using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MusicShare.Net;

/// <summary>筛选之前的一张网卡上的一个 IPv4 地址。</summary>
internal sealed record NicInfo(string Name, string Description, NetworkInterfaceType Type, bool IsUp,
    IPAddress Address, IPAddress Mask, bool HasGateway);

internal interface INicSource
{
    IReadOnlyList<NicInfo> GetNics();
}

/// <summary>可以对外提供服务的一个地址。</summary>
internal sealed record LanAddress(string NetworkName, IPAddress Address, IPAddress Mask);

internal interface ILanAddressProvider
{
    IReadOnlyList<LanAddress> GetAddresses();

    /// <summary>地址可能变了。任意线程触发，一次换网络可能连着触发好几次。</summary>
    event Action? Changed;
}

/// <summary>只挑局域网地址（NFR-004、设计 4.2）：公网、VPN、虚拟机网卡都不提供服务。</summary>
internal sealed class LanAddressProvider : ILanAddressProvider
{
    private const NetworkInterfaceType ProprietaryVirtual = (NetworkInterfaceType)53;

    // 认公司 VPN 客户端的虚拟网卡。不用 Virtual 这样的宽泛词：Hyper-V 外部交换机和电脑开的热点也带它。
    private static readonly string[] VpnMarks =
    {
        "TAP-", "Wintun", "WireGuard", "Tailscale", "ZeroTier", "VPN",
        "AnyConnect", "Cisco Secure Client", "PANGP", "GlobalProtect", "Fortinet", "Juniper Networks Virtual",
        "Pulse Secure", "Check Point Virtual", "SonicWall", "NordLynx", "Hamachi", "Sangfor", "Zscaler", "SoftEther"
    };

    private readonly INicSource _nics;
    private readonly object _sync = new();
    private Action? _changed;

    public LanAddressProvider(INicSource nics) => _nics = nics;

    // 只在有人订阅时监听系统事件，功能关闭后不留监听
    public event Action? Changed
    {
        add
        {
            lock (_sync)
            {
                if (_changed is null) NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
                _changed += value;
            }
        }
        remove
        {
            lock (_sync)
            {
                _changed -= value;
                if (_changed is null) NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            }
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e) => _changed?.Invoke();

    public IReadOnlyList<LanAddress> GetAddresses() => _nics.GetNics()
        .Where(IsLan)
        .Select(n => new LanAddress(n.Name, n.Address, n.Mask))
        .ToArray();

    private static bool IsLan(NicInfo nic)
    {
        if (!nic.IsUp || !IsEthernetOrWireless(nic.Type) || !IsPrivate(nic.Address)) return false;
        if (VpnMarks.Any(m => nic.Description.Contains(m, StringComparison.OrdinalIgnoreCase))) return false;

        // 电脑开热点时，热点网卡没有网关
        return nic.HasGateway ||
               nic.Description.StartsWith("Microsoft Wi-Fi Direct Virtual Adapter", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEthernetOrWireless(NetworkInterfaceType type) =>
        type != ProprietaryVirtual && type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
            or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx
            or NetworkInterfaceType.Ethernet3Megabit or NetworkInterfaceType.Wireless80211;

    private static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }
}

/// <summary>读本机网卡。</summary>
internal sealed class SystemNicSource : INicSource
{
    public IReadOnlyList<NicInfo> GetNics()
    {
        var result = new List<NicInfo>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                var properties = nic.GetIPProperties();
                var hasGateway = properties.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    result.Add(new NicInfo(nic.Name, nic.Description, nic.NetworkInterfaceType,
                        nic.OperationalStatus == OperationalStatus.Up, unicast.Address, unicast.IPv4Mask, hasGateway));
                }
            }
            catch (NetworkInformationException)
            {
                // 枚举期间网卡被拔掉，跳过它，下一次核对再读
            }
        }
        return result;
    }
}
