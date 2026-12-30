using System.Runtime.InteropServices;

namespace MusicShare.Files;

/// <summary>正在写的临时文件。</summary>
internal sealed record UploadPart(string Path, Stream Stream);

/// <summary>
/// 上传落盘（MPC-750 设计 4.3、5.4）：先写进音乐文件夹下的隐藏目录，收完、查重之后再移到最外层。
/// 文件夹路径由调用方传入，换文件夹后仍可以用同一个实例。
/// </summary>
internal sealed class UploadStore
{
    public const long MaxFileSize = 2L * 1024 * 1024 * 1024;
    private const long KeepFree = 200L * 1024 * 1024;
    private const string TempName = ".wmpshare-tmp";
    private const string PartExtension = ".part";

    private readonly Func<string, long> _freeSpace;
    private readonly Func<string, Stream> _createPart;
    private readonly HashCache _hashes;

    // 查重、取名、移动整体串行：多台设备同时传同一个文件时只留一份
    private readonly SemaphoreSlim _commit = new(1, 1);

    private readonly object _space = new();
    private readonly List<Reservation> _reservations = new();

    public UploadStore(HashCache hashes, Func<string, long> freeSpace, Func<string, Stream> createPart)
    {
        _hashes = hashes;
        _freeSpace = freeSpace;
        _createPart = createPart;
    }

    /// <summary>
    /// 检查和预留在同一把锁里：可用空间 − 别的上传还没写的部分 ≥ 文件大小 + 200 MB。
    /// </summary>
    /// <returns>空间不够时为 null。用完要释放。</returns>
    public Reservation? Reserve(string folder, long size)
    {
        lock (_space)
        {
            var promised = _reservations.Sum(r => r.Remaining);
            if (_freeSpace(folder) - promised < size + KeepFree) return null;
            var reservation = new Reservation(this, size);
            _reservations.Add(reservation);
            return reservation;
        }
    }

    public bool HasRoom(string folder, long size)
    {
        using var reservation = Reserve(folder, size);
        return reservation is not null;
    }

    /// <summary>建一个新的临时文件。</summary>
    /// <exception cref="UnauthorizedAccessException">文件夹不允许写，或临时目录指向了文件夹外面。</exception>
    public UploadPart CreatePart(string folder)
    {
        var temp = Path.Combine(folder, TempName);
        if (!Directory.Exists(temp))
        {
            var created = Directory.CreateDirectory(temp);
            if (OperatingSystem.IsWindows()) created.Attributes |= FileAttributes.Hidden;
        }
        CheckInside(folder, temp);

        var path = Path.Combine(temp, Guid.NewGuid().ToString("N") + PartExtension);
        var stream = _createPart(path);
        try
        {
            // 检查之后目录可能被换成链接，再看打开的文件实际在哪
            if (stream is FileStream file && !SafeOpen.IsUnder(SafeOpen.RealDirectoryPath(folder), SafeOpen.RealFilePath(file)))
                throw new UnauthorizedAccessException("临时文件不在音乐文件夹里");
        }
        catch
        {
            stream.Dispose();
            TryDelete(path);
            throw;
        }
        return new UploadPart(path, stream);
    }

    public static Stream OpenNewFile(string path) =>
        new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, useAsync: true);

    /// <summary>删掉上次没传完的临时文件。目录指向文件夹外面时不动它（先删后查会删到别处的文件）。</summary>
    public static void Cleanup(string folder)
    {
        try
        {
            var temp = Path.Combine(folder, TempName);
            if (!Directory.Exists(temp)) return;
            CheckInside(folder, temp);

            foreach (var path in Directory.EnumerateFiles(temp, "*" + PartExtension))
                if (TransferRegistry.IsId(Path.GetFileNameWithoutExtension(path)))
                    TryDelete(path);
            if (!Directory.EnumerateFileSystemEntries(temp).Any()) Directory.Delete(temp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 清不掉不影响功能
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>文件夹里有没有内容相同的文件（含子文件夹，文件名不管）。</summary>
    public async Task<bool> ContainsAsync(string folder, long size, string sha256, CancellationToken cancellationToken)
    {
        foreach (var file in await Task.Run(() => SameSize(folder, size), cancellationToken).ConfigureAwait(false))
        {
            try
            {
                if (await _hashes.GetAsync(file, cancellationToken).ConfigureAwait(false) == sha256) return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 正好被删掉或打不开的文件当作没有
            }
        }
        return false;
    }

    public static List<FileInfo> SameSize(string folder, long size) =>
        ShareIndex.AudioFiles(folder).Where(f => f.Length == size).ToList();

    /// <summary>
    /// 收尾：查重、取名、移到文件夹最外层。<paramref name="enterCommit"/> 在定下结果前调用，
    /// 返回 false（已经取消）时什么都不做。临时文件由调用方删除。
    /// </summary>
    /// <returns>保存的完整路径；内容已经存在时为 ""；已经取消时为 null。</returns>
    public async Task<string?> CommitAsync(string folder, string cleanName, string partPath, long size, string sha256,
        Func<bool> enterCommit, CancellationToken cancellationToken)
    {
        await _commit.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var exists = await ContainsAsync(folder, size, sha256, cancellationToken).ConfigureAwait(false);
            if (!enterCommit()) return null;
            if (exists) return "";

            // Windows 上本来就不分大小写；这里也按不分大小写找空名字
            var taken = Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; ; index++)
            {
                var name = FileNames.Candidate(folder, cleanName, index) ??
                           throw new PathTooLongException("文件夹路径太长");
                if (taken.Contains(name)) continue;
                var target = Path.Combine(folder, name);
                try
                {
                    // 绝不覆盖（NFR-005）
                    File.Move(partPath, target, overwrite: false);
                }
                catch (IOException) when (Path.Exists(target))
                {
                    continue;
                }
                var saved = new FileInfo(target);
                _hashes.Put(saved.FullName, saved.Length, saved.LastWriteTimeUtc.Ticks, sha256);
                return saved.FullName;
            }
        }
        finally
        {
            _commit.Release();
        }
    }

    /// <summary>临时目录的真实路径必须在音乐文件夹的真实路径之下。</summary>
    private static void CheckInside(string folder, string temp)
    {
        if (!SafeOpen.IsUnder(SafeOpen.RealDirectoryPath(folder), SafeOpen.RealDirectoryPath(temp)))
            throw new UnauthorizedAccessException("临时目录指向音乐文件夹外面");
    }

    /// <summary>剩余空间。按目录查，网络盘和挂载到目录的磁盘也能用。</summary>
    public static long FreeSpace(string folder)
    {
        if (!OperatingSystem.IsWindows()) return new DriveInfo(folder).AvailableFreeSpace;
        return GetDiskFreeSpaceExW(folder, out var available, out _, out _)
            ? (long)Math.Min(available, long.MaxValue)
            : throw new IOException("读取剩余空间失败", Marshal.GetHRForLastWin32Error());
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong available, out ulong total,
        out ulong free);

    /// <summary>一个上传占住的空间。写进去多少就少占多少。</summary>
    public sealed class Reservation : IDisposable
    {
        private readonly UploadStore _store;
        private long _remaining;

        public Reservation(UploadStore store, long size)
        {
            _store = store;
            _remaining = size;
        }

        public long Remaining => Interlocked.Read(ref _remaining);

        public void Written(long bytes) => Interlocked.Add(ref _remaining, -bytes);

        public void Dispose()
        {
            lock (_store._space) _store._reservations.Remove(this);
        }
    }
}
