using MusicShare.Net;

namespace MusicShare.Tests;

public sealed class LogLimiterTests
{
    private readonly ManualTimeProvider _time = new();

    [Fact]
    public void SameKey_IsAllowedOncePerMinute()
    {
        var limiter = new LogLimiter(_time);

        Assert.True(limiter.Allow("a"));
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.False(limiter.Allow("a"));
        Assert.True(limiter.Allow("b"));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(limiter.Allow("a"));
    }

    /// <summary>记住的个数有上限，满了清空重来。</summary>
    [Fact]
    public void RemembersAtMost256Keys()
    {
        var limiter = new LogLimiter(_time);
        for (var i = 0; i < 256; i++) Assert.True(limiter.Allow($"{i}"));
        Assert.False(limiter.Allow("0"));

        Assert.True(limiter.Allow("256"));
        Assert.True(limiter.Allow("0"));
    }
}
