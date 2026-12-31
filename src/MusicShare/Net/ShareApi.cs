using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MusicShare.Auth;
using MusicShare.Files;

namespace MusicShare.Net;

/// <summary>当前文件夹。<paramref name="Generation"/> 每换一次文件夹就变。</summary>
/// <param name="Path">完整路径，只在电脑端用。</param>
/// <param name="Replaced">换了别的文件夹时触发。</param>
/// <param name="Songs">这个文件夹的歌曲编号。</param>
/// <param name="Previous">换过来之前那个文件夹的歌曲编号，只用来说清楚旧编号为什么不能用。</param>
internal sealed record FolderState(string Name, bool Available, string Generation, string Path,
    CancellationToken Replaced, SongTable Songs, SongTable? Previous = null);

/// <summary>HTTP 接口和它们的通用规则（MPC-750 设计 2.3、5.1）。一次开启用一个实例。</summary>
internal sealed class ShareApi
{
    /// <summary>通过检查的请求在 <c>HttpContext.Items</c> 里带着会话标识。</summary>
    public const string SessionKey = "wmp-session";

    private const string SessionCookie = "__Host-wmp";
    private static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(30);

    /// <summary>读 JSON 请求体最多等这么久（设计 v1.3.5）。上传文件的请求体不走这里。</summary>
    private static readonly TimeSpan JsonReadTimeout = TimeSpan.FromSeconds(15);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly TimeProvider _time;
    private readonly AccessCode _code;
    private readonly SessionStore _sessions = new();
    private readonly LoginLimiter _limiter;
    private readonly Func<FolderState> _folder;
    private readonly UploadApi _uploads;
    private readonly SongApi _songs;
    private readonly DownloadApi _downloads;

    public ShareApi(AccessCode code, TimeProvider time, Func<FolderState> folder, UploadApi uploads, SongApi songs,
        DownloadApi downloads)
    {
        _uploads = uploads;
        _songs = songs;
        _downloads = downloads;
        _code = code;
        _time = time;
        _limiter = new LoginLimiter(time);
        _folder = folder;
    }

    /// <summary>
    /// 在路由之前检查。默认拒绝：<c>/api</c> 下只有两个公开接口，其余一律要会话，
    /// 以后新加的接口不用记得另外保护。
    /// </summary>
    /// <returns>请求被拒绝、响应已经写好时为 false。</returns>
    public async Task<bool> AuthorizeAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.Path.StartsWithSegments("/api")) context.Response.Headers.CacheControl = "no-store";

        // 会改变状态的请求必须是本页发出的。HEAD 是浏览器下载程序发的，和 GET 一样放行
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) &&
            (request.Headers["X-WMP"] != "1" || request.Headers.Origin != $"https://{request.Host.Value}"))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "bad_origin");
            return false;
        }

        if (request.Path.StartsWithSegments("/api") && !IsPublic(request))
        {
            var session = _sessions.IdOf(request.Cookies[SessionCookie]);
            if (session is null)
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "not_authenticated");
                return false;
            }
            context.Items[SessionKey] = session;
        }

        return true;
    }

    public void Map(WebApplication app)
    {
        app.MapGet("/api/state", (RequestDelegate)StateAsync);
        app.MapPost("/api/login", (RequestDelegate)LoginAsync);
        _uploads.Map(app);
        _songs.Map(app);
        _downloads.Map(app);
    }

    public static Task WriteErrorAsync(HttpContext context, int status, string error) =>
        WriteJsonAsync(context, status, new { error });

    public static Task WriteJsonAsync(HttpContext context, int status, object value)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(JsonSerializer.Serialize(value, Json));
    }

    private static bool IsPublic(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method) && request.Path == "/api/state") ||
        (HttpMethods.IsPost(request.Method) && request.Path == "/api/login");

    private bool IsAuthenticated(HttpContext context) =>
        _sessions.IsValid(context.Request.Cookies[SessionCookie]);

    private Task StateAsync(HttpContext context)
    {
        if (!IsAuthenticated(context)) return WriteJsonAsync(context, StatusCodes.Status200OK, new { authenticated = false });

        var folder = _folder();
        return WriteJsonAsync(context, StatusCodes.Status200OK, new
        {
            authenticated = true,
            folderAvailable = folder.Available,
            folderName = folder.Name,
            generation = folder.Generation
        });
    }

    private async Task LoginAsync(HttpContext context)
    {
        var code = await ReadJsonAsync(context, _time, root =>
            root.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null);
        // 格式不对不算输错一次（设计 5.1）
        if (!AccessCode.IsWellFormed(code))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "bad_code_format");
            return;
        }

        var address = context.Connection.RemoteIpAddress ?? IPAddress.None;
        var outcome = _limiter.Attempt(address, () => _code.Matches(code!));
        switch (outcome.Result)
        {
            case LoginResult.Accepted:
                context.Response.Cookies.Append(SessionCookie, _sessions.Create(), new CookieOptions
                {
                    Secure = true,
                    HttpOnly = true,
                    SameSite = SameSiteMode.Strict,
                    Path = "/",
                    MaxAge = CookieLifetime
                });
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                break;
            case LoginResult.Wrong:
                await WriteJsonAsync(context, StatusCodes.Status401Unauthorized,
                    new { error = "wrong_code", remaining = outcome.Remaining });
                break;
            default:
                await WriteJsonAsync(context, StatusCodes.Status429TooManyRequests,
                    new { error = "locked", retryAfterSeconds = (int)Math.Ceiling(outcome.RetryAfter.TotalSeconds) });
                break;
        }
    }

    /// <summary>
    /// 读 JSON 请求体并取出要用的值。所有读 JSON 的接口都用它：没有时限的话，只发一半的请求一直占着连接，
    /// 一台设备不用访问码就能占满全部连接，别人打不开网页。
    /// <para>取值也在这里做：JSON 语法没问题、但字符串或属性名里有不完整的 Unicode 字符时，
    /// 到取值时才抛异常，各接口自己取的话会变成 500。</para>
    /// </summary>
    /// <param name="read">只从对象里取值，取不出要的东西返回 null。</param>
    /// <returns>请求体不是 JSON 对象、<paramref name="read"/> 返回 null 或含不完整的 Unicode 字符时为 null。</returns>
    /// <exception cref="Microsoft.AspNetCore.Http.BadHttpRequestException">超时（408）或超过大小上限（413）。</exception>
    public static async Task<T?> ReadJsonAsync<T>(HttpContext context, TimeProvider time,
        Func<JsonElement, T?> read) where T : class
    {
        using var timeout = new CancellationTokenSource(JsonReadTimeout, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, context.RequestAborted);
        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: either.Token);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            try
            {
                return read(document.RootElement);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
        catch (JsonException)
        {
            return null;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // 请求体没读完，这条连接不能再用
            context.Response.Headers.Connection = "close";
            throw new Microsoft.AspNetCore.Http.BadHttpRequestException("读请求体超时",
                StatusCodes.Status408RequestTimeout);
        }
    }
}
