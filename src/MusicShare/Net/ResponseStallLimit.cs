using System.Buffers;
using System.IO.Pipelines;

namespace MusicShare.Net;

/// <summary>
/// 对方多久收不走内容就断开这个连接（SEC-01、设计 4.9）。放在 <c>connection.Features</c> 里，发大文件的接口按需要调大。
/// </summary>
internal sealed class ResponseStallLimit
{
    public static readonly TimeSpan Default = TimeSpan.FromSeconds(15);

    public TimeSpan Value = Default;
}

/// <summary>
/// 包住连接的发送端：写不下去超过 <see cref="ResponseStallLimit"/> 就断开。套在 TLS 下面，
/// 所以对所有响应都有效，包括网页文件和没有内容的 404；Kestrel 自带的最低速率限制做不到。
/// </summary>
internal sealed class StallLimitedPipe : PipeWriter, IDuplexPipe, IDisposable
{
    private readonly PipeWriter _inner;
    private readonly ResponseStallLimit _limit;
    private readonly ITimer _timer;

    public StallLimitedPipe(IDuplexPipe transport, ResponseStallLimit limit, TimeProvider time, Action abort)
    {
        Input = transport.Input;
        _inner = transport.Output;
        _limit = limit;
        _timer = time.CreateTimer(_ => abort(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public PipeReader Input { get; }

    public PipeWriter Output => this;

    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        var flush = _inner.FlushAsync(cancellationToken);
        // 立即完成说明缓冲还没满，不用计时
        return flush.IsCompleted ? flush : TimedAsync(flush);
    }

    private async ValueTask<FlushResult> TimedAsync(ValueTask<FlushResult> flush)
    {
        _timer.Change(_limit.Value, Timeout.InfiniteTimeSpan);
        try
        {
            return await flush.ConfigureAwait(false);
        }
        finally
        {
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    public override void Advance(int bytes) => _inner.Advance(bytes);

    public override Memory<byte> GetMemory(int sizeHint = 0) => _inner.GetMemory(sizeHint);

    public override Span<byte> GetSpan(int sizeHint = 0) => _inner.GetSpan(sizeHint);

    public override void CancelPendingFlush() => _inner.CancelPendingFlush();

    public override void Complete(Exception? exception = null) => _inner.Complete(exception);

    public override ValueTask CompleteAsync(Exception? exception = null) => _inner.CompleteAsync(exception);

    public override bool CanGetUnflushedBytes => _inner.CanGetUnflushedBytes;

    public override long UnflushedBytes => _inner.UnflushedBytes;

    public void Dispose() => _timer.Dispose();
}
