using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;

namespace MusicShare.Net;

/// <summary>
/// 在 TLS 握手之前按来源过滤（NFR-004、设计 4.2、5.2）：没通过的连接接触不到网页和任何接口。
/// </summary>
internal sealed class ConnectionGate
{
    private static readonly TimeSpan RejectLogInterval = TimeSpan.FromMinutes(1);
    private const int MaxRejectedSourcesRemembered = 256;

    private readonly TimeProvider _time;
    private readonly Action<string> _log;
    private readonly ConcurrentDictionary<ConnectionContext, bool> _open = new();
    private readonly Dictionary<IPAddress, DateTimeOffset> _rejectedAt = new();
    private volatile IReadOnlyList<LanAddress> _shown = Array.Empty<LanAddress>();

    public ConnectionGate(TimeProvider time, Action<string> log)
    {
        _time = time;
        _log = log;
    }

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
            await next(connection);
        }
        finally
        {
            _open.TryRemove(connection, out _);
        }
    }

    private bool Allows(ConnectionContext connection) =>
        connection.LocalEndPoint is IPEndPoint local && connection.RemoteEndPoint is IPEndPoint remote &&
        IsAllowed(_shown, local.Address, remote.Address);

    private void LogRejected(ConnectionContext connection)
    {
        if (connection.RemoteEndPoint is not IPEndPoint remote) return;

        var now = _time.GetUtcNow();
        lock (_rejectedAt)
        {
            if (_rejectedAt.TryGetValue(remote.Address, out var last) && now - last < RejectLogInterval) return;
            // 来源可以伪装成很多个，表不能一直长
            if (_rejectedAt.Count >= MaxRejectedSourcesRemembered) _rejectedAt.Clear();
            _rejectedAt[remote.Address] = now;
        }
        _log($"拒绝来源 {remote.Address}");
    }
}
