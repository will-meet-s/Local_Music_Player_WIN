using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

namespace MusicShare.Net;

/// <summary>Kestrel https 服务：监听、来源过滤、安全响应头和固定清单的网页资源。</summary>
internal sealed class ShareServer : IAsyncDisposable
{
    private const int PortsToTry = 10;
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    private const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self' 'wasm-unsafe-eval'; worker-src 'self'; style-src 'self'; " +
        "connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    /// <summary>只认这张清单上的路径，不按请求路径读磁盘。</summary>
    private static readonly (string Path, string Resource, string ContentType)[] Assets =
    {
        ("/", "web/index.html", "text/html; charset=utf-8"),
        ("/app.css", "web/app.css", "text/css; charset=utf-8"),
        ("/main.js", "web/main.js", "text/javascript; charset=utf-8"),
        ("/api.js", "web/api.js", "text/javascript; charset=utf-8"),
        ("/core.js", "web/core.js", "text/javascript; charset=utf-8"),
        ("/messages.js", "web/messages.js", "text/javascript; charset=utf-8"),
        ("/upload.js", "web/upload.js", "text/javascript; charset=utf-8"),
        ("/songs.js", "web/songs.js", "text/javascript; charset=utf-8"),
        ("/folder.js", "web/folder.js", "text/javascript; charset=utf-8"),
        ("/save.js", "web/save.js", "text/javascript; charset=utf-8"),
        ("/db.js", "web/db.js", "text/javascript; charset=utf-8"),
        ("/downloads.js", "web/downloads.js", "text/javascript; charset=utf-8"),
        ("/wakelock.js", "web/wakelock.js", "text/javascript; charset=utf-8"),
        ("/hash-worker.js", "web/hash-worker.js", "text/javascript; charset=utf-8"),
        ("/sha256.umd.min.js", "web/sha256.umd.min.js", "text/javascript; charset=utf-8")
    };

    private readonly WebApplication _app;

    private ShareServer(WebApplication app, int port)
    {
        _app = app;
        Port = port;
    }

    public int Port { get; }

    /// <summary>
    /// 从 <paramref name="firstPort"/> 起依次试 10 个，都不行由系统分配。每次开启都从头试，地址才能保持不变。
    /// </summary>
    /// <returns>没有任何端口可用时为 null。</returns>
    public static async Task<ShareServer?> StartAsync(int firstPort, Func<WebApplication, int, Task> bind,
        X509Certificate2 certificate, ConnectionGate gate, ShareApi api, Action<string, Exception?> report)
    {
        foreach (var port in Enumerable.Range(firstPort, PortsToTry).Append(0))
        {
            // 启动失败的实例不能再用，每次重新建
            var app = Build(port, certificate, gate, api, report);
            try
            {
                await bind(app, port).ConfigureAwait(false);
                return new ShareServer(app, port != 0 ? port : BoundPort(app));
            }
            catch (Exception e) when (IsPortRefused(e))
            {
                await app.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                await app.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        return null;
    }

    /// <summary>被别的程序占用（10048）或被系统保留（10013）。</summary>
    private static bool IsPortRefused(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
        {
            if (error is AddressInUseException) return true;
            if (error is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied })
                return true;
        }
        return false;
    }

    private static int BoundPort(WebApplication app) =>
        new Uri(app.Urls.First().Replace("0.0.0.0", "127.0.0.1")).Port;

    private static WebApplication Build(int port, X509Certificate2 certificate, ConnectionGate gate,
        ShareApi api, Action<string, Exception?> report)
    {
        // 空的构建器：不读环境变量和配置文件，不往任何地方写日志（日志里可能带文件名）
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddRoutingCore();
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 64 * 1024;
            kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
            // 单个来源另有上限（ConnectionGate），一台设备占不满
            kestrel.Limits.MaxConcurrentConnections = 200;
            kestrel.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
            // 最低速率限制关掉，超时由各个接口自己控制（设计 4.9）
            kestrel.Limits.MinRequestBodyDataRate = null;
            kestrel.Limits.MinResponseDataRate = null;

            // 只监听 IPv4
            kestrel.Listen(IPAddress.Any, port, listen =>
            {
                // 只能用 HTTP/1.1：DownloadApi 靠「套接字可读但没有字节」判断对方断开。
                // HTTP/2 下客户端在下载途中会发数据，可能误判成断开（设计 v1.3.10）
                listen.Protocols = HttpProtocols.Http1;
                // 必须在 UseHttps 之前：没通过的来源连握手都做不了
                listen.Use(next => connection => gate.RunAsync(connection, next));
                listen.UseHttps(certificate);
            });
        });

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            // 同一条连接上一个请求可能放宽过时限（下载），每个请求从默认值开始
            context.Features.Get<ResponseStallLimit>()!.Value = ResponseStallLimit.Default;

            var headers = context.Response.Headers;
            headers["Content-Security-Policy"] = ContentSecurityPolicy;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";

            if (!gate.IsShownHost(context.Request.Host.Value ?? "", context.Connection.LocalPort))
            {
                await ShareApi.WriteErrorAsync(context, StatusCodes.Status403Forbidden, "bad_origin");
                return;
            }

            // 客户端自己造成的错误不写日志：登录接口是公开的，否则不用访问码就能一直往日志里写
            try
            {
                if (await api.AuthorizeAsync(context)) await next(context);
            }
            catch (Microsoft.AspNetCore.Http.BadHttpRequestException e)
            {
                // 状态码由 Kestrel 给出，如请求体超过上限是 413
                if (!context.Response.HasStarted)
                    await ShareApi.WriteErrorAsync(context, e.StatusCode, "bad_request");
            }
            catch (Exception e) when (e is ConnectionResetException or ConnectionAbortedException)
            {
                // 对方已经断开，没有可回的
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // 关闭功能时电脑自己断开的请求。没有被断开时的 IOException（如磁盘错误）照常记录
                if (e is IOException && await IsAbortedAsync(context)) return;

                // 别人能反复触发出错时，同一种异常一分钟只记一条
                if (gate.Limiter.Allow($"error:{e.GetType().FullName}")) report("请求处理出错", e);
                if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            }
        });
        api.Map(app);

        foreach (var (path, resource, contentType) in Assets)
        {
            var bytes = ReadResource(resource);
            app.MapGet(path, (RequestDelegate)(context =>
            {
                context.Response.ContentType = contentType;
                context.Response.Headers.CacheControl = "no-cache";
                context.Response.ContentLength = bytes.Length;
                return context.Response.Body.WriteAsync(bytes).AsTask();
            }));
        }

        return app;
    }

    /// <summary>
    /// 连接是不是已经断开。断开时 Kestrel 另开线程触发 RequestAborted，读写的异常可能先到，所以要等一下再判断。
    /// </summary>
    private static async Task<bool> IsAbortedAsync(HttpContext context)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), context.RequestAborted);
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    private static byte[] ReadResource(string name)
    {
        using var stream = typeof(ShareServer).Assembly.GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException($"缺少嵌入资源 {name}");
        var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>停止接受新连接，2 秒后还没结束的强制断开。</summary>
    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(StopTimeout);
        try
        {
            await _app.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
