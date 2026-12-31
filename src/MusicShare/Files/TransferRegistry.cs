namespace MusicShare.Files;

internal enum TransferState { Active, Committing, Done, Cancelled, Failed }

/// <summary>一次传输。状态只由 <see cref="TransferRegistry"/> 修改。</summary>
internal sealed class Transfer
{
    private long _sent;

    public Transfer(string id, string session, long total)
    {
        Id = id;
        Session = session;
        Total = total;
    }

    public string Id { get; }

    /// <summary>创建它的会话。别的会话查不到、取消不了。</summary>
    public string Session { get; }

    public long Total { get; }

    public long Sent
    {
        get => Interlocked.Read(ref _sent);
        set => Interlocked.Exchange(ref _sent, value);
    }

    public TransferState State { get; set; }

    /// <summary>上传结束时的 <c>saved</c> 或 <c>exists</c>。</summary>
    public string? Result { get; set; }

    public string? Name { get; set; }

    /// <summary>电脑端的失败原因；没有原因（连接断了）时为 null。</summary>
    public string? Error { get; set; }

    public DateTimeOffset EndedAt { get; set; }

    /// <summary>取消时触发，让正在收发的一方停下来。</summary>
    public CancellationTokenSource Abort { get; } = new();

    /// <summary>收尾完成（临时文件已经处理掉）。</summary>
    public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal enum RegisterResult { Started, Cancelled, Busy, Duplicate }

/// <summary>
/// 传输登记（MPC-750 设计 2.3、4.11）。每个编号只有一个状态，改变时在同一把锁里：
/// <c>active → committing → done</c>，或 <c>active → cancelled / failed</c>。
/// </summary>
internal sealed class TransferRegistry
{
    private const int MaxActive = 8;
    private const int MaxEnded = 500;
    private static readonly TimeSpan KeepEnded = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _time;
    private readonly object _sync = new();
    private readonly Dictionary<string, Transfer> _transfers = new(StringComparer.Ordinal);
    private int _active;

    public TransferRegistry(TimeProvider time) => _time = time;

    /// <summary>正在传的个数变了。</summary>
    public event Action? ActiveChanged;

    /// <summary>浏览器自己下载的那些占了几个名额。它们另有登记，名额和这里的一起算。</summary>
    public Func<int> OtherActive { get; init; } = () => 0;

    /// <summary>正在传的上传和直接存入的下载。</summary>
    public int ActiveCount
    {
        get { lock (_sync) return _active; }
    }

    /// <summary>名额是不是已经占满。</summary>
    public bool IsFull
    {
        get { lock (_sync) return Full; }
    }

    private bool Full => _active + OtherActive() >= MaxActive;

    /// <summary>名额没满就执行 <paramref name="take"/>。检查和占用在同一把锁里。</summary>
    public bool TryReserve(Action take)
    {
        lock (_sync)
        {
            if (Full) return false;
            take();
            return true;
        }
    }

    public static bool IsId(string? id) =>
        id is { Length: 32 } && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public RegisterResult Register(string id, string session, long total, out Transfer? transfer)
    {
        transfer = null;
        lock (_sync)
        {
            Trim();
            if (_transfers.TryGetValue(id, out var existing))
                return existing.Session == session && existing.State == TransferState.Cancelled
                    ? RegisterResult.Cancelled
                    : RegisterResult.Duplicate;
            if (Full)
            {
                // 内容没收完就回 503 时连接会被重置，网页多半收不到。记下来让它能按编号查到原因，不占名额
                var refused = new Transfer(id, session, total)
                    { State = TransferState.Failed, Error = "busy", EndedAt = _time.GetUtcNow() };
                refused.Ended.SetResult();
                _transfers.Add(id, refused);
                return RegisterResult.Busy;
            }

            transfer = new Transfer(id, session, total);
            _transfers.Add(id, transfer);
            _active++;
        }
        ActiveChanged?.Invoke();
        return RegisterResult.Started;
    }

    /// <returns>编号不存在或属于别的会话时为 null。</returns>
    public Transfer? Find(string id, string session)
    {
        lock (_sync)
        {
            Trim();
            return _transfers.TryGetValue(id, out var transfer) && transfer.Session == session ? transfer : null;
        }
    }

