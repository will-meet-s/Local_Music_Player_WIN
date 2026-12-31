namespace MusicCore.Tests;

/// <summary>手动走时间的 <see cref="TimeProvider"/>，只支持一次性的计时器。</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly List<ManualTimer> _pending = new();
    private TimeSpan _now;

    /// <summary>还没到点的计时器个数。用来等被测代码开始计时。</summary>
    public int Waiting
    {
        get { lock (_pending) return _pending.Count; }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        List<ManualTimer> due;
        lock (_pending)
        {
            _now += by;
            due = _pending.Where(t => t.DueAt <= _now).ToList();
            foreach (var timer in due) _pending.Remove(timer);
        }
        foreach (var timer in due) timer.Fire();
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        public readonly Action Fire;

        public ManualTimer(ManualTimeProvider owner, Action fire)
        {
            _owner = owner;
            Fire = fire;
        }

        public TimeSpan DueAt { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._pending)
            {
                _owner._pending.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                DueAt = _owner._now + dueTime;
                _owner._pending.Add(this);
            }
            return true;
        }

        public void Dispose()
        {
            lock (_owner._pending) _owner._pending.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
