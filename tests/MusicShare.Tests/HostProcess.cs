using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace MusicShare.Tests;

/// <summary>真的宿主进程（tests/MusicShare.TestHost）。启动后功能已经开启。</summary>
internal sealed class HostProcess : IDisposable
{
    private readonly Process _process;

    private HostProcess(Process process) => _process = process;

    public int Id => _process.Id;

    public Uri Url { get; private set; } = null!;

    private string Code { get; set; } = "";

    public static async Task<HostProcess> Start(string dataDirectory, string music)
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
                     "--data-dir", dataDirectory, "--folder", music, "--loopback"
                 })
            start.ArgumentList.Add(argument);
        var host = new HostProcess(Process.Start(start)!);
        try
        {
            var line = await host.Read();
            Assert.Equal("None", line.GetProperty("error").GetString());
            host.Url = new Uri(line.GetProperty("url").GetString()!);
            host.Code = line.GetProperty("code").GetString()!;
            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    public async Task<Browser> Login()
    {
        var browser = new Browser(Url);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Login(Code)).Status);
        return browser;
    }

    public async Task<JsonElement> Command(string text)
    {
        await _process.StandardInput.WriteLineAsync(text);
        await _process.StandardInput.FlushAsync();
        return await Read();
    }

    public async Task Kill()
    {
        _process.Kill();
        await _process.WaitForExitAsync();
    }

    private async Task<JsonElement> Read()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var line = JsonDocument.Parse((await _process.StandardOutput.ReadLineAsync(timeout.Token))!);
        return line.RootElement.Clone();
    }

    public void Dispose()
    {
        if (!_process.HasExited) _process.Kill();
        _process.WaitForExit();
        _process.Dispose();
    }
}