    /// <summary>
    /// 取消。还没登记过的编号记为已取消，之后到的上传请求会被拒绝；
    /// 正在收尾的等收尾结束，按实际结果返回。
    /// </summary>
    /// <returns>编号属于别的会话时为 null。</returns>
    public async Task<Transfer?> CancelAsync(string id, string session)
    {
        Transfer? transfer;
        var abort = false;
        var committing = false;
        lock (_sync)
        {
            Trim();
            if (!_transfers.TryGetValue(id, out transfer))
            {
                transfer = new Transfer(id, session, 0) { State = TransferState.Cancelled, EndedAt = _time.GetUtcNow() };
                transfer.Ended.SetResult();
                _transfers.Add(id, transfer);
                return transfer;
            }
            if (transfer.Session != session) return null;
            if (transfer.State == TransferState.Active)
            {
                transfer.State = TransferState.Cancelled;
                abort = true;
            }
            committing = transfer.State == TransferState.Committing;
        }
        if (abort) transfer.Abort.Cancel();

        // 收尾中的结果还没定：文件可能存下来，多久都要等到结束，不能先回「已取消」
        if (committing) await transfer.Ended.Task.ConfigureAwait(false);
        // 已经取消的：回应时临时文件应当已经删掉，但处理方卡住时不让取消请求跟着卡住
        else await Task.WhenAny(transfer.Ended.Task, Task.Delay(TimeSpan.FromSeconds(5), _time)).ConfigureAwait(false);
        return transfer;
    }

    /// <summary>开始做不能中途放弃的收尾。已经被取消时返回 false。</summary>
    public bool TryCommit(Transfer transfer)
    {
        lock (_sync)
        {
            if (transfer.State != TransferState.Active) return false;
            transfer.State = TransferState.Committing;
            return true;
        }
    }

    public void Complete(Transfer transfer, string? result, string? name)
    {
        lock (_sync)
        {
            transfer.State = TransferState.Done;
            transfer.Result = result;
            transfer.Name = name;
        }
    }

    public void Fail(Transfer transfer, string? error)
    {
        lock (_sync)
        {
            if (transfer.State is TransferState.Done or TransferState.Cancelled or TransferState.Failed) return;
            transfer.State = TransferState.Failed;
            transfer.Error = error;
        }
    }

    /// <summary>处理方结束时调用一次，不论结果如何。</summary>
    public void End(Transfer transfer)
    {
        lock (_sync)
        {
            if (transfer.State is TransferState.Active or TransferState.Committing) transfer.State = TransferState.Failed;
            transfer.EndedAt = _time.GetUtcNow();
            _active--;
        }
        transfer.Ended.TrySetResult();
        ActiveChanged?.Invoke();
    }

    /// <summary>关闭或换文件夹：还没进入收尾的全部中止，原因是 <paramref name="error"/>。</summary>
    public void AbortAll(string? error)
    {
        var aborted = new List<Transfer>();
        lock (_sync)
        {
            foreach (var transfer in _transfers.Values.Where(t => t.State == TransferState.Active))
            {
                transfer.State = TransferState.Failed;
                transfer.Error = error;
                aborted.Add(transfer);
            }
        }
        foreach (var transfer in aborted) transfer.Abort.Cancel();
    }

    /// <summary>
    /// 结束的记录留 10 分钟、最多 500 条。超过时删记录最多的会话里最旧的：一个设备刷不掉别人的结果。在锁里调用。
    /// </summary>
    private void Trim()
    {
        var oldest = _time.GetUtcNow() - KeepEnded;
        var kept = new List<Transfer>();
        foreach (var transfer in _transfers.Values.Where(t => t.Ended.Task.IsCompleted).ToList())
        {
            if (transfer.EndedAt <= oldest) _transfers.Remove(transfer.Id);
            else kept.Add(transfer);
        }
        while (kept.Count > MaxEnded)
        {
            var drop = kept.GroupBy(t => t.Session).MaxBy(g => g.Count())!.MinBy(t => t.EndedAt)!;
            _transfers.Remove(drop.Id);
            kept.Remove(drop);
        }
    }
}
