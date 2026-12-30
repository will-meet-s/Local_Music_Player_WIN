using System.Net;
using Microsoft.AspNetCore.Connections;
using MusicShare.Net;

namespace MusicShare.Tests;

public sealed class ConnectionGateTests
{
    private static bool Allowed(string local, int prefix, string remote) => ConnectionGate.IsAllowed(
        new[] { FakeAddresses.Loopback(local, prefix) }, IPAddress.Parse(local), IPAddress.Parse(remote));

    /// <summary>TC-750-026。</summary>
    [Theory]
    [InlineData("192.168.1.77", true)]
    [InlineData("192.168.2.5", false)]
    [InlineData("10.8.0.6", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("169.254.3.4", false)]
    public void OnlySameSubnetSourcesAreAllowed(string remote, bool expected) =>
        Assert.Equal(expected, Allowed("192.168.1.20", 24, remote));

    /// <summary>TC-750-027。</summary>
    [Theory]
    [InlineData("192.168.1.130", 25, "192.168.1.129", true)]
    [InlineData("192.168.1.130", 25, "192.168.1.254", true)]
    [InlineData("192.168.1.130", 25, "192.168.1.127", false)]
    [InlineData("192.168.1.130", 25, "192.168.2.1", false)]
    [InlineData("10.0.5.8", 16, "10.0.255.1", true)]
    [InlineData("10.0.5.8", 16, "10.1.0.1", false)]
    public void SubnetBoundaries(string local, int prefix, string remote, bool expected) =>
        Assert.Equal(expected, Allowed(local, prefix, remote));

    [Fact]
    public void LocalAddressNotShown_IsRejected() => Assert.False(ConnectionGate.IsAllowed(
        new[] { FakeAddresses.Loopback("192.168.1.20", 24) },
        IPAddress.Parse("10.8.0.2"), IPAddress.Parse("10.8.0.6")));

    // TC-750-028
    [Theory]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:192.168.1.77")]
    public void Ipv6Sources_AreRejected(string remote) => Assert.False(Allowed("192.168.1.20", 24, remote));

    private static DefaultConnectionContext Connection(string local, string remote) => new()
    {
        LocalEndPoint = new IPEndPoint(IPAddress.Parse(local), 48760),
        RemoteEndPoint = new IPEndPoint(IPAddress.Parse(remote), 50000)
    };

    private static ConnectionGate Gate(List<string> log, ManualTimeProvider time)
    {
        var gate = new ConnectionGate(time, log.Add);
        gate.Update(new[] { FakeAddresses.Loopback("192.168.1.20", 24) });
        return gate;
    }

    [Fact]
    public async Task RejectedSource_NeverReachesTheNextStep_AndIsLoggedOncePerMinute()
    {
        var log = new List<string>();
        var time = new ManualTimeProvider();
        var gate = Gate(log, time);
        var reached = 0;

        for (var i = 0; i < 3; i++)
            await gate.RunAsync(Connection("192.168.1.20", "8.8.8.8"), _ => { reached++; return Task.CompletedTask; });
        Assert.Equal(0, reached);
        Assert.Single(log);
        Assert.Contains("8.8.8.8", log[0]);

        time.Advance(TimeSpan.FromMinutes(1));
        await gate.RunAsync(Connection("192.168.1.20", "8.8.8.8"), _ => Task.CompletedTask);
        Assert.Equal(2, log.Count);
    }

    [Fact]
    public async Task AddressChange_AbortsConnectionsOnTheOldAddress()
    {
        var gate = Gate(new List<string>(), new ManualTimeProvider());
        var connection = Connection("192.168.1.20", "192.168.1.77");
        var release = new TaskCompletionSource();
        var running = gate.RunAsync(connection, _ => release.Task);
        Assert.False(connection.ConnectionClosed.IsCancellationRequested);

        gate.Update(new[] { FakeAddresses.Loopback("192.168.1.21", 24) });

        // DefaultConnectionContext 在线程池上取消这个令牌
        Assert.True(connection.ConnectionClosed.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
        release.SetResult();
        await running;
    }

    [Theory]
    [InlineData("192.168.1.20:48760", true)]
    [InlineData("192.168.1.20:48761", false)]
    [InlineData("192.168.1.20", false)]
    [InlineData("winmusicplayer.local:48760", false)]
    [InlineData("evil.example:48760", false)]
    public void Host_MustBeAShownAddressAndPort(string host, bool expected) =>
        Assert.Equal(expected, Gate(new List<string>(), new ManualTimeProvider()).IsShownHost(host, 48760));
}
