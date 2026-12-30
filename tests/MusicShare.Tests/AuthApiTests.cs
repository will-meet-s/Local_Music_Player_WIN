using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace MusicShare.Tests;

public sealed class AuthApiTests : ServerFixture
{
    /// <summary>像网页一样访问：带 Cookie，非 GET 带 <c>X-WMP</c> 和 <c>Origin</c>。</summary>
    private sealed class Browser : IDisposable
    {
        private readonly SocketsHttpHandler _handler;
        private readonly HttpClient _client;

        public Browser(Uri url, string? source = null)
        {
            Url = url;
            _handler = new SocketsHttpHandler
            {
                UseCookies = true,
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, _, _, _) => true
                }
            };
            if (source is not null)
            {
                _handler.ConnectCallback = async (context, token) =>
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    socket.Bind(new IPEndPoint(IPAddress.Parse(source), 0));
                    await socket.ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, token);
                    return new NetworkStream(socket, ownsSocket: true);
                };
            }
            _client = new HttpClient(_handler) { BaseAddress = url, Timeout = TimeSpan.FromSeconds(10) };
        }

        public Uri Url { get; }

        public string Origin => Url.GetLeftPart(UriPartial.Authority);

        public CookieContainer Cookies => _handler.CookieContainer;

        public async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Send(
            HttpMethod method, string path, string? body = null, string? origin = "same", bool header = true,
            string? cookie = null)
        {
            var request = new HttpRequestMessage(method, path);
            if (method != HttpMethod.Get && method != HttpMethod.Head)
            {
                if (header) request.Headers.Add("X-WMP", "1");
                if (origin is not null) request.Headers.Add("Origin", origin == "same" ? Origin : origin);
            }
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            var response = await _client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(), response);
        }

        public Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Login(string code) =>
            Send(HttpMethod.Post, "api/login", JsonSerializer.Serialize(new { code }));

        public async Task<JsonElement> State() =>
            JsonDocument.Parse((await Send(HttpMethod.Get, "api/state")).Body).RootElement.Clone();

        public void Dispose() => _client.Dispose();
    }

    private static string CodeOf(ShareService service) => service.Snapshot.AccessCode!;

    private static string WrongCode(ShareService service) => CodeOf(service) == "000000" ? "000001" : "000000";

    private int LogCount
    {
        get { lock (_log) return _log.Count; }
    }

    [Fact]
    public async Task WithoutLogin_StateOnlySaysNotAuthenticated()
    {
        var service = await Started();
        using var browser = new Browser(Url(service));

        var (status, body, response) = await browser.Send(HttpMethod.Get, "api/state");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("{\"authenticated\":false}", body);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task RightCode_SetsTheSessionCookie_AndStateShowsTheFolder()
    {
        var service = await Started();
        using var browser = new Browser(Url(service));

        var (status, body, response) = await browser.Login(CodeOf(service));

        Assert.Equal(HttpStatusCode.NoContent, status);
        Assert.Equal("", body);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Matches("^__Host-wmp=[0-9A-F]{64};", cookie);
        foreach (var attribute in new[] { "max-age=2592000", "path=/", "secure", "httponly", "samesite=strict" })
            Assert.Contains("; " + attribute, cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);

        var state = await browser.State();
        Assert.True(state.GetProperty("authenticated").GetBoolean());
        Assert.True(state.GetProperty("folderAvailable").GetBoolean());
        Assert.Equal(Path.GetFileName(_music.Path), state.GetProperty("folderName").GetString());
        Assert.Matches("^[0-9a-f]{8}$", state.GetProperty("generation").GetString());
    }

    [Theory]
    [InlineData("{\"code\":\"12345\"}")]
    [InlineData("{\"code\":\"1234567\"}")]
    [InlineData("{\"code\":\"\"}")]
    [InlineData("{\"code\":123456}")]
    [InlineData("{\"code\":null}")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("")]
    public async Task BadFormat_Is400_AndNeverCountsAsAWrongCode(string body)
    {
        var service = await Started();
        using var browser = new Browser(Url(service));

        for (var i = 0; i < 6; i++)
        {
            var (status, response, _) = await browser.Send(HttpMethod.Post, "api/login", body);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Equal("{\"error\":\"bad_code_format\"}", response);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await browser.Login(CodeOf(service))).Status);
    }

    [Fact]
    public async Task WrongCodes_CountDown_ThenLock()
    {
        var service = await Started();
        using var browser = new Browser(Url(service));

        for (var remaining = 4; remaining >= 1; remaining--)
        {
            var (status, body, _) = await browser.Login(WrongCode(service));
            Assert.Equal(HttpStatusCode.Unauthorized, status);
            Assert.Equal($"{{\"error\":\"wrong_code\",\"remaining\":{remaining}}}", body);
        }
        var locked = await browser.Login(WrongCode(service));
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.Status);
        Assert.Equal("{\"error\":\"locked\",\"retryAfterSeconds\":300}", locked.Body);

        _time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromMilliseconds(500));
        // 不足 1 秒也报 1 秒，不能让网页显示「0 分钟后」
        Assert.Equal("{\"error\":\"locked\",\"retryAfterSeconds\":1}", (await browser.Login(CodeOf(service))).Body);

        _time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Login(CodeOf(service))).Status);
    }

    /// <summary>TC-750-043、044：限制按来源地址计，已登录的不受影响。</summary>
    [Fact]
    public async Task GlobalLimit_RefusesNewDevices_ButNotLoggedInOnes()
    {
        var service = await Started();
        using var loggedIn = new Browser(Url(service));
        await loggedIn.Login(CodeOf(service));

        for (var device = 2; device < 8; device++)
        {
            using var guesser = new Browser(Url(service), $"127.0.0.{device}");
            for (var i = 0; i < 5; i++) await guesser.Login(WrongCode(service));
        }

        using var newcomer = new Browser(Url(service), "127.0.0.8");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await newcomer.Login(CodeOf(service))).Status);
        Assert.True((await loggedIn.State()).GetProperty("authenticated").GetBoolean());
    }

    public static IEnumerable<object[]> ProtectedRequests()
    {
        const string id = "0123456789abcdef0123456789abcdef";
        foreach (var (method, path) in new[]
                 {
                     ("GET", "api/songs"), ("POST", "api/songs/hashes"), ("GET", $"api/songs/{id}/content?d={id}"),
                     ("POST", "api/downloads"), ("GET", $"api/downloads/{id}/a.mp3"), ("HEAD", $"api/downloads/{id}/a.mp3"),
                     ("POST", "api/transfers/status"), ("POST", "api/uploads/check"), ("PUT", $"api/uploads/{id}?name=a.mp3"),
                     ("GET", $"api/transfers/{id}"), ("POST", $"api/transfers/{id}/cancel"),
                     ("POST", "api/state"), ("GET", "api/login"), ("GET", "API/SONGS"), ("GET", "api")
                 })
            yield return new object[] { method, path };
    }

    /// <summary>TC-750-039。</summary>
    [Theory]
    [MemberData(nameof(ProtectedRequests))]
    public async Task EverythingButTheTwoPublicApis_NeedsASession(string method, string path)
    {
        var service = await Started();
        using var browser = new Browser(Url(service));

        foreach (var cookie in new[] { null, "__Host-wmp=" + new string('A', 64), "__Host-wmp=../x", "wmp=1" })
        {
            var (status, body, _) = await browser.Send(new HttpMethod(method), path, cookie: cookie);

            Assert.Equal(HttpStatusCode.Unauthorized, status);
            if (method != "HEAD") Assert.Equal("{\"error\":\"not_authenticated\"}", body);
        }
    }

    [Fact]
    public async Task WithASession_UnknownApisAreNotFound()
    {
        var service = await Started();
        using var browser = new Browser(Url(service));
        await browser.Login(CodeOf(service));

        Assert.Equal(HttpStatusCode.NotFound, (await browser.Send(HttpMethod.Get, "api/nothing")).Status);
    }

    /// <summary>TC-750-140 ①②③。</summary>
    [Theory]
    [InlineData("https://evil.example", true)]
    [InlineData("null", true)]
    [InlineData("http-same", true)]
    [InlineData(null, true)]
    [InlineData("same", false)]
    public async Task CrossSiteLogin_IsRefused_AndDoesNotCountAsAGuess(string? origin, bool header)
    {
        var service = await Started();
        using var browser = new Browser(Url(service));
        if (origin == "http-same") origin = browser.Origin.Replace("https:", "http:");

        for (var i = 0; i < 6; i++)
        {
            var (status, body, response) = await browser.Send(HttpMethod.Post, "api/login",
                $"{{\"code\":\"{CodeOf(service)}\"}}", origin, header);
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Equal("{\"error\":\"bad_origin\"}", body);
            Assert.False(response.Headers.Contains("Set-Cookie"));
        }

        Assert.Equal(HttpStatusCode.NoContent, (await browser.Login(CodeOf(service))).Status);
    }

    /// <summary>TC-750-041。</summary>
    [Fact]
    public async Task Reopening_ChangesTheCode_AndDropsOldSessions()
    {
        var service = await Started();
        using var browser = new Browser(Url(service));
        var first = CodeOf(service);
        await browser.Login(first);

        await service.StopAsync();
        Assert.Null(service.Snapshot.AccessCode);
        await service.StartAsync(_music.Path);
        while (CodeOf(service) == first)
        {
            await service.StopAsync();
            await service.StartAsync(_music.Path);
        }

        using var again = new Browser(Url(service));
        var old = browser.Cookies.GetCookieHeader(browser.Url);
        Assert.Equal("{\"authenticated\":false}", (await again.Send(HttpMethod.Get, "api/state", cookie: old)).Body);
        Assert.Equal(HttpStatusCode.Unauthorized, (await again.Login(first)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await again.Login(CodeOf(service))).Status);
    }

    [Fact]
    public async Task SwitchingFolder_KeepsCodeAndSession_ButChangesGeneration()
    {
        using var other = new TempFolder();
        var service = await Started();
        using var browser = new Browser(Url(service));
        var code = CodeOf(service);
        await browser.Login(code);
        var before = await browser.State();

        await service.SwitchFolderAsync(other.Path);
        var after = await browser.State();

        Assert.Equal(code, CodeOf(service));
        Assert.True(after.GetProperty("authenticated").GetBoolean());
        Assert.Equal(Path.GetFileName(other.Path), after.GetProperty("folderName").GetString());
        Assert.NotEqual(before.GetProperty("generation").GetString(), after.GetProperty("generation").GetString());
    }

    [Fact]
    public async Task Log_HasNeitherTheCodeNorTheSessionToken()
    {
        var service = await Started();
        using var browser = new Browser(Url(service));
        await browser.Login(WrongCode(service));
        await browser.Login(CodeOf(service));
        var token = browser.Cookies.GetCookies(browser.Url)["__Host-wmp"]!.Value;

        lock (_log)
        {
            Assert.DoesNotContain(_log, m => m.Contains(CodeOf(service)) || m.Contains(token));
        }
    }

    /// <summary>公开接口上客户端自己造成的错误不能写日志，否则不用访问码就能一直往里写。</summary>
    [Fact]
    public async Task OversizedLoginBody_Is413_AndIsNotLogged()
    {
        var service = await Started();
        var before = LogCount;

        for (var i = 0; i < 3; i++)
        {
            var (head, body) = await RawLogin(service, 64 * 1024 + 1, sent: 16);
            Assert.StartsWith("HTTP/1.1 413", head);
            Assert.EndsWith("{\"error\":\"bad_request\"}", body);
        }

        Assert.Equal(before, LogCount);
    }

    [Fact]
    public async Task HalfSentLoginBody_ThenDisconnect_IsNotLogged()
    {
        var service = await Started();
        var before = LogCount;

        for (var i = 0; i < 3; i++) await RawLogin(service, 100, sent: 16, disconnect: true);
        // 让服务端处理完断开
        await service.StopAsync();

        lock (_log) Assert.Equal(new[] { "关闭" }, _log.Skip(before));
    }

    /// <summary>
    /// 请求体发一半就不动：15 秒后结束并关掉连接。否则一台设备不用访问码就能占满全部连接。
    /// </summary>
    [Fact]
    public async Task StalledLoginBody_TimesOutAfter15Seconds_AndTheConnectionIsClosed()
    {
        var service = await Started();
        var before = LogCount;
        await using var stalled = await RawRequest.Send(service, 100, sent: 16);
        await WaitUntil(() => _time.HasTimer(TimeSpan.FromSeconds(15)));

        _time.Advance(TimeSpan.FromSeconds(15) - TimeSpan.FromMilliseconds(1));
        var response = stalled.ReadToClose();
        Assert.NotSame(response, await Task.WhenAny(response, Task.Delay(300)));

        _time.Advance(TimeSpan.FromMilliseconds(1));
        var (head, body) = await response;

        Assert.StartsWith("HTTP/1.1 408", head);
        Assert.EndsWith("{\"error\":\"bad_request\"}", body);
        Assert.Equal(before, LogCount);
    }

    /// <summary>关闭功能时被电脑自己断开的请求不是出错。</summary>
    [Fact]
    public async Task RequestsCutOffByTurningOff_AreNotLogged()
    {
        var service = await Started();
        var before = LogCount;
        await using var stalled = await RawRequest.Send(service, 100, sent: 16);
        await WaitUntil(() => _time.HasTimer(TimeSpan.FromSeconds(15)));

        await service.StopAsync();

        lock (_log) Assert.Equal(new[] { "关闭" }, _log.Skip(before));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    private static async Task<(string Head, string Body)> RawLogin(ShareService service, int declared, int sent,
        bool disconnect = false)
    {
        await using var request = await RawRequest.Send(service, declared, sent);
        if (!disconnect) return await request.ReadToClose();

        await Task.Delay(200);   // 等服务端开始读请求体
        request.Reset();
        return ("", "");
    }

    /// <summary>手写的登录请求：声明的长度和实际发送的长度可以不一样。</summary>
    private sealed class RawRequest : IAsyncDisposable
    {
        private readonly TcpClient _client = new();
        private SslStream _tls = null!;

        public static async Task<RawRequest> Send(ShareService service, int declared, int sent)
        {
            var url = Url(service);
            var raw = new RawRequest();
            await raw._client.ConnectAsync(IPAddress.Loopback, url.Port);
            raw._tls = new SslStream(raw._client.GetStream(), false, (_, _, _, _) => true);
            await raw._tls.AuthenticateAsClientAsync("127.0.0.1");
            var text = $"POST /api/login HTTP/1.1\r\nHost: {url.Authority}\r\nOrigin: https://{url.Authority}\r\n" +
                       $"X-WMP: 1\r\nContent-Type: application/json\r\nContent-Length: {declared}\r\n\r\n" +
                       new string(' ', sent);
            await raw._tls.WriteAsync(Encoding.ASCII.GetBytes(text));
            await raw._tls.FlushAsync();
            return raw;
        }

        /// <summary>读到服务端关掉连接为止，10 秒内没关就失败。</summary>
        public async Task<(string Head, string Body)> ReadToClose()
        {
            var received = new MemoryStream();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await _tls.CopyToAsync(received, timeout.Token); }
            catch (IOException) { /* 回完就复位也可以 */ }
            var text = Encoding.UTF8.GetString(received.ToArray());
            var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (split < 0) return (text, "");
            var body = text[(split + 4)..];
            var start = body.IndexOf('{');
            var end = body.LastIndexOf('}');
            return (text[..split], start < 0 || end < start ? body : body[start..(end + 1)]);
        }

        public void Reset()
        {
            _client.Client.LingerState = new LingerOption(true, 0);
            _client.Close();
        }

        public async ValueTask DisposeAsync()
        {
            await _tls.DisposeAsync();
            _client.Dispose();
        }
    }
}
