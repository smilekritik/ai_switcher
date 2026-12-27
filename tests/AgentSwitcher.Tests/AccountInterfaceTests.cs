using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.Tests;

public sealed class AccountInterfaceTests
{
    private static AccountRowViewModel Row(string name, double? hours, double? week, bool active = false, string note = "")
    {
        var now = DateTimeOffset.UtcNow;
        var profile = new AccountProfile(Guid.NewGuid(), name, "", note, "#176BCE", name, AccountStatus.Available,
            active, now, active ? now : null, now);
        return new AccountRowViewModel(profile, new UsageSnapshot(profile.Id,
            [new("hourly", 18000, hours, now.AddHours(2), QuotaSource.Automatic),
             new("weekly", 604800, week, now.AddDays(1), QuotaSource.Automatic)], now, true, "ok", "plus"), english: true);
    }

    [Theory]
    [InlineData(AccountSortModes.FiveHour, "CBADE")]
    [InlineData(AccountSortModes.Weekly, "ACBDE")]
    [InlineData(AccountSortModes.Name, "ABCDE")]
    [InlineData(AccountSortModes.Recent, "ABCDE")]
    [InlineData(AccountSortModes.ActiveFirst, "AEBCD")]
    public void CardsAndTrayUseTheSameOrder(string mode, string expected)
    {
        var rows = new[] { Row("E", 100, 0), Row("A", 20, 90, true), Row("B", 85, 10), Row("D", 0, 5), Row("C", 85, 75) };
        var cards = AccountOrdering.Sort(rows, mode);
        var tray = TrayMenuDataBuilder.Build(rows, true, true, true, true, false, false, false, false, null, true, mode);
        Assert.Equal(expected, string.Concat(cards.Select(x => x.Profile.DisplayName)));
        Assert.Equal(expected, string.Concat(Assert.Single(tray.Sections).Accounts.Select(x => x.DisplayName)));
    }

    [Fact]
    public void TrayOmitsZeroDurationInsteadOfRenderingAnUnavailableForecast()
    {
        var row = Row("Research", 0, 36);
        var analysis = new WindowActiveBurnAnalysis(row.Profile.Id, "Research", AccountProvider.Codex, "hourly",
            "5h", 0, null, [], 15, 1200, 30, 30, TimeSpan.Zero, ForecastConfidence.High, "",
            30, ForecastSource.RecentAccount);
        var estimate = new AccountForecastViewModel(analysis, "5h", true);
        Assert.False(estimate.HasRemainingEstimate);
        var positive = new AccountForecastViewModel(analysis with { ActiveWorkRemaining = TimeSpan.FromMinutes(1) }, "5h", true);
        Assert.True(positive.HasRemainingEstimate);
    }

    [Fact]
    public void IncompleteLimitsFollowUsablePairs()
    {
        var rows = new[] { Row("A", null, null), Row("B", 100, null), Row("C", 1, 1), Row("D", 0, 15) };
        Assert.Equal("CBDA", string.Concat(AccountOrdering.Sort(rows, new AppSettings().AccountSort).Select(r => r.Profile.DisplayName)));
        Assert.Equal(AccountSortModes.FiveHour, AccountSortModes.Normalize("Recommended"));
    }

    [Fact]
    public void SubscriptionDateUsesCalendarDaysAndManualOverride()
    {
        var row = Row("A", 20, 70, note: $"subscription_date={DateTime.Today.AddDays(4):yyyy-MM-dd};subscription_until=2000-01-01;reset_credits=2");
        Assert.Equal("Subscription · 4 days left", row.SubscriptionRemaining);
        Assert.Equal("↻ Resets 2", row.ResetCreditsText);
        Assert.Equal("Subscription date unknown", Row("B", 90, 90).SubscriptionRemaining);
        Assert.Equal("Subscription date unknown", Row("C", 90, 90, note: "subscription_date=2000-01-01").SubscriptionRemaining);
        Assert.Equal("Subscription · 4 days left", Row("D", 90, 90,
            note: $"subscription_date=2000-01-01;subscription_until={DateTime.Today.AddDays(4):yyyy-MM-dd}T12:00:00").SubscriptionRemaining);
    }

