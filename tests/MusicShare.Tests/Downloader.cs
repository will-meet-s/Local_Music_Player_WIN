using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace MusicShare.Tests;

/// <summary>像手机上的下载程序一样发请求：可以只读一部分就断开。</summary>
internal sealed class Downloader : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly SslStream _tls;

    private Downloader(TcpClient client, SslStream tls)
    {
        _client = client;
        _tls = tls;
    }

    public int Status { get; private set; }

    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public long Length => long.Parse(Headers["Content-Length"]);

    /// <summary>已经读到的内容字节数。</summary>
    public long Received { get; private set; }

    /// <summary>发出请求并读完响应头。</summary>
    public static async Task<Downloader> Send(ShareService service, string path, string? cookie,
        string? range = null, string? ifRange = null, string method = "GET")
    {
        var url = new Uri(service.Snapshot.Addresses[0].Url);
        // 接收缓冲限小：回环上默认会涨到几十兆，电脑端把整首写进缓冲时这边还没读多少
        var client = new TcpClient(AddressFamily.InterNetwork) { ReceiveBufferSize = 256 * 1024 };
        await client.ConnectAsync(IPAddress.Loopback, url.Port);
        var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync("127.0.0.1");
        var request = $"{method} {path} HTTP/1.1\r\nHost: {url.Authority}\r\nConnection: close\r\n" +
                      (cookie is null ? "" : $"Cookie: {cookie}\r\n") +
                      (range is null ? "" : $"Range: {range}\r\n") +
                      (ifRange is null ? "" : $"If-Range: {ifRange}\r\n") + "\r\n";
        await tls.WriteAsync(Encoding.ASCII.GetBytes(request));
        await tls.FlushAsync();

        var downloader = new Downloader(client, tls);
        var head = new StringBuilder();
        var one = new byte[1];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await tls.ReadAsync(one, timeout.Token) == 0) break;
            head.Append((char)one[0]);
        }
        var lines = head.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        downloader.Status = int.Parse(lines[0].Split(' ')[1]);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            downloader.Headers[line[..colon]] = line[(colon + 1)..].Trim();
        }
        return downloader;
    }

    /// <summary>读这么多内容；对方提前断开时读到哪算哪。</summary>
    public async Task<byte[]> Read(long count)
    {
        var received = new MemoryStream();
        var buffer = new byte[64 * 1024];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            while (received.Length < count)
            {
                var read = await _tls.ReadAsync(
                    buffer.AsMemory(0, (int)Math.Min(buffer.Length, count - received.Length)), timeout.Token);
                if (read == 0) break;
                received.Write(buffer, 0, read);
            }
        }
        catch (IOException)
        {
            // 电脑端复位了连接
        }
        Received += received.Length;
        return received.ToArray();
    }

    /// <summary>读完剩下的内容。错误回应没有长度，读到对方关连接为止（带分块标记）。</summary>
    public Task<byte[]> ReadAll() => Read(Headers.ContainsKey("Content-Length") ? Length - Received : 1 << 20);

    public void Disconnect() => _client.Close();

    public ValueTask DisposeAsync()
    {
        _client.Close();
        return ValueTask.CompletedTask;
    }
}
