using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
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

    private sealed record Duplex(PipeReader Input, PipeWriter Output) : IDuplexPipe;

    /// <summary>发送缓冲只有 16 字节，不读就写不下去；<see cref="Aborted"/> 在断开时当场置位。</summary>
    private sealed class FakeConnection : DefaultConnectionContext
    {
        public FakeConnection()
        {
            Sent = new Pipe(new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8,
                useSynchronizationContext: false));
            Transport = new Duplex(new Pipe().Reader, Sent.Writer);
        }

        public Pipe Sent { get; }

        public bool Aborted { get; private set; }

        public override void Abort(ConnectionAbortedException abortReason)
        {
            Aborted = true;
            base.Abort(abortReason);
        }
    }

    private static FakeConnection Connection(string local, string remote) => new()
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

    /// <summary>SEC-01：写不下去满 15 秒就断开；别的接口放宽以后按放宽的算。</summary>
    [Theory]
    [InlineData(15, null)]
    [InlineData(300, 300)]
    public async Task StalledWrite_IsAbortedAfterTheLimit(int seconds, int? widened)
    {
        var time = new ManualTimeProvider();
        var gate = Gate(new List<string>(), time);
        var connection = Connection("192.168.1.20", "192.168.1.77");
        var release = new TaskCompletionSource();
        var running = gate.RunAsync(connection, async c =>
        {
            if (widened is { } value)
                c.Features.Get<ResponseStallLimit>()!.Value = TimeSpan.FromSeconds(value);
            _ = c.Transport.Output.WriteAsync(new byte[64]);
            await release.Task;
        });

        time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
        Assert.False(connection.Aborted);
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(connection.Aborted);

        release.SetResult();
        await running;
    }

    /// <summary>对方收走了内容就停止计时：同一条连接用多久都不受影响。</summary>
    [Fact]
    public async Task WriteThatGoesThrough_StopsTheTimer()
    {
        var time = new ManualTimeProvider();
        var gate = Gate(new List<string>(), time);
        var connection = Connection("192.168.1.20", "192.168.1.77");
        var release = new TaskCompletionSource();
        var written = new TaskCompletionSource();
        var running = gate.RunAsync(connection, async c =>
        {
            await c.Transport.Output.WriteAsync(new byte[64]);
            written.SetResult();
            await release.Task;
        });

        var read = await connection.Sent.Reader.ReadAsync();
        connection.Sent.Reader.AdvanceTo(read.Buffer.End);
        await written.Task.WaitAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromHours(1));
        Assert.False(connection.Aborted);

        release.SetResult();
        await running;
    }

    /// <summary>处理结束后缓冲里还可能有没发出去的：过了时限还没关掉的连接要断开。</summary>
    [Fact]
    public async Task AfterTheConnectionIsHandled_ItIsAbortedOnceTheLimitPasses()
    {
        var time = new ManualTimeProvider();
        var gate = Gate(new List<string>(), time);
        var connection = Connection("192.168.1.20", "192.168.1.77");
        var transport = connection.Transport;

        await gate.RunAsync(connection, c =>
        {
            c.Features.Get<ResponseStallLimit>()!.Value = TimeSpan.FromMinutes(5);
            return Task.CompletedTask;
        });

        Assert.Same(transport, connection.Transport);
        time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromMilliseconds(1));
        await Task.Delay(100);
        Assert.False(connection.Aborted);
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(connection.ConnectionClosed.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
    }

    /// <summary>
    /// 等着到点的计时器不能拖住已经处理完的连接：不用访问码反复连接、断开，每个都留到点就是几百 MB。
    /// </summary>
    [Fact]
    public void HandledConnection_CanBeCollected_WhileItsTimerIsStillPending()
    {
        var time = new ManualTimeProvider();
        var gate = Gate(new List<string>(), time);
        var connection = HandleOne(gate);
        Assert.True(time.HasTimer(TimeSpan.FromSeconds(15)));

        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(connection.TryGetTarget(out _));
    }

    // 单独一个方法：返回后这里不再引用连接
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<ConnectionContext> HandleOne(ConnectionGate gate)
    {
        var connection = Connection("192.168.1.20", "192.168.1.77");
        Assert.True(gate.RunAsync(connection, _ => Task.CompletedTask).IsCompletedSuccessfully);
        return new WeakReference<ConnectionContext>(connection);
    }

    /// <summary>
    /// 真的连接：处理结束时还有内容没发出去、对方不读。回收过以后到点仍然能断开。
    /// </summary>
    [Fact]
    public async Task UnreadConnection_IsStillAbortedAfterACollection()
    {
        var time = new ManualTimeProvider();
        var gate = new ConnectionGate(time, _ => { });
        gate.Update(new[] { FakeAddresses.Loopback() });
        var closed = new TaskCompletionSource();
        ConnectionDelegate handler = async connection =>
        {
            connection.Features.Get<ResponseStallLimit>()!.Value = TimeSpan.FromMinutes(5);
            connection.ConnectionClosed.Register(() => closed.TrySetResult());
            // 分很多次写：一次写完的话系统可能整个收下，连接就直接正常关掉了
            var chunk = new byte[256 * 1024];
            for (var i = 0; i < 64; i++)
            {
                await connection.Transport.Output.WriteAsync(chunk);
                await Task.Delay(2);
            }
        };

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        // 发送缓冲不设上限，对方不读时处理方也能写完返回
        builder.Services.Configure<SocketTransportOptions>(o => o.MaxWriteBufferSize = null);
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0,
            listen => listen.Use(_ => connection => gate.RunAsync(connection, handler))));
        await using var app = builder.Build();
        await app.StartAsync();
        using var client = new TcpClient { ReceiveBufferSize = 4 * 1024 };
        await client.ConnectAsync(IPAddress.Loopback, new Uri(app.Urls.First()).Port);

        await ServerFixture.WaitUntil(() => time.HasTimer(TimeSpan.FromMinutes(5)));
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        // 这时连接还挂着：没有发完
        Assert.False(closed.Task.IsCompleted);

        time.Advance(TimeSpan.FromMinutes(5));

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>每个来源 48 个；没通过网段检查的不计数。</summary>
    [Fact]
    public async Task EachSource_IsLimitedSeparately()
    {
        var log = new List<string>();
        var gate = Gate(log, new ManualTimeProvider());
        var release = new TaskCompletionSource();
        var reached = 0;
        var running = new List<Task>();
        Task Run(string source) => gate.RunAsync(Connection("192.168.1.20", source), _ =>
        {
            reached++;
            return release.Task;
        });

        for (var i = 0; i < 48; i++) running.Add(Run("192.168.1.77"));
        var extra = Connection("192.168.1.20", "192.168.1.77");
        await gate.RunAsync(extra, _ => throw new InvalidOperationException("超过上限的连接不该走到这里"));
        Assert.True(extra.Aborted);
        Assert.Equal("来源 192.168.1.77 的连接数达到上限", Assert.Single(log));

        running.Add(Run("192.168.1.78"));
        Assert.Equal(49, reached);

        release.SetResult();
        await Task.WhenAll(running);

        release = new TaskCompletionSource();
        var again = Run("192.168.1.77");
        Assert.Equal(50, reached);
        release.SetResult();
        await again;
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
