using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;

namespace MusicShare.Tests;

/// <summary>安全修复的整体效果：按用例从网络上走一遍，单项的边界在各自的测试里。</summary>
public sealed class SecurityCaseTests : ServerFixture
{
    private async Task<(TcpClient Client, SslStream Tls)> Connect(string source)
    {
        var client = new TcpClient(new IPEndPoint(IPAddress.Parse(source), 0));
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, _firstPort);
            var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            await tls.AuthenticateAsClientAsync("127.0.0.1").WaitAsync(TimeSpan.FromSeconds(5));
            return (client, tls);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private async Task<TcpClient?> TryConnect(string source)
    {
        try
        {
            return (await Connect(source)).Client;
        }
        catch (Exception e) when (e is IOException or AuthenticationException or SocketException)
        {
            return null;
        }
    }

    private static async Task<string> Song(Browser browser) =>
        JsonDocument.Parse((await browser.Json(HttpMethod.Get, "api/songs")).Body).RootElement
            .GetProperty("songs")[0].GetProperty("id").GetString()!;

    /// <summary>TC-750-204：一台设备占着 48 个连接只请求不接收时，别的设备照常登录、看列表、上传。</summary>
    [Fact]
    public async Task WhileOneDeviceHoldsItsConnections_AnotherUsesThePageNormally()
    {
        File.WriteAllBytes(Path.Combine(_music.Path, "a.mp3"), new byte[1000]);
        var service = await Started();
        var requests = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(
            $"GET /sha256.umd.min.js HTTP/1.1\r\nHost: 127.0.0.1:{_firstPort}\r\n\r\n", 200)));
        var held = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 48; i++)
            {
                var (client, tls) = await Connect("127.0.0.2");
                held.Add(client);
                await tls.WriteAsync(requests);
            }
            // 时钟不动，占着的连接不会到点断开
            Assert.Null(await TryConnect("127.0.0.2"));

            using var other = new Browser(Url(service), "127.0.0.3");
            Assert.Equal(HttpStatusCode.OK, (await other.Send(HttpMethod.Get, "")).Status);
            Assert.Equal(HttpStatusCode.NoContent, (await other.Login(service.Snapshot.AccessCode!)).Status);
            Assert.NotEmpty(await Song(other));
            Assert.Equal(HttpStatusCode.OK, (await other.Upload("b.mp3", new byte[2000])).Status);
            Assert.Equal(2000, new FileInfo(Path.Combine(_music.Path, "b.mp3")).Length);
        }
        finally
        {
            foreach (var client in held) client.Dispose();
        }
    }

    /// <summary>TC-750-205：所有来源加起来最多 200 个，断开一个后又能连。</summary>
    [Fact]
    public async Task AllSourcesTogether_GetAtMost200Connections()
    {
        await Started();
        var held = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 200; i++) held.Add((await Connect($"127.0.0.{2 + i / 48}")).Client);
            Assert.Null(await TryConnect("127.0.0.9"));

            held[0].Dispose();
            await WaitUntil(async () =>
            {
                var client = await TryConnect("127.0.0.9");
                if (client is not null) held.Add(client);
                return client is not null;
            });
        }
        finally
        {
            foreach (var client in held) client.Dispose();
        }
    }

    /// <summary>TC-750-218：别的设备登记再取消 505 次以后，等待中的下载仍能完整取到。</summary>
    [Fact]
    public async Task AfterAnotherDeviceCancels505Downloads_AWaitingOneStillDelivers()
    {
        var content = new byte[300_000];
        new Random(1).NextBytes(content);
        File.WriteAllBytes(Path.Combine(_music.Path, "a.mp3"), content);
        var service = await Started();
        using var owner = new Browser(Url(service));
        using var other = new Browser(Url(service), "127.0.0.3");
        foreach (var browser in new[] { owner, other })
            Assert.Equal(HttpStatusCode.NoContent, (await browser.Login(service.Snapshot.AccessCode!)).Status);
        var song = await Song(owner);
        var (status, body) = await owner.Json(HttpMethod.Post, "api/downloads", new { song, transfer = Browser.NewId() });
        Assert.Equal(HttpStatusCode.OK, status);
        var url = JsonDocument.Parse(body).RootElement.GetProperty("url").GetString()!.TrimStart('/');

        for (var i = 0; i < 505; i++)
        {
            var id = Browser.NewId();
            Assert.Equal(HttpStatusCode.OK,
                (await other.Json(HttpMethod.Post, "api/downloads", new { song, transfer = id })).Status);
            Assert.Equal(HttpStatusCode.OK, (await other.Json(HttpMethod.Post, $"api/transfers/{id}/cancel")).Status);
            _time.Advance(TimeSpan.FromMilliseconds(1));
        }

        var reply = owner.Send(HttpMethod.Get, url);
        // 第一个请求的最后一段要等 3 秒才给，时钟由测试推进
        await WaitUntil(() =>
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            return reply.IsCompleted;
        });
        var (code, _, response) = await reply;
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal(content, await response.Content.ReadAsByteArrayAsync());
    }
}
