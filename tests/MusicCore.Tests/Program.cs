using System.Text.Json;
using MusicCore.Library;

namespace MusicCore.Tests;

/// <summary>
/// 让测试能另开一个进程读元数据：构造出来的文件读的时候要是栈溢出，整个进程直接退出，捕获不到。
/// 用法：<c>dotnet MusicCore.Tests.dll probe &lt;文件&gt;</c>。跑测试时不经过这里。
/// </summary>
internal static class Program
{
    internal sealed record Probe(string Title, string? Artist, string? Album, int Artwork, int Lyrics);

    private static int Main(string[] args)
    {
        if (args is not ["probe", var path]) return 2;
        // 播放器在线程池线程上读元数据，Windows 上这类线程的栈只有 1 MB 多。这里照样用小栈：
        // 主线程的栈大得多，有几种文件在它上面套 2 万层也不崩，测不出问题
        Probe? probe = null;
        var reader = new Thread(() =>
        {
            var track = MetadataLoader.Load(path);
            probe = new Probe(track.Title, track.Artist, track.Album,
                track.Artwork?.Length ?? 0, track.EmbeddedLyrics?.Length ?? 0);
        }, maxStackSize: 1024 * 1024);
        reader.Start();
        reader.Join();
        if (probe is null) return 1;
        Console.Write(JsonSerializer.Serialize(probe));
        return 0;
    }
}
