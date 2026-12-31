using System.Runtime.CompilerServices;
using MusicCore.Library;
using MusicCore.Models;
using Xunit;

namespace MusicCore.Tests;

/// <summary>限时读元数据（设计 4.5 第 8 步、v1.3.17）。</summary>
public sealed class MetadataReaderTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly ManualTimeProvider _time = new();
    private readonly MetadataReader _reader;

    /// <summary>卡住的读取在这里等。用例结束时全部放开，线程才能退出。</summary>
    private readonly List<ManualResetEventSlim> _gates = new();

    public MetadataReaderTests() => _reader = new MetadataReader(_time);

    public void Dispose()
    {
        foreach (var gate in _gates) gate.Set();
    }

    private ManualResetEventSlim Gate()
    {
        var gate = new ManualResetEventSlim();
        _gates.Add(gate);
        return gate;
    }

    private static Track Loaded(string path) => new(path) { Title = "读到了", MetadataLoaded = true };

    private static Func<string, Track> StuckOn(ManualResetEventSlim gate) => path =>
    {
        gate.Wait(TimeSpan.FromSeconds(30));
        return Loaded(path);
    };

    private Task<Track?> Read(Track track, Func<string, Track> load) =>
        _reader.ReadAsync(track, load, CancellationToken.None);

    [Fact]
    public async Task AfterThirtySeconds_ItStopsWaiting_AndTheTrackCountsAsRead()
    {
        var track = new Track("慢.flac");
        var read = Read(track, StuckOn(Gate()));

        _time.Advance(Limit - TimeSpan.FromMilliseconds(1));
        Assert.NotSame(read, await Task.WhenAny(read, Task.Delay(200)));
        _time.Advance(TimeSpan.FromMilliseconds(1));

        await Assert.ThrowsAsync<TimeoutException>(() => read);
        Assert.True(track.MetadataLoaded);
        Assert.Equal("慢", track.Title);
    }

    [Fact]
    public async Task ReadsRunOnBackgroundThreadsBelowNormalPriority()
    {
        (bool Background, bool Pool, ThreadPriority Priority) seen = default;

        await Read(new Track("a.mp3"), path =>
        {
            var thread = Thread.CurrentThread;
            seen = (thread.IsBackground, thread.IsThreadPoolThread, thread.Priority);
            return Loaded(path);
        });

        Assert.True(seen.Background);
        Assert.False(seen.Pool);
        // 只有 Windows 上线程优先级有效
        if (OperatingSystem.IsWindows()) Assert.Equal(ThreadPriority.BelowNormal, seen.Priority);
    }

    [Fact]
    public async Task WithFourStuckReads_TheNextIsNotStarted_UntilOneFinishes()
    {
        var gates = Enumerable.Range(0, 4).Select(_ => Gate()).ToArray();
        var stuck = gates.Select((gate, i) => Read(new Track($"{i}.flac"), StuckOn(gate))).ToArray();
        _time.Advance(Limit);
        foreach (var read in stuck) await Assert.ThrowsAsync<TimeoutException>(() => read);

        var fifth = new Track("后面.mp3");
        var started = 0;
        Func<string, Track> load = path =>
        {
            Interlocked.Increment(ref started);
            return Loaded(path);
        };
        Assert.Null(await Read(fifth, load));
        Assert.Equal(0, started);
        // 保持没读过：下次扫描或打开歌单时再读
        Assert.False(fifth.MetadataLoaded);

        gates[0].Set();
        Track? result = null;
        for (var i = 0; i < 500 && result is null; i++)
        {
            await Task.Delay(10);
            result = await Read(fifth, load);
        }
        Assert.Equal("读到了", result?.Title);
        Assert.Equal(1, started);
    }

    /// <summary>几处同时在读、都还没超时的时候也最多 4 个线程：后来的等一个空出来，不是跳过。</summary>
    [Fact]
    public async Task AtMostFourThreads_TheFifthReadWaitsForATurn()
    {
        var gates = Enumerable.Range(0, 4).Select(_ => Gate()).ToArray();
        var running = gates.Select((gate, i) => Read(new Track($"{i}.flac"), StuckOn(gate))).ToArray();
        var started = 0;

        var fifth = Read(new Track("后面.mp3"), path =>
        {
            Interlocked.Increment(ref started);
            return Loaded(path);
        });

        await Task.Delay(1500);
        Assert.False(fifth.IsCompleted);
        Assert.Equal(0, started);
        gates[0].Set();

        Assert.Equal("读到了", (await fifth.WaitAsync(TimeSpan.FromSeconds(5)))?.Title);
        await running[0];
    }

    /// <summary>超时后读取线程出错：没人等这个结果了，回收时不能触发未处理异常。</summary>
    [Fact]
    public async Task FailureAfterTheTimeout_LeavesNoUnobservedException()
    {
        var marker = Guid.NewGuid().ToString("N");
        var unobserved = 0;
        void Record(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.InnerExceptions.Any(x => x.Message == marker)) Interlocked.Increment(ref unobserved);
        }

        TaskScheduler.UnobservedTaskException += Record;
        try
        {
            await TimeOutThenFail(marker);
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.Equal(0, Volatile.Read(ref unobserved));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Record;
        }
    }

    // 单独一个方法：返回后任务和异常才能被回收
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task TimeOutThenFail(string marker)
    {
        var gate = Gate();
        Thread? reading = null;
        var read = Read(new Track("坏.flac"), _ =>
        {
            Volatile.Write(ref reading, Thread.CurrentThread);
            gate.Wait(TimeSpan.FromSeconds(30));
            throw new InvalidOperationException(marker);
        });
        _time.Advance(Limit);
        await Assert.ThrowsAsync<TimeoutException>(() => read);

        gate.Set();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reading) is not null, TimeSpan.FromSeconds(5)));
        Assert.True(reading!.Join(TimeSpan.FromSeconds(5)));
    }
}
