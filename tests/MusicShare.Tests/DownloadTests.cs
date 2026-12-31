using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MusicShare.Files;

namespace MusicShare.Tests;

/// <summary>浏览器自己下载：按下载程序的请求顺序重放（设计 4.12、7.4）。</summary>
public sealed class DownloadTests : ServerFixture
{
    private const int Small = 40 * 1024;
    private const int Medium = 5 * 1024 * 1024;
    private const int Large = 30 * 1024 * 1024;
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(3);

    private ShareService _service = null!;
    private Browser _browser = null!;

    private async Task Ready(params (string Name, int Size)[] files)
    {
        foreach (var (name, size) in files) File.WriteAllBytes(Path.Combine(_music.Path, name), Bytes(name, size));
        _service = await Started();
        _browser = await Login();
    }

    private async Task<Browser> Login()
    {
        var browser = new Browser(Url(_service));
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Login(_service.Snapshot.AccessCode!)).Status);
        return browser;
    }

    private static byte[] Bytes(string name, int size)
    {
        var data = new byte[size];
        new Random(name.Sum(c => c) + size).NextBytes(data);
        return data;
    }

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private async Task<string> SongId(string name, Browser? browser = null)
    {
        var (_, body) = await (browser ?? _browser).Json(HttpMethod.Get, "api/songs");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("songs").EnumerateArray()
            .Single(s => s.GetProperty("name").GetString() == name).GetProperty("id").GetString()!;
    }

    private Task<(HttpStatusCode Status, string Body)> Post(string song, string transfer, Browser? browser = null) =>
        (browser ?? _browser).Json(HttpMethod.Post, "api/downloads", new { song, transfer });

    private sealed record Registered(string Id, string Url);

    private async Task<Registered> Register(string name)
    {
        var id = Browser.NewId();
        var (status, body) = await Post(await SongId(name), id);
        Assert.Equal(HttpStatusCode.OK, status);
        using var document = JsonDocument.Parse(body);
        return new Registered(id, document.RootElement.GetProperty("url").GetString()!);
    }

    private Task<Downloader> Get(Registered download, string? range = null, string? ifRange = null,
        string method = "GET") =>
        Downloader.Send(_service, download.Url, _browser.Cookie, range, ifRange, method);

    private async Task<JsonElement> Status(string id, Browser? browser = null)
    {
        var (status, body) = await (browser ?? _browser).Json(HttpMethod.Post, "api/transfers/status",
            new { ids = new[] { id } });
        Assert.Equal(HttpStatusCode.OK, status);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("results")[0].Clone();
    }

    /// <summary><c>state</c>，停住时后面跟原因，失败时跟错误。</summary>
    private async Task<string> State(Registered download)
    {
        var status = await Status(download.Id);
        var state = status.GetProperty("state").GetString()!;
        if (status.TryGetProperty("reason", out var reason)) state += " " + reason.GetString();
        if (status.TryGetProperty("error", out var error)) state += " " + error.GetString();
        return state;
    }

    private async Task<long> Sent(Registered download) => (await Status(download.Id)).GetProperty("sent").GetInt64();

    /// <summary>等电脑端处理完全部 GET（发完或发现断开）。</summary>
    private Task Settled() => WaitUntil(() => _service.Downloads!.OpenConnections == 0);

    /// <summary>网页读到响应头就断开，交给下载程序。</summary>
    private async Task Probe(Registered download)
    {
        var probe = await Get(download);
        Assert.Equal(200, probe.Status);
        probe.Disconnect();
        await Settled();
    }

    private async Task<byte[]> Fetch(Registered download, string? range = null)
    {
        await using var request = await Get(download, range);
        Assert.Equal(range is null ? 200 : 206, request.Status);
        var data = await request.ReadAll();
        await Settled();
        return data;
    }

    /// <summary>整首请求读一小部分后断开。返回实际收到的。</summary>
    private async Task<byte[]> Break(Registered download, int bytes)
    {
        var request = await Get(download);
        var data = await request.Read(bytes);
        request.Disconnect();
        await Settled();
        return data;
    }

    private static string Range(long start, long end) => $"bytes={start}-{end - 1}";

    /// <summary>
    /// SEC-04：取消的下载不再占着算哈希的线程，别的设备的歌马上算得出来。
    /// 24 个各 1 GB 的任务要是照样算，会超过 5 秒很多。
    /// </summary>
    [Fact]
    public async Task CancelledDownloads_StopHashing_SoOthersGetTheirHashAtOnce()
    {
        using (var file = File.Create(Path.Combine(_music.Path, "大.flac"))) file.SetLength(1L << 30);
        await Ready(("小.mp3", Small));
        var big = await SongId("大.flac");
        for (var i = 0; i < 24; i++)
        {
            var id = Browser.NewId();
            Assert.Equal(HttpStatusCode.OK, (await Post(big, id)).Status);
            var (cancelled, _) = await _browser.Json(HttpMethod.Post, $"api/transfers/{id}/cancel");
            Assert.Equal(HttpStatusCode.OK, cancelled);
        }
        var other = await Login();
        var small = await SongId("小.mp3", other);

        var watch = Stopwatch.StartNew();
        var (status, body) = await other.Json(HttpMethod.Post, "api/songs/hashes", new { ids = new[] { small } });

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed.TotalSeconds:F1} 秒");
        Assert.Equal(HttpStatusCode.OK, status);
        using var document = JsonDocument.Parse(body);
        Assert.Equal(Sha(Bytes("小.mp3", Small)),
            document.RootElement.GetProperty("results")[0].GetProperty("sha256").GetString());
    }

    /// <summary>SEC-01：放开到 5 分钟的下载，暂停 4 分钟后继续，内容完整。</summary>
    [Fact]
    public async Task PausedForFourMinutes_ThenResumed_IsComplete()
    {
        await Ready(("d.flac", Large));
        var download = await Register("d.flac");
        await Probe(download);
        await using var request = await Get(download);
        // 客户端不读，电脑端写不下去
        await WaitUntil(() => _service.Downloads!.OpenConnections == 1);
        await Task.Delay(1000);

        _time.Advance(TimeSpan.FromMinutes(4));

        var received = await request.ReadAll();
        Assert.True(Bytes("d.flac", Large).AsSpan().SequenceEqual(received));
    }

    /// <summary>
    /// SEC-01：电脑端这边已经处理完请求，还有一部分没被收走。时限不能改回 15 秒，
    /// 否则暂停一会儿的下载会缺最后一段。
    /// </summary>
    [Fact]
    public async Task UnreadTailAfterTheRequestEnded_SurvivesAOneMinutePause()
    {
        await Ready(("a.mp3", Medium));
        var download = await Register("a.mp3");
        await Probe(download);
        await WaitUntil(() => _time.HasTimer(TimeSpan.FromMinutes(5)));
        await using var request = await Get(download);
        var head = await request.Read(Medium - 300 * 1024);
        await Settled();
        // 处理结束后的时限还是下载的 5 分钟：试探和这一次各留下一个计时器
        await WaitUntil(() => _time.Timers(TimeSpan.FromMinutes(5)) == 2);

        _time.Advance(TimeSpan.FromMinutes(1));
        await Task.Delay(500);

        var all = head.Concat(await request.ReadAll()).ToArray();
        Assert.True(Bytes("a.mp3", Medium).AsSpan().SequenceEqual(all));
    }

    [Fact]
    public async Task SentStaysCloseToWhatThePhoneReceived()
    {
        const int size = 60 * 1024 * 1024;
        await Ready(("长.flac", size));
        var download = await Register("长.flac");
        await Probe(download);

        var request = await Get(download);
        await request.Read(16 * 1024 * 1024);
        // 这边停着不读，让电脑端把缓冲写满
        await Task.Delay(500);
        var buffered = await Sent(download) - request.Received;
        request.Disconnect();
        await Settled();

        // 发送缓冲限在 256 KB：网页进度最多超前这么些（含两端缓冲）
        Assert.InRange(buffered, 0, 2 * 1024 * 1024);
    }

    // TC-750-154、163
    [Theory]
    [InlineData(Small)]
    [InlineData(Medium)]
    public async Task ProbeAlone_IsNeverDone(int size)
    {
        await Ready(("a.mp3", size));
        var download = await Register("a.mp3");
        await Probe(download);

        Assert.Equal("waiting", await State(download));
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal("waiting", await State(download));
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("stalled not_confirmed", await State(download));
        var status = await Status(download.Id);
        Assert.Equal(0, status.GetProperty("sent").GetInt64());
        Assert.Equal(size, status.GetProperty("total").GetInt64());
        Assert.False(status.TryGetProperty("sha256", out _));
    }

    // TC-750-155
    [Fact]
    public async Task ConfirmedAfterTheTimeout_StillFinishes()
    {
        await Ready(("a.mp3", Medium));
        var download = await Register("a.mp3");
        await Probe(download);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal("stalled not_confirmed", await State(download));

        var request = await Get(download);
        await request.Read(1000);
        Assert.Equal("active", await State(download));
        var rest = await request.ReadAll();
        await Settled();

        Assert.Equal(Medium - 1000, rest.Length);
        Assert.Equal("done", await State(download));
        await WaitUntil(async () => (await Status(download.Id)).GetProperty("sha256").ValueKind != JsonValueKind.Null);
        var status = await Status(download.Id);
        Assert.Equal(Sha(Bytes("a.mp3", Medium)), status.GetProperty("sha256").GetString());
        Assert.Equal(Medium, status.GetProperty("sent").GetInt64());
    }

    /// <summary>
    /// 每段单独一个连接的下载器收完最后一个字节马上关连接，这时电脑端可能还没走到写完以后的那几行
    /// （设计 v1.3.13）。两种请求走的路不同：第一个要扣住 3 秒再发，之后的直接发完。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosingRightAfterTheLastByte_IsDone(bool firstRequest)
    {
        await Ready(("a.mp3", 100 * 1024));

        // 是个竞争：一次只下一首碰不上，8 首同时收尾、多做几轮，让电脑端的线程抢不过来
        for (var batch = 0; batch < 25; batch++)
        {
            var downloads = new List<(Registered Download, Downloader Request)>();
            for (var i = 0; i < 8; i++)
            {
                var download = await Register("a.mp3");
                if (!firstRequest) await Probe(download);
                downloads.Add((download, null!));
            }
            for (var i = 0; i < 8; i++) downloads[i] = (downloads[i].Download, await Get(downloads[i].Download));
            var reads = downloads.Select(d => Task.Run(async () =>
            {
                await d.Request.ReadAll();
                d.Request.Disconnect();
            })).ToArray();
            if (firstRequest)
            {
                await WaitUntil(() => _time.Timers(Hold) >= 8);
                await Task.Run(() => _time.Advance(Hold));
            }
            await Task.WhenAll(reads);
            await Settled();

            foreach (var (download, _) in downloads)
                Assert.Equal((batch, "done"), (batch, await State(download)));
        }
    }

    /// <summary>
    /// 在最后一次写入前后关连接（设计 v1.3.13）。电脑端每次写之前、之后都会拨一下写超时计时器，
    /// 借它把电脑端停在要测的时刻。40 KB 分两次写：第 2 下是第一次写完，第 3 下是最后一次写入开始，
    /// 第 4 下是最后一次写完。
    /// </summary>
    [Theory]
    [InlineData(true, 2, "active")]
    [InlineData(false, 2, "active")]
    // 这个时刻对方还没收到最后一段，仍算发完：设计认下的代价
    [InlineData(true, 3, "done")]
    [InlineData(false, 3, "done")]
    [InlineData(true, 4, "done")]
    [InlineData(false, 4, "done")]
    public async Task ClosingAroundTheLastWrite(bool firstRequest, int stopAt, string expected)
    {
        await Ready(("a.mp3", Small));
        var download = await Register("a.mp3");
        var writeTimeout = TimeSpan.FromMinutes(5);
        if (!firstRequest)
        {
            await Probe(download);
            // 试探那条连接收尾时也建一个 5 分钟的计时器，等它建好再开始数
            await WaitUntil(() => _time.HasTimer(writeTimeout));
        }
        using var stopped = new ManualResetEventSlim();
        using var closed = new ManualResetEventSlim();
        var changes = 0;
        _time.Changing = (before, after) =>
        {
            var arm = after == writeTimeout;
            var disarm = after == Timeout.InfiniteTimeSpan && before == writeTimeout;
            if (!(arm || disarm) || Interlocked.Increment(ref changes) != stopAt) return;
            stopped.Set();
            closed.Wait(TimeSpan.FromSeconds(5));
            // 等电脑端的网络层也发现连接关了
            Thread.Sleep(200);
        };

        var request = await Get(download);
        var advance = Task.CompletedTask;
        if (firstRequest)
        {
            await WaitUntil(() => _time.HasTimer(Hold));
            // 到点的回调可能就在调用的线程上把内容写下去，不能让它停住测试线程
            advance = Task.Run(() => _time.Advance(Hold));
        }
        await request.Read(stopAt < 4 ? 32 * 1024 : Small);
        await WaitUntil(() => stopped.IsSet);
        request.Disconnect();
        closed.Set();
        await advance;
        await Settled();

        Assert.Equal(expected, await State(download));
    }

    // TC-750-156
    /// <summary>夸克的顺序：网页读一下；整首请求中途扔掉；探一个字节；分 3 段同时取。</summary>
    [Fact]
    public async Task QuarkSegments_AreDoneOnlyAfterTheLastOne()
    {
        await Ready(("d.flac", Large));
        var download = await Register("d.flac");
        await Probe(download);
        await Break(download, 1_000_000);
        await Fetch(download, "bytes=0-0");

        const long third = Large / 3;
        await using var last = await Get(download, $"bytes={2 * third}-");
        await using var middle = await Get(download, Range(third, 2 * third));
        await using var first = await Get(download, Range(0, third));
        var a = await first.ReadAll();
        var b = await middle.ReadAll();
        Assert.Equal("active", await State(download));
        var c = await last.ReadAll();
        await Settled();

        Assert.Equal("done", await State(download));
        Assert.Equal(Bytes("d.flac", Large), a.Concat(b).Concat(c).ToArray());
    }

    // TC-750-157、163
    [Fact]
    public async Task MissingSegment_IsInterrupted_UntilItArrives()
    {
        await Ready(("d.flac", Large));
        var download = await Register("d.flac");
        await Probe(download);
        const long third = Large / 3;
        await Fetch(download, Range(0, third));
        await Fetch(download, Range(third, 2 * third));

        _time.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal("active", await State(download));
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("stalled interrupted", await State(download));
        Assert.Equal(2 * third, await Sent(download));

        await Fetch(download, $"bytes={2 * third}-");
        Assert.Equal("done", await State(download));
    }

    // TC-750-158
    [Fact]
    public async Task Resuming_FromWhatWasReceived_IsDoneAfterTwoQuietSeconds()
    {
        await Ready(("d.flac", Large));
        var download = await Register("d.flac");
        await Probe(download);
        var head = await Break(download, 3_000_000);
        var before = await Sent(download);

        var tail = await Fetch(download, $"bytes={head.Length}-");

        Assert.Equal("active", await State(download));
        Assert.True(await Sent(download) >= before);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("done", await State(download));
        Assert.Equal(Bytes("d.flac", Large), head.Concat(tail).ToArray());
    }

    // TC-750-159
    [Theory]
    [InlineData(Small)]
    [InlineData(Medium)]
    public async Task OneRequest_GetsTheLastPartOnlyAfterThreeSeconds(int size)
    {
        await Ready(("a.mp3", size));
        var download = await Register("a.mp3");

        await using var request = await Get(download);
        var held = Math.Min(size, 64 * 1024);
        var early = await request.Read(size - held);
        await WaitUntil(() => _time.HasTimer(Hold));
        Assert.Equal("waiting", await State(download));
        _time.Advance(Hold);
        var late = await request.ReadAll();
        await Settled();

        Assert.Equal(held, late.Length);
        Assert.Equal(Bytes("a.mp3", size), early.Concat(late).ToArray());
        Assert.Equal("done", await State(download));
    }

    // TC-750-160
    [Fact]
    public async Task TwoDownloads_AreCountedSeparately()
    {
        await Ready(("a.mp3", Medium), ("d.flac", Large));
        var first = await Register("a.mp3");
        await Probe(first);
        _time.Advance(TimeSpan.FromSeconds(61));
        var second = await Register("d.flac");
        await Probe(second);

        await using var a = await Get(first);
        var b = await Get(second);
        await a.Read(100_000);
        await b.Read(Large / 2);
        await a.ReadAll();
        b.Disconnect();
        await Settled();

        Assert.Equal("done", await State(first));
        Assert.Equal("active", await State(second));
        Assert.InRange(await Sent(second), Large / 2, Large - 1);
        _time.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal("done", await State(first));
        Assert.Equal("stalled interrupted", await State(second));
    }

    // TC-750-161
    [Fact]
    public async Task Cancelled_WhileWaiting_GivesNothingAfterwards()
    {
        await Ready(("a.mp3", Medium));
        var download = await Register("a.mp3");
        await Probe(download);

        Assert.Equal((HttpStatusCode.OK, "{\"state\":\"cancelled\"}"),
            await _browser.Json(HttpMethod.Post, $"api/transfers/{download.Id}/cancel"));

        await using var request = await Get(download);
        Assert.Equal(410, request.Status);
        Assert.Contains("{\"error\":\"cancelled\"}", System.Text.Encoding.UTF8.GetString(await request.ReadAll()));
        Assert.Equal("cancelled", await State(download));
    }

    // TC-750-161
    [Fact]
    public async Task Cancelled_WhileSending_DropsTheConnection()
    {
        await Ready(("d.flac", Large));
        var download = await Register("d.flac");
        await Probe(download);
        await using var request = await Get(download);
        await request.Read(1000);

        await _browser.Json(HttpMethod.Post, $"api/transfers/{download.Id}/cancel");
        var rest = await request.ReadAll();
        await Settled();

        Assert.True(rest.Length < Large - 1000);
        await using var again = await Get(download, "bytes=0-0");
        Assert.Equal(410, again.Status);
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("cancelled", await State(download));
    }

    [Fact]
    public async Task Cancel_AfterItIsDone_SaysDone()
    {
        await Ready(("a.mp3", Medium));
        var download = await Register("a.mp3");
        await Probe(download);
        await Fetch(download);

        var (status, body) = await _browser.Json(HttpMethod.Post, $"api/transfers/{download.Id}/cancel");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("\"state\":\"done\"", body);
        Assert.Contains("\"state\":\"done\"",
            (await _browser.Json(HttpMethod.Get, $"api/transfers/{download.Id}")).Body);
    }

    // TC-750-163
    [Theory]
    [InlineData(2.9, "waiting")]
    [InlineData(3.1, "active")]
    public async Task FirstRequest_CountsOnlyIfItStaysThreeSeconds(double seconds, string expected)
    {
        await Ready(("d.flac", Large));
        var download = await Register("d.flac");
        var request = await Get(download);
        await request.Read(1000);

        _time.Advance(TimeSpan.FromSeconds(seconds));
        request.Disconnect();
        await Settled();

        Assert.Equal(expected, await State(download));
    }

    // TC-750-163
    [Theory]
    [InlineData(29, 200)]
    [InlineData(31, 410)]
    public async Task Address_LastsThirtyMinutes(int minutes, int expected)
    {
        await Ready(("a.mp3", Medium));
        var download = await Register("a.mp3");

        _time.Advance(TimeSpan.FromMinutes(minutes));

        await using var request = await Get(download, "bytes=0-0");
        Assert.Equal(expected == 200 ? 206 : expected, request.Status);
        if (expected == 410) Assert.Equal("unknown", await State(download));
    }

    // TC-750-164
    [Fact]
    public async Task Head_DoesNotChangeAnything()
    {
        await Ready(("a.mp3", Small));
        var download = await Register("a.mp3");

        await using (var head = await Get(download, method: "HEAD"))
        {
            Assert.Equal(200, head.Status);
            Assert.Equal(Small, head.Length);
        }
        // HEAD 之后的第一个 GET 仍按第一个请求处理
        await Probe(download);

        Assert.Equal("waiting", await State(download));
        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal("stalled not_confirmed", await State(download));
    }

    // TC-750-164
    [Fact]
    public async Task Response_HasDownloadHeaders_AndTheChineseName()
    {
        await Ready(("中文 歌名 (测试).mp3", Small));
        var download = await Register("中文 歌名 (测试).mp3");
        Assert.Equal($"/api/downloads/{download.Id}/{Uri.EscapeDataString("中文 歌名 (测试).mp3")}", download.Url);
        await Probe(download);

        await using var request = await Get(download);

        Assert.Equal("application/octet-stream", request.Headers["Content-Type"]);
        Assert.Equal("attachment; filename*=UTF-8''" + Uri.EscapeDataString("中文 歌名 (测试).mp3"),
            request.Headers["Content-Disposition"]);
        Assert.Equal("bytes", request.Headers["Accept-Ranges"]);
        Assert.Equal(Small, request.Length);
        Assert.Matches("^\"[0-9a-f]+-[0-9a-f]+\"$", request.Headers["ETag"]);
        Assert.Equal("no-store", request.Headers["Cache-Control"]);
    }

    [Theory]
    [InlineData("bytes=10-19", 206, 10, 20)]
    [InlineData("bytes=100-", 206, 100, Small)]
    [InlineData("bytes=-10", 206, Small - 10, Small)]
    [InlineData("bytes=0-999999999", 206, 0, Small)]
    [InlineData("bytes=0-1,5-6", 200, 0, Small)]
    [InlineData("bytes=9-3", 200, 0, Small)]
    [InlineData("items=0-1", 200, 0, Small)]
    public async Task Range_IsASingleSegment(string range, int status, int start, int end)
    {
        await Ready(("a.mp3", Small));
        var download = await Register("a.mp3");
        await Probe(download);

        await using var request = await Get(download, range);

        Assert.Equal(status, request.Status);
        Assert.Equal(end - start, request.Length);
        if (status == 206)
            Assert.Equal($"bytes {start}-{end - 1}/{Small}", request.Headers["Content-Range"]);
        Assert.Equal(Bytes("a.mp3", Small)[start..end], await request.ReadAll());
    }

    // TC-750-164
    [Theory]
    [InlineData("bytes=40960-")]
    [InlineData("bytes=50000-60000")]
    [InlineData("bytes=-0")]
    public async Task Range_OutsideTheFile_Is416(string range)
    {
        await Ready(("a.mp3", Small));
        var download = await Register("a.mp3");

        await using var request = await Get(download, range);

        Assert.Equal(416, request.Status);
        Assert.Equal($"bytes */{Small}", request.Headers["Content-Range"]);
    }

    // TC-750-164
    [Fact]
    public async Task IfRange_ThatDoesNotMatch_GivesTheWholeFile()
    {
        await Ready(("a.mp3", Small));
        var download = await Register("a.mp3");
        await Probe(download);
        string etag;
        await using (var head = await Get(download, method: "HEAD")) etag = head.Headers["ETag"];

        await using var same = await Get(download, "bytes=0-9", etag);
        await using var other = await Get(download, "bytes=0-9", "\"other\"");

        Assert.Equal(206, same.Status);
        Assert.Equal(200, other.Status);
        Assert.Equal(Small, other.Length);
    }

    // TC-750-164
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedOrDeletedFile_IsNeverSent(bool delete)
    {
        await Ready(("a.mp3", Medium));
        var download = await Register("a.mp3");
        await Probe(download);
        var path = Path.Combine(_music.Path, "a.mp3");

        if (delete) File.Delete(path);
        else File.WriteAllBytes(path, new byte[Medium]);

        await using var request = await Get(download);
        Assert.Equal(404, request.Status);
        Assert.Contains("{\"error\":\"file_missing\"}", System.Text.Encoding.UTF8.GetString(await request.ReadAll()));
        Assert.Equal("failed file_missing", await State(download));
    }

    // TC-750-164
    [Fact]
    public async Task SeventeenthConnection_IsRefused_AndTheOthersGoOn()
    {
        await Ready(("d.flac", Large));
        var download = await Register("d.flac");
        await Probe(download);
        var open = new List<Downloader>();
        for (var i = 0; i < 16; i++) open.Add(await Get(download));
        await WaitUntil(() => _service.Downloads!.OpenConnections == 16);

        await using var extra = await Get(download);

        Assert.Equal(503, extra.Status);
        Assert.Contains("{\"error\":\"busy\"}", System.Text.Encoding.UTF8.GetString(await extra.ReadAll()));
        Assert.Equal(Large, (await open[0].ReadAll()).Length);
        foreach (var request in open) await request.DisposeAsync();
    }

    // TC-750-165
    [Fact]
    public async Task Address_WorksOnlyForTheSessionThatAskedForIt()
    {
        await Ready(("a.mp3", Small));
        var download = await Register("a.mp3");
        var other = await Login();

        await using (var anonymous = await Downloader.Send(_service, download.Url, null))
            Assert.Equal(401, anonymous.Status);
        await using (var stranger = await Downloader.Send(_service, download.Url, other.Cookie))
            Assert.Equal(410, stranger.Status);
        Assert.Equal("unknown", (await Status(download.Id, other)).GetProperty("state").GetString());
        Assert.Equal((HttpStatusCode.NotFound, "{\"error\":\"unknown_transfer\"}"),
            await other.Json(HttpMethod.Get, "api/transfers/" + download.Id));

        var cookie = _browser.Cookie;
        await _service.StopAsync();
        Assert.Equal(ShareStartError.None, await _service.StartAsync(_music.Path));
        await using var old = await Downloader.Send(_service, download.Url, cookie);
        Assert.Equal(401, old.Status);
    }

    // TC-750-126、183
    [Fact]
    public async Task SwitchingFolder_WhileWaiting_VoidsTheAddress()
    {
        await Ready(("a.mp3", Medium));
        using var next = new TempFolder();
        File.WriteAllBytes(Path.Combine(next.Path, "新歌1.mp3"), new byte[10]);
        var oldSong = await SongId("a.mp3");
        var download = await Register("a.mp3");
        await Probe(download);
        Assert.Equal(1, _service.Snapshot.ActiveTransfers);

        await _service.SwitchFolderAsync(next.Path);

        Assert.Equal(0, _service.Snapshot.ActiveTransfers);
        await using var request = await Get(download);
        Assert.Equal(410, request.Status);
        Assert.Equal("failed folder_switched", await State(download));
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"folder_switched\"}"),
            await Post(oldSong, Browser.NewId()));
    }

    // TC-750-183
    [Fact]
    public async Task ActiveTransfers_DropsWhenTheWaitTimesOut()
    {
        await Ready(("a.mp3", Medium));
        await Register("a.mp3");
        Assert.Equal(1, _service.Snapshot.ActiveTransfers);

        _time.Advance(TimeSpan.FromSeconds(61));
        _time.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(0, _service.Snapshot.ActiveTransfers);
    }

    [Fact]
    public async Task Closing_DropsDownloadsInProgress()
    {
        await Ready(("d.flac", Large));
        var download = await Register("d.flac");
        await Probe(download);
        await using var request = await Get(download);
        await request.Read(1000);

        var stop = _service.StopAsync();
        var rest = await request.ReadAll();
        await stop;

        Assert.True(rest.Length < Large - 1000);
    }

    [Fact]
    public async Task PausedForFiveMinutes_IsDisconnected()
    {
        await Ready(("d.flac", Large));
        var download = await Register("d.flac");
        await Probe(download);
        await using var request = await Get(download);
        // 客户端不读，电脑端写不下去。试探那条连接自己留着一个 5 分钟的计时器
        await WaitUntil(() => _time.Timers(TimeSpan.FromMinutes(5)) >= 2);
        await Task.Delay(500);

        _time.Advance(TimeSpan.FromMinutes(5));

        await Settled();
        Assert.True((await request.ReadAll()).Length < Large);
    }

    [Fact]
    public async Task EightTransfers_FillTheSlots_AndRegisteredOnesStillGoOn()
    {
        await Ready(("a.mp3", Small));
        var song = await SongId("a.mp3");
        var first = await Register("a.mp3");
        for (var i = 1; i < 8; i++) await Register("a.mp3");

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "{\"error\":\"busy\"}"), await Post(song, Browser.NewId()));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "{\"error\":\"busy\"}"),
            await _browser.Json(HttpMethod.Post, "api/uploads/check", new { name = "新.mp3", size = 10 }));
        await Probe(first);
        await Fetch(first);
        Assert.Equal("done", await State(first));

        // 取完一个，空出一个名额
        Assert.Equal(HttpStatusCode.OK, (await Post(song, Browser.NewId())).Status);
    }

    [Theory]
    [InlineData("x", null, 400, "bad_request")]
    [InlineData(null, "x", 400, "bad_request")]
    [InlineData("00000000000000000000000000000000", null, 404, "file_missing")]
    public async Task Register_RefusesBadRequests(string? song, string? transfer, int status, string error)
    {
        await Ready(("a.mp3", Small));

        var reply = await Post(song ?? await SongId("a.mp3"), transfer ?? Browser.NewId());

        Assert.Equal(((HttpStatusCode)status, $"{{\"error\":\"{error}\"}}"), reply);
    }

    [Fact]
    public async Task Register_NeedsANewTransferId()
    {
        await Ready(("a.mp3", Small));
        var download = await Register("a.mp3");

        var reply = await Post(await SongId("a.mp3"), download.Id);

        Assert.Equal((HttpStatusCode.BadRequest, "{\"error\":\"bad_request\"}"), reply);
    }

    [Fact]
    public async Task UnavailableFolder_IsReported_OnRegisterAndOnFetch()
    {
        await Ready(("a.mp3", Medium));
        var song = await SongId("a.mp3");
        var download = await Register("a.mp3");
        await Probe(download);
        var away = _music.Path + "-away";
        await MoveOnceFree(_music.Path, away);
        try
        {
            Assert.Equal((HttpStatusCode.ServiceUnavailable, "{\"error\":\"folder_unavailable\"}"),
                await Post(song, Browser.NewId()));
            await using var request = await Get(download);
            Assert.Equal(503, request.Status);
            Assert.Equal("failed folder_unavailable", await State(download));
        }
        finally
        {
            Directory.Move(away, _music.Path);
        }
        // 插回来后同一个地址还能用
        await Fetch(download);
        Assert.Equal("done", await State(download));
    }

    /// <summary>
    /// 登记下载后，后台线程还要读这个文件算哈希。Windows 不让给里面有打开着的文件的文件夹改名，读完就行了。
    /// </summary>
    private static async Task MoveOnceFree(string from, string to)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (IOException) when (waited.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(10);
            }
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"ids\":[]}")]
    [InlineData("{\"ids\":[1]}")]
    [InlineData("不是 JSON")]
    public async Task Statuses_RefusesAMalformedRequest(string body)
    {
        await Ready();

        var reply = await _browser.Send(HttpMethod.Post, "api/transfers/status", body);

        Assert.Equal((HttpStatusCode.BadRequest, "{\"error\":\"bad_request\"}"), (reply.Status, reply.Body));
    }

    [Fact]
    public async Task Statuses_AnswersInOrder_ForDownloadsUploadsAndUnknown()
    {
        await Ready(("a.mp3", Small));
        var download = await Register("a.mp3");
        var upload = Browser.NewId();
        await _browser.Upload("b.mp3", new byte[20], upload);
        var unknown = Browser.NewId();

        var (status, body) = await _browser.Json(HttpMethod.Post, "api/transfers/status",
            new { ids = new[] { upload, unknown, download.Id } });

        Assert.Equal(HttpStatusCode.OK, status);
        using var document = JsonDocument.Parse(body);
        var results = document.RootElement.GetProperty("results").EnumerateArray()
            .Select(r => (r.GetProperty("id").GetString()!, r.GetProperty("state").GetString()!));
        Assert.Equal(new[] { (upload, "done"), (unknown, "unknown"), (download.Id, "waiting") }, results);
        var tooMany = await _browser.Json(HttpMethod.Post, "api/transfers/status",
            new { ids = Enumerable.Repeat(unknown, 101) });
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.Status);
    }

    // ----- 直接存入用的接口（设计 4.6、v1.3.14 第 10 条） -----

    /// <summary>网页自己取歌：编号是网页生成的，不用先登记。</summary>
    private async Task<Registered> Content(string name, string? transfer = null)
    {
        var id = transfer ?? Browser.NewId();
        return new Registered(id, $"/api/songs/{await SongId(name)}/content?d={id}");
    }

    private static async Task<string> Text(Downloader request) =>
        System.Text.Encoding.UTF8.GetString(await request.ReadAll());

    [Fact]
    public async Task Content_GivesTheWholeFileAtOnce_AndIsDone()
    {
        await Ready(("中文 歌.mp3", Medium));
        var download = await Content("中文 歌.mp3");

        await using var request = await Get(download);
        // 时间没有走过：不像浏览器下载那样扣住最后一段
        var data = await request.ReadAll();
        await Settled();

        Assert.Equal(200, request.Status);
        Assert.Equal(Medium, request.Length);
        Assert.Equal("application/octet-stream", request.Headers["Content-Type"]);
        Assert.Equal("attachment; filename*=UTF-8''" + Uri.EscapeDataString("中文 歌.mp3"),
            request.Headers["Content-Disposition"]);
        Assert.Equal("no-store", request.Headers["Cache-Control"]);
        Assert.Equal(Bytes("中文 歌.mp3", Medium), data);
        await WaitUntil(async () => await State(download) == "done");
        var status = await Status(download.Id);
        Assert.Equal(Medium, status.GetProperty("sent").GetInt64());
        Assert.False(status.TryGetProperty("result", out _));
        Assert.Equal(0, _service.Snapshot.ActiveTransfers);
        // 发的时候顺便算好了哈希，下次比对不用再读一遍文件
        var sha256 = Sha(Bytes("中文 歌.mp3", Medium));
        var cache = Path.Combine(_data.Path, "hash-cache.json");
        await WaitUntil(() => File.Exists(cache) && File.ReadAllText(cache).Contains(sha256));
    }

    [Theory]
    [InlineData("gone", 404, "file_missing")]
    [InlineData("unknown", 404, "file_missing")]
    [InlineData("switched", 409, "folder_switched")]
    [InlineData("unavailable", 503, "folder_unavailable")]
    public async Task Content_SaysWhyItCannotBeSent(string what, int status, string error)
    {
        await Ready(("a.mp3", Small));
        var download = await Content("a.mp3");
        using var next = new TempFolder();
        switch (what)
        {
            case "gone": File.Delete(Path.Combine(_music.Path, "a.mp3")); break;
            case "unknown": download = new Registered(download.Id, $"/api/songs/{Browser.NewId()}/content?d={download.Id}"); break;
            case "switched": await _service.SwitchFolderAsync(next.Path); break;
            case "unavailable": _music.Delete(); break;
        }

        await using var request = await Get(download);

        Assert.Equal(status, request.Status);
        Assert.Contains($"{{\"error\":\"{error}\"}}", await Text(request));
        if (what == "unavailable") _music.Recreate();
    }

    [Fact]
    public async Task Content_NeedsASessionAndATransferId()
    {
        await Ready(("a.mp3", Small));
        var song = await SongId("a.mp3");
        var download = await Content("a.mp3");

        await using (var anonymous = await Downloader.Send(_service, download.Url, null))
            Assert.Equal(401, anonymous.Status);
        foreach (var query in new[] { "", "?d=x" })
        {
            await using var bad = await Downloader.Send(_service, $"/api/songs/{song}/content{query}", _browser.Cookie);
            Assert.Equal(400, bad.Status);
        }
        // 用过的编号，浏览器下载登记过的也算
        await Fetch(download);
        var registered = await Register("a.mp3");
        foreach (var used in new[] { download.Id, registered.Id })
        {
            await using var again = await Get(await Content("a.mp3", used));
            Assert.Equal(400, again.Status);
        }
    }

    [Fact]
    public async Task Content_OfACancelledTransfer_IsRefused()
    {
        await Ready(("a.mp3", Small));
        var download = await Content("a.mp3");
        await _browser.Json(HttpMethod.Post, $"api/transfers/{download.Id}/cancel");

        await using var request = await Get(download);

        Assert.Equal(409, request.Status);
        Assert.Contains("{\"error\":\"cancelled\"}", await Text(request));
    }

    [Fact]
    public async Task Content_TakesASlot_AndGivesItBackWhenThePhoneLeaves()
    {
        await Ready(("d.flac", Large));
        var open = new List<(Registered Download, Downloader Request)>();
        for (var i = 0; i < 8; i++)
        {
            var download = await Content("d.flac");
            open.Add((download, await Get(download)));
        }
        Assert.Equal(8, _service.Snapshot.ActiveTransfers);

        await using (var extra = await Get(await Content("d.flac")))
        {
            Assert.Equal(503, extra.Status);
            Assert.Contains("{\"error\":\"busy\"}", await Text(extra));
        }
        open[0].Request.Disconnect();
        await WaitUntil(() => _service.Snapshot.ActiveTransfers == 7);

        // 没有原因：网页显示传输中断
        Assert.Equal("failed", await State(open[0].Download));
        await using var next = await Get(await Content("d.flac"));
        Assert.Equal(200, next.Status);
        foreach (var (_, request) in open) await request.DisposeAsync();
    }

    [Theory]
    [InlineData("cancel", "cancelled")]
    [InlineData("switch", "failed folder_switched")]
    [InlineData("shrink", "failed file_missing")]
    public async Task Content_StopsInTheMiddle(string what, string expected)
    {
        await Ready(("d.flac", Large));
        var download = await Content("d.flac");
        await using var request = await Get(download);
        await request.Read(1000);
        using var next = new TempFolder();

        switch (what)
        {
            case "cancel": await _browser.Json(HttpMethod.Post, $"api/transfers/{download.Id}/cancel"); break;
            case "switch": await _service.SwitchFolderAsync(next.Path); break;
            case "shrink": File.WriteAllBytes(Path.Combine(_music.Path, "d.flac"), new byte[10]); break;
        }
        var rest = await request.ReadAll();

        Assert.True(rest.Length < Large - 1000);
        await WaitUntil(() => _service.Snapshot.ActiveTransfers == 0);
        Assert.Equal(expected, await State(download));
    }

    [Fact]
    public async Task Content_NotBeingReadForAMinute_IsDisconnected()
    {
        await Ready(("d.flac", Large));
        var download = await Content("d.flac");
        await using var request = await Get(download);
        // 客户端不读，电脑端写不下去
        await WaitUntil(() => _time.HasTimer(TimeSpan.FromSeconds(60)));
        await Task.Delay(500);

        _time.Advance(TimeSpan.FromSeconds(60));

        await WaitUntil(() => _service.Snapshot.ActiveTransfers == 0);
        Assert.True((await request.ReadAll()).Length < Large);
        Assert.Equal("failed", await State(download));
    }

    /// <summary>和浏览器下载一样，最后一次写入开始以后对方断开仍算发完（设计 v1.3.13）。</summary>
    [Theory]
    [InlineData(2, "failed")]
    [InlineData(3, "done")]
    [InlineData(4, "done")]
    public async Task Content_ClosingAroundTheLastWrite(int stopAt, string expected)
    {
        await Ready(("a.mp3", Small));
        var download = await Content("a.mp3");
        var writeTimeout = TimeSpan.FromSeconds(60);
        using var stopped = new ManualResetEventSlim();
        using var closed = new ManualResetEventSlim();
        var changes = 0;
        _time.Changing = (before, after) =>
        {
            var arm = after == writeTimeout;
            var disarm = after == Timeout.InfiniteTimeSpan && before == writeTimeout;
            if (!(arm || disarm) || Interlocked.Increment(ref changes) != stopAt) return;
            stopped.Set();
            closed.Wait(TimeSpan.FromSeconds(5));
            Thread.Sleep(200);
        };

        var request = await Get(download);
        await request.Read(stopAt < 4 ? 32 * 1024 : Small);
        await WaitUntil(() => stopped.IsSet);
        request.Disconnect();
        closed.Set();

        await WaitUntil(() => _service.Snapshot.ActiveTransfers == 0);
        Assert.Equal(expected, await State(download));
    }
}
