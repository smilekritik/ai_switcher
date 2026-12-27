using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.Tests;

public sealed class WindowAutomationTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _time = new();
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("AgentSwitcher-auto-test-");
    private readonly WindowAutomation _auto;
    private readonly AccountProfile _a;
    private readonly AccountProfile _b;
    private readonly NotificationEventDetector _detector = new();

    public WindowAutomationTests()
    {
        _auto = Create();
        _auto.SetEnabled(true);
        _a = new(Guid.NewGuid(), "A", "", "", "", "a", AccountStatus.Available, false, _time.Now, null, _time.Now);
        _b = _a with { Id = Guid.NewGuid(), DisplayName = "B" };
    }

    private WindowAutomation Create()
    {
        var result = new WindowAutomation(_root.FullName, _time);
        result.Load();
        return result;
    }

    private UsageSnapshot Usage(AccountProfile profile, double left, DateTimeOffset? due, double weekly = 88,
        int credits = 0, QuotaSource source = QuotaSource.Automatic) =>
        new(profile.Id, [new("hourly", 18000, left, due, source),
            new("weekly", 604800, weekly, _time.Now.AddDays(6), source)], _time.Now, true, "", "plus", credits);

    private UsageRefreshResult Observe(AccountProfile p, UsageSnapshot? before, UsageSnapshot after)
    {
        var result = new UsageRefreshResult(p, before, after, p.Status, p.Status, before?.ResetCreditsAvailable);
        _auto.Observe(result, _detector.Detect(result));
        return result;
    }

    private UsageRefreshResult Reset(AccountProfile p, bool early = false, double weekly = 88, bool redeemed = false)
    {
        var previous = Usage(p, 0, _time.Now.AddMinutes(early ? 110 : 1), weekly, redeemed ? 1 : 0);
        Observe(p, null, previous);
        _time.Now = _time.Now.AddMinutes(2);
        return Observe(p, previous, Usage(p, 100, _time.Now.AddHours(5), weekly));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ScheduledFreeAndRedeemedResetsAreClaimedOnceAcrossRestarts(bool early, bool redeemed)
    {
        var result = Reset(_a, early, redeemed: redeemed);
        var reset = Assert.IsType<WindowReset>(_auto.Next().Reset);
        Assert.Contains(early ? "UnscheduledReset" : "ScheduledReset", reset.Key);
        Assert.True(_auto.Reserve(reset, _a, result.Current!));
        Assert.False(_auto.Reserve(reset, _a, result.Current!));
        var restarted = Create();
        restarted.Observe(result, _detector.Detect(result));
        Assert.Null(restarted.Next().Reset);
        Assert.Null(_auto.Next().Reset);
    }

    [Fact]
    public void FreshInstallationIsOffAndEnablingIncludesAllAccounts()
    {
        var clean = new WindowAutomation(_root.FullName, _time);
        Assert.False(clean.Enabled);
        clean.SetEnabled(true);
        Assert.True(clean.Included(_a.Id));
        Assert.True(clean.Included(_b.Id));
    }

    [Fact]
    public void TwoAccountsCanResetIndependentlyAndTheNextWindowIsEligible()
    {
        var first = Reset(_a);
        var second = Reset(_b);
        var reset = _auto.Next().Reset!;
        Assert.True(_auto.Reserve(reset, _a, first.Current!));
        Assert.True(_auto.Reserve(_auto.Next().Reset!, _b, second.Current!));
        _time.Now = _time.Now.AddHours(5);
        var again = Reset(_a);
        Assert.True(_auto.Reserve(_auto.Next().Reset!, _a, again.Current!));
    }

    [Fact]
    public void GlobalOffAndAccountExclusionsPersistAndCancelQueuedWork()
    {
        var result = Reset(_a);
        var job = _auto.Next().Reset!;
        _auto.SetIncluded(_a.Id, false);
        Assert.False(_auto.Reserve(job, _a, result.Current!));
        Reset(_a, true);
        Assert.Null(_auto.Next().Reset);
        Reset(_b, true);
        Assert.Equal(_b.Id, _auto.Next().Reset!.ProfileId);
        _auto.SetEnabled(false);
        Assert.Null(_auto.Next().Reset);
        var restored = Create();
        Assert.False(restored.Enabled);
        Assert.False(restored.Included(_a.Id));
        Assert.True(restored.Included(_b.Id));
        restored.SetEnabled(true);
        Assert.False(restored.Included(_a.Id));
        Assert.Null(restored.Next().Reset);
        restored.SetIncluded(_a.Id, true);
        Assert.True(Create().Included(_a.Id));
    }

    [Fact]
    public void WeeklyOrNewCreditWithoutFiveHourRefillDoesNotSend()
    {
        var due = _time.Now.AddHours(2);
        var previous = Usage(_a, 25, due, 0);
        Observe(_a, null, previous);
        _time.Now = _time.Now.AddMinutes(1);
        Observe(_a, previous, Usage(_a, 25, due, 100, 1));
        Assert.Null(_auto.Next().Reset);
    }

    [Fact]
    public void OnlyTheDueAccountIsCheckedAndTheClockAloneCannotSend()
    {
        Observe(_a, null, Usage(_a, 80, _time.Now.AddMinutes(1)));
        Observe(_b, null, Usage(_b, 80, _time.Now.AddHours(2)));
        _time.Now = _time.Now.AddMinutes(2);
        var next = _auto.Next();
        Assert.Equal(_a.Id, next.Check);
        Assert.Null(next.Reset);
        Assert.Null(_auto.Next().Check);
    }

    [Fact]
    public void AFullWindowWithAStableDeadlineCanRollOverWithoutPercentageGain()
    {
        var first = Usage(_a, 100, _time.Now.AddMinutes(20));
        Observe(_a, null, first);
        Assert.Null(_auto.Next().Reset);
        _time.Now = _time.Now.AddMinutes(21);
        Observe(_a, first, Usage(_a, 100, _time.Now.AddHours(5)));
        Assert.Equal(_a.Id, _auto.Next().Reset!.ProfileId);
    }

    [Fact]
    public void NoSendOnPausedOtherProvidersOrEmptyWeekly()
    {
        Reset(_a with { IsPaused = true });
        Reset(_b with { Provider = AccountProvider.Claude });
        Reset(_a, weekly: 0);
        Assert.Null(_auto.Next().Reset);
    }

    [Fact]
    public void ManualSendCancelsTheQueuedReset()
    {
        var result = Reset(_a);
        var job = _auto.Next().Reset!;
        _auto.ManualSend(_a.Id);
        Assert.False(_auto.Reserve(job, _a, result.Current!));
        Assert.Null(_auto.Next().Reset);
    }

    [Fact]
    public async Task DisabledBetweenThreadAndTurnDoesNotSend()
    {
        var result = Reset(_a);
        var job = _auto.Next().Reset!;
        using var output = new StringWriter();
        using var input = new StringReader("""{"id":1,"result":{"model":"luna","modelProvider":"openai","thread":{"id":"a"}}}""");
        var protocol = new CodexWindowProtocol(input, output, "empty");
        await Assert.ThrowsAsync<WindowSkippedException>(() => protocol.SendOneAsync("luna", default, () =>
        {
            _auto.SetEnabled(false);
            return Task.FromResult(_auto.Reserve(job, _a, result.Current!));
        }));
        Assert.DoesNotContain("turn/start", output.ToString());
    }

    public void Dispose() => _root.Delete(true);
}
