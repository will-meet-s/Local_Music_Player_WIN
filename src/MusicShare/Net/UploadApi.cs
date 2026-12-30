using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using MusicShare.Files;

namespace MusicShare.Net;

/// <summary>上传和传输查询、取消接口（MPC-750 设计 2.3、4.3、4.11）。会话在进来之前已经检查过。</summary>
internal sealed class UploadApi
{
    private const int BufferSize = 256 * 1024;

    // 电脑端读上传内容，这么久没有新数据就断开（设计 4.9）
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _time;
    private readonly Func<FolderState> _folder;
    private readonly UploadStore _store;
    private readonly HashCache _hashes;
    private readonly TransferRegistry _transfers;
    private readonly Action<string, string> _saved;
    private readonly Action _checkFolder;
    private readonly DownloadRegistry _downloads;

    /// <param name="saved">一个文件存好了：（文件夹, 完整路径）。</param>
    /// <param name="checkFolder">读写文件夹出了错，马上核对它还在不在。</param>
    public UploadApi(TimeProvider time, Func<FolderState> folder, UploadStore store, HashCache hashes,
        TransferRegistry transfers, DownloadRegistry downloads, Action<string, string> saved, Action checkFolder)
    {
        _downloads = downloads;
        _time = time;
        _folder = folder;
        _store = store;
        _hashes = hashes;
        _transfers = transfers;
        _saved = saved;
        _checkFolder = checkFolder;
    }

    public void Map(WebApplication app)
    {
        app.MapPost("/api/uploads/check", (RequestDelegate)CheckAsync);
        app.MapPut("/api/uploads/{id}", (RequestDelegate)UploadAsync);
        app.MapGet("/api/transfers/{id}", (RequestDelegate)StatusAsync);
        app.MapPost("/api/transfers/{id}/cancel", (RequestDelegate)CancelAsync);
    }

    private async Task CheckAsync(HttpContext context)
    {
        string? rawName, sha256 = null;
        long size;
        using (var document = await ShareApi.ReadJsonAsync(context, _time))
        {
            if (document is not { RootElement.ValueKind: JsonValueKind.Object } ||
                !document.RootElement.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                !document.RootElement.TryGetProperty("size", out var length) || length.ValueKind != JsonValueKind.Number ||
                !length.TryGetInt64(out size) || size < 0)
            {
                await Reply.BadRequest.WriteAsync(context);
                return;
            }
            rawName = name.GetString();
            if (document.RootElement.TryGetProperty("sha256", out var hash) && hash.ValueKind != JsonValueKind.Null)
            {
                sha256 = hash.ValueKind == JsonValueKind.String ? hash.GetString() : null;
                if (sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigit))
                {
                    await Reply.BadRequest.WriteAsync(context);
                    return;
                }
                sha256 = sha256.ToLowerInvariant();
            }
        }

