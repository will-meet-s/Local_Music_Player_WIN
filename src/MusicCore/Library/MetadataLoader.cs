using System.Runtime.CompilerServices;
using MusicCore.Models;
using MusicCore.Playback;
using TagLib.Id3v2;

namespace MusicCore.Library;

/// <summary>
/// 用 TagLib# 读取音频文件的元数据。
/// <para>
/// 相比 macOS 版这里省掉了自研的 FLAC Vorbis Comment 解析器 —— TagLib# 原生支持
/// ID3v2 / Vorbis Comment / MP4 atom / APE，歌词、封面、ReplayGain 一并覆盖。
/// </para>
/// <para>任何一步失败都只是让对应字段留空，不会抛错 —— 扫描不应因单个坏文件中断。</para>
/// <para>文件可能是别人经网页传进来的（MPC-750 SEC-03）：嵌套很深的结构会让 TagLib 递归到栈溢出，
/// 那是捕获不到的，整个播放器直接退出，下次启动扫描到它又退出。所以读文件时自己盯着栈和读取量。</para>
/// </summary>
public static class MetadataLoader
{
    /// <summary>Vorbis Comment 里表示歌词的字段名（不同打标签软件用法不一）。</summary>
    private static readonly string[] LyricsFieldNames =
        { "LYRICS", "UNSYNCEDLYRICS", "UNSYNCED LYRICS", "LYRIC" };

    // 超过上限的内容当作没有：封面和这些文本都留在内存里
    private const int MaxArtworkBytes = 20 * 1024 * 1024;
    private const int MaxTextLength = 1000;
    private const int MaxLyricsLength = 1_000_000;

    /// <summary>读一个文件的元数据总共最多要读这么多。</summary>
    private const long MaxRequestedBytes = 64 * 1024 * 1024;

    static MetadataLoader()
    {
        // 章节帧里可以再套章节帧，TagLib 在内存里递归解析，读文件时的栈检查管不到。播放器用不到章节，整帧不解析
        FrameFactory.AddFrameCreator((data, offset, header, version) =>
            header.FrameId == "CHAP" || header.FrameId == "CTOC" ? new UnknownFrame(header.FrameId) : null);
    }

    /// <summary>读取 <paramref name="path"/> 的元数据，返回填充后的 <see cref="Track"/>。</summary>
    public static Track Load(string path)
    {
        var track = new Track(path);

        try
        {
            using var file = TagLib.File.Create(new GuardedFile(path));

            ApplyTag(file, track);
            ApplyProperties(file, track);
            track.ReplayGain = ExtractReplayGain(file);
        }
        catch (Exception e) when (e is TagLib.CorruptFileException
                                       or TagLib.UnsupportedFormatException
                                       or IOException
                                       or UnauthorizedAccessException
                                       or InsufficientExecutionStackException)
        {
            // 标题已经降级为文件名，够用了
        }

        track.MetadataLoaded = true;
        return track;
    }

    private static void ApplyTag(TagLib.File file, Track track)
    {
        var tag = file.Tag;
        if (tag is null) return;

        if (Text(tag.Title) is { } title) track.Title = title;
        if (Text(tag.FirstPerformer ?? tag.FirstAlbumArtist) is { } artist) track.Artist = artist;
        if (Text(tag.Album) is { } album) track.Album = album;

        // TagLib 的通用 Lyrics 属性覆盖不到 Vorbis Comment 的自定义字段，补一次
        var lyrics = string.IsNullOrWhiteSpace(tag.Lyrics) ? ReadVorbisLyrics(file) : tag.Lyrics;
        if (lyrics is { Length: <= MaxLyricsLength }) track.EmbeddedLyrics = lyrics;

        // 先看大小再取内容：取内容要整份复制
        var picture = tag.Pictures?.FirstOrDefault()?.Data;
        if (picture is { Count: > 0 and <= MaxArtworkBytes }) track.Artwork = picture.Data;
    }

