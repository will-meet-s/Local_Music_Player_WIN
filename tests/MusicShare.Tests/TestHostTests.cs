using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MusicShare.TestHost;

namespace MusicShare.Tests;

public sealed class TestHostTests : IDisposable
{
    private readonly TempFolder _data = new();
    private readonly TempFolder _music = new();
    private readonly TempFolder _other = new();

    public void Dispose()
    {
        _data.Dispose();
        _music.Dispose();
        _other.Dispose();
    }

    private async Task<(int ExitCode, JsonElement[] Lines)> Run(string[] args, params string[] commands)
    {
        var output = new StringWriter();
        var exitCode = await HostSession.RunAsync(args, new StringReader(string.Join('\n', commands)), output);
        return (exitCode, Parse(output.ToString()));
    }

    private static JsonElement[] Parse(string output) => output
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(l => JsonDocument.Parse(l).RootElement.Clone())
        .ToArray();

    private string[] Args => new[] { "--data-dir", _data.Path, "--folder", _music.Path, "--loopback" };

    private static string? Text(JsonElement line, string name) => line.GetProperty(name).GetString();

    private static string? State(JsonElement line) => Text(line, "state");

    private static string FirstUrl(JsonElement line) =>
        line.GetProperty("addresses")[0].GetProperty("url").GetString()!;

    [Fact]
    public async Task Startup_TurnsOnAndAnnouncesItself()
    {
        var (exitCode, lines) = await Run(Args, "snapshot", "exit");

        Assert.Equal(0, exitCode);
        Assert.Equal(Environment.ProcessId, lines[0].GetProperty("pid").GetInt32());
        Assert.Matches(@"^https://127\.0\.0\.1:\d+/$", Text(lines[0], "url"));
        Assert.Matches("^[0-9]{6}$", Text(lines[0], "code"));
        Assert.Equal(Text(lines[0], "code"), Text(lines[1], "code"));
        Assert.Equal("None", Text(lines[0], "error"));
        Assert.Equal("On", State(lines[1]));
        Assert.True(lines[1].GetProperty("folderAvailable").GetBoolean());
    }

    [Fact]
    public async Task Startup_WithMissingFolder_SaysWhy()
    {
        _music.Delete();

        var (_, lines) = await Run(Args, "exit");

        Assert.Equal("FolderMissing", Text(lines[0], "error"));
        Assert.Equal(JsonValueKind.Null, lines[0].GetProperty("url").ValueKind);
    }

    [Fact]
    public async Task EveryCommand_AnswersWithOneLine()
    {
        var (_, lines) = await Run(Args, "stop", "start", $"switch {_other.Path}", "snapshot", "bogus", "exit");

        Assert.Equal(1 + 6, lines.Length);
        Assert.Equal("Off", State(lines[1]));
        Assert.Equal("On", State(lines[2]));
        Assert.Equal("None", Text(lines[2], "error"));
        Assert.Equal("On", State(lines[3]));
        Assert.Equal("unknown_command", Text(lines[5], "error"));
        Assert.Equal("Off", State(lines[6]));
    }

    [Fact]
    public async Task Addresses_ReplacesTheShownAddress()
    {
        // 地址变化有 1 秒的合并延迟，机器忙时还要更久：反复问到换过来为止
        var output = new StringWriter();
        var commands = new SnapshotUntil(output, "addresses 127.0.0.5/8",
            line => line.GetProperty("addresses").GetArrayLength() > 0 &&
                FirstUrl(line).StartsWith("https://127.0.0.5:"),
            TimeSpan.FromSeconds(10));

        await HostSession.RunAsync(Args, commands, output);

        // 最后一行是 exit 的回应，已经关闭，没有地址
        Assert.StartsWith("https://127.0.0.5:", FirstUrl(Parse(output.ToString())[^2]));
    }

    [Theory]
    [InlineData("addresses 192.168.1.20/24")]
    [InlineData("addresses 127.0.0.5")]
    [InlineData("addresses 127.0.0.5/40")]
    [InlineData("addresses nonsense/8")]
    public async Task Addresses_AcceptsLoopbackOnly(string command)
    {
        var (_, lines) = await Run(Args, command, "exit");

        Assert.Equal("bad_address", Text(lines[1], "error"));
    }

    [Fact]
    public async Task LoopbackPrefix_IsTakenFromTheOptionalValue()
    {
        var (exitCode, lines) = await Run(Args.Append("29").ToArray(), "exit");

        Assert.Equal(0, exitCode);
        Assert.Equal("None", Text(lines[0], "error"));
    }

    [Fact]
    public async Task Diagnostics_GoToShareLogInTheDataFolder()
    {
        await Run(Args, "exit");

        var log = File.ReadAllText(Path.Combine(_data.Path, "share.log"));
        Assert.Contains("开启", log);
        Assert.Contains("关闭", log);
    }

    [Theory]
    [InlineData("--data-dir")]
    [InlineData("--unknown", "x")]
    public async Task BadArguments_ExitWithUsageError(params string[] args)
    {
        var (exitCode, lines) = await Run(args);

        Assert.Equal(2, exitCode);
        Assert.Equal("bad_arguments", Text(lines[0], "error"));
    }

    /// <summary>真的起一个进程：标准输入固定按 UTF-8 读，中文路径不随控制台代码页变。</summary>
    [Fact]
    public async Task RealProcess_ReadsChinesePathsAsUtf8()
    {
        var chinese = Path.Combine(_other.Path, "音乐 文件夹");
        Directory.CreateDirectory(chinese);
        var utf8 = new UTF8Encoding(false);
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = utf8
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "MusicShare.TestHost.dll"));
        foreach (var argument in Args) start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        await process.StandardInput.BaseStream.WriteAsync(utf8.GetBytes($"switch {chinese}\nexit\n"));
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);

        var lines = Parse(output);
        Assert.Equal(0, process.ExitCode);
        Assert.False(output.StartsWith('\uFEFF'));
        Assert.True(lines[1].GetProperty("folderAvailable").GetBoolean());
    }

    /// <summary>给出第一条命令后反复读 snapshot，直到回应符合条件或超时，再退出。</summary>
    private sealed class SnapshotUntil(StringWriter output, string command, Func<JsonElement, bool> done,
        TimeSpan limit) : TextReader
    {
        private readonly Stopwatch _clock = new();

        public override async Task<string?> ReadLineAsync()
        {
            if (!_clock.IsRunning)
            {
                _clock.Start();
                return command;
            }
            if (done(Parse(output.ToString())[^1]) || _clock.Elapsed > limit) return "exit";
            await Task.Delay(100);
            return "snapshot";
        }
    }
}
