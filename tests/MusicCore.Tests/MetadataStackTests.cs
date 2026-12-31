using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Xunit;

namespace MusicCore.Tests;

/// <summary>SEC-03：嵌套很深的文件不能让播放器栈溢出退出。每个用例在单独的进程里读。</summary>
public sealed class MetadataStackTests : IDisposable
{
    private const int Depth = 20000;

    private readonly string _dir = Directory.CreateTempSubdirectory("wmp-metadata-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task<Program.Probe> Read(string name, byte[] content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, content);
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var argument in new[] { typeof(Program).Assembly.Location, "probe", path })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);
        var text = await error;
        Assert.True(process.ExitCode == 0, $"退出码 {process.ExitCode}：{text[..Math.Min(300, text.Length)]}");
        return JsonSerializer.Deserialize<Program.Probe>(await output)!;
    }

    [Theory]
    [InlineData("moov")]
    [InlineData("trak")]
    [InlineData("stbl")]
    [InlineData("udta")]
    [InlineData("ilst")]
    public async Task DeeplyNestedMp4Boxes_OnlyShowTheFileName(string box)
    {
        var read = await Read($"套娃-{box}.m4a", AudioBytes.Mp4(box, Depth));

        Assert.Equal($"套娃-{box}", read.Title);
    }

    [Theory]
    [InlineData("CHAP", "mp3")]
    [InlineData("CHAP", "flac")]
    [InlineData("CHAP", "aac")]
    [InlineData("CHAP", "wav")]
    [InlineData("CHAP", "aiff")]
    [InlineData("CTOC", "mp3")]
    [InlineData("CTOC", "flac")]
    [InlineData("CTOC", "aac")]
    [InlineData("CTOC", "wav")]
    [InlineData("CTOC", "aiff")]
    public async Task DeeplyNestedChapterFrames_OnlyShowTheFileName(string frame, string extension)
    {
        var read = await Read($"章节-{frame}.{extension}",
            AudioBytes.WithTag(extension, AudioBytes.NestedChapters(frame, Depth)));

        Assert.Equal($"章节-{frame}", read.Title);
    }

    [Fact]
    public async Task DeeplyNestedWmaHeaderExtensions_OnlyShowTheFileName()
    {
        var read = await Read("扩展头.wma", AudioBytes.Wma(Depth));

        Assert.Equal("扩展头", read.Title);
    }

    /// <summary>不解析章节帧以后，标题、封面照样读得到。每种容器一个，也证明上面几种文件的标签确实会被读到。</summary>
    [Theory]
    [InlineData("mp3")]
    [InlineData("flac")]
    [InlineData("aac")]
    [InlineData("wav")]
    [InlineData("aiff")]
    public async Task OrdinaryChapters_DoNotGetInTheWay(string extension)
    {
        var tag = AudioBytes.Id3(AudioBytes.Text("TIT2", "歌名"), AudioBytes.Chapter("第一章"), AudioBytes.Picture(100));

        var read = await Read($"带章节.{extension}", AudioBytes.WithTag(extension, tag));

        Assert.Equal(("歌名", 100), (read.Title, read.Artwork));
    }
}
