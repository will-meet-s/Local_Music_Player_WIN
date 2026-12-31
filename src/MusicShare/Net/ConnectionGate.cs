using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;

namespace MusicShare.Net;

/// <summary>
/// 在 TLS 握手之前按来源过滤（NFR-004、设计 4.2、5.2）：没通过的连接接触不到网页和任何接口。
/// 通过的连接限制每个来源的个数，对方收不走内容就断开（SEC-01）。
/// </summary>
internal sealed class ConnectionGate
{
    /// <summary>
    /// 网页一次只传一首，下载程序每首最多 16 个连接，上一首没断完时最多 32 个，再加网页自己约 6 个。
    /// </summary>
    private const int MaxConnectionsPerSource = 48;

    private readonly TimeProvider _time;
    private readonly Action<string> _log;
    private readonly ConcurrentDictionary<ConnectionContext, bool> _open = new();
    private readonly Dictionary<IPAddress, int> _perSource = new();
    private volatile IReadOnlyList<LanAddress> _shown = Array.Empty<LanAddress>();

    public ConnectionGate(TimeProvider time, Action<string> log)
    {
        _time = time;
        _log = log;
        Limiter = new LogLimiter(time);
    }

    /// <summary>限制别人能触发的日志，本次开启的几处日志共用。</summary>
    public LogLimiter Limiter { get; }

    public IReadOnlyList<LanAddress> Shown => _shown;

    /// <summary>本机一侧的地址在显示列表里，并且来源和它同网段。</summary>
    public static bool IsAllowed(IReadOnlyList<LanAddress> shown, IPAddress local, IPAddress remote)
    {
        if (local.AddressFamily != AddressFamily.InterNetwork || remote.AddressFamily != AddressFamily.InterNetwork)
            return false;

        return shown.Any(a => a.Address.Equals(local) && SameSubnet(local, remote, a.Mask));
    }

    private static bool SameSubnet(IPAddress a, IPAddress b, IPAddress mask)
    {
        var x = a.GetAddressBytes();
        var y = b.GetAddressBytes();
        var m = mask.GetAddressBytes();
        for (var i = 0; i < 4; i++)
        {
            if ((x[i] & m[i]) != (y[i] & m[i])) return false;
        }
        return true;
    }

    /// <summary>网页请求的 Host 必须是显示出来的地址和端口，挡住跨站和域名重绑定（设计 5.1）。</summary>
    public bool IsShownHost(string host, int port) => _shown.Any(a => host == $"{a.Address}:{port}");

    /// <summary>换成新的地址列表，并断开旧地址上的连接。</summary>
    public void Update(IReadOnlyList<LanAddress> shown)
    {
        _shown = shown;
        foreach (var connection in _open.Keys)
        {
            if (!Allows(connection)) connection.Abort();
        }
    }

    public async Task RunAsync(ConnectionContext connection, ConnectionDelegate next)
    {
        // 先登记再检查：和 Update 同时发生时，两边至少有一边能看到这个连接
        _open[connection] = true;
        try
        {
            if (!Allows(connection))
            {
                LogRejected(connection);
                connection.Abort();
                return;
            }

            var source = ((IPEndPoint)connection.RemoteEndPoint!).Address;
            if (!Enter(source))
            {
                if (Limiter.Allow($"limit:{source}")) _log($"来源 {source} 的连接数达到上限");
                connection.Abort();
                return;
            }
            try
            {
                await RunStallLimitedAsync(connection, next);
            }
            finally
            {
                Leave(source);
            }
        }
        finally
        {
            _open.TryRemove(connection, out _);
        }
    }

    private bool Enter(IPAddress source)
    {
        lock (_perSource)
        {
            var open = _perSource.GetValueOrDefault(source);
            if (open >= MaxConnectionsPerSource) return false;
            _perSource[source] = open + 1;
            return true;
        }
    }

    private void Leave(IPAddress source)
    {
        lock (_perSource)
        {
            if (--_perSource[source] == 0) _perSource.Remove(source);
        }
    }

    private async Task RunStallLimitedAsync(ConnectionContext connection, ConnectionDelegate next)
    {
        var transport = connection.Transport;
        var limit = new ResponseStallLimit();
        using var limited = new StallLimitedPipe(transport, limit, _time, connection.Abort);
        connection.Features.Set(limit);
        connection.Transport = limited;
        try
        {
            await next(connection);
        }
        finally
        {
            connection.Transport = transport;
            // 处理结束后缓冲里可能还有没发出去的内容，对方不收的话连接会一直留着，也不算在连接数里。
            // 不在这里等，免得占着名额
            // 只给弱引用：计时器拿着整个连接的话，不用访问码反复连接、断开就能让内存涨几百 MB。
            // 还有内容没发完的连接系统自己引用着，到点照样取得到
            _ = AbortLaterAsync(new WeakReference<ConnectionContext>(connection), limit.Value);
        }
    }

    /// <summary>早已正常关掉的连接要么已经回收，要么再断一次也没有影响。</summary>
    private async Task AbortLaterAsync(WeakReference<ConnectionContext> handled, TimeSpan delay)
    {
        await Task.Delay(delay, _time).ConfigureAwait(false);
        if (handled.TryGetTarget(out var connection)) connection.Abort();
    }

    private bool Allows(ConnectionContext connection) =>
        connection.LocalEndPoint is IPEndPoint local && connection.RemoteEndPoint is IPEndPoint remote &&
        IsAllowed(_shown, local.Address, remote.Address);

    private void LogRejected(ConnectionContext connection)
    {
        if (connection.RemoteEndPoint is IPEndPoint remote && Limiter.Allow($"reject:{remote.Address}"))
            _log($"拒绝来源 {remote.Address}");
    }
}
