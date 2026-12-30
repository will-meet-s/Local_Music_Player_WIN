using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MusicShare.Auth;

namespace MusicShare.Net;

/// <summary>网页能看到的当前文件夹。<paramref name="Generation"/> 每换一次文件夹就变。</summary>
internal sealed record FolderState(string Name, bool Available, string Generation);

/// <summary>HTTP 接口和它们的通用规则（MPC-750 设计 2.3、5.1）。一次开启用一个实例。</summary>
internal sealed class ShareApi
{
    private const string SessionCookie = "__Host-wmp";
    private static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly AccessCode _code;
    private readonly SessionStore _sessions = new();
    private readonly LoginLimiter _limiter;
    private readonly Func<FolderState> _folder;

    public ShareApi(AccessCode code, TimeProvider time, Func<FolderState> folder)
    {
        _code = code;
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

        if (request.Path.StartsWithSegments("/api") && !IsPublic(request) && !IsAuthenticated(context))
        {
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "not_authenticated");
            return false;
        }

        return true;
    }

    public void Map(WebApplication app)
    {
        app.MapGet("/api/state", (RequestDelegate)StateAsync);
        app.MapPost("/api/login", (RequestDelegate)LoginAsync);
    }

    public static Task WriteErrorAsync(HttpContext context, int status, string error) =>
        WriteJsonAsync(context, status, new { error });

    private static Task WriteJsonAsync(HttpContext context, int status, object value)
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
        var code = await ReadCodeAsync(context);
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

    /// <returns>请求体不是 <c>{"code":"…"}</c> 时为 null。超过大小上限的异常交给外层处理。</returns>
    private static async Task<string?> ReadCodeAsync(HttpContext context)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body,
                cancellationToken: context.RequestAborted);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                ? code.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
