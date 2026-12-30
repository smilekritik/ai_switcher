using System;
using System.Collections.Generic;
using System.Linq;
using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class TrayMenuTests
{
    private static AccountRowViewModel CreateRow(
        string name,
        string email,
        AccountProvider provider,
        AccountStatus status,
        bool isCurrentlyUsed,
        string? planType = null,
        UsageSnapshot? usage = null,
        bool showFullEmail = false,
        bool isEnglish = true,
        bool isPaused = false)
    {
        var now = DateTimeOffset.UtcNow;
        var note = !string.IsNullOrWhiteSpace(planType) ? $"plan={planType}" : "";
        var profileId = Guid.NewGuid();
        if (usage is null && !string.IsNullOrWhiteSpace(planType))
        {
            usage = new UsageSnapshot(profileId, [], now, true, "OK", PlanType: planType);
        }
        var profile = new AccountProfile(profileId, name, email, note, "#176BCE", "fp-" + name, status, isCurrentlyUsed, now, null, now, provider, IsPaused: isPaused || status == AccountStatus.Paused);
        return new AccountRowViewModel(profile, usage, isEnglish, apiActive: false, showFullEmail: showFullEmail);
    }

    [Fact]
    public void SkydiveShowsIndependentTrialMinutesOnlyWhenEnabled()
    {
        var now = DateTimeOffset.UtcNow;
        var usage = new UsageSnapshot(Guid.NewGuid(), [
            new("hourly", 18000, 68, now.AddHours(1), QuotaSource.Automatic),
            new("weekly", 604800, 79, now.AddDays(1), QuotaSource.Automatic)
        ], now, true, "OK", Skydive: new SkydiveTrial(75, null));
        var row = CreateRow("demo", "", AccountProvider.Codex, AccountStatus.Active, true, usage: usage);
        var claude = CreateRow("other", "", AccountProvider.Claude, AccountStatus.Active, true, usage: usage);
        Assert.Null(claude.Skydive);
        Assert.Equal(75, row.Skydive!.Progress);
        Assert.Contains("45 of 60 min left", row.Skydive.Text);
        IEnumerable<string> Lines(bool enabled) => TrayMenuDataBuilder.Build([row, claude], true, true, true,
            true, true, false, false, false, null, true, showSkydiveLimits: enabled)
            .Sections.SelectMany(s => s.Accounts).SelectMany(a => a.SubItems).Select(s => s.Text);
        Assert.DoesNotContain(Lines(false), s => s.Contains("Skydive"));
        Assert.Equal(row.Skydive.IsCurrent ? 1 : 0, Lines(true).Count(s => s.Contains("Skydive")));
        row.Skydive.Tick(SkydiveTrial.EndsAt);
        Assert.DoesNotContain(Lines(true), s => s.Contains("Skydive"));
    }

    [Fact]
    public void TrayMenu_StatusRepresentation_ActiveAccountShowsCheckmarkAndPlan()
    {
        var row = CreateRow("kritik", "kritik@example.com", AccountProvider.Codex, AccountStatus.Active, isCurrentlyUsed: true, planType: "plus", isEnglish: true);
        var data = TrayMenuDataBuilder.Build(
            [row],
            showCodex: true,
            showClaude: true,
            showAntigravity: true,
            antigravityShowGemini: true,
            antigravityShowClaude: true,
            showFullEmail: false,
            autoFailoverEnabled: false,
            isRefreshing: false,
            switchingTargetName: null,
            isEnglish: true);

        var section = Assert.Single(data.Sections);
        Assert.Equal(AccountProvider.Codex, section.Provider);
        var acc = Assert.Single(section.Accounts);
        Assert.Equal("✓  kritik · Plus", acc.MenuItemTitle);
    }

    [Fact]
    public void TrayMenu_StatusRepresentation_RateLimitedShowsLimitReached()
    {
        var row = CreateRow("kritik", "kritik@example.com", AccountProvider.Codex, AccountStatus.RateLimited, isCurrentlyUsed: false, planType: "plus", isEnglish: true);
        var data = TrayMenuDataBuilder.Build(
            [row],
            showCodex: true,
            showClaude: true,
            showAntigravity: true,
            antigravityShowGemini: true,
            antigravityShowClaude: true,
            showFullEmail: false,
            autoFailoverEnabled: false,
            isRefreshing: false,
            switchingTargetName: null,
            isEnglish: true);

        var section = Assert.Single(data.Sections);
        var acc = section.Accounts[0];
        Assert.Equal("     kritik · Plus", acc.MenuItemTitle);
        Assert.Equal(AccountStatus.RateLimited, acc.Status);
        Assert.Contains(acc.SubItems, s => s.Text.Contains("Limit reached", StringComparison.OrdinalIgnoreCase) || s.Text.Contains("Лимит исчерпан", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TrayMenu_StatusRepresentation_ReauthRequiredShowsSignInRequired()
    {
        var row = CreateRow("kritik", "kritik@example.com", AccountProvider.Claude, AccountStatus.ReauthRequired, isCurrentlyUsed: false, planType: "pro", isEnglish: true);
        var data = TrayMenuDataBuilder.Build(
            [row],
            showCodex: true,
            showClaude: true,
            showAntigravity: true,
            antigravityShowGemini: true,
            antigravityShowClaude: true,
            showFullEmail: false,
            autoFailoverEnabled: false,
            isRefreshing: false,
            switchingTargetName: null,
            isEnglish: true);

        var section = Assert.Single(data.Sections);
        Assert.Equal(AccountProvider.Claude, section.Provider);
        var acc = section.Accounts[0];
        Assert.Equal("     kritik · sign-in required", acc.MenuItemTitle);
    }

    [Fact]
    public void TrayMenu_HidesDisabledAccountsIncludingLegacyPausedStatus()
    {
        var row = CreateRow("kritik", "kritik@example.com", AccountProvider.Antigravity, AccountStatus.Paused, isCurrentlyUsed: false, isEnglish: true);
        var disabled = new AccountRowViewModel(row.Profile with { Status = AccountStatus.Available, IsPaused = true }, null);
        var data = TrayMenuDataBuilder.Build(
            [row, disabled],
            showCodex: true,
            showClaude: true,
            showAntigravity: true,
            antigravityShowGemini: true,
            antigravityShowClaude: true,
            showFullEmail: false,
            autoFailoverEnabled: false,
            isRefreshing: false,
            switchingTargetName: null,
            isEnglish: true);

        Assert.Empty(data.Sections);
    }

    [Fact]
    public void TrayMenu_Privacy_RespectsShowFullEmailAddresses()
    {
        var rowMasked = CreateRow("User", "developer@company.com", AccountProvider.Codex, AccountStatus.Available, isCurrentlyUsed: false, showFullEmail: false);
        var dataMasked = TrayMenuDataBuilder.Build([rowMasked], true, true, true, true, true, showFullEmail: false, false, false, null, true);
        Assert.Equal("de***@company.com", dataMasked.Sections[0].Accounts[0].MaskedEmail);

        var rowFull = CreateRow("User", "developer@company.com", AccountProvider.Codex, AccountStatus.Available, isCurrentlyUsed: false, showFullEmail: true);
        var dataFull = TrayMenuDataBuilder.Build([rowFull], true, true, true, true, true, showFullEmail: true, false, false, null, true);
        Assert.Equal("developer@company.com", dataFull.Sections[0].Accounts[0].MaskedEmail);
    }

    [Fact]
    public void TrayMenu_Freshness_CachedQuotaIncludesCachedMarker()
    {
        var now = DateTimeOffset.UtcNow;
        var usage = new UsageSnapshot(
            Guid.NewGuid(),
            [new QuotaWindow("5 hour", 18000, 100, now.AddHours(2), QuotaSource.Cached)],
            now.AddMinutes(-10),
            true,
            "OK");

        var row = CreateRow("Work", "w@test.com", AccountProvider.Codex, AccountStatus.Available, isCurrentlyUsed: false, usage: usage, isEnglish: true);
        var data = TrayMenuDataBuilder.Build([row], true, true, true, true, true, false, false, false, null, isEnglish: true);

        var subItem = Assert.Single(data.Sections[0].Accounts[0].SubItems);
        Assert.Contains("· cached", subItem.Text);
    }

    [Fact]
    public void TrayMenu_SwitchProgress_PopulatesSwitchingTarget()
    {
        var row1 = CreateRow("mulder1", "m1@test.com", AccountProvider.Codex, AccountStatus.Available, false);
        var row2 = CreateRow("mulder2", "m2@test.com", AccountProvider.Codex, AccountStatus.Available, false);

        var data = TrayMenuDataBuilder.Build(
            [row1, row2],
            true, true, true, true, true, false, false, false,
            switchingTargetName: "mulder2",
            isEnglish: true);

        Assert.Equal("mulder2", data.SwitchingTargetName);
    }

    [Fact]
    public void TrayMenu_AutoFailoverIndicator_ShowsWhenEnabled()
    {
        var row = CreateRow("User", "u@test.com", AccountProvider.Codex, AccountStatus.Available, false);
        var dataOn = TrayMenuDataBuilder.Build([row], true, true, true, true, true, false, autoFailoverEnabled: true, false, null, isEnglish: true);
        Assert.True(dataOn.AutoFailoverEnabled);
        Assert.Equal("⚡ Auto-Failover: On", dataOn.AutoFailoverText);

        var dataOff = TrayMenuDataBuilder.Build([row], true, true, true, true, true, false, autoFailoverEnabled: false, false, null, isEnglish: true);
        Assert.False(dataOff.AutoFailoverEnabled);
    }

    [Fact]
    public void TrayMenu_RefreshBusyState_SubItemsShowLoading()
    {
        var row = CreateRow("User", "u@test.com", AccountProvider.Codex, AccountStatus.Available, false);
        var dataRefreshing = TrayMenuDataBuilder.Build([row], true, true, true, true, true, false, false, isRefreshing: true, null, isEnglish: true);

        Assert.True(dataRefreshing.IsRefreshing);
        var subItem = Assert.Single(dataRefreshing.Sections[0].Accounts[0].SubItems);
        Assert.Contains("loading...", subItem.Text);
    }

    [Fact]
    public void TrayMenu_StatusRepresentation_MissingCredentialsAndStale_UsesCentralMapper()
    {
        var rowMissing = CreateRow("Missing", "m@test.com", AccountProvider.Codex, AccountStatus.MissingCredentials, false, isEnglish: true);
        var rowStale = CreateRow("Stale", "s@test.com", AccountProvider.Claude, AccountStatus.Stale, false, isEnglish: true);

        var data = TrayMenuDataBuilder.Build(
            [rowMissing, rowStale],
            showCodex: true,
            showClaude: true,
            showAntigravity: true,
            antigravityShowGemini: true,
            antigravityShowClaude: true,
            showFullEmail: false,
            autoFailoverEnabled: false,
            isRefreshing: false,
            switchingTargetName: null,
            isEnglish: true);

        var codexAcc = data.Sections.First(s => s.Provider == AccountProvider.Codex).Accounts[0];
        Assert.Equal("     Missing · credentials missing", codexAcc.MenuItemTitle);
        Assert.Contains(codexAcc.SubItems, s => s.Text.Contains("Credentials missing", StringComparison.OrdinalIgnoreCase));

        var claudeAcc = data.Sections.First(s => s.Provider == AccountProvider.Claude).Accounts[0];
        Assert.Equal("     Stale · data is stale", claudeAcc.MenuItemTitle);
        Assert.Contains(claudeAcc.SubItems, s => s.Text.Contains("Data is stale", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TrayMenu_PerAccountVisibility_HidesOnlySelectedAccount()
    {
        var visible = CreateRow("Visible", "visible@test.com", AccountProvider.Codex, AccountStatus.Available, false);
        var hiddenBase = CreateRow("Hidden", "hidden@test.com", AccountProvider.Codex, AccountStatus.Available, false);
        var hidden = new AccountRowViewModel(hiddenBase.Profile.WithHiddenFromTray(true), null, english: true);

        var data = TrayMenuDataBuilder.Build(
            [visible, hidden], true, true, true, true, true, false, false, false, null, isEnglish: true);

        var account = Assert.Single(Assert.Single(data.Sections).Accounts);
        Assert.Equal("Visible", account.DisplayName);
        Assert.True(visible.Profile.IsVisibleInTrayAndTelegram());
        Assert.False(hidden.Profile.IsVisibleInTrayAndTelegram());
    }

    [Fact]
    public void TrayMenu_AntigravityQuotaVisibility_HidesClaudeFamilyOnlyForThatAccount()
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var profile = new AccountProfile(
            id, "kritik", "k@test.com", "", "#4285F4", "fp", AccountStatus.Available,
            false, now, null, now, AccountProvider.Antigravity)
            .WithTrayQuotaGroupHidden("claude", true);
        var usage = new UsageSnapshot(id,
        [
            new QuotaWindow("gemini_5h", 18_000, 68, now.AddHours(2), QuotaSource.Automatic),
            new QuotaWindow("gemini_weekly", 604_800, 7, now.AddDays(1), QuotaSource.Automatic),
            new QuotaWindow("claude_5h", 18_000, 100, now.AddHours(3), QuotaSource.Automatic),
            new QuotaWindow("claude_weekly", 604_800, 100, now.AddDays(6), QuotaSource.Automatic)
        ], now, true, "ok");
        var row = new AccountRowViewModel(profile, usage, english: true);

        var data = TrayMenuDataBuilder.Build(
            [row], true, true, true, true, true, false, false, false, null, isEnglish: true);

        var account = Assert.Single(Assert.Single(data.Sections).Accounts);
        Assert.Equal(2, account.SubItems.Count);
        Assert.All(account.SubItems, item => Assert.Contains("Gemini", item.Text));
        Assert.DoesNotContain(account.SubItems, item => item.Text.Contains("Claude", StringComparison.OrdinalIgnoreCase));

        Assert.Collection(
            row.TrayQuotaVisibilityOptions.OrderBy(x => x.Label),
            claude => { Assert.Equal("Claude", claude.Label); Assert.False(claude.IsVisible); },
            gemini => { Assert.Equal("Gemini", gemini.Label); Assert.True(gemini.IsVisible); });
    }

    [Fact]
    public void TrayMenu_QuotaRow_ProvidesAlignedColumnsAndRightForecast()
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var profile = new AccountProfile(
            id, "mulder", "m@test.com", "", "#10A37F", "fp", AccountStatus.Active,
            true, now, now, now, AccountProvider.Codex);
        var usage = new UsageSnapshot(id,
            [new QuotaWindow("5h", 18_000, 7, now.AddHours(3), QuotaSource.Automatic)],
            now, true, "ok");
        var analysis = new WindowActiveBurnAnalysis(
            id, "mulder", AccountProvider.Codex, "5h", "5h", 7, null, [], 0, 0,
            null, null, TimeSpan.FromMinutes(39), ForecastConfidence.High,
            "Recent account usage", 10, ForecastSource.RecentAccount);
        var forecast = new AccountForecastViewModel(analysis, "5h", english: true);
        var row = new AccountRowViewModel(profile, usage, english: true, forecasts: [forecast]);

        var data = TrayMenuDataBuilder.Build(
            [row], true, true, true, true, true, false, false, false, null, isEnglish: true);

        var quota = Assert.Single(Assert.Single(Assert.Single(data.Sections).Accounts).SubItems);
        Assert.True(quota.IsQuota);
        Assert.Equal("7%", quota.QuotaPercentText);
        Assert.Contains("5h · reset ", quota.QuotaDetailText);
        Assert.Equal("~39m", quota.ForecastText);
    }

    [Fact]
    public void AntigravityClaude_IsHiddenInTrayByDefault_ButCanBeEnabledPerAccount()
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var profile = new AccountProfile(id, "kritik", "k@test.com", "", "#4285F4", "fp",
            AccountStatus.Available, false, now, null, now, AccountProvider.Antigravity);
        var usage = new UsageSnapshot(id,
        [
            new QuotaWindow("gemini_5h", 18_000, 70, now.AddHours(3), QuotaSource.Automatic),
            new QuotaWindow("claude_5h", 18_000, 80, now.AddHours(3), QuotaSource.Automatic)
        ], now, true, "ok");

        var defaultRow = new AccountRowViewModel(profile, usage, english: true);
        var defaultData = TrayMenuDataBuilder.Build(
            [defaultRow], true, true, true, true, false, false, false, false, null, true);
        Assert.DoesNotContain(Assert.Single(Assert.Single(defaultData.Sections).Accounts).SubItems,
            x => x.Text.Contains("Claude", StringComparison.OrdinalIgnoreCase));
        Assert.False(defaultRow.TrayQuotaVisibilityOptions.Single(x => x.Label == "Claude").IsVisible);

        var enabledProfile = profile.WithTrayQuotaGroupHidden("claude", hidden: false);
        var enabledRow = new AccountRowViewModel(enabledProfile, usage, english: true);
        var enabledData = TrayMenuDataBuilder.Build(
            [enabledRow], true, true, true, true, false, false, false, false, null, true);
        Assert.Contains(Assert.Single(Assert.Single(enabledData.Sections).Accounts).SubItems,
            x => x.Text.Contains("Claude", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AppQuotaVisibility_CanHideClaudeWithoutRemovingItFromTrayData()
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var profile = new AccountProfile(id, "kritik", "k@test.com", "", "#4285F4", "fp",
            AccountStatus.Available, false, now, null, now, AccountProvider.Antigravity)
            .WithAppQuotaGroupHidden("claude", true)
            .WithTrayQuotaGroupHidden("claude", false);
        var usage = new UsageSnapshot(id,
        [
            new QuotaWindow("gemini_5h", 18_000, 70, now.AddHours(3), QuotaSource.Automatic),
            new QuotaWindow("claude_5h", 18_000, 80, now.AddHours(3), QuotaSource.Automatic)
        ], now, true, "ok");
        var row = new AccountRowViewModel(profile, usage, english: true);

        Assert.Single(row.Quotas);
        Assert.Equal(2, row.AllQuotas.Count);
        Assert.DoesNotContain(row.Quotas, x => x.Kind.Contains("claude", StringComparison.OrdinalIgnoreCase));
        Assert.False(row.AppQuotaVisibilityOptions.Single(x => x.Label == "Claude").IsVisible);

        var tray = TrayMenuDataBuilder.Build(
            [row], true, true, true, true, true, false, false, false, null, true);
        Assert.Contains(Assert.Single(Assert.Single(tray.Sections).Accounts).SubItems,
            x => x.Text.Contains("Claude", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ManualUsage_MergesEditedWindow_AndCachedFallbackKeepsManualSource()
    {
        var now = DateTimeOffset.UtcNow;
        var existing = new[]
        {
            new QuotaWindow("gemini_5h", 18_000, 70, now.AddHours(3), QuotaSource.Automatic),
            new QuotaWindow("gemini_weekly", 604_800, 80, now.AddDays(6), QuotaSource.Automatic)
        };
        var edit = new QuotaWindow("gemini_5h", 18_000, 55, now.AddHours(2), QuotaSource.Manual);

        var merged = ProviderAccountsViewModel.MergeManualUsageWindows(existing, [edit]);
        Assert.Equal(2, merged.Count);
        Assert.Equal(55, merged.Single(x => x.Kind == "gemini_5h").PercentLeft);
        Assert.Equal(80, merged.Single(x => x.Kind == "gemini_weekly").PercentLeft);

        var fallback = UsageRefreshService.PreserveManualWindowsForCachedFallback(merged);
        Assert.Equal(QuotaSource.Manual, fallback.Single(x => x.Kind == "gemini_5h").Source);
        Assert.Equal(QuotaSource.Cached, fallback.Single(x => x.Kind == "gemini_weekly").Source);
    }

    [Fact]
    public void TrayMenu_ZeroPercentWeekly_ShowsLimitReachedTitleAndKeepsQuotaRows()
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var profile = new AccountProfile(
            id, "Vitaly", "v@test.com", "plan=plus", "#10A37F", "fp",
            AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        var usage = new UsageSnapshot(id, [
            new QuotaWindow("hourly", 18000, 100, now.AddHours(5), QuotaSource.Automatic),
            new QuotaWindow("weekly", 604800, 0, now.AddHours(2), QuotaSource.Automatic)
        ], now, true, "ok", "plus");
        var row = new AccountRowViewModel(profile, usage, english: true);

        var data = TrayMenuDataBuilder.Build(
            [row], true, true, true, true, true, false, false, false, null, isEnglish: true);

        var acc = Assert.Single(Assert.Single(data.Sections).Accounts);
        Assert.Equal("     Vitaly · Plus", acc.MenuItemTitle);
        Assert.Equal(AccountStatus.RateLimited, acc.Status);
        Assert.Equal(2, acc.SubItems.Count);
        Assert.All(acc.SubItems, s => Assert.True(s.IsQuota));
    }
}
