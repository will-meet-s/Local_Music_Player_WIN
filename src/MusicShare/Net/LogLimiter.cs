namespace MusicShare.Net;

/// <summary>同一件事一分钟只记一条日志（设计 5.5）：这些事别人想触发多少次都行，不能让日志一直长。</summary>
internal sealed class LogLimiter
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private const int MaxKeys = 256;

    private readonly TimeProvider _time;
    private readonly Dictionary<string, DateTimeOffset> _loggedAt = new();

    public LogLimiter(TimeProvider time) => _time = time;

    /// <returns>这个 <paramref name="key"/> 现在可以记一条时为 true。</returns>
    public bool Allow(string key)
    {
        var now = _time.GetUtcNow();
        lock (_loggedAt)
        {
            if (_loggedAt.TryGetValue(key, out var last) && now - last < Interval) return false;
            // 来源可以伪装成很多个，表不能一直长
            if (_loggedAt.Count >= MaxKeys) _loggedAt.Clear();
            _loggedAt[key] = now;
            return true;
        }
    }
}
