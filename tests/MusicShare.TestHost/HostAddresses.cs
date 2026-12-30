using System.Net;
using System.Net.Sockets;
using MusicShare.Net;

namespace MusicShare.TestHost;

/// <summary>回环地址只在测试宿主里有，产品代码没有任何允许回环的开关（设计 7.4）。</summary>
internal sealed class LoopbackAddresses : ILanAddressProvider
{
    private volatile IReadOnlyList<LanAddress> _addresses;

    public LoopbackAddresses(int prefix) => _addresses = new[] { Create(IPAddress.Loopback, prefix) };

    public event Action? Changed;

    public IReadOnlyList<LanAddress> GetAddresses() => _addresses;

    /// <param name="value">「地址/掩码位数」，地址只能在 127.0.0.0/8 内。</param>
    public bool TrySet(string value)
    {
        var parts = value.Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.GetAddressBytes()[0] != 127 ||
            !TryParsePrefix(parts[1], out var prefix))
            return false;

        _addresses = new[] { Create(address, prefix) };
        Changed?.Invoke();
        return true;
    }

    public static bool TryParsePrefix(string text, out int prefix) =>
        int.TryParse(text, out prefix) && prefix is >= 8 and <= 32;

    private static LanAddress Create(IPAddress address, int prefix)
    {
        var bits = uint.MaxValue << (32 - prefix);
        var mask = new IPAddress(new[] { (byte)(bits >> 24), (byte)(bits >> 16), (byte)(bits >> 8), (byte)bits });
        return new LanAddress("回环", address, mask);
    }
}

/// <summary>非 Windows 上没有 DPAPI。只给测试宿主用，数据目录是临时的。</summary>
internal sealed class UnprotectedOnNonWindows : ISecretProtector
{
    public byte[] Protect(byte[] data) => data;

    public byte[] Unprotect(byte[] data) => data;
}
