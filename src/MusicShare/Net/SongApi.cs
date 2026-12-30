using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MusicShare.Files;

namespace MusicShare.Net;

/// <summary>歌曲列表和电脑端的哈希（MPC-750 设计 2.3、4.6、5.4）。</summary>
internal sealed class SongApi
{
    private const int MaxIds = 20;

    private readonly TimeProvider _time;
    private readonly Func<FolderState> _folder;
    private readonly HashCache _hashes;
    private readonly Action _checkFolder;

    /// <param name="checkFolder">读文件夹出了错，马上核对它还在不在。</param>
    public SongApi(TimeProvider time, Func<FolderState> folder, HashCache hashes, Action checkFolder)
    {
        _time = time;
        _folder = folder;
        _hashes = hashes;
        _checkFolder = checkFolder;
    }

    public void Map(WebApplication app)
    {
        app.MapGet("/api/songs", (RequestDelegate)ListAsync);
        app.MapPost("/api/songs/hashes", (RequestDelegate)HashesAsync);
    }

    private async Task ListAsync(HttpContext context)
    {
        var folder = _folder();
        var songs = await Task.Run(() => folder.Songs.List(folder.Path, context.RequestAborted));
        // 列完再看：中途文件夹没了时列出来的是半截的
        if (!Directory.Exists(folder.Path))
        {
            await UnavailableAsync(context);
            return;
        }
        await ShareApi.WriteJsonAsync(context, StatusCodes.Status200OK,
            new { generation = folder.Generation, songs });
    }

    private async Task HashesAsync(HttpContext context)
    {
        var ids = await ReadIdsAsync(context);
        if (ids is null)
        {
            await ShareApi.WriteErrorAsync(context, StatusCodes.Status400BadRequest, "bad_request");
            return;
        }

        var folder = _folder();
        var results = new List<object>(ids.Length);
        foreach (var id in ids)
        {
            var sha256 = await HashAsync(folder, id, context.RequestAborted);
            results.Add(sha256 is null ? new { id, error = "file_missing" } : new { id, sha256 });
        }

        if (!Directory.Exists(folder.Path))
        {
            await UnavailableAsync(context);
            return;
        }
        await ShareApi.WriteJsonAsync(context, StatusCodes.Status200OK, new { results });
    }

    /// <returns>没有这个编号、文件已经不在、读不了或实际在文件夹外面时为 null。</returns>
    private async Task<string?> HashAsync(FolderState folder, string id, CancellationToken cancellationToken)
    {
        if (folder.Songs.PathOf(id) is not { } path) return null;
        try
        {
            var root = SafeOpen.RealDirectoryPath(folder.Path);
            // 缓存命中时不会再打开文件，所以这里先查一次
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            {
                if (!SafeOpen.IsUnder(root, SafeOpen.RealFilePath(file))) return null;
            }
            return await _hashes.GetAsync(new FileInfo(path), cancellationToken, root);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _checkFolder();
            return null;
        }
    }

    private Task UnavailableAsync(HttpContext context)
    {
        _checkFolder();
        return ShareApi.WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "folder_unavailable");
    }

    /// <returns>请求体不是 1～20 个编号时为 null。</returns>
    private async Task<string[]?> ReadIdsAsync(HttpContext context)
    {
        using var document = await ShareApi.ReadJsonAsync(context, _time);
        if (document is not { RootElement.ValueKind: JsonValueKind.Object } ||
            !document.RootElement.TryGetProperty("ids", out var ids) || ids.ValueKind != JsonValueKind.Array ||
            ids.GetArrayLength() is < 1 or > MaxIds ||
            ids.EnumerateArray().Any(id => id.ValueKind != JsonValueKind.String))
            return null;
        return ids.EnumerateArray().Select(id => id.GetString()!).ToArray();
    }
}
