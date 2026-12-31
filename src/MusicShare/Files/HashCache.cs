using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace MusicShare.Files;

/// <summary>
/// 电脑上文件的 SHA-256（MPC-750 设计 3、4.10）。大小和修改时间都没变才用缓存。
/// 计算只用一个线程，Windows 上降为后台优先级，让出磁盘和 CPU，不影响播放。
/// </summary>
internal sealed class HashCache : IDisposable
{
    private const string FileName = "hash-cache.json";
    private const int BufferSize = 256 * 1024;

    private readonly string _path;
    private readonly int _capacity;
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries;
    private readonly BlockingCollection<Job> _jobs = new();
    private long _uses;
    private bool _dirty;

    public HashCache(string dataDirectory, int capacity = 20000)
    {
        _path = Path.Combine(dataDirectory, FileName);
        _capacity = capacity;
        _entries = Load(_path);
        _uses = _entries.Count == 0 ? 0 : _entries.Values.Max(e => e.Used);
        new Thread(Work) { IsBackground = true, Name = "WMP share hash" }.Start();
    }

    /// <param name="root">给了就要求打开的文件实际在这个目录之下，否则抛 <see cref="UnauthorizedAccessException"/>。</param>
    public async Task<string> GetAsync(FileInfo file, CancellationToken cancellationToken, string? root = null)
    {
        file.Refresh();
        var (path, size, modified) = (file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
        lock (_sync)
        {
            if (_entries.TryGetValue(path, out var entry) && entry.Size == size && entry.Modified == modified)
            {
                entry.Used = ++_uses;
                return entry.Sha256;
            }
        }

        var job = new Job(path, new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously),
            cancellationToken, root);
        _jobs.Add(job, cancellationToken);
        var sha256 = await job.Result.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        Put(path, size, modified, sha256);
        return sha256;
    }

    /// <summary>刚收到的文件边收边算过了，不用再读一遍。</summary>
    public void Put(string path, long size, long modified, string sha256)
    {
        lock (_sync)
        {
            _entries[path] = new Entry { Path = path, Size = size, Modified = modified, Sha256 = sha256, Used = ++_uses };
            while (_entries.Count > _capacity) _entries.Remove(_entries.Values.MinBy(e => e.Used)!.Path);
            _dirty = true;
        }
    }

    /// <summary>有变化才写。先写临时文件再替换；写不了就算了，下次重新算。</summary>
    public void Save()
    {
        lock (_sync)
        {
            if (!_dirty) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var temp = _path + ".tmp";
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(_entries.Values.ToArray()));
                File.Move(temp, _path, overwrite: true);
                _dirty = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public void Dispose()
    {
        _jobs.CompleteAdding();
        Save();
    }

    private static Dictionary<string, Entry> Load(string path)
    {
        try
        {
            var entries = JsonSerializer.Deserialize<Entry[]>(File.ReadAllBytes(path));
            return entries!.ToDictionary(e => e.Path);
        }
        catch (Exception)
        {
            // 没有、损坏或读不了：丢弃重建（设计 3）
            return new Dictionary<string, Entry>();
        }
    }

    private void Work()
    {
        if (OperatingSystem.IsWindows()) SetThreadPriority(GetCurrentThread(), BackgroundModeBegin);
        var buffer = new byte[BufferSize];
        foreach (var job in _jobs.GetConsumingEnumerable())
        {
            try
            {
                job.Cancellation.ThrowIfCancellationRequested();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                // 允许别人同时读、写、删，不妨碍播放器打开同一个文件
                using var stream = new FileStream(job.Path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.SequentialScan);
                // 检查过之后、读之前文件还可能被换成指向外面的链接
                if (job.Root is not null && !SafeOpen.IsUnder(job.Root, SafeOpen.RealFilePath(stream)))
                    throw new UnauthorizedAccessException();
                int read;
                while ((read = stream.Read(buffer)) > 0)
                {
                    job.Cancellation.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, read);
                }
                job.Result.TrySetResult(Convert.ToHexStringLower(hash.GetHashAndReset()));
            }
            catch (Exception e)
            {
                // 交给等结果的一方处理，这个线程不能退出
                job.Result.TrySetException(e);
                // 调用方可能已经取消、不再等了。读一次标记为已处理，回收时就不会当成没人处理的异常
                _ = job.Result.Task.Exception;
            }
        }
    }

    private sealed record Job(string Path, TaskCompletionSource<string> Result, CancellationToken Cancellation,
        string? Root);

    private sealed class Entry
    {
        public string Path { get; set; } = "";
        public long Size { get; set; }
        public long Modified { get; set; }
        public string Sha256 { get; set; } = "";
        public long Used { get; set; }
    }

    private const int BackgroundModeBegin = 0x00010000;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern bool SetThreadPriority(IntPtr thread, int priority);
}
