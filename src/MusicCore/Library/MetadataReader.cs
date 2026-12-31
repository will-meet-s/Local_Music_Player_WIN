using MusicCore.Models;

namespace MusicCore.Library;

/// <summary>
/// 限时读元数据（设计 4.5 第 8 步、v1.3.17）。特制的文件能让 TagLib 在内存里解析几十秒以上，
/// 又没法中途停下，歌是逐首读的，后面的就一直读不到。所以每首用单独的低优先级线程读，超过时限就不再等。
/// </summary>
internal sealed class MetadataReader
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>同时最多这么多个读取线程，包括超时以后还没跑完的。</summary>
    private const int MaxThreads = 4;

    /// <summary>曲库和歌单页共用，上限是整个程序的。</summary>
    public static MetadataReader Shared { get; } = new(TimeProvider.System);

    private readonly TimeProvider _time;
    private readonly object _sync = new();
    private int _running;

    /// <summary><see cref="_running"/> 里已经超时、没人再等的个数。</summary>
    private int _abandoned;

    /// <summary>有线程结束或超时时完成一次，让排队的重新看一眼。</summary>
    private TaskCompletionSource _changed = NewSignal();

    public MetadataReader(TimeProvider time) => _time = time;

    /// <summary>读 <paramref name="track"/> 的元数据。读取出的错原样抛给调用方。</summary>
    /// <returns>
    /// 读到的内容。超时还没跑完的线程已经有 4 个时这首不读，返回 null，<paramref name="track"/> 保持没读过，
    /// 以后再读。取消了排队时也返回 null。
    /// </returns>
    /// <exception cref="TimeoutException">
    /// 30 秒没读完。<paramref name="track"/> 已标为读过，只显示文件名，本次运行不再读。
    /// </exception>
    public async Task<Track?> ReadAsync(Track track, Func<string, Track> load, CancellationToken token)
    {
        if (!await TakeThreadAsync(token)) return null;

        var read = new Read();
        var path = track.Path;
        new Thread(() => Run(read, path, load))
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "WMP metadata"
        }.Start();

        try
        {
            return await read.Result.Task.WaitAsync(Limit, _time);
        }
        catch (TimeoutException)
        {
            // 线程已经结束：到点的同时正好读完了，或者这个异常是读取本身抛的
            if (!Abandon(read)) return await read.Result.Task;
            track.MetadataLoaded = true;
            throw;
        }
    }

    /// <summary>
    /// 占一个线程名额。几处同时在读、还没超时的时候等一个空出来；超时的线程占满了才放弃。
    /// </summary>
    private async Task<bool> TakeThreadAsync(CancellationToken token)
    {
        while (true)
        {
            Task changed;
            lock (_sync)
            {
                if (token.IsCancellationRequested || _abandoned >= MaxThreads) return false;
                if (_running < MaxThreads)
                {
                    _running++;
                    return true;
                }
                changed = _changed.Task;
            }
            await changed;
        }
    }

    private void Run(Read read, string path, Func<string, Track> load)
    {
        try
        {
            var loaded = load(path);
            Finish(read);
            read.Result.SetResult(loaded);
        }
        catch (Exception e)
        {
            // 这个线程上抛出去会让整个程序退出
            Finish(read);
            read.Result.SetException(e);
            // 超时以后没人再等：当场标记为已处理，回收时不会当成没人处理的异常
            _ = read.Result.Task.Exception;
        }
    }

    /// <returns>线程还在跑、记成超时成功时为 true。</returns>
    private bool Abandon(Read read)
    {
        lock (_sync)
        {
            if (read.Finished) return false;
            read.Abandoned = true;
            _abandoned++;
            Signal();
            return true;
        }
    }

    private void Finish(Read read)
    {
        lock (_sync)
        {
            read.Finished = true;
            _running--;
            if (read.Abandoned) _abandoned--;
            Signal();
        }
    }

    /// <summary>在锁里调用。</summary>
    private void Signal()
    {
        _changed.SetResult();
        _changed = NewSignal();
    }

    // 续体不能在持有锁的线程上直接跑
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Read
    {
        public TaskCompletionSource<Track> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Finished { get; set; }
        public bool Abandoned { get; set; }
    }
}
