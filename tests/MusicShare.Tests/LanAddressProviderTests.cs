using System.Net.NetworkInformation;
using MusicShare.Net;
using static MusicShare.Tests.FakeNics;

namespace MusicShare.Tests;

public sealed class LanAddressProviderTests
{
    private static string[] Shown(params NicInfo[] nics) =>
        new LanAddressProvider(new FakeNics(nics)).GetAddresses().Select(a => $"{a.NetworkName} {a.Address}").ToArray();

    /// <summary>TC-750-019：只显示应显示的 4 个。</summary>
    [Fact]
    public void MixedAdapters_OnlyLanAddressesAreShown_WithTheirNetworkNames()
    {
        var shown = Shown(
            Nic("以太网", "192.168.1.20"),
            Nic("WLAN", "10.0.5.8", 16, type: NetworkInterfaceType.Wireless80211),
            Nic("以太网 2", "172.31.0.5", 16),
            Nic("本地连接* 2", "192.168.137.1", gateway: false, type: NetworkInterfaceType.Wireless80211,
                description: "Microsoft Wi-Fi Direct Virtual Adapter #2"),
            Nic("vEthernet", "172.20.0.1", 20, gateway: false, description: "Hyper-V Virtual Ethernet"),
            Nic("公网", "203.0.113.5"),
            Nic("越界", "172.32.0.5", 16),
            Nic("自动", "169.254.3.4", 16),
            Nic("TAP", "10.8.0.2", description: "TAP-Windows Adapter V9"),
            Nic("拨号", "10.9.0.2", type: NetworkInterfaceType.Ppp),
            Nic("未连接", "192.168.5.5", up: false),
            Nic("Loopback", "127.0.0.1", 8, type: NetworkInterfaceType.Loopback));

        Assert.Equal(new[]
        {
            "以太网 192.168.1.20", "WLAN 10.0.5.8", "以太网 2 172.31.0.5", "本地连接* 2 192.168.137.1"
        }, shown);
    }

    [Theory]
    [InlineData("TAP-Windows Adapter V9")]
    [InlineData("Wintun Userspace Tunnel")]
    [InlineData("WireGuard Tunnel")]
    [InlineData("Tailscale Tunnel")]
    [InlineData("ZeroTier One Virtual Port")]
    [InlineData("Company vpn Adapter")]
    public void VpnAdapters_AreExcludedByDescription(string description) =>
        Assert.Empty(Shown(Nic("x", "10.0.0.2", description: description)));

    /// <summary>SEC-05：设计 v1.3.16 补充的每个关键字一条。描述是按关键字拼的示例。</summary>
    [Theory]
    [InlineData("Cisco AnyConnect Virtual Miniport Adapter for Windows x64")]
    [InlineData("Cisco Secure Client Virtual Miniport Adapter")]
    [InlineData("PANGP Virtual Ethernet Adapter Secure")]
    [InlineData("GlobalProtect Adapter")]
    [InlineData("Fortinet Virtual Ethernet Adapter (NDIS 6.30)")]
    [InlineData("Juniper Networks Virtual Adapter")]
    [InlineData("Pulse Secure Adapter")]
    [InlineData("Check Point Virtual Network Adapter For Endpoint")]
    [InlineData("SonicWall NetExtender Adapter")]
    [InlineData("NordLynx Tunnel")]
    [InlineData("LogMeIn Hamachi Virtual Ethernet Adapter")]
    [InlineData("Sangfor SSL Adapter")]
    [InlineData("Zscaler Network Adapter 1.0.2.0")]
    [InlineData("SoftEther Virtual Adapter")]
    public void CorporateVpnAdapters_AreExcludedByDescription(string description) =>
        Assert.Empty(Shown(Nic("x", "10.0.0.2", description: description)));

    /// <summary>SEC-05：关键字里没有 Virtual 这样的宽泛词，Hyper-V 外部交换机和电脑开的热点照常提供服务。</summary>
    [Theory]
    [InlineData("Hyper-V Virtual Ethernet Adapter", true)]
    [InlineData("Microsoft Wi-Fi Direct Virtual Adapter", false)]
    public void LanVirtualAdapters_AreStillShown(string description, bool gateway) =>
        Assert.Single(Shown(Nic("x", "10.0.0.2", gateway: gateway, description: description)));

    [Theory]
    [InlineData(NetworkInterfaceType.Ppp)]
    [InlineData(NetworkInterfaceType.Tunnel)]
    [InlineData((NetworkInterfaceType)53)]
    [InlineData(NetworkInterfaceType.Loopback)]
    public void NonEthernetTypes_AreExcluded(NetworkInterfaceType type) =>
        Assert.Empty(Shown(Nic("x", "10.0.0.2", type: type)));

    [Theory]
    [InlineData("10.255.255.254", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.15.0.1", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.0.1", true)]
    [InlineData("192.169.0.1", false)]
    [InlineData("11.0.0.1", false)]
    [InlineData("100.64.0.1", false)]
    public void OnlyPrivateRangesAreShown(string address, bool expected) =>
        Assert.Equal(expected, Shown(Nic("x", address)).Length == 1);

    [Fact]
    public void HotspotException_StillRequiresAPrivateAddress() =>
        Assert.Empty(Shown(Nic("x", "203.0.113.9", gateway: false,
            description: "Microsoft Wi-Fi Direct Virtual Adapter")));
}
