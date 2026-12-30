using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace MusicShare.Tests;

/// <summary>像网页一样访问：带 Cookie，非 GET 带 <c>X-WMP</c> 和 <c>Origin</c>。</summary>
internal sealed class Browser : IDisposable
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
        string? cookie = null, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (method != HttpMethod.Get && method != HttpMethod.Head)
        {
            if (header) request.Headers.Add("X-WMP", "1");
            if (origin is not null) request.Headers.Add("Origin", origin == "same" ? Origin : origin);
        }
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (content is not null) request.Content = content;
        var response = await _client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    public Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Login(string code) =>
        Send(HttpMethod.Post, "api/login", JsonSerializer.Serialize(new { code }));

    public async Task<JsonElement> State() =>
        JsonDocument.Parse((await Send(HttpMethod.Get, "api/state")).Body).RootElement.Clone();

    public async Task<(HttpStatusCode Status, string Body)> Send(HttpRequestMessage request)
    {
        request.Headers.Add("X-WMP", "1");
        request.Headers.Add("Origin", Origin);
        var response = await _client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>发 JSON，返回状态码和回应内容。</summary>
    public async Task<(HttpStatusCode Status, string Body)> Json(HttpMethod method, string path, object? body = null)
    {
        var reply = await Send(method, path, body is null ? null : JsonSerializer.Serialize(body));
        return (reply.Status, reply.Body);
    }

    /// <summary>像网页一样上传一个文件。</summary>
    public async Task<(HttpStatusCode Status, string Body)> Upload(string name, byte[] data, string? id = null)
    {
        var reply = await Send(HttpMethod.Put, $"api/uploads/{id ?? NewId()}?name={Uri.EscapeDataString(name)}",
            content: new ByteArrayContent(data));
        return (reply.Status, reply.Body);
    }

    /// <summary>会话 Cookie，手写请求时用。</summary>
    public string Cookie => Cookies.GetCookieHeader(Url);

    public static string NewId() => Guid.NewGuid().ToString("N");

    public void Dispose() => _client.Dispose();
}

/// <summary>手写的请求：声明的长度和实际发送的长度可以不一样。</summary>
internal sealed class RawRequest : IAsyncDisposable
{
    private readonly TcpClient _client = new();
    private SslStream _tls = null!;

    public static Task<RawRequest> Login(ShareService service, int declared, int sent) =>
        Send(service, "POST /api/login", declared, new byte[sent].Select(_ => (byte)' ').ToArray());

    public static async Task<RawRequest> Send(ShareService service, string line, long declared, byte[] sent,
        string? cookie = null)
    {
        var url = new Uri(service.Snapshot.Addresses[0].Url);
        var raw = new RawRequest();
        await raw._client.ConnectAsync(IPAddress.Loopback, url.Port);
        raw._tls = new SslStream(raw._client.GetStream(), false, (_, _, _, _) => true);
        await raw._tls.AuthenticateAsClientAsync("127.0.0.1");
        var head = $"{line} HTTP/1.1\r\nHost: {url.Authority}\r\nOrigin: https://{url.Authority}\r\n" +
                   $"X-WMP: 1\r\nContent-Type: application/json\r\nContent-Length: {declared}\r\n" +
                   (cookie is null ? "" : $"Cookie: {cookie}\r\n") + "\r\n";
        await raw._tls.WriteAsync(Encoding.ASCII.GetBytes(head));
        await raw.Write(sent);
        return raw;
    }

    public async Task Write(byte[] data)
    {
        await _tls.WriteAsync(data);
        await _tls.FlushAsync();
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
