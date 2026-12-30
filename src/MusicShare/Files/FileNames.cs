using System.Text;
using MusicCore.Library;

namespace MusicShare.Files;

/// <summary>网页传来的文件名怎么变成能放进音乐文件夹的名字（MPC-750 设计 4.4，NFR-002）。</summary>
internal static class FileNames
{
    private const int MaxLength = 200;
    private const int MaxFullPath = 255;
    private const int MinRoom = 20;

    private static readonly HashSet<string> Reserved = BuildReserved();

    /// <summary>
    /// 只留文件名本身，去掉 Windows 不能用的内容。结果不含目录分隔符，拼在文件夹后面不会跑到外面。
    /// </summary>
    public static string Clean(string raw)
    {
        var name = raw[(raw.LastIndexOfAny(new[] { '/', '\\' }) + 1)..];

        var builder = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
        {
            // 半个代理字符会被读成 U+FFFD，可以照常当文件名
            if (Rune.IsControl(rune) || IsBidiControl(rune.Value) || IsNoncharacter(rune.Value)) continue;
            builder.Append(rune.Value is '<' or '>' or ':' or '"' or '|' or '?' or '*' ? "_" : rune.ToString());
        }
        name = builder.ToString().Normalize(NormalizationForm.FormC).TrimEnd('.', ' ');

        var extension = Path.GetExtension(name);
        var stem = name[..^extension.Length];
        if (stem.Length == 0) return "未命名" + extension;

        // 保留名看第一个点之前的部分：CON.a.mp3 在部分 Windows 上同样打不开
        var head = stem.Split('.')[0].TrimEnd(' ');
        return Reserved.Contains(head) ? "_" + name : name;
    }

    public static bool IsSupported(string name) => LibraryScanner.SupportedExtensions.Contains(Path.GetExtension(name));

    /// <summary>
    /// 第 <paramref name="index"/> 个候选名：0 是原名，之后是「歌名 (1).mp3」。过长时截短主名。
    /// </summary>
    /// <returns>文件夹路径太长，放不下像样的文件名时为 null。</returns>
    public static string? Candidate(string folder, string cleanName, int index)
    {
        var room = Math.Min(MaxLength, MaxFullPath - folder.Length - 1);
        if (room < MinRoom) return null;

        var extension = Path.GetExtension(cleanName);
        var suffix = (index == 0 ? "" : $" ({index})") + extension;
        var stem = cleanName[..^extension.Length];
        var keep = room - suffix.Length;
        if (keep < 1) return null;
        if (stem.Length > keep)
        {
            // 不能把一个字符截成两半
            if (char.IsHighSurrogate(stem[keep - 1])) keep--;
            stem = stem[..keep].TrimEnd('.', ' ');
        }
        return stem + suffix;
    }

    /// <summary>Unicode 非字符。留着的话下面的归一化会抛异常。</summary>
    private static bool IsNoncharacter(int c) => c is >= 0xFDD0 and <= 0xFDEF || (c & 0xFFFE) == 0xFFFE;

    private static bool IsBidiControl(int c) =>
        c is 0x061C or 0x200E or 0x200F or (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069);

    private static HashSet<string> BuildReserved()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" };
        foreach (var digit in "0123456789¹²³")
        {
            names.Add("COM" + digit);
            names.Add("LPT" + digit);
        }
        return names;
    }
}
