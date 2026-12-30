using MusicShare.Files;

namespace MusicShare.Tests;

/// <summary>整首有没有被取走（设计 4.12、7.4）。区间一律左闭右开。</summary>
public sealed class ByteCoverageTests
{
    private static ByteCoverage.Part Send(ByteCoverage coverage, long start, long end, long bytes)
    {
        var part = coverage.Begin(start, end);
        coverage.Sent(part, bytes);
        return part;
    }

    private static void Finish(ByteCoverage coverage, long start, long end) =>
        coverage.Complete(Send(coverage, start, end, end - start));

    [Fact]
    public void OneCompleteRequest_IsEnough()
    {
        var coverage = new ByteCoverage(100);

        Finish(coverage, 0, 100);

        Assert.True(coverage.FullyCompleted);
        Assert.Equal(100, coverage.Transferred);
    }

    [Fact]
    public void SegmentsCount_OnlyWhenAllAreComplete()
    {
        var coverage = new ByteCoverage(90);

        Finish(coverage, 30, 60);
        Finish(coverage, 60, 90);
        Assert.False(coverage.FullyCovered);
        Finish(coverage, 0, 30);

        Assert.True(coverage.FullyCompleted);
    }

    [Fact]
    public void AnInterruptedRequest_DoesNotCountByItself()
    {
        var coverage = new ByteCoverage(100);

        coverage.Abort(Send(coverage, 0, 100, 100));

        Assert.False(coverage.FullyCovered);
        Assert.Equal(100, coverage.Transferred);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    [InlineData(60)]
    public void Resuming_CountsWhatCameBeforeTheNewStart(long from)
    {
        var coverage = new ByteCoverage(100);
        coverage.Abort(Send(coverage, 0, 100, 60));

        Finish(coverage, from, 100);

        Assert.False(coverage.FullyCompleted);
        Assert.True(coverage.FullyCovered);
    }

    [Fact]
    public void StartingPastWhatWasSent_ProvesNothing()
    {
        var coverage = new ByteCoverage(100);
        coverage.Abort(Send(coverage, 0, 100, 60));

        Finish(coverage, 61, 100);

        Assert.False(coverage.FullyCovered);
    }

    /// <summary>取消息到得早、断线发现得晚：续传的请求可能比前一个请求的结束先到。</summary>
    [Fact]
    public void Resuming_BeforeTheDisconnectIsNoticed_StillCounts()
    {
        var coverage = new ByteCoverage(100);
        var first = Send(coverage, 0, 100, 60);
        var second = coverage.Begin(40, 100);

        coverage.Abort(first);
        coverage.Sent(second, 60);
        coverage.Complete(second);

        Assert.True(coverage.FullyCovered);
    }

    [Fact]
    public void TheNextSegment_DoesNotProveTheOneBefore()
    {
        var coverage = new ByteCoverage(100);
        coverage.Abort(Send(coverage, 0, 50, 50));

        // 50 是前一段的结尾，不是「中间」
        Finish(coverage, 50, 100);

        Assert.False(coverage.FullyCovered);
    }

    /// <summary>夸克：先有一个整首请求，传一部分就扔掉，再分段取。分段先后到达都一样。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartsAskedForAgain_MustBeSentAgain(bool middleFirst)
    {
        var coverage = new ByteCoverage(90);
        coverage.Abort(Send(coverage, 0, 90, 70));

        var head = middleFirst ? null : coverage.Begin(0, 30);
        var middle = coverage.Begin(30, 60);
        head ??= coverage.Begin(0, 30);
        foreach (var (part, length) in new[] { (middle, 30), (coverage.Begin(60, 90), 30) })
        {
            coverage.Sent(part, length);
            coverage.Complete(part);
        }

        Assert.False(coverage.FullyCovered);
        coverage.Sent(head, 30);
        coverage.Complete(head);
        Assert.True(coverage.FullyCovered);
    }

    [Fact]
    public void AskingAgainForSomethingAlreadyComplete_NeedsItAgain()
    {
        var coverage = new ByteCoverage(100);
        Finish(coverage, 0, 50);
        // 客户端没收全，从 30 接着要
        coverage.Abort(Send(coverage, 30, 50, 5));
        Finish(coverage, 50, 100);

        Assert.False(coverage.FullyCovered);
    }

    [Fact]
    public void ADiscardedRequest_ProvesNothing_AndShowsNoProgress()
    {
        var coverage = new ByteCoverage(100);
        var first = coverage.Begin(0, 100, pending: true);
        coverage.Sent(first, 60);

        Assert.Equal(0, coverage.Transferred);
        var resumed = coverage.Begin(40, 100);
        coverage.Discard(first);
        coverage.Sent(resumed, 60);
        coverage.Complete(resumed);

        Assert.False(coverage.FullyCovered);
        Assert.Equal(60, coverage.Transferred);
    }

    [Fact]
    public void AConfirmedFirstRequest_CountsLikeAnyOther()
    {
        var coverage = new ByteCoverage(100);
        var first = coverage.Begin(0, 100, pending: true);
        coverage.Sent(first, 60);
        coverage.Confirm(first);
        Assert.Equal(60, coverage.Transferred);
        coverage.Abort(first);

        Finish(coverage, 60, 100);

        Assert.True(coverage.FullyCovered);
    }

    /// <summary>
    /// TC-750-162：一开始就请求全部分段、互不重叠，过程中断线、从实际收到的位置续传、放弃。
    /// 手机没取完时不能算取完；取完后必须算取完。
    /// </summary>
    [Fact]
    public void RandomSegmentedDownloads_NeverDisagreeWithThePhone()
    {
        long[] sizes = { 1, 65535, 65536, 65537, 5 * 1024 * 1024 };
        for (var seed = 0; seed < 100_000; seed++)
        {
            var random = new Random(seed);
            var total = sizes[seed % sizes.Length];
            var coverage = new ByteCoverage(total);
            var count = (int)Math.Min(total, random.Next(1, 7));
            var cuts = new SortedSet<long> { 0, total };
            while (cuts.Count <= count) cuts.Add(random.NextInt64(1, total));
            var bounds = cuts.ToArray();

            // 每一段：手机实际收到哪里、当前连接
            var received = bounds[..^1].ToArray();
            var parts = new ByteCoverage.Part?[count];
            var abandoned = new bool[count];
            foreach (var i in Enumerable.Range(0, count).OrderBy(_ => random.Next()))
                parts[i] = coverage.Begin(bounds[i], bounds[i + 1]);

            while (true)
            {
                var open = Enumerable.Range(0, count)
                    .Where(i => !abandoned[i] && received[i] < bounds[i + 1]).ToArray();
                if (open.Length == 0) break;
                var i = open[random.Next(open.Length)];
                var end = bounds[i + 1];
                if (parts[i] is not { } part)
                {
                    // 续传
                    parts[i] = coverage.Begin(received[i], end);
                    continue;
                }

                var left = end - part.Start - part.Sent;
                var chunk = random.Next(3) == 0 ? left : random.NextInt64(left + 1);
                coverage.Sent(part, chunk);
                var sentTo = part.Start + part.Sent;
                // 手机收到的在原来位置和电脑发出的位置之间
                received[i] = random.Next(2) == 0 ? sentTo : random.NextInt64(received[i], sentTo + 1);
                if (sentTo == end && received[i] == end)
                {
                    coverage.Complete(part);
                    parts[i] = null;
                }
                else if (random.Next(3) == 0)
                {
                    coverage.Abort(part);
                    parts[i] = null;
                    abandoned[i] = random.Next(8) == 0;
                }

                var phoneHasAll = Enumerable.Range(0, count).All(n => received[n] == bounds[n + 1]);
                Assert.False(coverage.FullyCovered && !phoneHasAll, $"误记为取完，种子 {seed}");
            }

            if (Enumerable.Range(0, count).All(n => received[n] == bounds[n + 1]))
                Assert.True(coverage.FullyCovered, $"取完了却没记上，种子 {seed}");
        }
    }
}
