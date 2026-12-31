using System.Buffers.Binary;
using System.Text;

namespace MusicCore.Tests;

/// <summary>手工拼出元数据读取要处理的几种结构（SEC-03）。</summary>
internal static class AudioBytes
{
    public static byte[] Concat(params byte[][] parts)
    {
        var all = new byte[parts.Sum(p => (long)p.Length)];
        var at = 0;
        foreach (var part in parts)
        {
            part.CopyTo(all, at);
            at += part.Length;
        }
        return all;
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    private static byte[] Big(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Little(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }

    /// <summary>
    /// 一层套一层：<paramref name="head"/> 按这一层内容的总长度生成这一层里子结构之前的部分。
    /// 从里向外算长度、从外向里写，层数多时不用反复复制。
    /// </summary>
    private static byte[] Nest(int depth, Func<long, byte[]> head)
    {
        var heads = new byte[depth][];
        long inner = 0;
        for (var i = depth - 1; i >= 0; i--)
        {
            heads[i] = head(inner);
            inner += heads[i].Length;
        }
        return Concat(heads);
    }

    // ---- MP4 ----

    private static byte[] Box(string type, byte[] body) => Concat(Big((uint)(8 + body.Length)), Ascii(type), body);

    /// <summary><paramref name="type"/> 套 <paramref name="depth"/> 层的 m4a。</summary>
    public static byte[] Mp4(string type, int depth)
    {
        var nested = Nest(depth, inner => Concat(Big((uint)(8 + inner)), Ascii(type)));
        // udta 和 ilst 只在它们该在的位置才往下读
        var moov = type switch
        {
            "moov" => nested,
            "ilst" => Box("moov", Box("udta", Box("meta", Concat(new byte[4], nested)))),
            _ => Box("moov", nested)
        };
        return Concat(Box("ftyp", Concat(Ascii("M4A "), new byte[4], Ascii("M4A mp42"))), moov);
    }

    // ---- ID3v2.4 ----

    private static byte[] Syncsafe(long value) =>
        new[] { (byte)(value >> 21 & 0x7F), (byte)(value >> 14 & 0x7F), (byte)(value >> 7 & 0x7F), (byte)(value & 0x7F) };

    public static byte[] Frame(string id, byte[] body) =>
        Concat(Ascii(id), Syncsafe(body.Length), new byte[2], body);

    public static byte[] Id3(params byte[][] frames)
    {
        var body = Concat(frames);
        return Concat(Ascii("ID3"), new byte[] { 4, 0, 0 }, Syncsafe(body.Length), body);
    }

    private static byte[] ChapterHead(string id) => id == "CHAP"
        // 元素编号、起止时间、起止偏移
        ? Concat(Ascii("c"), new byte[1], new byte[16])
        // 元素编号、标志、子项个数 1、子项编号
        : new byte[] { (byte)'t', 0, 3, 1, (byte)'c', 0 };

    /// <summary>章节帧套 <paramref name="depth"/> 层的 ID3 标签。</summary>
    public static byte[] NestedChapters(string id, int depth) => Id3(Nest(depth, inner =>
    {
        var head = ChapterHead(id);
        return Concat(Ascii(id), Syncsafe(head.Length + inner), new byte[2], head);
    }));

    /// <summary>一个带子标题帧的正常章节。</summary>
    public static byte[] Chapter(string title) =>
        Frame("CHAP", Concat(ChapterHead("CHAP"), Frame("TIT2", Concat(new byte[] { 3 }, Encoding.UTF8.GetBytes(title)))));

    public static byte[] Text(string id, string value) =>
        Frame(id, Concat(new byte[] { 3 }, Encoding.UTF8.GetBytes(value)));

    public static byte[] Picture(int size) => Frame("APIC",
        Concat(new byte[] { 3 }, Ascii("image/jpeg"), new byte[] { 0, 3, 0 }, new byte[size]));

    public static byte[] Lyrics(string value) =>
        Frame("USLT", Concat(new byte[] { 3 }, Ascii("zho"), new byte[1], Encoding.UTF8.GetBytes(value)));

    // ---- 带 ID3 标签的几种容器 ----

    private static byte[] MpegFrames()
    {
        var frame = new byte[417];
        new byte[] { 0xFF, 0xFB, 0x90, 0x64 }.CopyTo(frame, 0);
        return Concat(frame, frame, frame);
    }

    private static byte[] AdtsFrames()
    {
        var frame = new byte[64];
        new byte[] { 0xFF, 0xF1, 0x50, 0x80, 0x08, 0x1F, 0xFC }.CopyTo(frame, 0);
        return Concat(frame, frame, frame);
    }

    private static byte[] StreamInfo(bool last)
    {
        var info = new byte[34];
        // 最小、最大块长 4096；44100 Hz、双声道、16 位
        new byte[] { 0x10, 0x00, 0x10, 0x00, 0, 0, 0, 0, 0, 0, 0x0A, 0xC4, 0x42, 0xF0 }.CopyTo(info, 0);
        return Concat(new byte[] { (byte)(last ? 0x80 : 0), 0, 0, 34 }, info);
    }

    /// <summary>带一个 Vorbis 注释字段的 flac。</summary>
    public static byte[] FlacWithComment(string name, string value)
    {
        var field = Encoding.UTF8.GetBytes($"{name}={value}");
        var comment = Concat(Little(0), Little(1), Little((uint)field.Length), field);
        // 类型 4 是 VORBIS_COMMENT，最高位表示最后一个块
        var head = Big((uint)comment.Length);
        head[0] = 0x84;
        return Concat(Ascii("fLaC"), StreamInfo(last: false), head, comment, new byte[64]);
    }

    private static byte[] RiffChunk(string id, byte[] body) =>
        Concat(Ascii(id), Little((uint)body.Length), body, new byte[body.Length % 2]);

    private static byte[] AiffChunk(string id, byte[] body) =>
        Concat(Ascii(id), Big((uint)body.Length), body, new byte[body.Length % 2]);

    /// <summary>扩展名决定把 ID3 标签放在哪。</summary>
    public static byte[] WithTag(string extension, byte[] id3)
    {
        switch (extension)
        {
            case "mp3":
                return Concat(id3, MpegFrames());
            case "aac":
                return Concat(id3, AdtsFrames());
            case "flac":
                return Concat(id3, Ascii("fLaC"), StreamInfo(last: true), new byte[64]);
            case "wav":
                // PCM、单声道、8000 Hz、16 位
                var format = new byte[] { 1, 0, 1, 0, 0x40, 0x1F, 0, 0, 0x80, 0x3E, 0, 0, 2, 0, 16, 0 };
                var wave = Concat(Ascii("WAVE"), RiffChunk("fmt ", format), RiffChunk("data", new byte[64]),
                    RiffChunk("id3 ", id3));
                return Concat(Ascii("RIFF"), Little((uint)wave.Length), wave);
            case "aiff":
                // 单声道、32 帧、16 位、44100 Hz（80 位扩展浮点数）
                var common = new byte[] { 0, 1, 0, 0, 0, 32, 0, 16, 0x40, 0x0E, 0xAC, 0x44, 0, 0, 0, 0, 0, 0 };
                var form = Concat(Ascii("AIFF"), AiffChunk("COMM", common), AiffChunk("SSND", new byte[8 + 64]),
                    AiffChunk("ID3 ", id3));
                return Concat(Ascii("FORM"), Big((uint)form.Length), form);
            default:
                throw new ArgumentOutOfRangeException(nameof(extension));
        }
    }

    // ---- WMA ----

    private static readonly Guid AsfHeader = new("75B22630-668E-11CF-A6D9-00AA0062CE6C");
    private static readonly Guid AsfHeaderExtension = new("5FBF03B5-A92E-11CF-8EE3-00C00C205365");
    private static readonly Guid AsfReserved = new("ABD3D211-A9BA-11CF-8EE6-00C00C205365");

    private static byte[] Long(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return bytes;
    }

    /// <summary>扩展头套 <paramref name="depth"/> 层的 wma。</summary>
    public static byte[] Wma(int depth)
    {
        var nested = Nest(depth, inner => Concat(AsfHeaderExtension.ToByteArray(), Long(46 + inner),
            AsfReserved.ToByteArray(), new byte[] { 6, 0 }, Little((uint)inner)));
        return Concat(AsfHeader.ToByteArray(), Long(30 + nested.Length), Little(1), new byte[] { 1, 2 }, nested);
    }
}
