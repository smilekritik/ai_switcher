using System;
using System.Collections.Generic;
using AgentSwitcher.App;
using AgentSwitcher.Core;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class VisualSystemAndFreshnessTests
{
    [Fact]
    public void FreshnessFormatter_NullTimestamp_ReturnsAppropriateMessage()
    {
        var en = FreshnessFormatter.FormatRelative(null, true);
        var ru = FreshnessFormatter.FormatRelative(null, false);

        Assert.Equal("Usage has not been refreshed yet", en);
        Assert.Equal("Лимиты ещё не загружены", ru);
    }

    [Fact]
    public void FreshnessFormatter_LessThanMinute_ReturnsJustNow()
    {
        var now = DateTimeOffset.UtcNow;
        var ts = now - TimeSpan.FromSeconds(30);

        var en = FreshnessFormatter.FormatRelative(ts, now, true);
        var ru = FreshnessFormatter.FormatRelative(ts, now, false);

        Assert.Equal("Updated just now", en);
        Assert.Equal("Обновлено только что", ru);
    }

    [Fact]
    public void FreshnessFormatter_MinutesAgo_ReturnsRelativeMinutes()
    {
        var now = DateTimeOffset.UtcNow;
        var ts = now - TimeSpan.FromMinutes(15);

        var en = FreshnessFormatter.FormatRelative(ts, now, true);
        var ru = FreshnessFormatter.FormatRelative(ts, now, false);

        Assert.Equal("Updated 15 min ago", en);
        Assert.Equal("Обновлено 15 мин назад", ru);
    }

    [Fact]
    public void FreshnessFormatter_Badge_FormatsCachedAndManualCorrectly()
    {
        var ts = new DateTimeOffset(2026, 8, 27, 14, 30, 0, TimeSpan.Zero);
        var localTime = ts.ToLocalTime();

        var cachedEn = FreshnessFormatter.FormatFreshnessBadge(QuotaSource.Cached, ts, true);
        var cachedRu = FreshnessFormatter.FormatFreshnessBadge(QuotaSource.Cached, ts, false);
        var manualEn = FreshnessFormatter.FormatFreshnessBadge(QuotaSource.Manual, ts, true);
        var manualRu = FreshnessFormatter.FormatFreshnessBadge(QuotaSource.Manual, ts, false);
        var live = FreshnessFormatter.FormatFreshnessBadge(QuotaSource.Automatic, ts, true);

        Assert.Equal($"Cached · {localTime:HH:mm}", cachedEn);
        Assert.Equal($"Кэш · {localTime:HH:mm}", cachedRu);
        Assert.Equal($"Manual · {localTime:HH:mm}", manualEn);
        Assert.Equal($"Вручную · {localTime:HH:mm}", manualRu);
        Assert.Empty(live);
    }

    [Fact]
    public void AccountStatusPresentation_AllStatusesMappedAndDistinct()
    {
        var statuses = Enum.GetValues<AccountStatus>();
        foreach (var status in statuses)
        {
            var p = AccountStatusMapper.GetPresentation(status, isCurrentlyUsed: false, isPaused: false);
            Assert.NotNull(p);
            Assert.False(string.IsNullOrWhiteSpace(p.TextEn));
            Assert.False(string.IsNullOrWhiteSpace(p.TextRu));
            Assert.False(string.IsNullOrWhiteSpace(p.Glyph));
            Assert.False(string.IsNullOrWhiteSpace(p.ColorHex));
            Assert.False(string.IsNullOrWhiteSpace(p.StatusResourceKey));
        }
    }

    [Fact]
    public void AccountStatusPresentation_PausedInactive_MapsToPaused()
    {
        var p = AccountStatusMapper.GetPresentation(AccountStatus.Active, isCurrentlyUsed: false, isPaused: true);
        Assert.Equal(AccountStatus.Paused, p.Status);
        Assert.Equal("Paused", p.TextEn);
        Assert.Equal("Приостановлен", p.TextRu);
    }

    [Fact]
    public void AccountStatusPresentation_ActivePausedForAutomation_TruthfullyActive()
    {
        var p = AccountStatusMapper.GetPresentation(AccountStatus.Active, isCurrentlyUsed: true, isPaused: true);
        Assert.Equal(AccountStatus.Active, p.Status);
        Assert.Equal("Active", p.TextEn);
    }

    [Fact]
    public void QuotaRowViewModel_AccessibleTextAndFormatting_Valid()
    {
        var reset = DateTimeOffset.UtcNow.AddHours(2);
        var window = new QuotaWindow(
            Kind: "gemini_5h",
            PercentLeft: 42,
            ResetAt: reset,
            WindowSeconds: 18000,
            Source: QuotaSource.Automatic);

        var vm = new QuotaRowViewModel(window, english: true);

        Assert.Equal("Gemini (5h)", vm.Label);
        Assert.Equal("42% remaining", vm.RemainingText);
        Assert.Equal(42, vm.Progress);
        Assert.False(vm.IsCritical);
        Assert.False(vm.IsWarning);
        Assert.Contains("Gemini (5h)", vm.AccessibleText);
        Assert.Contains("42 percent", vm.AccessibleText);
        Assert.False(vm.HasFreshnessBadge);
    }

    [Fact]
    public void AccountQuotaRows_KeepRemainingLabelWhenItFits_AndCompactFourColumns()
    {
        var now = DateTimeOffset.UtcNow;
        var profile = new AccountProfile(
            Guid.NewGuid(), "kritik", "k@test.com", "", "#D97757", "fp",
            AccountStatus.Active, true, now, now, now, AccountProvider.Claude);
        var twoWindows = new UsageSnapshot(profile.Id,
        [
            new QuotaWindow("5h", 18_000, 71, now.AddHours(4), QuotaSource.Automatic),
            new QuotaWindow("7d", 604_800, 20, now.AddDays(4), QuotaSource.Automatic)
        ], now, true, "ok");
        var twoColumnRow = new AccountRowViewModel(profile, twoWindows, english: true);

        Assert.All(twoColumnRow.Quotas, quota => Assert.Contains("remaining", quota.RemainingText));

        var fourWindows = new UsageSnapshot(profile.Id,
        [
            new QuotaWindow("gemini_5h", 18_000, 42, now.AddHours(4), QuotaSource.Automatic),
            new QuotaWindow("gemini_weekly", 604_800, 87, now.AddDays(6), QuotaSource.Automatic),
            new QuotaWindow("claude_5h", 18_000, 100, now.AddHours(4), QuotaSource.Automatic),
            new QuotaWindow("claude_weekly", 604_800, 100, now.AddDays(6), QuotaSource.Automatic)
        ], now, true, "ok");
        var fourColumnRow = new AccountRowViewModel(
            profile with { Provider = AccountProvider.Antigravity }, fourWindows, english: true);

        Assert.All(fourColumnRow.Quotas, quota => Assert.DoesNotContain("remaining", quota.RemainingText));
        Assert.Equal("42%", fourColumnRow.Quotas[0].RemainingText);
    }

    [Fact]
    public void FreshnessFormatter_Tooltip_FormatsCachedAndManualTruthfully()
    {
        var ts = new DateTimeOffset(2026, 8, 27, 16, 32, 0, TimeSpan.Zero);
        var localTime = ts.ToLocalTime();

        var cachedEn = FreshnessFormatter.FormatFreshnessTooltip(QuotaSource.Cached, ts, true);
        var cachedRu = FreshnessFormatter.FormatFreshnessTooltip(QuotaSource.Cached, ts, false);
        var manualEn = FreshnessFormatter.FormatFreshnessTooltip(QuotaSource.Manual, ts, true);
        var manualRu = FreshnessFormatter.FormatFreshnessTooltip(QuotaSource.Manual, ts, false);
        var live = FreshnessFormatter.FormatFreshnessTooltip(QuotaSource.Automatic, ts, true);

        Assert.Equal($"Cached data • measured at {localTime:HH:mm}", cachedEn);
        Assert.Equal($"Кэшированные данные • измерено в {localTime:HH:mm}", cachedRu);
        Assert.Equal($"Entered manually • {localTime:HH:mm}", manualEn);
        Assert.Equal($"Введено вручную • {localTime:HH:mm}", manualRu);
        Assert.Empty(live);
    }

    [Fact]
    public void QuotaRowViewModel_CachedWindow_HasIsCachedAndFreshnessTooltip()
    {
        var ts = new DateTimeOffset(2026, 8, 27, 16, 32, 0, TimeSpan.Zero);
        var localTime = ts.ToLocalTime();
        var window = new QuotaWindow("gemini_5h", 18000, 75, ts.AddHours(3), QuotaSource.Cached);

        var vmEn = new QuotaRowViewModel(window, english: true, fetchedAt: ts);
        var vmRu = new QuotaRowViewModel(window, english: false, fetchedAt: ts);

        Assert.True(vmEn.IsCached);
        Assert.False(vmEn.IsManual);
        Assert.False(vmEn.IsAutomatic);
        Assert.Equal($"Cached data • measured at {localTime:HH:mm}", vmEn.FreshnessTooltip);
        Assert.Equal($"Кэшированные данные • измерено в {localTime:HH:mm}", vmRu.FreshnessTooltip);
    }
}