    [Fact]
    public void StaleAutomaticDateDoesNotMarkPaidAccountExpired()
    {
        var row = Row("Plus", 0, 84, note: "subscription_until=2000-01-01T11:48:33Z");
        Assert.True(row.IsPaidPlan);
        Assert.Equal("Subscription date unknown", row.SubscriptionRemaining);
        Assert.False(row.HasSubscriptionDate);
        Assert.Empty(row.DurationText);
        Assert.Equal(SubscriptionTone.Neutral, row.DurationTone);

        var usage = new UsageSnapshot(row.Profile.Id, [], DateTimeOffset.UtcNow, true, "ok", "plus",
            SubscriptionUntil: DateTimeOffset.Now.AddDays(-2));
        var localized = new AccountRowViewModel(row.Profile, usage, english: false);
        Assert.Equal("Срок подписки неизвестен", localized.SubscriptionLabel);
        var renewed = new AccountRowViewModel(row.Profile, usage with { SubscriptionUntil = DateTimeOffset.Now.AddDays(15) }, english: true);
        Assert.Equal("15 days left", renewed.DurationText);
        var free = new AccountRowViewModel(row.Profile, usage with { PlanType = "free" }, english: true);
        Assert.Equal("Free plan", free.SubscriptionLabel);
    }

    [Theory]
    [InlineData(31, SubscriptionTone.Green, "31 день")]
    [InlineData(15, SubscriptionTone.Green, "15 дней")]
    [InlineData(14, SubscriptionTone.Amber, "14 дней")]
    [InlineData(11, SubscriptionTone.Amber, "11 дней")]
    [InlineData(8, SubscriptionTone.Amber, "8 дней")]
    [InlineData(7, SubscriptionTone.Orange, "7 дней")]
    [InlineData(4, SubscriptionTone.Orange, "4 дня")]
    [InlineData(3, SubscriptionTone.Red, "3 дня")]
    [InlineData(1, SubscriptionTone.Red, "1 день")]
    [InlineData(0, SubscriptionTone.Red, "Истекает сегодня")]
    [InlineData(-1, SubscriptionTone.Red, "Истекла")]
    public void SubscriptionBadgeUsesCalendarDays(int days, SubscriptionTone tone, string label)
    {
        var profile = Row("A", 80, 90, note: $"subscription_date={DateTime.Today.AddDays(days):yyyy-MM-dd}").Profile;
        var row = new AccountRowViewModel(profile, null, english: false);
        Assert.True(row.HasSubscriptionDate);
        Assert.Equal(tone, row.DurationTone);
        Assert.Equal(label, row.DurationText);
    }

    [Fact]
    public void MissingSubscriptionDateHasNoCountdown()
    {
        var row = Row("B", 90, 90);
        Assert.False(row.HasSubscriptionDate);
        Assert.Equal(SubscriptionTone.Neutral, row.DurationTone);
        Assert.Empty(row.DurationText);
    }

    [Fact]
    public void SystemThemeFallsBackToDarkAndManualChoiceWins()
    {
        Assert.Equal("Light", ThemeService.Resolve("System", () => 1));
        Assert.Equal("Dark", ThemeService.Resolve("System", () => 0));
        Assert.Equal("Dark", ThemeService.Resolve("System", () => null));
        Assert.Equal("Dark", ThemeService.Resolve("System", () => throw new UnauthorizedAccessException()));
        Assert.Equal("Light", ThemeService.Resolve("Light", () => throw new InvalidOperationException()));
        Assert.Equal("Dark", ThemeService.Resolve("Dark", () => 1));
    }

    [Fact]
    public void SeparateCodexUsesStablePerAccountPathsWithoutChangingParentEnvironment()
    {
        var original = Environment.GetEnvironmentVariable("CODEX_HOME");
        var id = Guid.NewGuid();
        var first = SeparateCodex.CreateStartInfo(@"C:\Program Files\Codex.exe", @"C:\Test Space", id);
        var next = SeparateCodex.CreateStartInfo(first.FileName, @"C:\Test Space", id);
        var other = SeparateCodex.CreateStartInfo(first.FileName, @"C:\Test Space", Guid.NewGuid());
        Assert.False(first.UseShellExecute);
        Assert.Equal(original, Environment.GetEnvironmentVariable("CODEX_HOME"));
        Assert.Equal(first.Environment["CODEX_HOME"], next.Environment["CODEX_HOME"]);
        Assert.NotEqual(first.Environment["CODEX_HOME"], other.Environment["CODEX_HOME"]);
        Assert.Equal("--user-data-dir=" + first.Environment["CODEX_ELECTRON_USER_DATA_PATH"], Assert.Single(first.ArgumentList));
        Assert.NotEqual(first.ArgumentList[0], other.ArgumentList[0]);
    }
}
