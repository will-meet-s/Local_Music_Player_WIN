using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using MusicShare.Net;

namespace MusicShare.Tests;

internal sealed class FakeAddresses : ILanAddressProvider
{
    private volatile IReadOnlyList<LanAddress> _addresses;

    public FakeAddresses(params LanAddress[] addresses) => _addresses = addresses;

    public event Action? Changed;

    public int Subscribers => Changed?.GetInvocationList().Length ?? 0;

    public IReadOnlyList<LanAddress> GetAddresses() => _addresses;

    /// <summary>改了地址但不发通知，用来测定时核对。</summary>
    public void SetQuietly(params LanAddress[] addresses) => _addresses = addresses;

    public void Set(params LanAddress[] addresses)
    {
        SetQuietly(addresses);
        Changed?.Invoke();
    }

    public static LanAddress Loopback(string ip = "127.0.0.1", int prefix = 8, string name = "回环") =>
        new(name, IPAddress.Parse(ip), Mask(prefix));

    public static IPAddress Mask(int prefix)
    {
        var bits = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        return new IPAddress(new[] { (byte)(bits >> 24), (byte)(bits >> 16), (byte)(bits >> 8), (byte)bits });
    }
}

internal sealed class FakeNics : INicSource
{
    private readonly NicInfo[] _nics;

    public FakeNics(params NicInfo[] nics) => _nics = nics;

    public IReadOnlyList<NicInfo> GetNics() => _nics;

    public static NicInfo Nic(string name, string address, int prefix = 24, bool gateway = true,
        NetworkInterfaceType type = NetworkInterfaceType.Ethernet, string description = "Intel Ethernet", bool up = true) =>
        new(name, description, type, up, IPAddress.Parse(address), FakeAddresses.Mask(prefix), gateway);
}

/// <summary>代替 DPAPI：测试要能在 Linux 上跑。按位取反，落盘内容不是能直接读的 PFX。</summary>
internal sealed class FlipProtector : ISecretProtector
{
    public byte[] Protect(byte[] data) => Flip(data);

    public byte[] Unprotect(byte[] data) => Flip(data);

    private static byte[] Flip(byte[] data) => data.Select(b => (byte)~b).ToArray();
}

internal static class Ports
{
    /// <summary>取一个当前空闲的端口作起点，测试之间、测试和本机正在运行的播放器之间不抢 48760。</summary>
    public static int Free()
    {
        var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static bool IsListening(int port) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port);
}
