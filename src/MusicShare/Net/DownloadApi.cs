using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MusicShare.Files;

namespace MusicShare.Net;

/// <summary>下载的接口和状态查询（MPC-750 设计 2.3、4.12）。会话在进来之前已经检查过。</summary>
internal sealed partial class DownloadApi
{
    private const int ReadSize = 256 * 1024;

    // 每写这么多记一次「发出了新内容」。大了的话网速慢的手机会被当成中断
    private const int WriteSize = 32 * 1024;
    private const int SendBufferSize = 256 * 1024;

    private const int HeldBytes = 64 * 1024;
    private const int MaxStatusIds = 100;

    // 浏览器可能把下载暂停一会儿（设计 4.9）
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time;
    private readonly Func<FolderState> _folder;
    private readonly DownloadRegistry _downloads;
    private readonly TransferRegistry _transfers;
    private readonly HashCache _hashes;
    private readonly Action _checkFolder;
    private readonly CancellationToken _closing;

    /// <param name="closing">关闭功能时触发，停下后台的哈希计算。</param>
    public DownloadApi(TimeProvider time, Func<FolderState> folder, DownloadRegistry downloads,
        TransferRegistry transfers, HashCache hashes, Action checkFolder, CancellationToken closing)
    {
        _time = time;
        _folder = folder;
        _downloads = downloads;
        _transfers = transfers;
        _hashes = hashes;
        _checkFolder = checkFolder;
        _closing = closing;
    }

    public void Map(WebApplication app)
    {
        app.MapPost("/api/downloads", (RequestDelegate)RegisterAsync);
        app.MapMethods("/api/downloads/{id}/{name}", new[] { HttpMethods.Get, HttpMethods.Head },
            (RequestDelegate)ContentAsync);
        app.MapPost("/api/transfers/status", (RequestDelegate)StatusesAsync);
        MapDirect(app);
    }

    /// <summary>状态查询里一个下载的样子。没有的字段不写；<c>done</c> 一定带 <c>sha256</c>，没算好时为 null。</summary>
    public static Dictionary<string, object?> Describe(DownloadStatus status)
    {
        var result = new Dictionary<string, object?>
        {
            ["state"] = status.State.ToString().ToLowerInvariant(),
            ["sent"] = status.Sent,
            ["total"] = status.Total
        };
        if (status.Reason is not null) result["reason"] = status.Reason;
        if (status.Error is not null) result["error"] = status.Error;
        if (status.State == DownloadState.Done) result["sha256"] = status.Sha256;
        return result;
    }

