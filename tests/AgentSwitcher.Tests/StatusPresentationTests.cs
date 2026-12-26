using System;
using AgentSwitcher.App;
using AgentSwitcher.Core;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class StatusPresentationTests
{
    [Theory]
    [InlineData(AccountStatus.Active, true, "Active", "Активен", "●", "#75D69C", StatusSeverity.Normal)]
    [InlineData(AccountStatus.Active, false, "Available", "Доступен", "●", "#75D69C", StatusSeverity.Normal)]
    [InlineData(AccountStatus.Available, false, "Available", "Доступен", "●", "#75D69C", StatusSeverity.Normal)]
    [InlineData(AccountStatus.RateLimited, false, "Limit reached", "Лимит исчерпан", "!", "#FF8A8A", StatusSeverity.Critical)]
    [InlineData(AccountStatus.ReauthRequired, false, "Sign-in required", "Требуется вход", "×", "#FF8A8A", StatusSeverity.Error)]
    [InlineData(AccountStatus.Paused, false, "Paused", "Приостановлен", "⏸", "#F7C95C", StatusSeverity.Warning)]
    [InlineData(AccountStatus.MissingCredentials, false, "Credentials missing", "Учетные данные отсутствуют", "—", "#FF8A8A", StatusSeverity.Error)]
    [InlineData(AccountStatus.Stale, false, "Data is stale", "Данные устарели", "◷", "#F7C95C", StatusSeverity.Warning)]
    public void AccountStatusMapper_ReturnsConsistentPresentation(
        AccountStatus status,
        bool isCurrentlyUsed,
        string expectedEn,
        string expectedRu,
        string expectedGlyph,
        string expectedColorHex,
        StatusSeverity expectedSeverity)
    {
        var presentation = AccountStatusMapper.GetPresentation(status, isCurrentlyUsed);

        Assert.Equal(expectedEn, presentation.GetText(english: true));
        Assert.Equal(expectedRu, presentation.GetText(english: false));
        Assert.Equal(expectedGlyph, presentation.Glyph);
        Assert.Equal(expectedColorHex, presentation.ColorHex);
        Assert.Equal(expectedSeverity, presentation.Severity);
        Assert.False(string.IsNullOrWhiteSpace(presentation.AccessibleDescriptionEn));
        Assert.False(string.IsNullOrWhiteSpace(presentation.AccessibleDescriptionRu));
        Assert.False(string.IsNullOrWhiteSpace(presentation.StatusResourceKey));
    }

    [Fact]
    public void EveryAccountStatusEnumValue_HasExplicitMapping_WithoutCollapsing()
    {
        var allStatuses = Enum.GetValues<AccountStatus>();
        foreach (var status in allStatuses)
        {
            var presentation = AccountStatusMapper.GetPresentation(status, isCurrentlyUsed: status == AccountStatus.Active);
            Assert.NotNull(presentation);
            Assert.Equal(status, presentation.Status);
            Assert.False(string.IsNullOrWhiteSpace(presentation.TextEn));
            Assert.False(string.IsNullOrWhiteSpace(presentation.TextRu));
        }

        // Distinct semantic assertions
        var reauth = AccountStatusMapper.GetPresentation(AccountStatus.ReauthRequired);
        var missing = AccountStatusMapper.GetPresentation(AccountStatus.MissingCredentials);
        var stale = AccountStatusMapper.GetPresentation(AccountStatus.Stale);

        Assert.NotEqual(reauth.TextEn, missing.TextEn);
        Assert.NotEqual(reauth.TextEn, stale.TextEn);
        Assert.NotEqual(missing.TextEn, stale.TextEn);
        Assert.NotEqual(reauth.Glyph, missing.Glyph);
        Assert.NotEqual(reauth.Severity, stale.Severity);
    }

    [Fact]
    public void AccountStatusMapper_HandlesIsPausedAndCurrentlyUsedSeparately()
    {
        var pInactivePaused = AccountStatusMapper.GetPresentation(AccountStatus.Available, isCurrentlyUsed: false, isPaused: true);
        Assert.Equal("Paused", pInactivePaused.TextEn);
        Assert.Equal("Приостановлен", pInactivePaused.TextRu);
        Assert.Equal("⏸", pInactivePaused.Glyph);
        Assert.Equal(StatusSeverity.Warning, pInactivePaused.Severity);

        var pActivePaused = AccountStatusMapper.GetPresentation(AccountStatus.Active, isCurrentlyUsed: true, isPaused: true);
        Assert.Equal("Active", pActivePaused.TextEn);
        Assert.Equal("Активен", pActivePaused.TextRu);
        Assert.Equal("●", pActivePaused.Glyph);
        Assert.Equal(StatusSeverity.Normal, pActivePaused.Severity);

        var pRateLimited = AccountStatusMapper.GetPresentation(AccountStatus.RateLimited, isCurrentlyUsed: false, isPaused: false);
        Assert.Equal("Limit reached", pRateLimited.TextEn);
        Assert.Equal(StatusSeverity.Critical, pRateLimited.Severity);
    }

    [Fact]
    public void AccountRowViewModel_ExposesMappedStatusPresentation()
    {
        var now = DateTimeOffset.UtcNow;
        var profile = new AccountProfile(
            Guid.NewGuid(), "Test Account", "test@example.com", "", "#000000", "fp",
            AccountStatus.RateLimited, true, now, null, now, AccountProvider.Codex);

        var rowEn = new AccountRowViewModel(profile, usage: null, english: true);
        Assert.Equal("Limit reached", rowEn.StatusText);
        Assert.Equal("!", rowEn.StatusIcon);
        Assert.Equal("#FF8A8A", rowEn.StatusColor);
        Assert.Equal(StatusSeverity.Critical, rowEn.StatusPresentation.Severity);
        Assert.True(rowEn.StatusPresentation.IsErrorOrCritical);

        var rowRu = new AccountRowViewModel(profile, usage: null, english: false);
        Assert.Equal("Лимит исчерпан", rowRu.StatusText);
    }

    [Fact]
    public void QuotaRowViewModel_AutomaticQuota_HasNoFreshnessBadge()
    {
        var resetAt = DateTimeOffset.UtcNow.AddHours(4);
        var win = new QuotaWindow("5h", 18000, 75, resetAt, QuotaSource.Automatic);
        var vmEn = new QuotaRowViewModel(win, english: true);

        Assert.True(vmEn.IsAutomatic);
        Assert.False(vmEn.IsCached);
        Assert.False(vmEn.IsManual);
        Assert.False(vmEn.HasFreshnessBadge);
        Assert.Equal("", vmEn.FreshnessBadge);
        Assert.DoesNotContain("cached", vmEn.TrayText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("manual", vmEn.TrayText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("75 percent remaining", vmEn.AccessibleText);
    }

    [Fact]
    public void QuotaRowViewModel_CachedQuota_ShowsSubtleFreshnessInformation()
    {
        var resetAt = DateTimeOffset.UtcNow.AddHours(4);
        var fetchedAt = new DateTimeOffset(2026, 8, 27, 23, 48, 0, TimeSpan.Zero);
        var win = new QuotaWindow("5h", 18000, 80, resetAt, QuotaSource.Cached);

        var vmEn = new QuotaRowViewModel(win, english: true, fetchedAt: fetchedAt);
        var expectedTime = fetchedAt.ToLocalTime().ToString("HH:mm");
        Assert.True(vmEn.IsCached);
        Assert.False(vmEn.IsAutomatic);
        Assert.True(vmEn.HasFreshnessBadge);
        Assert.StartsWith("Cached · ", vmEn.FreshnessBadge);
        Assert.Contains("· cached", vmEn.TrayText);
        Assert.Contains($"cached at {expectedTime}", vmEn.AccessibleText);

        var vmRu = new QuotaRowViewModel(win, english: false, fetchedAt: fetchedAt);
        Assert.StartsWith("Кэш · ", vmRu.FreshnessBadge);
        Assert.Contains("· кэш", vmRu.TrayText);
        Assert.Contains($"кэш от {expectedTime}", vmRu.AccessibleText);
    }

    [Fact]
    public void QuotaRowViewModel_ManualQuota_ShowsManualMarker()
    {
        var resetAt = DateTimeOffset.UtcNow.AddHours(4);
        var fetchedAt = new DateTimeOffset(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
        var win = new QuotaWindow("5h", 18000, 50, resetAt, QuotaSource.Manual);

        var vmEn = new QuotaRowViewModel(win, english: true, fetchedAt: fetchedAt);
        Assert.True(vmEn.IsManual);
        Assert.True(vmEn.HasFreshnessBadge);
        Assert.StartsWith("Manual · ", vmEn.FreshnessBadge);
        Assert.Contains("· manual", vmEn.TrayText);
    }

    [Fact]
    public void QuotaRowViewModel_SubPercentValue_DoesNotRenderAsZero()
    {
        var window = new QuotaWindow("5h", 18000, 0.4, DateTimeOffset.UtcNow.AddHours(4), QuotaSource.Automatic);
        var analysis = ForecastAnalysis(window.Kind, activeWorkRemaining: TimeSpan.FromMinutes(12));
        var forecast = new AccountForecastViewModel(analysis, "5h", english: true);

        var vm = new QuotaRowViewModel(window, english: true, fetchedAt: DateTimeOffset.UtcNow, forecast: forecast);

        Assert.Equal("<1% remaining", vm.RemainingText);
        Assert.Contains("less than 1 percent remaining", vm.AccessibleText);
        Assert.Equal("· ~12m", vm.ForecastText);
    }

    [Fact]
    public void QuotaRowViewModel_ExactZero_DoesNotShowRemainingTimeForecast()
    {
        var window = new QuotaWindow("5h", 18000, 0, DateTimeOffset.UtcNow.AddHours(4), QuotaSource.Automatic);
        var forecast = new AccountForecastViewModel(ForecastAnalysis(window.Kind), "5h", english: true);

        var vm = new QuotaRowViewModel(window, english: true, fetchedAt: DateTimeOffset.UtcNow, forecast: forecast);

        Assert.Equal("0% remaining", vm.RemainingText);
        Assert.False(vm.HasForecast);
        Assert.Equal("", vm.ForecastText);
        Assert.DoesNotContain("Not enough data", vm.AccessibleText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QuotaRowViewModel_UnobservedPastReset_ShowsAssumedFullQuotaInPurple()
    {
        var now = DateTimeOffset.UtcNow;
        var resetAt = now.AddMinutes(-2);
        var window = new QuotaWindow("5h", 18000, 0, resetAt, QuotaSource.Cached);
        var forecast = new AccountForecastViewModel(ForecastAnalysis(window.Kind), "5h", english: true);

        var vm = new QuotaRowViewModel(window, english: true, fetchedAt: now.AddMinutes(-10), forecast: forecast);

        Assert.True(vm.IsAssumedReset);
        Assert.Equal(100, vm.PercentLeft);
        Assert.Equal(100, vm.Progress);
        Assert.Equal("#C7A7FF", vm.QuotaTextColor);
        Assert.Equal("#A855F7", vm.ProgressColor);
        Assert.Equal("limit reset", vm.ResetText);
        Assert.Equal("· ~2h 00m", vm.ForecastText);
    }

    private static WindowActiveBurnAnalysis ForecastAnalysis(string kind, TimeSpan? activeWorkRemaining = null) =>
        new(
            Guid.NewGuid(), "account", AccountProvider.Antigravity, kind, kind, 0, null, [], 0, 0,
            50, 50, activeWorkRemaining, ForecastConfidence.Medium,
            "Based on saved active-work history.", 50, ForecastSource.HistoricalAccount);
 
    [Fact]
    public void Antigravity_InactiveSavedAccountWithCachedQuotas_DoesNotShowAlarmingBox()
    {
        var now = DateTimeOffset.UtcNow;
        var profile = new AccountProfile(
            Guid.NewGuid(), "Anti Inactive", "anti@example.com", "note", "#000000", "fp",
            AccountStatus.Available, false, now, null, now, AccountProvider.Antigravity);

        var cachedWindows = new[]
        {
            new QuotaWindow("gemini_5h", 18000, 85, now.AddHours(3), QuotaSource.Cached)
        };
        var usage = new UsageSnapshot(profile.Id, cachedWindows, now.AddHours(-1), false, "Antigravity IDE closed", "Pro");

        var row = new AccountRowViewModel(profile, usage, english: true);

        // Inactive account with cached quota: Quotas are visible with [Cached · HH:mm], alarming box is hidden
        Assert.True(row.ShowQuotas);
        Assert.False(row.ShowAntigravityOpenIde);
        Assert.False(row.ShowAntigravityOpenIdeButton);
    }

    [Fact]
    public void Antigravity_ActiveAccountWithClosedIde_ShowsOpenIdePrompt()
    {
        var now = DateTimeOffset.UtcNow;
        var profile = new AccountProfile(
            Guid.NewGuid(), "Anti Active", "anti@example.com", "note", "#000000", "fp",
            AccountStatus.Active, true, now, null, now, AccountProvider.Antigravity);

        var cachedWindows = new[]
        {
            new QuotaWindow("gemini_5h", 18000, 85, now.AddHours(3), QuotaSource.Cached)
        };
        var usage = new UsageSnapshot(profile.Id, cachedWindows, now.AddHours(-1), false, "Antigravity IDE closed", "Pro");

        var row = new AccountRowViewModel(profile, usage, english: true);

        // Active account: user needs to know IDE is closed so they can open it to get fresh limits
        Assert.True(row.ShowAntigravityOpenIde);
        Assert.True(row.ShowAntigravityOpenIdeButton);
    }

    [Fact]
    public void Antigravity_InactiveAccountWithNoQuotas_ShowsOpenIdePrompt()
    {
        var now = DateTimeOffset.UtcNow;
        var profile = new AccountProfile(
            Guid.NewGuid(), "Anti Fresh", "anti@example.com", "note", "#000000", "fp",
            AccountStatus.Available, false, now, null, now, AccountProvider.Antigravity);

        var usage = new UsageSnapshot(profile.Id, [], now, false, "Antigravity IDE closed", "Pro");
        var row = new AccountRowViewModel(profile, usage, english: true);

        // 0 quotas: user needs to open IDE to get initial limits
        Assert.True(row.ShowAntigravityOpenIde);
    }

    [Fact]
    public void AccountRowViewModel_ZeroPercent5hOrWeekly_ResolvesToRateLimitedEvenWhenActive()
    {
        var now = DateTimeOffset.UtcNow;
        var active5hZero = new AccountProfile(
            Guid.NewGuid(), "Active5hZero", "a@test.com", "", "#000000", "fp1",
            AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        var active5hZeroUsage = new UsageSnapshot(active5hZero.Id, [
            new QuotaWindow("hourly", 18000, 0, now.AddMinutes(30), QuotaSource.Automatic),
            new QuotaWindow("weekly", 604800, 84, now.AddDays(6), QuotaSource.Automatic)
        ], now, true, "ok");

        var rowActive = new AccountRowViewModel(active5hZero, active5hZeroUsage, english: true);
        Assert.Equal(AccountStatus.RateLimited, rowActive.EffectiveStatus);
        Assert.Equal("Limit reached", rowActive.StatusText);

        var inactiveWeeklyZero = new AccountProfile(
            Guid.NewGuid(), "WeeklyZero", "b@test.com", "", "#000000", "fp2",
            AccountStatus.Available, false, now, now, now, AccountProvider.Codex);
        var weeklyZeroUsage = new UsageSnapshot(inactiveWeeklyZero.Id, [
            new QuotaWindow("hourly", 18000, 100, now.AddHours(5), QuotaSource.Automatic),
            new QuotaWindow("weekly", 604800, 0, now.AddHours(2), QuotaSource.Automatic)
        ], now, true, "ok");

        var rowWeekly = new AccountRowViewModel(inactiveWeeklyZero, weeklyZeroUsage, english: false);
        Assert.Equal(AccountStatus.RateLimited, rowWeekly.EffectiveStatus);
        Assert.Equal("Лимит исчерпан", rowWeekly.StatusText);
    }

    [Fact]
    public void AccountStatusMapper_AntigravityAndAssumedReset_HandledCorrectly()
    {
        var now = DateTimeOffset.UtcNow;

        // Cached 0% window whose reset time already passed should not stay RateLimited
        var staleResetProfile = new AccountProfile(
            Guid.NewGuid(), "RolledOver", "r@test.com", "", "#000000", "fp3",
            AccountStatus.RateLimited, false, now.AddHours(-2), null, now.AddHours(-2), AccountProvider.Codex);
        var rolledOverUsage = new UsageSnapshot(staleResetProfile.Id, [
            new QuotaWindow("hourly", 18000, 0, now.AddMinutes(-5), QuotaSource.Cached),
            new QuotaWindow("weekly", 604800, 50, now.AddDays(5), QuotaSource.Cached)
        ], now.AddHours(-1), false, "cached");
        Assert.Equal(AccountStatus.Available, AccountStatusMapper.ResolveQuotaStatus(staleResetProfile, rolledOverUsage, now));

        // Antigravity: only Claude exhausted while Gemini has quota => still Available
        var agProfile = new AccountProfile(
            Guid.NewGuid(), "AG", "ag@test.com", "", "#000000", "fp4",
            AccountStatus.Available, false, now, null, now, AccountProvider.Antigravity);
        var oneFamilyZero = new UsageSnapshot(agProfile.Id, [
            new QuotaWindow("gemini_5h", 18000, 70, now.AddHours(2), QuotaSource.Automatic),
            new QuotaWindow("gemini_weekly", 604800, 80, now.AddDays(5), QuotaSource.Automatic),
            new QuotaWindow("claude_gpt_5h", 18000, 0, now.AddHours(2), QuotaSource.Automatic),
            new QuotaWindow("claude_gpt_weekly", 604800, 90, now.AddDays(5), QuotaSource.Automatic)
        ], now, true, "ok");
        Assert.Equal(AccountStatus.Available, AccountStatusMapper.ResolveQuotaStatus(agProfile, oneFamilyZero, now));

        // Antigravity: both Gemini and Claude exhausted => RateLimited
        var bothFamiliesZero = new UsageSnapshot(agProfile.Id, [
            new QuotaWindow("gemini_5h", 18000, 0, now.AddHours(2), QuotaSource.Automatic),
            new QuotaWindow("gemini_weekly", 604800, 80, now.AddDays(5), QuotaSource.Automatic),
            new QuotaWindow("claude_gpt_5h", 18000, 50, now.AddHours(2), QuotaSource.Automatic),
            new QuotaWindow("claude_gpt_weekly", 604800, 0, now.AddDays(5), QuotaSource.Automatic)
        ], now, true, "ok");
        Assert.Equal(AccountStatus.RateLimited, AccountStatusMapper.ResolveQuotaStatus(agProfile, bothFamiliesZero, now));
    }
}
