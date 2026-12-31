namespace MusicShare.Files;

internal enum DownloadState { Waiting, Active, Stalled, Done, Cancelled, Failed }

/// <summary>某一刻的下载状态。</summary>
/// <param name="Reason">停住的原因：<c>not_confirmed</c> 或 <c>interrupted</c>。</param>
/// <param name="Error">电脑端的失败原因。</param>
/// <param name="Sha256">取完且哈希算好了才有。</param>
internal sealed record DownloadStatus(DownloadState State, long Sent, long Total, string? Reason, string? Error,
    string? Sha256);

/// <summary>一个浏览器自己下载的地址（设计 4.12）。可变的状态只由 <see cref="DownloadRegistry"/> 读写。</summary>
internal sealed class Download
{
    public required string Id { get; init; }
    public required string Session { get; init; }

    /// <summary>登记时的文件夹。换了文件夹地址就作废。</summary>
    public required string Generation { get; init; }

    public required string Path { get; init; }
    public required long Size { get; init; }

    /// <summary>登记时的修改时间。之后变了就不再发，免得拼出两个版本的内容。</summary>
    public required DateTime Modified { get; init; }

    /// <summary>登记时就在后台算，下载记录按它认歌。算不出来时为 null。</summary>
    public Task<string?> Hash { get; set; } = Task.FromResult<string?>(null);

    /// <summary>取消、换文件夹、关闭时触发，让正在发的连接停下来。</summary>
    public CancellationTokenSource Abort { get; } = new();

    public ByteCoverage Coverage { get; set; } = null!;
    public DateTimeOffset Registered { get; set; }
    public DateTimeOffset LastSent { get; set; }
    public DateTimeOffset LastEnded { get; set; }
    public int Connections { get; set; }
    public bool SeenFirst { get; set; }

    /// <summary>有没有算数的请求。没有就还是「等待浏览器确认」。</summary>
    public bool Counted { get; set; }

    public DownloadRequest? Pending { get; set; }
    public bool AnyCompleted { get; set; }
    public bool Done { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }
}

/// <summary>正在处理中的一个 GET。</summary>
internal sealed class DownloadRequest
{
    public required Download Download { get; init; }
    public required ByteCoverage.Part Part { get; init; }
    public required DateTimeOffset Started { get; init; }

    /// <summary>这个地址上的第一个 GET：要扣住最后一段，早早断开就整个不算。</summary>
    public required bool First { get; init; }

    public bool Completed { get; set; }
}

internal enum OpenResult { Ok, Gone, TooMany }

/// <summary>
/// 浏览器自己下载的登记和状态（设计 4.12）。时间都按电脑的时钟算，状态在读的时候推出来，不用定时器：
/// 手机上的网页切到后台也准。
/// </summary>
internal sealed class DownloadRegistry
{
    public static readonly TimeSpan FirstRequestHold = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ConfirmWithin = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InterruptedAfter = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan QuietBeforeDone = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    private const int MaxConnections = 16;
    private const int MaxEntries = 500;

    private readonly TimeProvider _time;
    private readonly object _sync = new();
    private readonly Dictionary<string, Download> _downloads = new(StringComparer.Ordinal);

    public DownloadRegistry(TimeProvider time) => _time = time;

    /// <summary>可能影响「正在传几个」时触发。不在锁里。</summary>
    public event Action? Changed;

    /// <summary>传输中和等待浏览器确认的。停住的不算，虽然它还可能续上。</summary>
    public int ActiveCount
    {
        get
        {
            lock (_sync)
            {
                var now = Trim();
                return _downloads.Values.Count(d => StateOf(d, now) is DownloadState.Waiting or DownloadState.Active);
            }
        }
    }

    /// <summary>正在处理中的 GET 个数。自动测试用它等电脑端发现连接断了。</summary>
    public int OpenConnections
    {
        get { lock (_sync) return _downloads.Values.Sum(d => d.Connections); }
    }

    /// <summary>登记完、出了调用方的锁以后调用。</summary>
    public void Announce() => Changed?.Invoke();

    /// <returns>编号已经用过时为 false。</returns>
    public bool Add(Download download)
    {
        lock (_sync)
        {
            var now = Trim();
            download.Coverage = new ByteCoverage(download.Size);
            download.Registered = download.LastSent = now;
            if (!_downloads.TryAdd(download.Id, download)) return false;
            while (_downloads.Count > MaxEntries)
            {
                // 删记录最多的会话的：一个设备反复登记刷不掉别人的下载。先删已经结束的，再删最旧的
                var drop = _downloads.Values.GroupBy(d => d.Session).MaxBy(g => g.Count())!
                    .OrderByDescending(d => StateOf(d, now)
                        is DownloadState.Done or DownloadState.Cancelled or DownloadState.Failed)
                    .ThenBy(d => d.LastSent)
                    // 时钟分辨不出先后时也不能删掉刚登记的这一条
                    .ThenBy(d => d == download)
                    .First();
                _downloads.Remove(drop.Id);
            }
            return true;
        }
    }

    /// <returns>没登记过、过期了或属于别的会话时为 null。</returns>
    public Download? Find(string id, string session)
    {
        lock (_sync)
        {
            Trim();
            return _downloads.TryGetValue(id, out var download) && download.Session == session ? download : null;
        }
    }

    public DownloadStatus Status(Download download)
    {
        lock (_sync)
        {
            var now = _time.GetUtcNow();
            var state = StateOf(download, now);
            return new DownloadStatus(state,
                state == DownloadState.Done ? download.Size : download.Coverage.Transferred, download.Size,
                state != DownloadState.Stalled ? null : download.Counted ? "interrupted" : "not_confirmed",
                state == DownloadState.Failed ? download.Error : null,
                state == DownloadState.Done && download.Hash.IsCompletedSuccessfully ? download.Hash.Result : null);
        }
    }

