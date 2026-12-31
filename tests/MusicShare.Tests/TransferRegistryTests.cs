using MusicShare.Files;

namespace MusicShare.Tests;

public sealed class TransferRegistryTests
{
    private const string Id = "0123456789abcdef0123456789abcdef";

    private readonly ManualTimeProvider _time = new();

    private (TransferRegistry Registry, Transfer Transfer) Started()
    {
        var registry = new TransferRegistry(_time);
        Assert.Equal(RegisterResult.Started, registry.Register(Id, "s", 10, out var transfer));
        return (registry, transfer!);
    }

    /// <summary>SEC-04：超过 500 条时删记录最多的会话里最旧的，别人的结果还查得到。</summary>
    [Fact]
    public async Task OneSessionFillingTheTable_DoesNotPushOutAnotherSessionsResult()
    {
        var (registry, transfer) = Started();
        registry.Complete(transfer, "saved", "a.mp3");
        registry.End(transfer);

        for (var i = 0; i < 505; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(1));
            await registry.CancelAsync(i.ToString("x32"), "别人");
        }

        Assert.Equal(TransferState.Done, registry.Find(Id, "s")!.State);
        // 最旧的几条是记录最多的那个会话的
        Assert.Null(registry.Find(0.ToString("x32"), "别人"));
        Assert.NotNull(registry.Find(504.ToString("x32"), "别人"));
    }

    /// <summary>收尾中的不能回「已取消」：文件随后还会存下。多久都等它结束。</summary>
    [Fact]
    public async Task CancelDuringCommit_WaitsForTheRealOutcome()
    {
        var (registry, transfer) = Started();
        Assert.True(registry.TryCommit(transfer));

        var cancel = registry.CancelAsync(Id, "s");
        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.NotSame(cancel, await Task.WhenAny(cancel, Task.Delay(200)));

        registry.Complete(transfer, "saved", "a.mp3");
        registry.End(transfer);
        Assert.Equal(TransferState.Done, (await cancel)!.State);
    }

    [Fact]
    public async Task Cancel_DoesNotHangOnAStuckUpload()
    {
        var (registry, transfer) = Started();

        var cancel = registry.CancelAsync(Id, "s");
        Assert.True(transfer.Abort.IsCancellationRequested);
        _time.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(TransferState.Cancelled, (await cancel.WaitAsync(TimeSpan.FromSeconds(2)))!.State);
    }
}
