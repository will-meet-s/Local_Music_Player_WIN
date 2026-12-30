using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Connections;

namespace MusicShare.Tests;

/// <summary>真实启动 Kestrel，从回环地址访问。</summary>
public abstract class ServerFixture : IAsyncLifetime
{
    internal readonly TempFolder _music = new();
    internal readonly TempFolder _data = new();
    internal readonly ManualTimeProvider _time = new();
    internal readonly FakeAddresses _addresses = new(FakeAddresses.Loopback());
    internal readonly List<string> _log = new();
    private readonly List<IAsyncDisposable> _services = new();
    internal readonly int _firstPort = Ports.Free();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var service in _services) await service.DisposeAsync();
        _music.Dispose();
        _data.Dispose();
    }

    internal ShareService Create(Action<ShareEnvironment>? adjust = null)
    {
        var environment = new ShareEnvironment
        {
            Time = _time,
            DataDirectory = _data.Path,
            Addresses = _addresses,
            Protector = new FlipProtector(),
            FirstPort = _firstPort
        };
        adjust?.Invoke(environment);
        var service = new ShareService(environment);
        service.Diagnostic = (message, error) =>
        {
            lock (_log) _log.Add(error is null ? message : $"{message}: {error.GetType().Name}");
        };
        _services.Add(service);
        return service;
    }

    internal async Task<ShareService> Started()
    {
        var service = Create();
        Assert.Equal(ShareStartError.None, await service.StartAsync(_music.Path));
        return service;
    }

    internal static Uri Url(ShareService service) => new(Assert.Single(service.Snapshot.Addresses).Url);

    internal static Task WaitUntil(Func<bool> condition) => WaitUntil(() => Task.FromResult(condition()));

    /// <summary>条件里要发请求时用这个，不能在测试线程上阻塞等结果。</summary>
    internal static async Task WaitUntil(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 500; i++)
        {
            if (await condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail("5 秒内条件没有成立");
    }
}

public sealed class ServerTests : ServerFixture
{
    private sealed record Page(HttpResponseMessage Response, string Body, string Thumbprint);

