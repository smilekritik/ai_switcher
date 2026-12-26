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
        Assert.Equal("Subscription expired", Row("C", 90, 90, note: "subscription_until=2000-01-01").SubscriptionRemaining);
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
