using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using MusicShare.Files;

namespace MusicShare.Net;

/// <summary>
/// 直接存入用的下载接口（MPC-750 设计 2.3、4.6、v1.3.14 第 10 条）。网页自己读内容，一个请求就是一次传输，
/// 和上传一起记在 <see cref="TransferRegistry"/> 里。
/// </summary>
internal sealed partial class DownloadApi
{
    // 网页一直在读，读不动就是出了问题，不用像浏览器自己下载那样等用户
    private static readonly TimeSpan DirectWriteTimeout = TimeSpan.FromSeconds(60);

    private void MapDirect(WebApplication app) =>
        app.MapGet("/api/songs/{song}/content", (RequestDelegate)SongContentAsync);

    private async Task SongContentAsync(HttpContext context)
    {
        var song = context.Request.RouteValues["song"] as string;
        var id = context.Request.Query["d"].ToString();
        var session = SessionOf(context);
        if (!TransferRegistry.IsId(id) || _downloads.Find(id, session) is not null)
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
        if (song is null || folder.Songs.PathOf(song) is not { } path)
        {
            // 编号是换文件夹之前列出来的，说清楚原因
            if (song is not null && folder.Previous?.PathOf(song) is not null)
                await ShareApi.WriteErrorAsync(context, StatusCodes.Status409Conflict, "folder_switched");
            else
                await ShareApi.WriteErrorAsync(context, StatusCodes.Status404NotFound, "file_missing");
            return;
        }

        using var file = Open(folder.Path, path);
        if (file is null)
        {
            await ShareApi.WriteErrorAsync(context, StatusCodes.Status404NotFound, "file_missing");
            return;
        }

        switch (_transfers.Register(id, session, file.Length, out var transfer))
        {
            case RegisterResult.Cancelled:
                await ShareApi.WriteErrorAsync(context, StatusCodes.Status409Conflict, "cancelled");
                return;
            case RegisterResult.Busy:
                await ShareApi.WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "busy");
                return;
            case RegisterResult.Duplicate:
                await ShareApi.WriteErrorAsync(context, StatusCodes.Status400BadRequest, "bad_request");
                return;
        }

        try
        {
            await SendSongAsync(context, file, path, transfer!, folder);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException)
        {
            // 对方断开、取消、换文件夹、关闭：断掉连接，对方知道内容没收全
            if (folder.Replaced.IsCancellationRequested) _transfers.Fail(transfer!, "folder_switched");
            context.Abort();
        }
        finally
        {
            // 没发完就走到这里的记为失败。名额马上释放
            _transfers.End(transfer!);
        }
    }

    private async Task SendSongAsync(HttpContext context, FileStream file, string path, Transfer transfer,
        FolderState folder)
    {
        var size = transfer.Total;
        var modified = File.GetLastWriteTimeUtc(file.SafeFileHandle);
        var response = context.Response;
        response.ContentType = "application/octet-stream";
        response.ContentLength = size;
        response.Headers.ContentDisposition =
            "attachment; filename*=UTF-8''" + Uri.EscapeDataString(Path.GetFileName(path));

        var closed = context.Features.Get<IConnectionLifetimeFeature>()!.ConnectionClosed;
        var socket = context.Features.Get<IConnectionSocketFeature>()!.Socket;
        using var revoked = CancellationTokenSource.CreateLinkedTokenSource(transfer.Abort.Token, folder.Replaced);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, closed, revoked.Token);
        using var idle = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _time);
        using var writing = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, idle.Token);
        // 最后一次写入不看连接（设计 v1.3.13）
        using var lastWriting = CancellationTokenSource.CreateLinkedTokenSource(revoked.Token, idle.Token);

        // 发完以后不改回默认值，理由同 SendAsync
        context.Features.Get<ResponseStallLimit>()!.Value = DirectWriteTimeout;
        await response.StartAsync(stop.Token);
        await response.Body.FlushAsync(stop.Token);

        // 发的时候顺便算哈希，下次比对不用再读一遍
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ReadSize];
        long sent = 0;
        while (sent < size)
        {
            var read = await ReadAsync((int)Math.Min(buffer.Length, size - sent));
            hash.AppendData(buffer, 0, read);
            for (var offset = 0; offset < read; offset += WriteSize)
            {
                var count = Math.Min(WriteSize, read - offset);
                stop.Token.ThrowIfCancellationRequested();
                // 令牌由别的线程触发，可能晚于丢数据的写入，所以直接看连接本身
                if (PeerClosed(socket)) throw new IOException("对方已经断开");
                idle.CancelAfter(DirectWriteTimeout);
                sent += count;
                await response.Body.WriteAsync(buffer.AsMemory(offset, count),
                    sent < size ? writing.Token : lastWriting.Token);
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                transfer.Sent = sent;
            }
        }

        revoked.Token.ThrowIfCancellationRequested();
        if (!_transfers.TryCommit(transfer)) return;
        _transfers.Complete(transfer, null, null);

        var sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
        var info = new FileInfo(path);
        // 发的过程中变过的文件，算出来的哈希对不上任何一个版本
        if (info.Exists && info.Length == size && info.LastWriteTimeUtc == modified)
        {
            _hashes.Put(info.FullName, size, modified.Ticks, sha256);
            _hashes.Save();
        }

        // 文件本身读不出来时记下原因，网页按编号能查到
        async Task<int> ReadAsync(int count)
        {
            try
            {
                var read = await file.ReadAsync(buffer.AsMemory(0, count), stop.Token);
                return read > 0 ? read : throw new IOException("文件变了");
            }
            catch (IOException)
            {
                var present = Directory.Exists(folder.Path);
                if (!present) _checkFolder();
                _transfers.Fail(transfer, present ? "file_missing" : "folder_unavailable");
                throw;
            }
        }
    }
}