    /// <returns>空白或太长时为 null。</returns>
    private static string? Text(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaxTextLength ? value : null;

    private static void ApplyProperties(TagLib.File file, Track track)
    {
        var properties = file.Properties;
        if (properties is null) return;

        var seconds = properties.Duration.TotalSeconds;
        if (seconds > 0 && !double.IsInfinity(seconds)) track.Duration = seconds;
    }

    private static string? ReadVorbisLyrics(TagLib.File file)
    {
        if (file.GetTag(TagLib.TagTypes.Xiph) is not TagLib.Ogg.XiphComment xiph) return null;

        foreach (var name in LyricsFieldNames)
        {
            var values = xiph.GetField(name);
            var text = values?.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return null;
    }

    /// <summary>
    /// ReplayGain 的存放位置随容器而异：FLAC / OGG 在 Vorbis Comment 的自定义字段，
    /// mp3 在 ID3v2 的 TXXX 帧，还有些文件用 APE 标签。这里逐个来源找。
    /// </summary>
    private static ReplayGain? ExtractReplayGain(TagLib.File file)
    {
        double? gain = null;
        double? peak = null;

        void Absorb(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (gain is null && ReplayGain.IsTrackGainKey(key)) gain = ReplayGain.ParseGain(value);
            else if (peak is null && ReplayGain.IsTrackPeakKey(key)) peak = ReplayGain.ParsePeak(value);
        }

        if (file.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph)
        {
            foreach (var field in xiph)
                Absorb(field, xiph.GetField(field)?.FirstOrDefault());
        }

        if (file.GetTag(TagLib.TagTypes.Id3v2) is TagLib.Id3v2.Tag id3)
        {
            foreach (var frame in id3.GetFrames<TagLib.Id3v2.UserTextInformationFrame>())
                Absorb(frame.Description ?? "", frame.Text?.FirstOrDefault());
        }

        if (file.GetTag(TagLib.TagTypes.Ape) is TagLib.Ape.Tag ape)
        {
            foreach (var key in new[] { "REPLAYGAIN_TRACK_GAIN", "REPLAYGAIN_TRACK_PEAK" })
                Absorb(key, ape.GetItem(key)?.ToString());
        }

        var result = new ReplayGain(gain, peak);
        return result.IsEmpty ? null : result;
    }

    /// <summary>TagLib 读文件经过这里：栈快用完或读得太多时抛出可以捕获的异常。</summary>
    private sealed class GuardedFile : TagLib.File.IFileAbstraction
    {
        private long _requested;

        public GuardedFile(string path) => Name = path;

        public string Name { get; }

        public Stream ReadStream =>
            new GuardedStream(new FileStream(Name, FileMode.Open, FileAccess.Read, FileShare.Read), this);

        public Stream WriteStream => throw new NotSupportedException("只读元数据");

        public void CloseStream(Stream stream) => stream.Dispose();

        public void BeforeRead(int count)
        {
            // 结构一层套一层时 TagLib 每进一层都要读文件，在这里拦得住
            RuntimeHelpers.EnsureSufficientExecutionStack();
            _requested += count;
            if (_requested > MaxRequestedBytes) throw new IOException("元数据超过读取上限");
        }
    }

    private sealed class GuardedStream : Stream
    {
        private readonly FileStream _file;
        private readonly GuardedFile _guard;

        public GuardedStream(FileStream file, GuardedFile guard)
        {
            _file = file;
            _guard = guard;
        }

        public override bool CanRead => _file.CanRead;
        public override bool CanSeek => _file.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _file.Length;

        public override long Position
        {
            get => _file.Position;
            set => _file.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            _guard.BeforeRead(count);
            return _file.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            _guard.BeforeRead(buffer.Length);
            return _file.Read(buffer);
        }

        public override int ReadByte()
        {
            _guard.BeforeRead(1);
            return _file.ReadByte();
        }

        public override long Seek(long offset, SeekOrigin origin) => _file.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _file.Dispose();
            base.Dispose(disposing);
        }
    }
}
