using AgentSwitcher.App;
using AgentSwitcher.Core;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class PersonalForecastTests
{
    private static readonly DateTimeOffset T0 = new(2026, 8, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SameProviderAndRemaining_DifferentAccountHistory_ProducesDifferentForecasts()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var points = new[]
        {
            P(a, "kritik", "7d", 60, T0), P(a, "kritik", "7d", 40, T0.AddHours(1)),
            P(b, "kritik1", "7d", 50, T0), P(b, "kritik1", "7d", 40, T0.AddHours(1))
        };

        var result = AnalyticsDataCalculator.AnalyzeForecasts(points);
        var fa = result.Single(x => x.ProfileId == a);
        var fb = result.Single(x => x.ProfileId == b);

        Assert.Equal(ForecastSource.RecentAccount, fa.ForecastSource);
        Assert.Equal(ForecastSource.RecentAccount, fb.ForecastSource);
        Assert.Equal(2, fa.ActiveWorkRemaining!.Value.TotalHours, 2);
        Assert.Equal(4, fb.ActiveWorkRemaining!.Value.TotalHours, 2);
    }

    [Fact]
    public void StaleRecentSession_UsesThisAccountsHistoricalRate()
    {
        var id = Guid.NewGuid();
        var points = new[]
        {
            P(id, "A", "7d", 80, T0),
            P(id, "A", "7d", 70, T0.AddHours(1)),
            P(id, "A", "7d", 70, T0.AddDays(3))
        };

        var forecast = AnalyticsDataCalculator.AnalyzeForecasts(points).Single();
        Assert.Equal(ForecastSource.HistoricalAccount, forecast.ForecastSource);
        Assert.Equal(10, forecast.EffectiveForecastBurnRatePerHour!.Value, 2);
        Assert.Contains("typical historical", forecast.Explanation);
    }

    [Fact]
    public void ShortHistory_NeverBecomesFullWindowHistory()
    {
        var id = Guid.NewGuid();
        var points = new[]
        {
            P(id, "A", "5h", 80, T0), P(id, "A", "5h", 70, T0.AddHours(1)),
            P(id, "A", "7d", 40, T0), P(id, "A", "7d", 40, T0.AddHours(1))
        };

        var result = AnalyticsDataCalculator.AnalyzeForecasts(points);
        Assert.Equal(ForecastSource.RecentAccount, result.Single(x => x.Kind == "5h").ForecastSource);
        Assert.Equal(ForecastSource.None, result.Single(x => x.Kind == "7d").ForecastSource);
        Assert.Null(result.Single(x => x.Kind == "7d").ActiveWorkRemaining);
        Assert.Equal("7d", AnalyticsDataCalculator.GetCanonicalFullLimitWindow(result.Select(x => x.Kind)));
        Assert.Equal("5h", AnalyticsDataCalculator.GetCanonicalFullLimitWindow(["5h"]));
    }

    [Fact]
    public void NewAccount_UsesProviderEstimate_ThenSwitchesToOwnHistory()
    {
        var donor1 = Guid.NewGuid();
        var donor2 = Guid.NewGuid();
        var target = Guid.NewGuid();
        var points = new List<QuotaHistoryPoint>
        {
            P(donor1, "D1", "7d", 90, T0), P(donor1, "D1", "7d", 80, T0.AddHours(1)),
            P(donor2, "D2", "7d", 90, T0), P(donor2, "D2", "7d", 70, T0.AddHours(1)),
            P(target, "New", "7d", 45, T0.AddHours(1))
        };
        var plans = new Dictionary<Guid, string> { [donor1] = "pro", [donor2] = "pro", [target] = "pro" };

        var estimated = AnalyticsDataCalculator.AnalyzeForecasts(points, plans).Single(x => x.ProfileId == target);
        Assert.Equal(ForecastSource.ProviderEstimate, estimated.ForecastSource);
        Assert.Equal(15, estimated.EffectiveForecastBurnRatePerHour!.Value, 2);
        Assert.Contains("does not have enough history", estimated.Explanation);

        points.Insert(points.Count - 1, P(target, "New", "7d", 55, T0));
        var personal = AnalyticsDataCalculator.AnalyzeForecasts(points, plans).Single(x => x.ProfileId == target);
        Assert.Equal(ForecastSource.RecentAccount, personal.ForecastSource);
        Assert.Equal(10, personal.EffectiveForecastBurnRatePerHour!.Value, 2);
    }

    [Fact]
    public void ProviderFallback_RequiresTwoAccounts_AndNeverCrossesWindowFamily()
    {
        var donor = Guid.NewGuid();
        var otherFamily = Guid.NewGuid();
        var target = Guid.NewGuid();
        var points = new[]
        {
            P(donor, "Gemini donor", "gemini_weekly", 90, T0), P(donor, "Gemini donor", "gemini_weekly", 80, T0.AddHours(1)),
            P(otherFamily, "Claude donor", "claude_gpt_weekly", 90, T0), P(otherFamily, "Claude donor", "claude_gpt_weekly", 70, T0.AddHours(1)),
            P(target, "New", "gemini_weekly", 50, T0.AddHours(1))
        };

        var forecast = AnalyticsDataCalculator.AnalyzeForecasts(points).Single(x => x.ProfileId == target);
        Assert.Equal(ForecastSource.None, forecast.ForecastSource);
    }

    [Fact]
    public void CachedDuplicatesAndResetBoundaries_DoNotCreateConsumption()
    {
        var id = Guid.NewGuid();
        var reset = T0.AddHours(2);
        var points = new[]
        {
            P(id, "A", "7d", 20, T0, resetAt: reset),
            P(id, "A", "7d", 15, T0.AddHours(1), resetAt: reset),
            P(id, "A", "7d", 100, reset, resetAt: reset.AddDays(7)),
            P(id, "A", "7d", 100, reset.AddMinutes(10), QuotaSource.Cached, reset.AddDays(7)),
            P(id, "A", "7d", 95, reset.AddHours(1), QuotaSource.Cached, reset.AddDays(7))
        };

        var segments = AnalyticsDataCalculator.ExtractActiveSegments(points);
        Assert.Single(segments);
        Assert.Equal(5, segments[0].ConsumedPercent, 2);
    }

    [Fact]
    public void EstimatedPresentation_IsVisiblyMarked()
    {
        var analysis = new WindowActiveBurnAnalysis(
            Guid.NewGuid(), "New", AccountProvider.Claude, "7d", "7d", 45, null, [], 0, 0,
            null, null, TimeSpan.FromHours(3), ForecastConfidence.Low, "provider estimate", 15,
            ForecastSource.ProviderEstimate);

        var vm = new AccountForecastViewModel(analysis, "Full", english: true);
        Assert.True(vm.IsEstimated);
        Assert.Contains("est.", vm.SourceMarker);
    }

    [Fact]
    public void Forecast_IsShownOnlyBesideItsMatchingQuotaWindow()
    {
        var id = Guid.NewGuid();
        var profile = new AccountProfile(
            id, "mulder", "mulder@example.com", "", "#10A37F", "fp",
            AccountStatus.Active, true, T0, T0, T0, AccountProvider.Codex);
        var usage = new UsageSnapshot(id,
        [
            new QuotaWindow("5h", 18_000, 50, T0.AddHours(4), QuotaSource.Automatic),
            new QuotaWindow("weekly", 604_800, 74, T0.AddDays(5), QuotaSource.Automatic)
        ], T0, true, "ok");
        var analysis = new WindowActiveBurnAnalysis(
            id, "mulder", AccountProvider.Codex, "5h", "5h", 50, null, [], 0, 0,
            null, null, TimeSpan.FromMinutes(40), ForecastConfidence.High,
            "Based on this account's recent 5h usage.", 75, ForecastSource.RecentAccount);
        var forecast = new AccountForecastViewModel(analysis, "5h", english: true);

        var row = new AccountRowViewModel(profile, usage, english: true, forecasts: [forecast]);
        var shortQuota = row.Quotas.Single(x => x.Kind == "5h");
        var weeklyQuota = row.Quotas.Single(x => x.Kind == "weekly");

        Assert.True(shortQuota.HasForecast);
        Assert.Equal("· ~40m", shortQuota.ForecastText);
        Assert.Contains("recent 5h usage", shortQuota.ForecastTooltip);
        Assert.Contains("estimated active work remaining ~40m", shortQuota.AccessibleText);
        Assert.False(weeklyQuota.HasForecast);
        Assert.Equal("", weeklyQuota.ForecastText);
    }

    [Fact]
    public void AnalyticsAndStatistics_ExposeTheSameCanonicalForecast()
    {
        var id = Guid.NewGuid();
        var points = new[] { P(id, "A", "7d", 60, T0), P(id, "A", "7d", 40, T0.AddHours(1)) };
        var profile = new AccountProfile(id, "A", "a@test", "", "#000000", "fp", AccountStatus.Active, true, T0, T0, T0, AccountProvider.Antigravity);

        var canonical = AnalyticsDataCalculator.AnalyzeForecasts(points).Single();
        var analytics = AnalyticsDataCalculator.Calculate(points, "all", AccountProvider.Antigravity, "A", null, T0, T0.AddHours(2)).WindowAnalyses.Single();
        var statistics = StatisticsDataCalculator.Calculate([profile], points, [], "all", AccountProvider.Antigravity, T0, T0.AddHours(2)).AccountRows.Single().FullForecast!;

        Assert.Equal(canonical.ForecastSource, analytics.ForecastSource);
        Assert.Equal(canonical.ForecastSource, statistics.ForecastSource);
        Assert.Equal(canonical.EffectiveForecastBurnRatePerHour, analytics.EffectiveForecastBurnRatePerHour);
        Assert.Equal(canonical.EffectiveForecastBurnRatePerHour, statistics.EffectiveForecastBurnRatePerHour);
    }

    [Fact]
    public void HistoricalForecastOutsideChartRange_IsReusedWithoutChangingPeriodConsumption()
    {
        var id = Guid.NewGuid();
        var oldStart = T0;
        var current = T0.AddDays(10);
        var allHistory = new[]
        {
            P(id, "A", "7d", 80, oldStart),
            P(id, "A", "7d", 70, oldStart.AddHours(1)),
            P(id, "A", "7d", 70, current, resetAt: current.AddDays(7))
        };
        var visibleRange = new[] { allHistory[^1] };

        var result = AnalyticsDataCalculator.Calculate(
            visibleRange, "24h", AccountProvider.Antigravity, "A", null,
            current.AddHours(-24), current, true, null, "full", allHistory);
        var analysis = result.WindowAnalyses.Single();

        Assert.Equal(0, analysis.TotalConsumedPercent);
        Assert.Equal(ForecastSource.HistoricalAccount, analysis.ForecastSource);
        Assert.Equal(7, analysis.ActiveWorkRemaining!.Value.TotalHours, 2);
    }

    [Fact]
    public void PollingLatency_DoesNotBecomeActiveBurnRate()
    {
        var id = Guid.NewGuid();
        var points = new[]
        {
            P(id, "A", "7d", 100, T0),
            P(id, "A", "7d", 99, T0.AddSeconds(5)),
            P(id, "A", "7d", 99, T0.AddMinutes(4).AddSeconds(55)),
            P(id, "A", "7d", 98, T0.AddMinutes(5)),
            P(id, "A", "7d", 98, T0.AddMinutes(9).AddSeconds(55)),
            P(id, "A", "7d", 97, T0.AddMinutes(10))
        };

        var analysis = AnalyticsDataCalculator.AnalyzeWindow(
            id, "A", AccountProvider.Antigravity, "7d", points);

        Assert.Equal(2, analysis.Segments.Count);
        Assert.InRange(analysis.EffectiveForecastBurnRatePerHour!.Value, 11, 13);
        Assert.InRange(analysis.ActiveWorkRemaining!.Value.TotalHours, 7, 9);
    }

    [Fact]
    public void FirstChangeAfterIdle_OpensSessionButDoesNotCountIdleOrPollingDelay()
    {
        var id = Guid.NewGuid();
        var points = new[]
        {
            P(id, "A", "7d", 100, T0),
            P(id, "A", "7d", 100, T0.AddHours(2)),
            P(id, "A", "7d", 90, T0.AddHours(2).AddSeconds(5))
        };

        var analysis = AnalyticsDataCalculator.AnalyzeWindow(
            id, "A", AccountProvider.Antigravity, "7d", points);

        Assert.Empty(analysis.Segments);
        Assert.Null(analysis.ActiveWorkRemaining);
    }

    [Fact]
    public void TerminalDepletionAfterIdle_StillProducesCappedForecastEvidence()
    {
        var id = Guid.NewGuid();
        var points = new[]
        {
            P(id, "A", "5h", 100, T0),
            P(id, "A", "5h", 100, T0.AddHours(2)),
            P(id, "A", "5h", 0, T0.AddHours(2).AddMinutes(2))
        };

        var analysis = AnalyticsDataCalculator.AnalyzeWindow(
            id, "A", AccountProvider.Antigravity, "5h", points);

        var segment = Assert.Single(analysis.Segments);
        Assert.Equal(100, segment.ConsumedPercent);
        Assert.InRange(segment.ActiveDurationSeconds, 114, 126);
        Assert.NotEqual(ForecastSource.None, analysis.ForecastSource);
        Assert.NotNull(analysis.EffectiveForecastBurnRatePerHour);
    }

    [Fact]
    public void Codex_WithShortLimit_HasShortWindowForecast()
    {
        var id = Guid.NewGuid();
        var points = new[]
        {
            new QuotaHistoryPoint(id, "mulder", AccountProvider.Codex, "#10A37F", "hourly", 18_000, 80, T0.AddHours(5), T0),
            new QuotaHistoryPoint(id, "mulder", AccountProvider.Codex, "#10A37F", "hourly", 18_000, 70, T0.AddHours(5), T0.AddMinutes(30)),
            new QuotaHistoryPoint(id, "mulder", AccountProvider.Codex, "#10A37F", "weekly", 604_800, 80, T0.AddDays(7), T0),
            new QuotaHistoryPoint(id, "mulder", AccountProvider.Codex, "#10A37F", "weekly", 604_800, 75, T0.AddDays(7), T0.AddMinutes(30))
        };

        var analyses = AnalyticsDataCalculator.AnalyzeForecasts(points);
        var shortForecast = analyses.Single(x => x.Kind == "hourly");
        var fullForecast = analyses.Single(x => x.Kind == "weekly");

        Assert.NotEqual(ForecastSource.None, shortForecast.ForecastSource);
        Assert.NotNull(shortForecast.ActiveWorkRemaining);
        Assert.NotEqual(ForecastSource.None, fullForecast.ForecastSource);
    }

    private static QuotaHistoryPoint P(
        Guid id,
        string account,
        string kind,
        double left,
        DateTimeOffset at,
        QuotaSource source = QuotaSource.Automatic,
        DateTimeOffset? resetAt = null) =>
        new(id, account, AccountProvider.Antigravity, "#4285F4", kind,
            AnalyticsDataCalculator.IsShortQuotaWindow(kind) ? 18_000 : 604_800,
            left, resetAt ?? T0.AddDays(7), at, source);
}
