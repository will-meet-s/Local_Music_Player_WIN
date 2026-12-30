using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using MusicCore.Library;

namespace MusicShare.Tests;

/// <summary>TC-750-067：上传到一半时强制结束真的宿主进程。</summary>
public sealed class KilledHostTests : IDisposable
{
    // 用例写的是 1 GB。会不会留下不完整的文件和大小无关，这里用 100 MB，省时间和磁盘
    private const int Size = 100 * 1024 * 1024;

    private readonly TempFolder _data = new();
    private readonly TempFolder _music = new();
    private readonly List<Process> _processes = new();

    public void Dispose()
    {
        foreach (var process in _processes)
        {
            if (!process.HasExited) process.Kill();
            process.WaitForExit();
            process.Dispose();
        }
        _data.Dispose();
        _music.Dispose();
    }

    [Fact]
    public async Task KilledHalfway_LeavesNoPartialSong_AndTheNextStartCleansUp()
    {
        var content = new byte[Size];
        new Random(67).NextBytes(content);
        var (first, browser) = await Start();
        using (browser)
        {
            var half = new HalfContent(content);
            var id = Browser.NewId();
            var upload = browser.Send(HttpMethod.Put, $"api/uploads/{id}?name=big.flac", content: half);
            await WaitUntil(async () => await Sent(browser, id) == Size / 2);

            first.Kill();
            await first.WaitForExitAsync();
            half.Release();
            await Assert.ThrowsAsync<HttpRequestException>(() => upload);
        }

        // 临时文件还在，但曲库扫描不到
        Assert.Single(Files(), f => f.EndsWith(".part", StringComparison.Ordinal));
        Assert.Single(Files());
        Assert.Empty(LibraryScanner.Scan(_music.Path));

        var (_, again) = await Start();
        using (again)
        {
            Assert.Empty(Files());
            Assert.Empty(await Songs(again));

            Assert.Equal(HttpStatusCode.OK, (await again.Upload("big.flac", content)).Status);
            Assert.Equal(new[] { "big.flac" }, Files());
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(_music.Path, "big.flac")));
            Assert.Single(LibraryScanner.Scan(_music.Path));
        }
    }

    private async Task<(Process Process, Browser Browser)> Start()
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = new UTF8Encoding(false)
        };
        foreach (var argument in new[]
                 {
                     Path.Combine(AppContext.BaseDirectory, "MusicShare.TestHost.dll"),
                     "--data-dir", _data.Path, "--folder", _music.Path, "--loopback"
                 })
            start.ArgumentList.Add(argument);
        var process = Process.Start(start)!;
        _processes.Add(process);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var line = JsonDocument.Parse((await process.StandardOutput.ReadLineAsync(timeout.Token))!).RootElement;
        Assert.Equal("None", line.GetProperty("error").GetString());
        var browser = new Browser(new Uri(line.GetProperty("url").GetString()!));
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Login(line.GetProperty("code").GetString()!)).Status);
        return (process, browser);
    }

    private string[] Files() => Directory.GetFiles(_music.Path, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(_music.Path, f)).ToArray();

    private static async Task<long> Sent(Browser browser, string id)
    {
        var (status, body) = await browser.Json(HttpMethod.Get, "api/transfers/" + id);
        return status == HttpStatusCode.OK ? JsonDocument.Parse(body).RootElement.GetProperty("sent").GetInt64() : 0;
    }

    private static async Task<JsonElement[]> Songs(Browser browser) =>
        JsonDocument.Parse((await browser.Json(HttpMethod.Get, "api/songs")).Body).RootElement
            .GetProperty("songs").EnumerateArray().ToArray();

    private static async Task WaitUntil(Func<Task<bool>> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(30), "等待超时");
            await Task.Delay(20);
        }
    }

    /// <summary>发出一半后停住，放行后再发另一半。</summary>
    private sealed class HalfContent(byte[] content) : HttpContent
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _released.TrySetResult();

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(content.AsMemory(0, content.Length / 2));
            await stream.FlushAsync();
            await _released.Task;
            await stream.WriteAsync(content.AsMemory(content.Length / 2));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = content.Length;
            return true;
        }
    }
}
