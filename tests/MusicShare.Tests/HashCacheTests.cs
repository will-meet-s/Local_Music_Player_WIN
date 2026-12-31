using System.Runtime.CompilerServices;
using MusicShare.Files;

namespace MusicShare.Tests;

public sealed class HashCacheTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    /// <summary>
    /// SEC-06：调用方取消以后没人再等这个任务，后台线程给它设的异常要当场标记为已处理。
    /// 否则回收时触发 <see cref="TaskScheduler.UnobservedTaskException"/>，主程序把它记成崩溃日志。
    /// </summary>
    [Fact]
    public async Task CancelledHash_LeavesNoUnobservedException()
    {
        using var cancel = new CancellationTokenSource();
        var unobserved = 0;
        void Record(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            // 这个事件是全进程的，只认本用例取消产生的
            if (e.Exception.InnerExceptions.OfType<OperationCanceledException>()
                .Any(x => x.CancellationToken == cancel.Token))
                Interlocked.Increment(ref unobserved);
        }

        TaskScheduler.UnobservedTaskException += Record;
        try
        {
            await CancelOneQueuedHash(cancel);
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

    // 单独一个方法：返回后任务和它的异常才能被回收
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task CancelOneQueuedHash(CancellationTokenSource cancel)
    {
        using var cache = new HashCache(Path.Combine(_folder.Path, "data"));
        // 计算线程只有一个：先让它忙在大文件上，第二个任务排着队时取消
        var busy = cache.GetAsync(Sized("大.bin", 64 * 1024 * 1024), CancellationToken.None);
        var cancelled = cache.GetAsync(Sized("取消.bin", 1), cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await busy;
        // 排在后面的算完了，说明取消的那个任务已经处理过
        await cache.GetAsync(Sized("之后.bin", 1), CancellationToken.None);
    }

    private FileInfo Sized(string name, int size)
    {
        var path = Path.Combine(_folder.Path, name);
        using (var stream = File.Create(path)) stream.SetLength(size);
        return new FileInfo(path);
    }
}
