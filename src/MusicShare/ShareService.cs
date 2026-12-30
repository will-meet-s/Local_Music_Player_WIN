namespace MusicShare;

public enum ShareState { Off, Starting, On, Stopping }

public enum ShareStartError { None, FolderMissing, PortUnavailable, CertificateFailed, Unknown }

public sealed record ShareAddress(string NetworkName, string Url);

public sealed record ShareSnapshot(ShareState State, string? AccessCode,
    IReadOnlyList<ShareAddress> Addresses, bool FolderAvailable, int ActiveTransfers);

/// <summary>
/// 网页传歌的唯一对外入口（MPC-750 设计 2.2）。开关状态只在内存里，每次启动软件都是关闭（FR-002）。
/// </summary>
public sealed class ShareService : IAsyncDisposable
{
    private static readonly TimeSpan FolderCheckInterval = TimeSpan.FromSeconds(5);

    private static readonly ShareSnapshot OffSnapshot =
        new(ShareState.Off, null, Array.Empty<ShareAddress>(), false, 0);

    private readonly TimeProvider _time;

    // StartAsync、StopAsync、SwitchFolderAsync 串行执行，连点开关时后一次等前一次做完
    private readonly SemaphoreSlim _gate = new(1, 1);

    // 保护下面三个字段：定时检查在线程池上跑，不走 _gate
    private readonly object _sync = new();
    private ShareSnapshot _snapshot = OffSnapshot;
    private string _folder = "";
    private ITimer? _folderTimer;

    private bool _disposed;

    /// <summary>接 crash.log。内容里不放访问码、令牌和文件名（设计 5.5）。</summary>
    public Action<string, Exception?>? Diagnostic;

    public ShareService() : this(TimeProvider.System) { }

    internal ShareService(TimeProvider time) => _time = time;

    public ShareSnapshot Snapshot
    {
        get { lock (_sync) return _snapshot; }
    }

    /// <summary>在任意线程触发，界面自行切回 UI 线程。</summary>
    public event Action? Changed;

    public async Task<ShareStartError> StartAsync(string folder)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return ShareStartError.Unknown;
            if (Snapshot.State == ShareState.On) return ShareStartError.None;

            // 移动硬盘、网络盘上的检查可能很慢，不能占着界面线程
            if (!await FolderExistsAsync(folder).ConfigureAwait(false)) return ShareStartError.FolderMissing;

            Publish(OffSnapshot with { State = ShareState.Starting });
            lock (_sync)
            {
                _folder = Normalize(folder);
                _folderTimer = _time.CreateTimer(_ => CheckFolder(), null,
                    FolderCheckInterval, Timeout.InfiniteTimeSpan);
            }
            Publish(OffSnapshot with { State = ShareState.On, FolderAvailable = true });
            Report("开启");
            return ShareStartError.None;
        }
        catch (Exception e)
        {
            Report("开启失败", e);
            Release();
            return ShareStartError.Unknown;
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Snapshot.State == ShareState.Off) return;

            Publish(Snapshot with { State = ShareState.Stopping });
            Release();
            Report("关闭");
        }
        finally { _gate.Release(); }
    }

    public async Task SwitchFolderAsync(string folder)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // 关闭状态下没有要切换的东西，下次开启时由 StartAsync 传入当前文件夹
            if (Snapshot.State != ShareState.On) return;

            var next = Normalize(folder);
            // Windows 路径不区分大小写；重选同一个文件夹不能打断传输（设计 4.8）
            lock (_sync)
            {
                if (string.Equals(next, _folder, StringComparison.OrdinalIgnoreCase)) return;
            }

            var available = await FolderExistsAsync(next).ConfigureAwait(false);
            ShareSnapshot updated;
            lock (_sync)
            {
                _folder = next;
                updated = _snapshot with { FolderAvailable = available };
            }
            Publish(updated);
            Report("切换文件夹");
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    private static Task<bool> FolderExistsAsync(string folder) =>
        Task.Run(() => !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder));

    private static string Normalize(string folder) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    private void Release()
    {
        lock (_sync)
        {
            _folderTimer?.Dispose();
            _folderTimer = null;
            _folder = "";
        }
        Publish(OffSnapshot);
    }

    /// <summary>文件夹不可用时功能保持开启，恢复后不用重新开启（FR-013、设计 4.8）。</summary>
    private void CheckFolder()
    {
        string folder;
        lock (_sync) folder = _folder;

        var available = Directory.Exists(folder);

        var changed = false;
        lock (_sync)
        {
            // 检查期间可能已经关闭或换了文件夹，这时结果作废
            if (_folderTimer is null) return;
            if (folder == _folder && _snapshot.State == ShareState.On && available != _snapshot.FolderAvailable)
            {
                _snapshot = _snapshot with { FolderAvailable = available };
                changed = true;
            }
            // 一次性定时器，做完再排下一次，慢盘上不会叠在一起
            _folderTimer.Change(FolderCheckInterval, Timeout.InfiniteTimeSpan);
        }
        if (changed) RaiseChanged();
    }

    private void Publish(ShareSnapshot snapshot)
    {
        lock (_sync)
        {
            if (snapshot == _snapshot) return;
            _snapshot = snapshot;
        }
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception e)
        {
            // 界面刷新出错不能把开关卡在中间状态
            Report("状态通知失败", e);
        }
    }

    private void Report(string message, Exception? error = null) => Diagnostic?.Invoke(message, error);
}