        var reply = await CheckFileAsync(_folder(), rawName!, size, sha256, context.RequestAborted);
        _hashes.Save();
        await reply.WriteAsync(context);
    }

    private async Task<Reply> CheckFileAsync(FolderState folder, string rawName, long size, string? sha256,
        CancellationToken cancellationToken)
    {
        var name = FileNames.Clean(rawName);
        if (Refusal(folder.Path, name, size) is { } refusal) return refusal;
        if (!Directory.Exists(folder.Path)) return Unavailable();

        // 大小不同就不可能内容相同，不用让网页算哈希
        if (sha256 is null)
        {
            var sameSize = await Task.Run(() => UploadStore.SameSize(folder.Path, size), cancellationToken);
            if (sameSize.Count > 0) return Reply.Ok(new { result = "need_hash" });
        }
        else if (await _store.ContainsAsync(folder.Path, size, sha256, cancellationToken))
        {
            return Reply.Ok(new { result = "exists" });
        }

        try
        {
            if (!_store.HasRoom(folder.Path, size)) return Reply.DiskFull;
            // 只读的文件夹现在就说，不要等传完
            var part = _store.CreatePart(folder.Path);
            part.Stream.Dispose();
            UploadStore.TryDelete(part.Path);
        }
        catch (Exception e) when (FolderFailure(e, folder.Path) is { } failure)
        {
            return failure;
        }
        // 名额满时现在就说，让网页等着，不要白传一遍内容
        return _transfers.IsFull ? Reply.Busy : Reply.Ok(new { result = "send" });
    }

    private async Task UploadAsync(HttpContext context)
    {
        var id = context.Request.RouteValues["id"] as string;
        var name = context.Request.Query["name"].ToString();
        if (!TransferRegistry.IsId(id) || name.Length == 0)
        {
            await Reply.BadRequest.WriteAsync(context);
            return;
        }
        // 没有长度就没法预留空间，也不知道收完没有
        if (context.Request.ContentLength is not { } length)
        {
            await Reply.Of(StatusCodes.Status411LengthRequired, "length_required").WriteAsync(context);
            return;
        }

        switch (_transfers.Register(id!, SessionOf(context), length, out var transfer))
        {
            case RegisterResult.Cancelled:
                await Reply.Cancelled.WriteAsync(context);
                return;
            case RegisterResult.Busy:
                await Reply.Busy.WriteAsync(context);
                return;
            case RegisterResult.Duplicate:
                await Reply.BadRequest.WriteAsync(context);
                return;
        }

        Reply? reply;
        try
        {
            reply = await ReceiveAsync(context, transfer!, name, length);
        }
        finally
        {
            // 登记之后不论哪里出错都要走到这里，否则名额一直占着
            _transfers.End(transfer!);
        }
        // 回应之前临时文件已经处理完、名额已经释放
        if (reply is null) context.Abort();
        else await reply.WriteAsync(context);
    }

    /// <returns>要直接断开连接时为 null。</returns>
    private async Task<Reply?> ReceiveAsync(HttpContext context, Transfer transfer, string rawName, long length)
    {
        var name = FileNames.Clean(rawName);
        var folder = _folder();
        var received = false;
        UploadPart? part = null;
        UploadStore.Reservation? space = null;
        try
        {
            if (Refusal(folder.Path, name, length) is { } refusal) return Fail(transfer, refusal);
            if (!Directory.Exists(folder.Path)) return Fail(transfer, Unavailable());
            space = _store.Reserve(folder.Path, length);
            if (space is null) return Fail(transfer, Reply.DiskFull);
            part = _store.CreatePart(folder.Path);

            // 只有这个接口放开到 2 GB
            context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = UploadStore.MaxFileSize;

            // 用户取消、换文件夹、关闭功能：任何时候都停下
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(transfer.Abort.Token, folder.Replaced);
            string sha256;
            using (var idle = new CancellationTokenSource(IdleTimeout, _time))
            using (var receiving = CancellationTokenSource.CreateLinkedTokenSource(
                       stop.Token, context.RequestAborted, idle.Token))
            {
                sha256 = await CopyAsync(context.Request.Body, part.Stream, transfer, space, length, idle,
                    receiving.Token);
            }
            // 从这里起内容已经全部收到，断网不再让它作废：查重可能要很久，网页连上后按编号查结果
            received = true;
            if (part.Stream is FileStream file) file.Flush(flushToDisk: true);
            await part.Stream.DisposeAsync();

            var saved = await _store.CommitAsync(folder.Path, name, part.Path, length, sha256,
                () => _transfers.TryCommit(transfer), stop.Token);
            if (saved is null) return Reply.Cancelled;
            if (saved.Length == 0)
            {
                _transfers.Complete(transfer, "exists", null);
                return Reply.Ok(new { result = "exists" });
            }

            var savedName = Path.GetFileName(saved);
            _transfers.Complete(transfer, "saved", savedName);
            _saved(folder.Path, saved);
            return Reply.Ok(new { result = "saved", name = savedName });
        }
        catch (OperationCanceledException)
        {
            if (transfer.State == TransferState.Cancelled) return Reply.Cancelled;
            if (folder.Replaced.IsCancellationRequested) return Fail(transfer, Reply.FolderSwitched);
            // 对方断开、长时间没有数据、功能关闭：没有原因可说
            _transfers.Fail(transfer, null);
            return null;
        }
        // 收内容时对方断开引起的异常不算文件夹的问题
        catch (Exception e) when ((received || !context.RequestAborted.IsCancellationRequested) &&
                                  FolderFailure(e, folder.Path) is { } failure)
        {
            return Fail(transfer, failure);
        }
        finally
        {
            if (part is not null)
            {
                await part.Stream.DisposeAsync();
                UploadStore.TryDelete(part.Path);
            }
            space?.Dispose();
            _hashes.Save();
        }
    }

    /// <summary>边收边算哈希。</summary>
    private static async Task<string> CopyAsync(Stream from, Stream to, Transfer transfer,
        UploadStore.Reservation space, long length, CancellationTokenSource idle, CancellationToken cancellationToken)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];
        long total = 0;
        int read;
        while ((read = await from.ReadAsync(buffer, cancellationToken)) > 0)
        {
            idle.CancelAfter(IdleTimeout);
            await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            hash.AppendData(buffer, 0, read);
            total += read;
            space.Written(read);
            transfer.Sent = total;
        }
        // 不完整的内容绝不能当成文件存下来（NFR-003）
        if (total != length) throw new ConnectionResetException("内容没有收全");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private Task StatusAsync(HttpContext context)
    {
        var id = context.Request.RouteValues["id"] as string;
        if (TransferRegistry.IsId(id) && _downloads.Find(id!, SessionOf(context)) is { } download)
            return Reply.Ok(DownloadApi.Describe(_downloads.Status(download))).WriteAsync(context);
        var transfer = TransferRegistry.IsId(id) ? _transfers.Find(id!, SessionOf(context)) : null;
        return (transfer is null ? Reply.UnknownTransfer : Reply.Ok(Describe(transfer))).WriteAsync(context);
    }

    private async Task CancelAsync(HttpContext context)
    {
        var id = context.Request.RouteValues["id"] as string;
        if (!TransferRegistry.IsId(id))
        {
            await Reply.BadRequest.WriteAsync(context);
            return;
        }
        if (_downloads.Find(id!, SessionOf(context)) is { } download)
        {
            var status = _downloads.Cancel(download);
            await Reply.Ok(status.State == DownloadState.Done
                ? DownloadApi.Describe(status)
                : new { state = "cancelled" }).WriteAsync(context);
            return;
        }
        var transfer = await _transfers.CancelAsync(id!, SessionOf(context));
        var reply = transfer is null ? Reply.UnknownTransfer
            : transfer.State == TransferState.Done ? Reply.Ok(Describe(transfer))
            : Reply.Ok(new { state = "cancelled" });
        await reply.WriteAsync(context);
    }

    /// <summary>状态查询里一个上传的样子。</summary>
    public static Dictionary<string, object?> Describe(Transfer transfer)
    {
        var result = new Dictionary<string, object?>
        {
            ["state"] = transfer.State switch
            {
                TransferState.Done => "done",
                TransferState.Cancelled => "cancelled",
                TransferState.Failed => "failed",
                _ => "active"
            }
        };
        if (transfer.State is TransferState.Done or TransferState.Active or TransferState.Committing)
        {
            result["sent"] = transfer.Sent;
            result["total"] = transfer.Total;
        }
        if (transfer.State == TransferState.Done)
        {
            // 直接存入的下载没有这一项
            if (transfer.Result is not null) result["result"] = transfer.Result;
            if (transfer.Name is not null) result["name"] = transfer.Name;
        }
        if (transfer.State == TransferState.Failed && transfer.Error is not null) result["error"] = transfer.Error;
        return result;
    }

    private static string SessionOf(HttpContext context) => (string)context.Items[ShareApi.SessionKey]!;

    private Reply Fail(Transfer transfer, Reply reply)
    {
        _transfers.Fail(transfer, reply.Error);
        return reply;
    }

    /// <summary>和网页上的检查一样，防止绕过网页直接请求。</summary>
    private static Reply? Refusal(string folder, string name, long size) =>
        !FileNames.IsSupported(name) ? Reply.Of(StatusCodes.Status415UnsupportedMediaType, "unsupported_type")
        : size == 0 ? Reply.Of(StatusCodes.Status400BadRequest, "empty_file")
        : size > UploadStore.MaxFileSize ? Reply.Of(StatusCodes.Status413PayloadTooLarge, "too_large")
        : FileNames.Candidate(folder, name, 0) is null ? Reply.Of(StatusCodes.Status400BadRequest, "bad_name")
        : null;

    private Reply Unavailable()
    {
        _checkFolder();
        return Reply.Of(StatusCodes.Status503ServiceUnavailable, "folder_unavailable");
    }

    /// <summary>读写文件夹的异常对应什么错误。认不出来的返回 null，按程序出错处理并记日志。</summary>
    private Reply? FolderFailure(Exception e, string folder)
    {
        const int WriteProtect = 19, HandleDiskFull = 39, DiskFull = 112;
        var code = e is IOException ? e.HResult & 0xFFFF : 0;
        if (code is HandleDiskFull or DiskFull) return Reply.DiskFull;
        if (e is UnauthorizedAccessException || code == WriteProtect)
            return Reply.Of(StatusCodes.Status403Forbidden, "folder_readonly");
        if (e is IOException && !Directory.Exists(folder)) return Unavailable();
        return null;
    }

    /// <summary>一个 JSON 回应。</summary>
    private sealed record Reply(int Status, object Body, string? Error = null)
    {
        public static Reply Ok(object body) => new(StatusCodes.Status200OK, body);

        public static readonly Reply BadRequest = Of(StatusCodes.Status400BadRequest, "bad_request");
        public static readonly Reply Busy = Of(StatusCodes.Status503ServiceUnavailable, "busy");
        public static readonly Reply Cancelled = Of(StatusCodes.Status409Conflict, "cancelled");
        public static readonly Reply FolderSwitched = Of(StatusCodes.Status409Conflict, "folder_switched");
        public static readonly Reply DiskFull = Of(StatusCodes.Status507InsufficientStorage, "disk_full");
        public static readonly Reply UnknownTransfer = Of(StatusCodes.Status404NotFound, "unknown_transfer");

        public static Reply Of(int status, string error) => new(status, new { error }, error);

        public Task WriteAsync(HttpContext context) => ShareApi.WriteJsonAsync(context, Status, Body);
    }
}
