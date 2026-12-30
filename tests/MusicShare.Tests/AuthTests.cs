using System.Net;
using MusicShare.Auth;

namespace MusicShare.Tests;

public sealed class AuthTests
{
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);

    private readonly ManualTimeProvider _time = new();

    private static IPAddress Device(int n) => IPAddress.Parse($"192.168.1.{n}");

    private static LoginOutcome Wrong(LoginLimiter limiter, int device) => limiter.Attempt(Device(device), () => false);

    private static LoginOutcome Right(LoginLimiter limiter, int device) => limiter.Attempt(Device(device), () => true);

    [Fact]
    public void AccessCode_IsSixDigits_AndChanges()
    {
        var codes = Enumerable.Range(0, 20).Select(_ => AccessCode.Generate()).ToArray();

        Assert.All(codes, c => Assert.Matches("^[0-9]{6}$", c.Value));
        Assert.True(codes.Select(c => c.Value).Distinct().Count() > 1);
    }

    [Fact]
    public void AccessCode_MatchesOnlyItself()
    {
        var code = AccessCode.Generate();
        var other = code.Value[..5] + (code.Value[5] == '0' ? '1' : '0');

        Assert.True(code.Matches(code.Value));
        Assert.False(code.Matches(other));
        Assert.False(code.Matches(code.Value[..5]));
        Assert.False(code.Matches(code.Value + "0"));
        Assert.False(code.Matches(""));
    }

    [Theory]
    [InlineData("482913", true)]
    [InlineData("000000", true)]
    [InlineData("48291", false)]
    [InlineData("4829130", false)]
    [InlineData("48291a", false)]
    [InlineData("４８２９１３", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AccessCodeFormat(string? text, bool valid) => Assert.Equal(valid, AccessCode.IsWellFormed(text));

    [Fact]
    public void Sessions_OnlyIssuedTokensAreValid()
    {
        var store = new SessionStore();
        var token = store.Create();

        Assert.Matches("^[0-9A-F]{64}$", token);
        Assert.True(store.IsValid(token));
        Assert.False(store.IsValid(null));
        Assert.False(store.IsValid(""));
        Assert.False(store.IsValid(new string('0', 64)));
        Assert.False(store.IsValid(token.ToLowerInvariant()));
        Assert.False(new SessionStore().IsValid(token));
    }

    [Fact]
    public void Sessions_KeepAtMostOneHundred_DroppingTheOldest()
    {
        var store = new SessionStore();
        var tokens = Enumerable.Range(0, 101).Select(_ => store.Create()).ToArray();

        Assert.False(store.IsValid(tokens[0]));
        Assert.All(tokens.Skip(1), t => Assert.True(store.IsValid(t)));
    }

    // TC-750-042
    [Fact]
    public void FourWrongThenRight_IsAccepted_AndTheCountStartsOver()
    {
        var limiter = new LoginLimiter(_time);
        for (var i = 4; i >= 1; i--) Assert.Equal(new LoginOutcome(LoginResult.Wrong, i, TimeSpan.Zero), Wrong(limiter, 2));

        Assert.Equal(LoginResult.Accepted, Right(limiter, 2).Result);

        Assert.Equal(4, Wrong(limiter, 2).Remaining);
    }

    // TC-750-042
    [Fact]
    public void FifthWrong_LocksThatDeviceForFiveMinutes()
    {
        var limiter = new LoginLimiter(_time);
        for (var i = 0; i < 4; i++) Wrong(limiter, 2);

        Assert.Equal(new LoginOutcome(LoginResult.Locked, 0, FiveMinutes), Wrong(limiter, 2));
        Assert.Equal(LoginResult.Locked, Right(limiter, 2).Result);
        Assert.Equal(LoginResult.Accepted, Right(limiter, 3).Result);

        _time.Advance(FiveMinutes - OneSecond);
        Assert.Equal(new LoginOutcome(LoginResult.Locked, 0, OneSecond), Right(limiter, 2));

        _time.Advance(OneSecond);
        Assert.Equal(4, Wrong(limiter, 2).Remaining);
        Assert.Equal(LoginResult.Accepted, Right(limiter, 2).Result);
    }

    [Fact]
    public void WhileLocked_TheCodeIsNotEvenChecked()
    {
        var limiter = new LoginLimiter(_time);
        for (var i = 0; i < 5; i++) Wrong(limiter, 2);
        var checks = 0;

        limiter.Attempt(Device(2), () => { checks++; return true; });

        Assert.Equal(0, checks);
    }

    /// <summary>TC-750-044、145。</summary>
    [Fact]
    public void ThirtyWrongWithinTenMinutes_RefusesEveryDeviceForTenMinutes()
    {
        var limiter = new LoginLimiter(_time);
        for (var device = 2; device < 8; device++)
            for (var i = 0; i < 5; i++)
                Wrong(limiter, device);

        Assert.Equal(new LoginOutcome(LoginResult.Locked, 0, TenMinutes), Right(limiter, 8));

        _time.Advance(TenMinutes - OneSecond);
        Assert.Equal(LoginResult.Locked, Right(limiter, 9).Result);

        _time.Advance(OneSecond);
        Assert.Equal(LoginResult.Accepted, Right(limiter, 9).Result);
        Assert.Equal(4, Wrong(limiter, 10).Remaining);
    }

    [Fact]
    public void WrongAttemptsOlderThanTenMinutes_DoNotCountTowardsTheGlobalLimit()
    {
        var limiter = new LoginLimiter(_time);
        for (var device = 2; device < 31; device++) Wrong(limiter, device);   // 29 次

        _time.Advance(TenMinutes);
        Wrong(limiter, 40);

        Assert.Equal(LoginResult.Accepted, Right(limiter, 41).Result);
    }

    [Fact]
    public async Task ConcurrentGuesses_CannotGetPastTheLimit()
    {
        var limiter = new LoginLimiter(_time);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => Task.Run(() => Wrong(limiter, 2))));

        Assert.Equal(4, outcomes.Count(o => o.Result == LoginResult.Wrong));
        Assert.Equal(96, outcomes.Count(o => o.Result == LoginResult.Locked));
    }
}
