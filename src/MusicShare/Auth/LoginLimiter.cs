using System.Net;

namespace MusicShare.Auth;

internal enum LoginResult { Accepted, Wrong, Locked }

/// <param name="Remaining">还能再试几次，只在 <see cref="LoginResult.Wrong"/> 时有意义。</param>
/// <param name="RetryAfter">还要等多久，只在 <see cref="LoginResult.Locked"/> 时有意义。</param>
internal readonly record struct LoginOutcome(LoginResult Result, int Remaining, TimeSpan RetryAfter);

/// <summary>
/// 挡住逐个试访问码（A-4、设计 5.1）：同一设备连续输错 5 次锁 5 分钟；
/// 所有设备 10 分钟内共输错 30 次，10 分钟内拒绝新登录。已登录的不经过这里，不受影响。
/// </summary>
internal sealed class LoginLimiter
{
    private const int DeviceLimit = 5;
    private const int GlobalLimit = 30;
    private static readonly TimeSpan DeviceLock = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan GlobalWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan GlobalLock = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _time;
    private readonly object _sync = new();
    private readonly Dictionary<IPAddress, Device> _devices = new();
    private readonly Queue<DateTimeOffset> _recentFailures = new();
    private DateTimeOffset _lockedUntil;

    public LoginLimiter(TimeProvider time) => _time = time;

    /// <summary>
    /// 检查、比对、记次在同一把锁里，并发请求也越不过次数。锁定期间不比对访问码，也不延长锁定。
    /// </summary>
    public LoginOutcome Attempt(IPAddress address, Func<bool> isCorrect)
    {
        lock (_sync)
        {
            var now = _time.GetUtcNow();
            if (!_devices.TryGetValue(address, out var device)) device = new Device();

            var until = device.LockedUntil > _lockedUntil ? device.LockedUntil : _lockedUntil;
            if (until > now) return Locked(until - now);

            if (isCorrect())
            {
                _devices.Remove(address);
                return new LoginOutcome(LoginResult.Accepted, 0, TimeSpan.Zero);
            }

            _devices[address] = device;
            device.Failures++;
            if (device.Failures >= DeviceLimit)
            {
                device.Failures = 0;
                device.LockedUntil = now + DeviceLock;
            }

            while (_recentFailures.TryPeek(out var oldest) && now - oldest >= GlobalWindow) _recentFailures.Dequeue();
            _recentFailures.Enqueue(now);
            if (_recentFailures.Count >= GlobalLimit)
            {
                _recentFailures.Clear();
                _lockedUntil = now + GlobalLock;
            }

            until = device.LockedUntil > _lockedUntil ? device.LockedUntil : _lockedUntil;
            return until > now
                ? Locked(until - now)
                : new LoginOutcome(LoginResult.Wrong, DeviceLimit - device.Failures, TimeSpan.Zero);
        }
    }

    private static LoginOutcome Locked(TimeSpan retryAfter) => new(LoginResult.Locked, 0, retryAfter);

    private sealed class Device
    {
        public int Failures;
        public DateTimeOffset LockedUntil;
    }
}