    /// <summary>一个 GET 开始发 <c>[start, end)</c>。</summary>
    public OpenResult Open(Download download, long start, long end, out DownloadRequest? request)
    {
        request = null;
        lock (_sync)
        {
            var now = _time.GetUtcNow();
            if (download.Cancelled || download.Abort.IsCancellationRequested) return OpenResult.Gone;
            if (download.Connections >= MaxConnections) return OpenResult.TooMany;

            // 新请求可能要回已经发过的部分，之前够不够算取完要先定下来
            StateOf(download, now);
            var first = !download.SeenFirst;
            download.SeenFirst = true;
            download.Connections++;
            download.Error = null;
            request = new DownloadRequest
            {
                Download = download,
                Part = download.Coverage.Begin(start, end, pending: first),
                Started = now,
                First = first
            };
            if (first)
            {
                download.Pending = request;
            }
            else
            {
                download.Counted = true;
                download.LastSent = now;
            }
        }
        Changed?.Invoke();
        return OpenResult.Ok;
    }

    /// <summary>这么多字节马上要写出去。</summary>
    public void Sending(DownloadRequest request, long bytes)
    {
        lock (_sync) request.Download.Coverage.Sent(request.Part, bytes);
    }

    /// <summary>刚才的字节写出去了。</summary>
    public void Written(DownloadRequest request)
    {
        lock (_sync) request.Download.LastSent = _time.GetUtcNow();
    }

    /// <summary>这个请求要的内容全部写出去了。</summary>
    public void Complete(DownloadRequest request)
    {
        lock (_sync)
        {
            request.Completed = true;
            request.Download.AnyCompleted = true;
            request.Download.Coverage.Complete(request.Part);
        }
    }

    /// <summary>请求结束时调用一次，不论结果。</summary>
    public void Close(DownloadRequest request)
    {
        lock (_sync)
        {
            var download = request.Download;
            var now = _time.GetUtcNow();
            download.Connections--;
            download.LastEnded = now;
            if (download.Pending == request)
            {
                if (request.Completed || now - request.Started >= FirstRequestHold) Confirm(download);
                else
                {
                    // 网页读一下就断开，再交给下载程序：整个不算
                    download.Coverage.Discard(request.Part);
                    download.Pending = null;
                }
            }
            if (!request.Completed) download.Coverage.Abort(request.Part);
            StateOf(download, now);
        }
        Changed?.Invoke();
    }

    /// <summary>电脑端发不了：文件没了、文件夹不可用。之后又发得了就不算失败。</summary>
    public void Fail(Download download, string error)
    {
        lock (_sync)
        {
            if (!download.Done && !download.Cancelled) download.Error = error;
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// 取消。没取完的地址作废、连接断开；已经取完的保持 <see cref="DownloadState.Done"/>。
    /// </summary>
    public DownloadStatus Cancel(Download download)
    {
        var abort = false;
        lock (_sync)
        {
            if (StateOf(download, _time.GetUtcNow()) != DownloadState.Done)
            {
                download.Cancelled = true;
                abort = true;
            }
        }
        if (abort) download.Abort.Cancel();
        Changed?.Invoke();
        return Status(download);
    }

    /// <summary>换文件夹或关闭：没取完的全部作废。</summary>
    public void Invalidate(string? error)
    {
        List<Download> aborted;
        lock (_sync)
        {
            var now = _time.GetUtcNow();
            aborted = _downloads.Values.Where(d => StateOf(d, now) is not (DownloadState.Done or DownloadState.Cancelled))
                .ToList();
            foreach (var download in aborted) download.Error = error;
        }
        foreach (var download in aborted) download.Abort.Cancel();
        Changed?.Invoke();
    }

    private void Confirm(Download download)
    {
        if (download.Pending is not { } first) return;
        download.Pending = null;
        download.Coverage.Confirm(first.Part);
        download.Counted = true;
        var confirmed = first.Started + FirstRequestHold;
        if (confirmed > download.LastSent) download.LastSent = confirmed;
    }

    /// <summary>在锁里调用。顺带把到了时间的第一个请求和取完的判断定下来。</summary>
    private DownloadState StateOf(Download download, DateTimeOffset now)
    {
        if (download.Pending is { } first && now - first.Started >= FirstRequestHold) Confirm(download);

        if (!download.Done && download.AnyCompleted && !download.Cancelled &&
            (download.Coverage.FullyCompleted ||
             // 靠推断的部分再等一下：下载程序可能马上又要回去
             (download.Coverage.FullyCovered && download.Connections == 0 &&
              now - download.LastEnded >= QuietBeforeDone)))
            download.Done = true;

        if (download.Done) return DownloadState.Done;
        if (download.Cancelled) return DownloadState.Cancelled;
        // 作废的地址发不出内容了
        if (download.Error is not null || download.Abort.IsCancellationRequested) return DownloadState.Failed;
        if (!download.Counted)
            return now - download.Registered > ConfirmWithin ? DownloadState.Stalled : DownloadState.Waiting;
        return now - download.LastSent > InterruptedAfter ? DownloadState.Stalled : DownloadState.Active;
    }

    /// <summary>从登记或最后一次发出内容算起 30 分钟，地址删掉。在锁里调用。</summary>
    private DateTimeOffset Trim()
    {
        var now = _time.GetUtcNow();
        foreach (var expired in _downloads.Values.Where(d => now - d.LastSent > Lifetime).ToList())
        {
            _downloads.Remove(expired.Id);
            // 只让令牌失效，正在发的会自己停
            if (expired.Connections > 0) Task.Run(expired.Abort.Cancel);
        }
        return now;
    }
}
