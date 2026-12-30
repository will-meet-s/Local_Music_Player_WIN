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
        var lines = output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToArray();
        return (exitCode, lines);
    }

    private string[] Args => new[] { "--data-dir", _data.Path, "--folder", _music.Path };

    private static string? State(JsonElement line) => line.GetProperty("state").GetString();

    [Fact]
    public async Task Startup_TurnsOnAndAnnouncesItself()
    {
        var (exitCode, lines) = await Run(Args, "snapshot", "exit");

        Assert.Equal(0, exitCode);
        Assert.Equal(Environment.ProcessId, lines[0].GetProperty("pid").GetInt32());
        Assert.Equal(JsonValueKind.Null, lines[0].GetProperty("url").ValueKind);
        Assert.Equal(JsonValueKind.Null, lines[0].GetProperty("code").ValueKind);
        Assert.Equal("On", State(lines[1]));
        Assert.True(lines[1].GetProperty("folderAvailable").GetBoolean());
    }

    [Fact]
    public async Task EveryCommand_AnswersWithOneLine()
    {
        var (_, lines) = await Run(Args, "stop", "start", $"switch {_other.Path}", "snapshot", "bogus", "exit");

        Assert.Equal(1 + 6, lines.Length);
        Assert.Equal("Off", State(lines[1]));
        Assert.Equal("On", State(lines[2]));
        Assert.Equal("None", lines[2].GetProperty("error").GetString());
        Assert.Equal("On", State(lines[3]));
        Assert.Equal("unknown_command", lines[5].GetProperty("error").GetString());
        Assert.Equal("Off", State(lines[6]));
    }

    [Fact]
    public async Task Start_WithMissingFolder_ReportsFolderMissing()
    {
        _music.Delete();

        var (_, lines) = await Run(Args, "start", "exit");

        Assert.Equal("FolderMissing", lines[1].GetProperty("error").GetString());
        Assert.Equal("Off", State(lines[1]));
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
        Assert.Equal("bad_arguments", lines[0].GetProperty("error").GetString());
    }
}
