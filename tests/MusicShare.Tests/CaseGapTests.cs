using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace MusicShare.Tests;

/// <summary>正式执行前逐步核对用例时，发现没有测到的步骤。</summary>
public sealed class CaseGapTests : ServerFixture
{
    /// <summary>TC-750-039：有真的歌曲、下载和正在进行的上传时，没有会话、伪造的会话都被拒绝，上传不受影响。</summary>
    [Fact]
    public async Task WithoutASession_RealSongsAndRunningTransfers_AreOutOfReach()
    {
        const string secret = "测试歌A";
        File.WriteAllBytes(Path.Combine(_music.Path, secret + ".mp3"), new byte[1000]);
        var service = await Started();
        using var owner = new Browser(Url(service));
        Assert.Equal(HttpStatusCode.NoContent, (await owner.Login(service.Snapshot.AccessCode!)).Status);
        var song = JsonDocument.Parse((await owner.Json(HttpMethod.Get, "api/songs")).Body).RootElement
            .GetProperty("songs")[0].GetProperty("id").GetString()!;
        var download = Browser.NewId();
        var url = JsonDocument.Parse((await owner.Json(HttpMethod.Post, "api/downloads", new { song, transfer = download })).Body)
            .RootElement.GetProperty("url").GetString()!.TrimStart('/');
        var upload = Browser.NewId();
        await using var running = await RawRequest.Send(service, $"PUT /api/uploads/{upload}?name=b.mp3", 1000, new byte[16],
            owner.Cookie);
        await WaitUntil(async () => (await owner.Json(HttpMethod.Get, "api/transfers/" + upload)).Body.Contains("\"sent\":16,"));

        using var stranger = new Browser(Url(service));
        foreach (var cookie in new[] { null, "__Host-wmp=" + new string('A', 64), "__Host-wmp=../x" })
            foreach (var (method, path, body) in new (string, string, string?)[]
                     {
                         ("GET", "api/songs", null),
                         ("POST", "api/songs/hashes", $"{{\"ids\":[\"{song}\"]}}"),
                         ("GET", $"api/songs/{song}/content?d={Browser.NewId()}", null),
                         ("POST", "api/downloads", $"{{\"song\":\"{song}\",\"transfer\":\"{Browser.NewId()}\"}}"),
                         ("GET", url, null),
                         ("POST", "api/transfers/status", $"{{\"ids\":[\"{upload}\",\"{download}\"]}}"),
                         ("POST", "api/uploads/check", "{\"name\":\"c.mp3\",\"size\":1000}"),
                         ("PUT", $"api/uploads/{Browser.NewId()}?name=c.mp3", "abc"),
                         ("GET", $"api/transfers/{upload}", null),
                         ("POST", $"api/transfers/{upload}/cancel", null),
                         ("POST", $"api/transfers/{download}/cancel", null)
                     })
            {
                var (status, reply, _) = await stranger.Send(new HttpMethod(method), path, body, cookie: cookie);
                Assert.Equal((path, HttpStatusCode.Unauthorized), (path, status));
                Assert.Equal("{\"error\":\"not_authenticated\"}", reply);
            }

        await running.Write(new byte[1000 - 16].Select(_ => (byte)7).ToArray());
        await WaitUntil(async () => (await owner.Json(HttpMethod.Get, "api/transfers/" + upload)).Body.Contains("\"saved\""));
        Assert.Contains("\"waiting\"", (await owner.Json(HttpMethod.Get, "api/transfers/" + download)).Body);
        Assert.Equal(new[] { "b.mp3", secret + ".mp3" },
            Directory.GetFiles(_music.Path).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal));
    }

    /// <summary>TC-750-022 第 3 步：端口释放后恢复原来的端口，并且能打开网页。</summary>
    [Fact]
    public async Task ReturningToTheOriginalPort_StillServesThePage()
    {
        var service = Create();
        var blocker = new TcpListener(IPAddress.Any, _firstPort);
        blocker.Start();
        Assert.Equal(ShareStartError.None, await service.StartAsync(_music.Path));
        Assert.NotEqual(_firstPort, Url(service).Port);
        await service.StopAsync();
        blocker.Stop();

        Assert.Equal(ShareStartError.None, await service.StartAsync(_music.Path));

        Assert.Equal(_firstPort, Url(service).Port);
        using var browser = new Browser(Url(service));
        Assert.Equal(HttpStatusCode.OK, (await browser.Send(HttpMethod.Get, "")).Status);
    }
}
