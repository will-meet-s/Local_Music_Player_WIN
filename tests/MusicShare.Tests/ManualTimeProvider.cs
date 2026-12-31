namespace MusicShare.Tests;

/// <summary>时间只在 <see cref="Advance"/> 时前进；到期的定时器在调用线程上同步执行。</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly List<ManualTimer> _timers = new();
    private TimeSpan _now = TimeSpan.Zero;
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => _start + _now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        // 服务端线程也会建计时器
        lock (_timers) _timers.Add(timer);
        return timer;
    }

    /// <summary>有没有正好在 <paramref name="dueIn"/> 之后到点的计时器。用来等服务端开始计时。</summary>
    public bool HasTimer(TimeSpan dueIn)
    {
        lock (_timers) return _timers.Any(t => t.DueAt == _now + dueIn);
    }

    /// <summary>这样的计时器有几个。</summary>
    public int Timers(TimeSpan dueIn)
    {
        lock (_timers) return _timers.Count(t => t.DueAt == _now + dueIn);
    }

    /// <summary>有人改计时器时在它的线程上调用：原来还有多久到点、改成多久。用例借它让那个线程停一停。</summary>
    public Action<TimeSpan?, TimeSpan>? Changing { get; set; }

    public void Advance(TimeSpan by)
    {
        var target = _now + by;
        while (true)
        {
            ManualTimer? next;
            lock (_timers) next = _timers.Where(t => t.DueAt <= target).OrderBy(t => t.DueAt).FirstOrDefault();
            if (next is null) break;
            _now = next.DueAt!.Value;
            next.Fire();
        }
        _now = target;
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private TimeSpan _period;
        private bool _disposed;

        public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
        }

        public TimeSpan? DueAt { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (_disposed) return false;
            _owner.Changing?.Invoke(DueAt - _owner._now, dueTime);
            DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : _owner._now + dueTime;
            _period = period;
            return true;
        }

        public void Fire()
        {
            DueAt = _period == Timeout.InfiniteTimeSpan || _period == TimeSpan.Zero ? null : DueAt + _period;
            _callback(_state);
        }

        public void Dispose()
        {
            _disposed = true;
            DueAt = null;
            // 真的计时器释放以后不再引用回调，回调引用的对象可以回收
            lock (_owner._timers) _owner._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
