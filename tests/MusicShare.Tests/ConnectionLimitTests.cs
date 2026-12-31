using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace MusicShare.Tests;

/// <summary>SEC-01：一台设备占不满连接；对方收不走内容就断开（设计 v1.3.16 第 1 节）。</summary>
public sealed class ConnectionLimitTests : ServerFixture
{
    private const int PerSource = 48;

    /// <summary>从指定来源建一条连接并完成握手：握手成功说明它通过了检查、已经计数。</summary>
    private async Task<(TcpClient Client, SslStream Tls)> Connect(string source, int receiveBuffer = 0)
    {
        var client = new TcpClient(new IPEndPoint(IPAddress.Parse(source), 0));
        if (receiveBuffer > 0) client.ReceiveBufferSize = receiveBuffer;
        await client.ConnectAsync(IPAddress.Loopback, _firstPort);
        var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        try
        {
            await tls.AuthenticateAsClientAsync("127.0.0.1");
        }
        catch
        {
            client.Dispose();
            throw;
        }
        return (client, tls);
    }

    private async Task<bool> CanConnect(string source)
    {
        try
        {
            var (client, _) = await Connect(source);
            client.Dispose();
            return true;
        }
        catch (Exception e) when (e is IOException or AuthenticationException or SocketException)
        {
            return false;
        }
    }

    private int LimitLogs(string source)
    {
        lock (_log) return _log.Count(m => m == $"来源 {source} 的连接数达到上限");
    }

    [Fact]
    public async Task OneSource_GetsAtMost48Connections_AndOthersAreUnaffected()
    {
        await Started();
        var held = new List<TcpClient>();
        try
        {
            for (var i = 0; i < PerSource; i++) held.Add((await Connect("127.0.0.2")).Client);

            Assert.False(await CanConnect("127.0.0.2"));
            Assert.True(await CanConnect("127.0.0.3"));

            // 断开一个以后又能连一个，也只能一个
            held[0].Dispose();
            (TcpClient Client, SslStream Tls)? again = null;
            await WaitUntil(async () =>
            {
                try
                {
                    again = await Connect("127.0.0.2");
                    return true;
                }
                catch (Exception e) when (e is IOException or AuthenticationException or SocketException)
                {
                    return false;
                }
            });
            held.Add(again!.Value.Client);
            Assert.False(await CanConnect("127.0.0.2"));
        }
        finally
        {
            foreach (var client in held) client.Dispose();
        }
    }

    [Fact]
    public async Task ReachingTheLimit_IsLoggedOncePerMinute()
    {
        await Started();
        var held = new List<TcpClient>();
        try
        {
            for (var i = 0; i < PerSource; i++) held.Add((await Connect("127.0.0.2")).Client);

            for (var i = 0; i < 3; i++) Assert.False(await CanConnect("127.0.0.2"));
            await WaitUntil(() => LimitLogs("127.0.0.2") > 0);
            Assert.Equal(1, LimitLogs("127.0.0.2"));

            _time.Advance(TimeSpan.FromMinutes(1));
            Assert.False(await CanConnect("127.0.0.2"));
            await WaitUntil(() => LimitLogs("127.0.0.2") == 2);
        }
        finally
        {
            foreach (var client in held) client.Dispose();
        }
    }

    /// <summary>
    /// 连着发很多请求却不读回应：发送缓冲满了以后电脑端写不下去，15 秒后断开。
    /// 一个是网页文件，一个是没有内容的 404。
    /// </summary>
    [Theory]
    [InlineData("/sha256.umd.min.js", 1000)]
    [InlineData("/no-such-page", 40000)]
    public async Task ResponsesNotBeingRead_DisconnectAfter15Seconds(string path, int requests)
    {
        await Started();
        var (client, tls) = await Connect("127.0.0.2", receiveBuffer: 64 * 1024);
        using var _ = client;
        var request = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:{_firstPort}\r\n\r\n");
        var all = new byte[request.Length * requests];
        for (var i = 0; i < requests; i++) request.CopyTo(all, i * request.Length);
        // 电脑端写不下去以后也不再读请求，这边的写入会跟着停住
        var sending = Task.Run(async () =>
        {
            try { await tls.WriteAsync(all); }
            catch (IOException) { }
        });

        var limit = TimeSpan.FromSeconds(15);
        await WaitUntil(() => _time.HasTimer(limit));
        await Task.Delay(1000);
        _time.Advance(limit - TimeSpan.FromMilliseconds(1));
        Assert.True(_time.HasTimer(TimeSpan.FromMilliseconds(1)));

        _time.Advance(TimeSpan.FromMilliseconds(1));

        // 走到这里说明 10 秒内断开了。下限是 0：电脑端用复位断开时，Windows 会丢掉这边还没读的内容
        var responses = await CountResponses(tls);
        Assert.InRange(responses, 0, requests - 1);
        await sending.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>读到连接断开为止，数收到了几个响应。10 秒内不断开就失败。</summary>
    private static async Task<int> CountResponses(Stream stream)
    {
        var marker = "HTTP/1.1 "u8.ToArray();
        var buffer = new byte[64 * 1024];
        var (count, matched) = (0, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                foreach (var b in buffer.AsSpan(0, read))
                {
                    matched = b == marker[matched] ? matched + 1 : b == marker[0] ? 1 : 0;
                    if (matched != marker.Length) continue;
                    count++;
                    matched = 0;
                }
            }
        }
        catch (IOException) { /* 复位也是断开 */ }
        return count;
    }
}

/// <summary>SEC-01：空闲连接 30 秒后断开。这个时限由 Kestrel 按真实时间算，所以单独一个类，和别的用例并行等。</summary>
public sealed class IdleConnectionTests : ServerFixture
{
    [Fact]
    public async Task IdleConnections_AreClosedAfter30Seconds()
    {
        await Started();

        async Task<TimeSpan> ClosedAfter(bool sendOneRequest)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, _firstPort);
            await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            await tls.AuthenticateAsClientAsync("127.0.0.1");
            if (sendOneRequest)
                await tls.WriteAsync(Encoding.ASCII.GetBytes(
                    $"GET /app.css HTTP/1.1\r\nHost: 127.0.0.1:{_firstPort}\r\n\r\n"));
            var watch = Stopwatch.StartNew();
            var buffer = new byte[64 * 1024];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try
            {
                while (await tls.ReadAsync(buffer, timeout.Token) > 0) { }
            }
            catch (IOException) { }
            return watch.Elapsed;
        }

        foreach (var closed in await Task.WhenAll(ClosedAfter(false), ClosedAfter(true)))
            Assert.InRange(closed, TimeSpan.FromSeconds(28), TimeSpan.FromSeconds(40));
    }
}
