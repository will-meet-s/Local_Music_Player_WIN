using System.Security.Cryptography;
using System.Text;
using MusicCore.Library;

namespace MusicShare.Files;

/// <param name="Id">只在这一个文件夹的这一次共享里有效。</param>
/// <param name="Folder">所在子文件夹，用 <c>/</c> 分隔，最外层为空。</param>
internal sealed record Song(string Id, string Name, long Size, string Folder);

/// <summary>
/// 一个共享文件夹的歌曲编号（MPC-750 设计 3）。客户端只能拿编号来要歌，电脑端只在最近一次列出的表里查，
/// 不接受任何路径。换文件夹就换一个实例，密钥随之更换，旧编号全部失效。
/// </summary>
internal sealed class SongTable
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private volatile IReadOnlyDictionary<string, string> _paths = new Dictionary<string, string>();

    /// <summary>重新列一遍文件夹。按子文件夹、再按歌名排。</summary>
    /// <returns>
    /// 列完时文件夹已经不在时为 null，编号表保持原样：U 盘插回来后，已打开的网页手里的编号还要能用。
    /// </returns>
    public IReadOnlyList<Song>? List(string folder, CancellationToken cancellationToken)
    {
        var paths = new Dictionary<string, string>();
        var songs = new List<Song>();
        foreach (var file in ShareIndex.AudioFiles(folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            long size;
            try
            {
                size = file.Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 列的过程中被删掉或移走
                continue;
            }

            var relative = Path.GetRelativePath(folder, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
            var id = Convert.ToHexStringLower(
                HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(relative)).AsSpan(0, 16));
            var slash = relative.LastIndexOf('/');
            paths[id] = file.FullName;
            songs.Add(new Song(id, file.Name, size, slash < 0 ? "" : relative[..slash]));
        }

        // 列完再看：中途文件夹没了时列出来的是半截的
        if (!Directory.Exists(folder)) return null;
        _paths = paths;
        return songs
            .OrderBy(s => s.Folder, NaturalStringComparer.Instance)
            .ThenBy(s => s.Name, NaturalStringComparer.Instance)
            .ToArray();
    }

    /// <returns>没有这个编号时为 null。</returns>
    public string? PathOf(string id) => _paths.GetValueOrDefault(id);
}