    private static async Task<Page> Get(Uri url, string? source = null, string? host = null)
    {
        var thumbprint = "";
        using var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    thumbprint = certificate!.GetCertHashString();
                    return true;
                }
            }
        };
        if (source is not null)
        {
            handler.ConnectCallback = async (context, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                socket.Bind(new IPEndPoint(IPAddress.Parse(source), 0));
                await socket.ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, token);
                return new NetworkStream(socket, ownsSocket: true);
            };
        }
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (host is not null) request.Headers.Host = host;
        var response = await client.SendAsync(request);
        return new Page(response, await response.Content.ReadAsStringAsync(), thumbprint);
    }

    [Fact]
    public async Task ShownAddress_ServesThePageAndStyle_WithSecurityHeaders()
    {
        var service = await Started();
        var url = Url(service);
        Assert.Equal($"https://127.0.0.1:{_firstPort}/", url.ToString());
        Assert.Equal("回环", service.Snapshot.Addresses[0].NetworkName);

        var page = await Get(url);
        var style = await Get(new Uri(url, "app.css"));

        Assert.Equal(HttpStatusCode.OK, page.Response.StatusCode);
        Assert.Equal("text/html", page.Response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("网页传歌", page.Body);
        Assert.Equal(HttpStatusCode.OK, style.Response.StatusCode);
        Assert.Equal("text/css", style.Response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("default-src 'none'; script-src 'self' 'wasm-unsafe-eval'; worker-src 'self'; style-src 'self'; " +
                     "connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
            page.Response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", page.Response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", page.Response.Headers.GetValues("Referrer-Policy").Single());
        Assert.False(page.Response.Headers.Contains("Server"));
        Assert.False(page.Response.Headers.Contains("Strict-Transport-Security"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("index.html")]
    [InlineData("..%2f..%2fcert.bin")]
    [InlineData("web/index.html")]
    [InlineData("package.json")]
    public async Task AnythingOutsideTheFixedList_IsNotFound_AndSendsNoHsts(string path)
    {
        var service = await Started();

        var page = await Get(new Uri(Url(service), path));

        Assert.Equal(HttpStatusCode.NotFound, page.Response.StatusCode);
        Assert.False(page.Response.Headers.Contains("Strict-Transport-Security"));
    }

    [Theory]
    [InlineData("evil.example")]
    [InlineData("127.0.0.1:1")]
    [InlineData("localhost:{port}")]
    public async Task OtherHostNames_AreRefused(string host)
    {
        var service = await Started();

        var page = await Get(Url(service), host: host.Replace("{port}", _firstPort.ToString()));

        Assert.Equal(HttpStatusCode.Forbidden, page.Response.StatusCode);
        Assert.Equal("{\"error\":\"bad_origin\"}", page.Body);
    }

    [Theory]
    [InlineData("main.js")]
    [InlineData("api.js")]
    [InlineData("core.js")]
    [InlineData("messages.js")]
    [InlineData("upload.js")]
    [InlineData("songs.js")]
    [InlineData("folder.js")]
    [InlineData("save.js")]
    [InlineData("db.js")]
    [InlineData("downloads.js")]
    [InlineData("wakelock.js")]
    [InlineData("hash-worker.js")]
    [InlineData("sha256.umd.min.js")]
    public async Task Scripts_AreServedAsJavaScript(string name)
    {
        var service = await Started();

        var page = await Get(new Uri(Url(service), name));

        Assert.Equal(HttpStatusCode.OK, page.Response.StatusCode);
        Assert.Equal("text/javascript", page.Response.Content.Headers.ContentType!.MediaType);
        // 升级后浏览器不能混用新旧脚本
        Assert.Equal("no-cache", page.Response.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task PlainHttp_GetsNothing()
    {
        await Started();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _firstPort);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{_firstPort}\r\n\r\n"));

        Assert.DoesNotContain("网页传歌", await ReadToEnd(stream));
    }

    private static async Task<string> ReadToEnd(Stream stream)
    {
        var received = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await stream.CopyToAsync(received, timeout.Token); }
        catch (IOException) { /* 对端直接复位也算断开 */ }
        return Encoding.UTF8.GetString(received.ToArray());
    }

    /// <summary>TC-750-123。</summary>
    [Fact]
    public async Task SourceOutsideTheSubnet_IsDroppedBeforeTheHandshake()
    {
        _addresses.SetQuietly(FakeAddresses.Loopback(prefix: 29));
        var service = await Started();

        Assert.Equal(HttpStatusCode.OK, (await Get(Url(service), source: "127.0.0.2")).Response.StatusCode);

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.9"), 0));
        await socket.ConnectAsync(IPAddress.Loopback, _firstPort);
        // 回调只能在一处设置，设两处时客户端还没握手就抛异常，测试会白白通过
        await using var tls = new SslStream(new NetworkStream(socket));
        var certificateSeen = false;
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "127.0.0.1",
            RemoteCertificateValidationCallback = (_, _, _, _) => certificateSeen = true
        }));
        Assert.True(failure is IOException or AuthenticationException, failure.ToString());
        Assert.False(certificateSeen);
        await WaitUntil(() => { lock (_log) return _log.Contains("拒绝来源 127.0.0.9"); });
    }

    // TC-750-028
    [Fact]
    public async Task Ipv6_IsNotListened()
    {
        await Started();
        using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);

        await Assert.ThrowsAsync<SocketException>(() => socket.ConnectAsync(IPAddress.IPv6Loopback, _firstPort));
    }

    // TC-750-006
    [Fact]
    public async Task Listening_OnlyWhileOn()
    {
        var service = Create();
        Assert.False(Ports.IsListening(_firstPort));

        await service.StartAsync(_music.Path);
        Assert.True(Ports.IsListening(_firstPort));

        await service.StopAsync();
        Assert.False(Ports.IsListening(_firstPort));
        Assert.Empty(service.Snapshot.Addresses);
        Assert.Equal(0, _addresses.Subscribers);
    }

    [Fact]
    public async Task Stop_WithAnOpenConnection_FinishesWithinThreeSeconds()
    {
        var service = await Started();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _firstPort);
        await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync("127.0.0.1");
        // 请求头只发一半，连接停在「处理中」
        await tls.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n"));
        await tls.FlushAsync();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await service.StopAsync();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
        Assert.False(Ports.IsListening(_firstPort));
    }

    /// <summary>TC-750-022：被占用就换下一个，释放后回到原来的端口。</summary>
    [Fact]
    public async Task BusyPort_MovesToAnother_AndReturnsOnceItIsFree()
    {
        var service = Create();
        var blocker = new TcpListener(IPAddress.Any, _firstPort);
        blocker.Start();

        Assert.Equal(ShareStartError.None, await service.StartAsync(_music.Path));
        var moved = Url(service);
        Assert.NotEqual(_firstPort, moved.Port);
        Assert.Equal(HttpStatusCode.OK, (await Get(moved)).Response.StatusCode);

        await service.StopAsync();
        blocker.Stop();
        await service.StartAsync(_music.Path);

        Assert.Equal(_firstPort, Url(service).Port);
    }

    [Theory]
    [InlineData("in_use")]
    [InlineData("reserved")]
    public async Task TenBusyPorts_FallBackToASystemAssignedOne(string reason)
    {
        var tried = new List<int>();
        var service = Create(e => e.Bind = (app, port) =>
        {
            tried.Add(port);
            if (port != 0) throw Refusal(reason);
            return app.StartAsync();
        });

        Assert.Equal(ShareStartError.None, await service.StartAsync(_music.Path));

        Assert.Equal(Enumerable.Range(_firstPort, 10).Append(0), tried);
        Assert.Equal(HttpStatusCode.OK, (await Get(Url(service))).Response.StatusCode);
    }

    private static Exception Refusal(string reason) => reason == "reserved"
        ? new SocketException((int)SocketError.AccessDenied)
        : new IOException("bind", new AddressInUseException("in use"));

    /// <summary>TC-750-023。</summary>
    [Fact]
    public async Task NoPortAtAll_FailsWithPortUnavailable_AndStaysOff()
    {
        var service = Create(e => e.Bind = (_, _) => throw Refusal("in_use"));

        Assert.Equal(ShareStartError.PortUnavailable, await service.StartAsync(_music.Path));
        Assert.Equal(ShareState.Off, service.Snapshot.State);
        Assert.Equal(0, _addresses.Subscribers);
    }

    [Fact]
    public async Task OtherBindFailure_IsUnknown_NotAPortRetry()
    {
        var attempts = 0;
        var service = Create(e => e.Bind = (_, _) => { attempts++; throw new InvalidOperationException(); });

        Assert.Equal(ShareStartError.Unknown, await service.StartAsync(_music.Path));
        Assert.Equal(1, attempts);
        Assert.Equal(ShareState.Off, service.Snapshot.State);
    }

    [Fact]
    public async Task UnusableDataFolder_FailsWithCertificateFailed()
    {
        var file = Path.Combine(_data.Path, "not-a-folder");
        File.WriteAllText(file, "x");
        var service = Create(e => e.DataDirectory = file);

        Assert.Equal(ShareStartError.CertificateFailed, await service.StartAsync(_music.Path));
        Assert.Equal(ShareState.Off, service.Snapshot.State);
    }

    /// <summary>TC-750-021、032。</summary>
    [Fact]
    public async Task Restart_KeepsAddressAndCertificate()
    {
        var first = await Started();
        var url = Url(first);
        var thumbprint = (await Get(url)).Thumbprint;
        await first.DisposeAsync();

        var second = await Started();

        Assert.Equal(url, Url(second));
        Assert.Equal(thumbprint, (await Get(url)).Thumbprint);
    }

    /// <summary>TC-750-125。</summary>
    [Fact]
    public async Task AddressChange_IsAppliedAfterTheSettleDelay_AndDropsOldConnections()
    {
        var service = await Started();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _firstPort);
        await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync("127.0.0.1");

        _addresses.Set(FakeAddresses.Loopback("127.0.0.5"));
        _addresses.Set(FakeAddresses.Loopback("127.0.0.5"));
        _time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Contains("127.0.0.1", Url(service).Host);

        _time.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal("127.0.0.5", Url(service).Host);
        Assert.Equal(ShareState.On, service.Snapshot.State);
        Assert.Equal("", await ReadToEnd(tls));
        Assert.Equal(HttpStatusCode.OK, (await Get(Url(service))).Response.StatusCode);
    }

    [Fact]
    public async Task MissedNotification_IsCaughtByThePeriodicCheck()
    {
        var service = await Started();

        _addresses.SetQuietly(FakeAddresses.Loopback("127.0.0.7"));
        _time.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal("127.0.0.7", Url(service).Host);
    }

    /// <summary>TC-750-025、124。</summary>
    [Fact]
    public async Task NoLan_StaysOn_AndShowsTheAddressOnceThereIsOne()
    {
        _addresses.SetQuietly();
        var service = await Started();
        Assert.Equal(ShareState.On, service.Snapshot.State);
        Assert.Empty(service.Snapshot.Addresses);

        _addresses.Set(FakeAddresses.Loopback());
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(HttpStatusCode.OK, (await Get(Url(service))).Response.StatusCode);
    }

    [Fact]
    public async Task Log_HasThePortButNoFolderPath()
    {
        await Started();

        lock (_log)
        {
            Assert.Contains($"端口 {_firstPort}", _log);
            Assert.DoesNotContain(_log, m => m.Contains(_music.Path));
        }
    }
}
