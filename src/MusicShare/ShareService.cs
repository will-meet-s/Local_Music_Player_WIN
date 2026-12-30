using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MusicShare.Auth;
using MusicShare.Files;
using MusicShare.Net;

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
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    // 第一个文件传完后等这么久，把这期间传完的一起通知；不重新计时，连续上传时曲库也能在 10 秒内更新
    private static readonly TimeSpan UploadBatchDelay = TimeSpan.FromSeconds(2);

    // 换一次网络系统会连着通知好几次，等它稳定下来再读
    private static readonly TimeSpan AddressSettleDelay = TimeSpan.FromSeconds(1);

    private static readonly ShareSnapshot OffSnapshot =
        new(ShareState.Off, null, Array.Empty<ShareAddress>(), false, 0);

    private readonly ShareEnvironment _environment;

    // StartAsync、StopAsync、SwitchFolderAsync 串行执行，连点开关时后一次等前一次做完
    private readonly SemaphoreSlim _gate = new(1, 1);

    // 保护 _snapshot 和 _session。定时器和地址变化在线程池上跑，不走 _gate
    private readonly object _sync = new();

    // 读网卡和应用结果整体串行，免得先读到的旧结果盖掉后读到的新结果
    private readonly object _refresh = new();

    private ShareSnapshot _snapshot = OffSnapshot;
    private Session? _session;
    private bool _disposed;

    /// <summary>接 crash.log。内容里不放访问码、令牌和文件名（设计 5.5）。</summary>
    public Action<string, Exception?>? Diagnostic;

    public ShareService() : this(new ShareEnvironment()) { }

    internal ShareService(ShareEnvironment environment) => _environment = environment;

    public ShareSnapshot Snapshot
    {
        get { lock (_sync) return _snapshot; }
    }

    /// <summary>浏览器自己下载的登记，关闭状态下为 null。只给自动测试看。</summary>
    internal DownloadRegistry? Downloads
    {
        get { lock (_sync) return _session?.Downloads; }
    }

    /// <summary>在任意线程触发，界面自行切回 UI 线程。</summary>
    public event Action? Changed;

    /// <summary>网页传来了新文件：（文件夹, 新文件完整路径）。在任意线程触发。</summary>
    public event Action<string, IReadOnlyList<string>>? FilesUploaded;

    public async Task<ShareStartError> StartAsync(string folder)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return ShareStartError.Unknown;
            if (Snapshot.State == ShareState.On) return ShareStartError.None;

            // 先进入 Starting 再检查：网络盘响应慢时，面板上看得出正在开启
            Update(_ => OffSnapshot with { State = ShareState.Starting });
            var error = await TurnOnAsync(folder).ConfigureAwait(false);
            if (error != ShareStartError.None) Update(_ => OffSnapshot);
            return error;
        }
        catch (Exception e)
        {
            Report("开启失败", e);
            await ReleaseAsync().ConfigureAwait(false);
            return ShareStartError.Unknown;
        }
        finally { _gate.Release(); }
    }

    private async Task<ShareStartError> TurnOnAsync(string folder)
    {
        // 移动硬盘、网络盘上的检查可能很慢，不能占着界面线程
        if (!await FolderExistsAsync(folder).ConfigureAwait(false)) return ShareStartError.FolderMissing;

        X509Certificate2 certificate;
        try
        {
            certificate = await Task.Run(() => ShareCertificate.LoadOrCreate(
                _environment.DataDirectory, _environment.Protector, _environment.Time)).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Report("证书处理失败", e);
            return ShareStartError.CertificateFailed;
        }

        // 上次没传完的临时文件（软件被强制结束时会留下）
        var path = Normalize(folder);
        await Task.Run(() => UploadStore.Cleanup(path)).ConfigureAwait(false);

        Session? session = null;
        HashCache? hashes = null;
        try
        {
            var connections = new ConnectionGate(_environment.Time, message => Report(message));
            connections.Update(_environment.Addresses.GetAddresses());

            var code = AccessCode.Generate();
            var shared = new SharedFolder(path);
            var downloads = new DownloadRegistry(_environment.Time);
            var transfers = new TransferRegistry(_environment.Time) { OtherActive = () => downloads.ActiveCount };
            var closing = new CancellationTokenSource();
            hashes = new HashCache(_environment.DataDirectory);
            var uploads = new UploadApi(_environment.Time, () => Describe(shared),
                new UploadStore(hashes, _environment.FreeSpace, _environment.CreatePart), hashes, transfers, downloads,
                // 能走到这里的请求都在访问码显示出来之后，那时 session 已经建好
                (to, saved) => OnUploaded(session!, to, saved), CheckSoon);
            var songs = new SongApi(_environment.Time, () => Describe(shared), hashes, CheckSoon);
            var files = new DownloadApi(_environment.Time, () => Describe(shared), downloads, transfers, hashes,
                CheckSoon, closing.Token);
            var api = new ShareApi(code, _environment.Time, () => Describe(shared), uploads, songs, files);

            var server = await ShareServer.StartAsync(_environment.FirstPort, _environment.Bind,
                certificate, connections, api, Report).ConfigureAwait(false);
            if (server is null) return ShareStartError.PortUnavailable;

            session = new Session(shared, code, server, connections, certificate, transfers, downloads, closing,
                hashes);
            transfers.ActiveChanged += () => CountTransfers(session);
            downloads.Changed += () => CountTransfers(session);
        }
        finally
        {
            if (session is null)
            {
                certificate.Dispose();
                hashes?.Dispose();
            }
        }

        session.CheckTimer = _environment.Time.CreateTimer(_ => Check(), null, CheckInterval, Timeout.InfiniteTimeSpan);
        session.AddressTimer = _environment.Time.CreateTimer(_ => ApplyAddressChange(), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        session.UploadTimer = _environment.Time.CreateTimer(_ => AnnounceUploads(session), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        lock (_sync) _session = session;
        _environment.Addresses.Changed += OnAddressesChanged;

        Update(_ => OffSnapshot with
        {
            State = ShareState.On,
            AccessCode = session.Code.Value,
            FolderAvailable = true,
            Addresses = Describe(session.Connections.Shown, session.Server.Port)
        });
        Report("开启");
        Report($"端口 {session.Server.Port}");
        return ShareStartError.None;
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Snapshot.State == ShareState.Off) return;

            Update(s => s with { State = ShareState.Stopping });
            await ReleaseAsync().ConfigureAwait(false);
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
            Session? session;
            lock (_sync) session = _session;
            if (session is null) return;

            var next = Normalize(folder);
            // Windows 路径不区分大小写；重选同一个文件夹不能打断传输（设计 4.8）
            if (string.Equals(next, session.Folder.Path, StringComparison.OrdinalIgnoreCase)) return;

            var available = await FolderExistsAsync(next).ConfigureAwait(false);
            // 先清掉新文件夹里的遗留，再切过去：反过来可能删掉刚开始的上传
            await Task.Run(() => UploadStore.Cleanup(next)).ConfigureAwait(false);
            // 访问码和会话不变（设计 4.8）
            SharedFolder old;
            lock (_sync)
            {
                old = session.Folder;
                session.Folder = new SharedFolder(next, old.Songs);
            }
            // 传到旧文件夹的上传中断，各自删掉临时文件
            old.Replace();
            // 包括还在等浏览器确认的：没有连接可断，地址要在这里作废
            session.Downloads.Invalidate("folder_switched");
            Update(s => s with { FolderAvailable = available });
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

    /// <summary>网页接口读当前文件夹。</summary>
    private FolderState Describe(SharedFolder initial)
    {
        lock (_sync)
        {
            // 开启过程中会话还没有挂上，这时访问码也还没有显示出来
            var folder = _session?.Folder ?? initial;
            var name = Path.GetFileName(folder.Path);
            // 整个盘符作文件夹时没有文件名
            return new FolderState(name.Length > 0 ? name : folder.Path, _snapshot.FolderAvailable, folder.Generation,
                folder.Path, folder.Replaced, folder.Songs, folder.Previous);
        }
    }

    private void OnUploaded(Session session, string folder, string path)
    {
        lock (_sync)
        {
            session.Uploaded.Add((folder, path));
            if (session.Uploaded.Count == 1) session.UploadTimer?.Change(UploadBatchDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void AnnounceUploads(Session session)
    {
        (string Folder, string Path)[] uploaded;
        lock (_sync)
        {
            uploaded = session.Uploaded.ToArray();
            session.Uploaded.Clear();
        }
        foreach (var group in uploaded.GroupBy(u => u.Folder))
        {
            try
            {
                FilesUploaded?.Invoke(group.Key, group.Select(u => u.Path).ToArray());
            }
            catch (Exception e)
            {
                // 在定时器线程上，抛出去会让整个程序退出
                Report("上传通知失败", e);
            }
        }
    }

    /// <summary>面板上的「正在传输 N 个」：上传和直接存入，加上浏览器自己的下载。</summary>
    private void CountTransfers(Session session) => Update(s => _session == session
        ? s with { ActiveTransfers = session.Transfers.ActiveCount + session.Downloads.ActiveCount }
        : s);

    /// <summary>读写文件夹出错时马上核对，不等下一个 5 秒。</summary>
    private void CheckSoon()
    {
        lock (_sync) _session?.CheckTimer?.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private static IReadOnlyList<ShareAddress> Describe(IReadOnlyList<LanAddress> addresses, int port) =>
        addresses.Select(a => new ShareAddress(a.NetworkName, $"https://{a.Address}:{port}/")).ToArray();

    private async Task ReleaseAsync()
    {
        Session? session;
        lock (_sync)
        {
            session = _session;
            _session = null;
        }
        if (session is not null)
        {
            _environment.Addresses.Changed -= OnAddressesChanged;
            session.CheckTimer?.Dispose();
            session.AddressTimer?.Dispose();
            session.UploadTimer?.Dispose();
            // 先让传输停下来删掉临时文件，再停服务
            session.Transfers.AbortAll(null);
            session.Downloads.Invalidate(null);
            session.Closing.Cancel();
            try
            {
                await session.Server.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Report("停止服务出错", e);
            }
            var folder = session.Folder.Path;
            await Task.Run(() => UploadStore.Cleanup(folder)).ConfigureAwait(false);
            // 还没来得及通知的，已经存进文件夹了，关闭时也要让曲库知道
            AnnounceUploads(session);
            session.Hashes.Dispose();
            session.Certificate.Dispose();
        }
        Update(_ => OffSnapshot);
    }

    /// <summary>每 5 秒一次：核对网卡（防止漏掉系统通知），再看文件夹还在不在。</summary>
    private void Check()
    {
        RefreshAddresses();

        Session? session;
        string folder;
        lock (_sync)
        {
            session = _session;
            folder = session?.Folder.Path ?? "";
        }
        if (session is null) return;

        // 文件夹不可用时功能保持开启，恢复后不用重新开启（FR-013、设计 4.8）
        var available = Directory.Exists(folder);
        // 检查期间可能已经关闭或换了文件夹，这时结果作废
        Update(s => _session == session && session.Folder.Path == folder ? s with { FolderAvailable = available } : s);

        // 下载停住、超时只和时间有关，没有事件，在这里跟上
        CountTransfers(session);

        // 一次性定时器，做完再排下一次，慢盘上不会叠在一起
        lock (_sync)
        {
            if (_session == session) session.CheckTimer?.Change(CheckInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnAddressesChanged()
    {
        lock (_sync)
        {
            // 已经排上了就不重排，否则通知不断时永远等不到
            if (_session is not { AddressPending: false } session) return;
            session.AddressPending = true;
            session.AddressTimer?.Change(AddressSettleDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void ApplyAddressChange()
    {
        lock (_sync)
        {
            if (_session is { } session) session.AddressPending = false;
        }
        RefreshAddresses();
    }

    private void RefreshAddresses()
    {
        lock (_refresh)
        {
            Session? session;
            lock (_sync) session = _session;
            if (session is null) return;

            IReadOnlyList<LanAddress> addresses;
            try
            {
                addresses = _environment.Addresses.GetAddresses();
            }
            catch (Exception e)
            {
                // 在定时器线程上，抛出去会让整个程序退出
                Report("读取网卡失败", e);
                return;
            }
            if (addresses.SequenceEqual(session.Connections.Shown)) return;

            session.Connections.Update(addresses);
            Update(s => _session == session
                ? s with { Addresses = Describe(addresses, session.Server.Port) }
                : s);
        }
    }

    /// <summary>读取、修改、写回在同一次加锁里完成，别的线程的更新不会被旧值盖掉。</summary>
    private void Update(Func<ShareSnapshot, ShareSnapshot> change)
    {
        lock (_sync)
        {
            var next = change(_snapshot);
            if (next == _snapshot) return;
            _snapshot = next;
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

    /// <summary>正在共享的文件夹。换文件夹就换一个实例和新的 <see cref="Generation"/>。</summary>
    private sealed class SharedFolder
    {
        private readonly CancellationTokenSource _replaced = new();

        public SharedFolder(string path, SongTable? previous = null)
        {
            Previous = previous;
            Path = path;
            Replaced = _replaced.Token;
        }

        public CancellationToken Replaced { get; }

        public void Replace() => _replaced.Cancel();

        public string Path { get; }
        public SongTable Songs { get; } = new();
        public SongTable? Previous { get; }
        public string Generation { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
    }

    /// <summary>一次开启期间持有的资源。访问码和会话随它一起丢掉。</summary>
    private sealed class Session
    {
        public Session(SharedFolder folder, AccessCode code, ShareServer server, ConnectionGate connections,
            X509Certificate2 certificate, TransferRegistry transfers, DownloadRegistry downloads,
            CancellationTokenSource closing, HashCache hashes)
        {
            Downloads = downloads;
            Closing = closing;
            Transfers = transfers;
            Hashes = hashes;
            Folder = folder;
            Code = code;
            Server = server;
            Connections = connections;
            Certificate = certificate;
        }

        public SharedFolder Folder { get; set; }
        public AccessCode Code { get; }
        public ShareServer Server { get; }
        public ConnectionGate Connections { get; }
        public X509Certificate2 Certificate { get; }
        public ITimer? CheckTimer { get; set; }
        public ITimer? AddressTimer { get; set; }
        public bool AddressPending { get; set; }
        public TransferRegistry Transfers { get; }
        public DownloadRegistry Downloads { get; }

        /// <summary>关闭时触发。</summary>
        public CancellationTokenSource Closing { get; }
        public HashCache Hashes { get; }
        public ITimer? UploadTimer { get; set; }
        public List<(string Folder, string Path)> Uploaded { get; } = new();
    }
}