    private async Task RegisterAsync(HttpContext context)
    {
        var wanted = await ShareApi.ReadJsonAsync(context, _time, root =>
            StringOf(root, "song") is { } song && StringOf(root, "transfer") is { } transfer
                ? new Wanted(song, transfer)
                : null);
        var (song, id) = (wanted?.Song, wanted?.Transfer);
        var session = SessionOf(context);
        if (!TransferRegistry.IsId(song) || !TransferRegistry.IsId(id) || _transfers.Find(id!, session) is not null)
        {
            await ShareApi.WriteErrorAsync(context, StatusCodes.Status400BadRequest, "bad_request");
            return;
        }

        var folder = _folder();
        if (!Directory.Exists(folder.Path))
        {
            await UnavailableAsync(context);
            return;
        }
        if (folder.Songs.PathOf(song!) is not { } path)
        {
            // 编号是换文件夹之前列出来的，说清楚原因
            if (folder.Previous?.PathOf(song!) is not null)
                await ShareApi.WriteErrorAsync(context, StatusCodes.Status409Conflict, "folder_switched");
            else
                await ShareApi.WriteErrorAsync(context, StatusCodes.Status404NotFound, "file_missing");
            return;
        }

        Download download;
        using (var file = Open(folder.Path, path))
        {
            if (file is null)
            {
                await ShareApi.WriteErrorAsync(context, StatusCodes.Status404NotFound, "file_missing");
                return;
            }
            download = new Download
            {
                Id = id!,
                Session = session,
                Generation = folder.Generation,
                Path = path,
                Size = file.Length,
                Modified = File.GetLastWriteTimeUtc(file.SafeFileHandle)
            };
        }

        var added = false;
        if (!_transfers.TryReserve(() => added = _downloads.Add(download)))
        {
            await ShareApi.WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "busy");
            return;
        }
        if (!added)
        {
            await ShareApi.WriteErrorAsync(context, StatusCodes.Status400BadRequest, "bad_request");
            return;
        }
        _downloads.Announce();
        download.Hash = HashAsync(folder.Path, download);
        await ShareApi.WriteJsonAsync(context, StatusCodes.Status200OK,
            new { url = $"/api/downloads/{id}/{Uri.EscapeDataString(Path.GetFileName(path))}" });
    }

    private async Task<string?> HashAsync(string folder, Download download)
    {
        try
        {
            // 取消、换文件夹后就不用算了：计算线程只有一个，别的设备还在排队
            using var either = CancellationTokenSource.CreateLinkedTokenSource(_closing, download.Abort.Token);
            var sha256 = await _hashes.GetAsync(new FileInfo(download.Path), either.Token,
                SafeOpen.RealDirectoryPath(folder));
            _hashes.Save();
            return sha256;
        }
        catch (Exception)
        {
            // 读不了、取消了或正在关闭：这次下载不记进下载记录
            return null;
        }
    }

    private async Task ContentAsync(HttpContext context)
    {
        var id = context.Request.RouteValues["id"] as string;
        var download = TransferRegistry.IsId(id) ? _downloads.Find(id!, SessionOf(context)) : null;
        var folder = _folder();
        if (download is null || download.Abort.IsCancellationRequested || download.Generation != folder.Generation)
        {
            await ShareApi.WriteErrorAsync(context, StatusCodes.Status410Gone, "cancelled");
            return;
        }
        if (!Directory.Exists(folder.Path))
        {
            _downloads.Fail(download, "folder_unavailable");
            await UnavailableAsync(context);
            return;
        }

        using var file = Open(folder.Path, download.Path);
        if (file is null || file.Length != download.Size ||
            File.GetLastWriteTimeUtc(file.SafeFileHandle) != download.Modified)
        {
            _downloads.Fail(download, "file_missing");
            await ShareApi.WriteErrorAsync(context, StatusCodes.Status404NotFound, "file_missing");
            return;
        }

        var request = context.Request;
        var response = context.Response;
        var head = HttpMethods.IsHead(request.Method);
        var etag = $"\"{download.Size:x}-{download.Modified.Ticks:x}\"";
        var range = head || (request.Headers.IfRange.Count > 0 && request.Headers.IfRange != etag)
            ? null
            : ParseRange(request.Headers.Range, download.Size);
        if (range is { } wanted && wanted.Start >= wanted.End)
        {
            response.Headers.ContentRange = $"bytes */{download.Size}";
            response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            return;
        }

        var (start, end) = range ?? (0, download.Size);
        response.StatusCode = range is null ? StatusCodes.Status200OK : StatusCodes.Status206PartialContent;
        response.ContentType = "application/octet-stream";
        response.ContentLength = end - start;
        response.Headers.AcceptRanges = "bytes";
        response.Headers.ETag = etag;
        response.Headers.ContentDisposition =
            "attachment; filename*=UTF-8''" + Uri.EscapeDataString(Path.GetFileName(download.Path));
        if (range is not null) response.Headers.ContentRange = $"bytes {start}-{end - 1}/{download.Size}";
        // HEAD 只看响应头，不影响状态
        if (head) return;

        switch (_downloads.Open(download, start, end, out var open))
        {
            case OpenResult.Gone:
                await WriteRefusalAsync(context, StatusCodes.Status410Gone, "cancelled");
                return;
            case OpenResult.TooMany:
                await WriteRefusalAsync(context, StatusCodes.Status503ServiceUnavailable, "busy");
                return;
        }

        try
        {
            await SendAsync(context, file, start, end, open!, folder);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException)
        {
            // 对方断开、取消、换文件夹、关闭：断掉连接，对方知道内容没收全
            context.Abort();
        }
        finally
        {
            _downloads.Close(open!);
        }
    }

    /// <summary>已经设好了内容的响应头，改成回错误时要先清掉。</summary>
    private static Task WriteRefusalAsync(HttpContext context, int status, string error)
    {
        var headers = context.Response.Headers;
        headers.Remove("Content-Disposition");
        headers.Remove("Content-Range");
        headers.Remove("Accept-Ranges");
        headers.Remove("ETag");
        context.Response.ContentLength = null;
        return ShareApi.WriteErrorAsync(context, status, error);
    }

    private async Task SendAsync(HttpContext context, FileStream file, long start, long end, DownloadRequest request,
        FolderState folder)
    {
        var closed = context.Features.Get<IConnectionLifetimeFeature>()!.ConnectionClosed;
        var socket = context.Features.Get<IConnectionSocketFeature>()!.Socket;
        // 进度按写进系统缓冲的量算。缓冲默认能涨到几兆，一首歌才几兆：手机没收到多少就显示发了大半，
        // 甚至误显示「电脑已发完」。限小只能缩小误差，手机端的接收缓冲仍在（设计 v1.3.11）
        socket.SendBufferSize = SendBufferSize;
        // 发完以后不改回默认值：最后几十 KB 可能还在缓冲里，改回去会截断暂停中的下载
        context.Features.Get<ResponseStallLimit>()!.Value = WriteTimeout;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, closed, request.Download.Abort.Token, folder.Replaced);
        // 电脑端自己要收回这个下载：用户取消、换文件夹
        using var revoked = CancellationTokenSource.CreateLinkedTokenSource(
            request.Download.Abort.Token, folder.Replaced);
        using var idle = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _time);
        using var writing = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, idle.Token);
        // 最后一次写入不看连接：收完最后一个字节就关连接是正常的（设计 v1.3.13）
        using var lastWriting = CancellationTokenSource.CreateLinkedTokenSource(revoked.Token, idle.Token);
        var remaining = end - start;
        var buffer = new byte[ReadSize];
        file.Position = start;

        // 响应头先发出去：网页读到它就断开，转给下载程序
        await context.Response.StartAsync(stop.Token);
        await context.Response.Body.FlushAsync(stop.Token);

        // 第一个请求扣住最后一段，满 3 秒再发：这样读一下就走的请求一定没有「取完」
        var held = request.First ? Math.Min(end - start, HeldBytes) : 0;
        await CopyAsync(end - start - held);
        if (request.First)
        {
            var wait = request.Started + DownloadRegistry.FirstRequestHold - _time.GetUtcNow();
            if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, stop.Token);
        }
        await CopyAsync(held);
        // 这里也不看连接：关得快的下载器，走到这里时连接已经没了。代价是恰好在最后一次写入
        // （最多 32 KB）里断网会算作发完，和本来就认的「最后一小段断网可能误报」是一回事
        revoked.Token.ThrowIfCancellationRequested();
        _downloads.Complete(request);

        async Task CopyAsync(long length)
        {
            while (length > 0)
            {
                var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), stop.Token);
                // 发的过程中文件变短了
                if (read == 0) throw new IOException("文件变了");
                for (var offset = 0; offset < read; offset += WriteSize)
                {
                    var count = Math.Min(WriteSize, read - offset);
                    ThrowIfGone();
                    _downloads.Sending(request, count);
                    idle.CancelAfter(WriteTimeout);
                    remaining -= count;
                    await context.Response.Body.WriteAsync(buffer.AsMemory(offset, count),
                        remaining > 0 ? writing.Token : lastWriting.Token);
                    idle.CancelAfter(Timeout.InfiniteTimeSpan);
                    _downloads.Written(request);
                }
                length -= read;
            }
        }

        void ThrowIfGone()
        {
            stop.Token.ThrowIfCancellationRequested();
            // 上面的令牌由别的线程触发，可能晚于丢数据的写入，所以直接看连接本身
            if (PeerClosed(socket)) throw new IOException("对方已经断开");
        }
    }

    private static bool PeerClosed(Socket socket)
    {
        try
        {
            // 可读但没有数据：对方关了连接
            return socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>只认单段。</summary>
    /// <returns>不按分段处理时为 null；要的位置超出文件时 <c>Start >= End</c>。</returns>
    private static (long Start, long End)? ParseRange(string? header, long size)
    {
        if (header is null || RangePattern().Match(header) is not { Success: true } match) return null;
        var (from, to) = (match.Groups[1].Value, match.Groups[2].Value);
        if (from.Length == 0)
        {
            // 最后 N 个字节
            return long.TryParse(to, out var last) ? (size - Math.Min(last, size), size) : null;
        }
        if (!long.TryParse(from, out var start)) return null;
        if (to.Length == 0) return (start, size);
        if (!long.TryParse(to, out var lastByte) || lastByte < start) return null;
        return (start, lastByte >= size ? size : lastByte + 1);
    }

    [GeneratedRegex(@"^bytes=(\d*)-(\d*)$")]
    private static partial Regex RangePattern();

    private async Task StatusesAsync(HttpContext context)
    {
        var ids = await ReadIdsAsync(context);
        if (ids is null)
        {
            await ShareApi.WriteErrorAsync(context, StatusCodes.Status400BadRequest, "bad_request");
            return;
        }

        var session = SessionOf(context);
        var results = ids.Select(id =>
        {
            var result = TransferRegistry.IsId(id) && _downloads.Find(id, session) is { } download
                ? Describe(_downloads.Status(download))
                : TransferRegistry.IsId(id) && _transfers.Find(id, session) is { } upload
                    ? UploadApi.Describe(upload)
                    : new Dictionary<string, object?> { ["state"] = "unknown" };
            result["id"] = id;
            return result;
        }).ToArray();
        await ShareApi.WriteJsonAsync(context, StatusCodes.Status200OK, new { results });
    }

    /// <returns>请求体不是 1～100 个编号时为 null。</returns>
    private Task<string[]?> ReadIdsAsync(HttpContext context) =>
        ShareApi.ReadJsonAsync(context, _time, root =>
            root.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array &&
            ids.GetArrayLength() is >= 1 and <= MaxStatusIds &&
            ids.EnumerateArray().All(id => id.ValueKind == JsonValueKind.String)
                ? ids.EnumerateArray().Select(id => id.GetString()!).ToArray()
                : null);

    /// <returns>打不开或实际在音乐文件夹外面时为 null。</returns>
    private FileStream? Open(string folder, string path)
    {
        FileStream? file = null;
        try
        {
            var root = SafeOpen.RealDirectoryPath(folder);
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                ReadSize, FileOptions.SequentialScan | FileOptions.Asynchronous);
            if (SafeOpen.IsUnder(root, SafeOpen.RealFilePath(file))) return file;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _checkFolder();
        }
        file?.Dispose();
        return null;
    }

    private Task UnavailableAsync(HttpContext context)
    {
        _checkFolder();
        return ShareApi.WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "folder_unavailable");
    }

    private sealed record Wanted(string Song, string Transfer);

    private static string? StringOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string SessionOf(HttpContext context) => (string)context.Items[ShareApi.SessionKey]!;
}
