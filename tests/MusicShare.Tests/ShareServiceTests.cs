namespace MusicShare.Tests;

public sealed class ShareServiceTests : IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    private readonly TempFolder _music = new();
    private readonly TempFolder _other = new();
    private readonly TempFolder _data = new();
    private readonly ManualTimeProvider _time = new();
    private readonly ShareService _service;
    private readonly List<ShareSnapshot> _changes = new();

    public ShareServiceTests()
    {
        _service = new ShareService(new ShareEnvironment
        {
            Time = _time,
            DataDirectory = _data.Path,
            Addresses = new FakeAddresses(FakeAddresses.Loopback()),
            Protector = new FlipProtector(),
            FirstPort = Ports.Free()
        });
        _service.Changed += () => _changes.Add(_service.Snapshot);
    }

    public void Dispose()
    {
        _service.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _music.Dispose();
        _other.Dispose();
        _data.Dispose();
    }

    private IEnumerable<ShareState> ChangedStates => _changes.Select(c => c.State);

    [Fact]
    public void NewService_IsOff_WithNothingExposed()
    {
        var snapshot = _service.Snapshot;

        Assert.Equal(ShareState.Off, snapshot.State);
        Assert.Null(snapshot.AccessCode);
        Assert.Empty(snapshot.Addresses);
        Assert.False(snapshot.FolderAvailable);
        Assert.Equal(0, snapshot.ActiveTransfers);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Start_WithoutChosenFolder_ReturnsFolderMissingAndStaysOff(string folder)
    {
        var error = await _service.StartAsync(folder);

        Assert.Equal(ShareStartError.FolderMissing, error);
        Assert.Equal(ShareState.Off, _service.Snapshot.State);
        // 先进入 Starting 再检查：网络盘响应慢时面板上看得出正在开启
        Assert.Equal(new[] { ShareState.Starting, ShareState.Off }, ChangedStates);
    }

    [Fact]
    public async Task Start_WhenFolderNoLongerExists_ReturnsFolderMissingAndStaysOff()
    {
        _music.Delete();

        var error = await _service.StartAsync(_music.Path);

        Assert.Equal(ShareStartError.FolderMissing, error);
        Assert.Equal(ShareState.Off, _service.Snapshot.State);
    }

    [Fact]
    public async Task Start_WhenPathIsAFile_ReturnsFolderMissing()
    {
        var file = Path.Combine(_music.Path, "a.mp3");
        File.WriteAllText(file, "x");

        Assert.Equal(ShareStartError.FolderMissing, await _service.StartAsync(file));
        Assert.Equal(ShareState.Off, _service.Snapshot.State);
    }

    [Fact]
    public async Task Start_WithExistingFolder_TurnsOnThroughStarting()
    {
        var error = await _service.StartAsync(_music.Path);

        Assert.Equal(ShareStartError.None, error);
        Assert.Equal(ShareState.On, _service.Snapshot.State);
        Assert.True(_service.Snapshot.FolderAvailable);
        Assert.Equal(new[] { ShareState.Starting, ShareState.On }, ChangedStates);
    }

    [Fact]
    public async Task Start_WhenAlreadyOn_DoesNothing()
    {
        await _service.StartAsync(_music.Path);
        _changes.Clear();

        Assert.Equal(ShareStartError.None, await _service.StartAsync(_music.Path));
        Assert.Empty(_changes);
    }

    [Fact]
    public async Task Stop_WhenOn_TurnsOffThroughStopping()
    {
        await _service.StartAsync(_music.Path);
        _changes.Clear();

        await _service.StopAsync();

        Assert.Equal(new[] { ShareState.Stopping, ShareState.Off }, ChangedStates);
        Assert.False(_service.Snapshot.FolderAvailable);
    }

    [Fact]
    public async Task Stop_WhenOff_DoesNothing()
    {
        await _service.StopAsync();

        Assert.Empty(_changes);
        Assert.Equal(ShareState.Off, _service.Snapshot.State);
    }

    [Fact]
    public async Task RapidToggling_IsSerialized_AndEndsInTheLastRequestedState()
    {
        var calls = new List<Task>();
        for (var i = 0; i < 20; i++)
        {
            calls.Add(_service.StartAsync(_music.Path));
            calls.Add(_service.StopAsync());
        }
        calls.Add(_service.StartAsync(_music.Path));

        await Task.WhenAll(calls);

        Assert.Equal(ShareState.On, _service.Snapshot.State);
    }

    [Fact]
    public async Task FolderRemovedWhileOn_IsReportedAtTheNextCheck_AndStaysOn()
    {
        await _service.StartAsync(_music.Path);
        _changes.Clear();
        _music.Delete();

        _time.Advance(CheckInterval - TimeSpan.FromMilliseconds(1));
        Assert.Empty(_changes);

        _time.Advance(TimeSpan.FromMilliseconds(1));

        var change = Assert.Single(_changes);
        Assert.Equal(ShareState.On, change.State);
        Assert.False(change.FolderAvailable);
    }

    [Fact]
    public async Task FolderComingBack_BecomesAvailableWithoutRestarting()
    {
        await _service.StartAsync(_music.Path);
        _music.Delete();
        _time.Advance(CheckInterval);

        _music.Recreate();
        _time.Advance(CheckInterval);

        Assert.Equal(ShareState.On, _service.Snapshot.State);
        Assert.True(_service.Snapshot.FolderAvailable);
    }

    [Fact]
    public async Task UnchangedFolder_RaisesNoChangeOnChecks()
    {
        await _service.StartAsync(_music.Path);
        _changes.Clear();

        _time.Advance(CheckInterval * 3);

        Assert.Empty(_changes);
    }

    [Fact]
    public async Task AfterStop_FolderIsNoLongerWatched()
    {
        await _service.StartAsync(_music.Path);
        await _service.StopAsync();
        _changes.Clear();
        _music.Delete();

        _time.Advance(CheckInterval * 3);

        Assert.Empty(_changes);
    }

    [Fact]
    public async Task SwitchFolder_WhileOn_WatchesTheNewFolderOnly()
    {
        await _service.StartAsync(_music.Path);
        await _service.SwitchFolderAsync(_other.Path);
        _changes.Clear();

        _music.Delete();
        _time.Advance(CheckInterval);
        Assert.Empty(_changes);

        _other.Delete();
        _time.Advance(CheckInterval);
        Assert.False(_service.Snapshot.FolderAvailable);
    }

    [Fact]
    public async Task SwitchFolder_FromUnavailableFolder_IsAvailableImmediately()
    {
        await _service.StartAsync(_music.Path);
        _music.Delete();
        _time.Advance(CheckInterval);
        _changes.Clear();

        await _service.SwitchFolderAsync(_other.Path);

        var change = Assert.Single(_changes);
        Assert.Equal(ShareState.On, change.State);
        Assert.True(change.FolderAvailable);
    }

    [Fact]
    public async Task SwitchFolder_ToTheSameFolder_ChangesNothing()
    {
        await _service.StartAsync(_music.Path);
        _changes.Clear();

        await _service.SwitchFolderAsync(_music.Path + Path.DirectorySeparatorChar);

        Assert.Empty(_changes);
    }

    [Fact]
    public async Task SwitchFolder_WhileOff_StaysOff()
    {
        await _service.SwitchFolderAsync(_other.Path);

        Assert.Equal(ShareState.Off, _service.Snapshot.State);
        Assert.Empty(_changes);
    }

    [Fact]
    public async Task Dispose_TurnsOff_AndCannotBeStartedAgain()
    {
        await _service.StartAsync(_music.Path);

        await _service.DisposeAsync();

        Assert.Equal(ShareState.Off, _service.Snapshot.State);
        Assert.Equal(ShareStartError.Unknown, await _service.StartAsync(_music.Path));
        Assert.Equal(ShareState.Off, _service.Snapshot.State);
    }

    [Fact]
    public async Task ThrowingChangedHandler_DoesNotBreakTheSwitch_AndIsDiagnosed()
    {
        var diagnosed = new List<Exception?>();
        _service.Diagnostic = (_, e) => diagnosed.Add(e);
        _service.Changed += () => throw new InvalidOperationException("界面出错");

        Assert.Equal(ShareStartError.None, await _service.StartAsync(_music.Path));
        await _service.StopAsync();

        Assert.Equal(ShareState.Off, _service.Snapshot.State);
        Assert.Contains(diagnosed, e => e is InvalidOperationException);
    }

    [Fact]
    public async Task Diagnostic_RecordsOnAndOff_WithoutFolderPaths()
    {
        var messages = new List<string>();
        _service.Diagnostic = (message, _) => messages.Add(message);

        await _service.StartAsync(_music.Path);
        await _service.SwitchFolderAsync(_other.Path);
        await _service.StopAsync();

        Assert.Contains("开启", messages);
        Assert.Contains("关闭", messages);
        Assert.DoesNotContain(messages, m => m.Contains(_music.Path) || m.Contains(_other.Path));
    }
}
