using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class AnalyticsViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "analytics-vm-tests-" + Guid.NewGuid().ToString("N"));

    private (SqliteProfileRepository Repo, AppPaths Paths) CreateRepository()
    {
        var paths = new AppPaths(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
        paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        return (repo, paths);
    }

    [Fact]
    public async Task CachedForecasts_RefreshAfterNewUsageAndClear()
    {
        var (repo, _) = CreateRepository();
        await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        await repo.UpsertProfileAsync(new AccountProfile(id, "Test", "", "", "#10A37F", "fp",
            AccountStatus.Available, false, now, null, now));
        Task Save(int minutesAgo, double remaining) => repo.SaveUsageAsync(new UsageSnapshot(id,
            [new("5h", 18000, remaining, now.AddHours(3), QuotaSource.Automatic)], now.AddMinutes(-minutesAgo), true, "ok"));
        await Save(60, 100);
        await Save(30, 90);
        var vm = new AnalyticsViewModel(repo, () => true, (ru, en) => en);
        await vm.SetRangeAsync("24h");
        var estimate = vm.KpiActiveWorkRemaining;
        await vm.LoadAsync();
        Assert.Equal(estimate, vm.KpiActiveWorkRemaining);
        await Save(0, 80);
        await vm.LoadAsync();
        Assert.False(vm.HasError, vm.ErrorMessage);
        Assert.Equal("80%", vm.KpiLowestQuotaNow);
        Assert.NotEqual(estimate, vm.KpiActiveWorkRemaining);
        await repo.ClearUsageHistoryAsync();
        await vm.LoadAsync();
        Assert.False(vm.HasChartData);
    }

    [Fact]
    public void FivePercentInThirtyMinutes_YieldsTenPercentPerHour()
    {
        // 10:00 (100%) -> 10:30 (95%)
        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(30);
        var pId = Guid.NewGuid();

        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, t0.AddHours(5), t0),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 95.0, t0.AddHours(5), t1)
        };

        var segments = AnalyticsDataCalculator.ExtractActiveSegments(points);
        Assert.Single(segments);
        Assert.Equal(5.0, segments[0].ConsumedPercent, 2);
        Assert.Equal(1800.0, segments[0].ActiveDurationSeconds, 1);
        Assert.Equal(10.0, segments[0].BurnRatePerHour, 2);

        var analysis = AnalyticsDataCalculator.AnalyzeWindow(pId, "UserA", AccountProvider.Codex, "5h", points);
        Assert.NotNull(analysis.TypicalBurnRatePerHour);
        Assert.Equal(10.0, analysis.TypicalBurnRatePerHour.Value, 2);
    }

    [Fact]
    public void FivePercentInThirtyMinutes_ThenSixHoursUnchanged_DoesNotDiluteRate()
    {
        // 10:00 (100%) -> 10:30 (95%) -> 16:30 (95% - 6 hours idle)
        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(30);
        var t2 = t1.AddHours(6);
        var pId = Guid.NewGuid();

        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, t0.AddHours(5), t0),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 95.0, t0.AddHours(5), t1),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 95.0, t0.AddHours(11), t2)
        };

        var segments = AnalyticsDataCalculator.ExtractActiveSegments(points);
        // The 6-hour idle period (95% -> 95%) must NOT be included as an active segment
        Assert.Single(segments);
        Assert.Equal(10.0, segments[0].BurnRatePerHour, 2);

        var analysis = AnalyticsDataCalculator.AnalyzeWindow(pId, "UserA", AccountProvider.Codex, "5h", points);
        Assert.NotNull(analysis.TypicalBurnRatePerHour);
        // Rate is still 10%/h and was not diluted to 5% / 6.5h = 0.77%/h
        Assert.Equal(10.0, analysis.TypicalBurnRatePerHour.Value, 2);
    }

    [Fact]
    public void ResetJump_IsExcluded()
    {
        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddHours(1);
        var t2 = t1.AddMinutes(30);
        var pId = Guid.NewGuid();

        var resetTime = t0.AddMinutes(45);

        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 10.0, resetTime, t0),
            // Reset jump at 11:00 (reset occurred at 10:45) -> 100%
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, resetTime.AddHours(5), t1),
            // Normal consumption after reset -> 95%
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 95.0, resetTime.AddHours(5), t2)
        };

        var segments = AnalyticsDataCalculator.ExtractActiveSegments(points);
        // The reset jump (10% -> 100%) is excluded; only the post-reset consumption (100% -> 95%) is included
        Assert.Single(segments);
        Assert.Equal(100.0, segments[0].StartPercent);
        Assert.Equal(95.0, segments[0].EndPercent);
    }

    [Fact]
    public void CachedRepeatedPoints_AreExcluded()
    {
        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(15);
        var pId = Guid.NewGuid();

        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 80.0, t0.AddHours(5), t0, QuotaSource.Cached),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 80.0, t0.AddHours(5), t1, QuotaSource.Cached)
        };

        var segments = AnalyticsDataCalculator.ExtractActiveSegments(points);
        Assert.Empty(segments);
    }

    [Fact]
    public void PercentageIncrease_IsExcluded()
    {
        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(15);
        var pId = Guid.NewGuid();

        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 50.0, t0.AddHours(5), t0),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 60.0, t0.AddHours(5), t1)
        };

        var segments = AnalyticsDataCalculator.ExtractActiveSegments(points);
        Assert.Empty(segments);
    }

    [Fact]
    public void LongSparseGap_IsCappedByDefinedRule()
    {
        // 80% -> 75% over 6 hours (offline / overnight work gap)
        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddHours(6);
        var pId = Guid.NewGuid();

        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 80.0, t0.AddHours(24), t0),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 75.0, t0.AddHours(24), t1)
        };

        var maxCap = TimeSpan.FromMinutes(45);
        var segments = AnalyticsDataCalculator.ExtractActiveSegments(points, maxCap);

        Assert.Single(segments);
        // Capped active duration is 45m (2700s) rather than 6h (21600s)
        Assert.Equal(2700.0, segments[0].ActiveDurationSeconds);
        // Rate is 5% / 0.75h = 6.67%/h (instead of 5% / 6h = 0.83%/h)
        Assert.Equal(5.0 / 0.75, segments[0].BurnRatePerHour, 2);
    }

    [Fact]
    public void MultipleConsumingSegments_CombinedCorrectly()
    {
        // Segment 1: 100% -> 95% in 30m (5% in 0.5h)
        // Segment 2: 95% -> 85% in 60m (10% in 1.0h)
        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(30);
        var t2 = t1.AddMinutes(60);
        var pId = Guid.NewGuid();

        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, t0.AddHours(5), t0),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 95.0, t0.AddHours(5), t1),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 85.0, t0.AddHours(5), t2)
        };

        var analysis = AnalyticsDataCalculator.AnalyzeWindow(pId, "UserA", AccountProvider.Codex, "5h", points);
        Assert.Equal(2, analysis.Segments.Count);
        Assert.Equal(15.0, analysis.TotalConsumedPercent, 2);
        Assert.Equal(5400.0, analysis.TotalActiveDurationSeconds, 1); // 1.5 hours
        // Typical rate: 15% / 1.5h = 10.0%/h
        Assert.NotNull(analysis.TypicalBurnRatePerHour);
        Assert.Equal(10.0, analysis.TypicalBurnRatePerHour.Value, 2);
    }

    [Fact]
    public void RecentVsTypicalRates_DifferAppropriately()
    {
        // Morning: 100% -> 90% over 1 hour (10%/h)
        // Afternoon: 90% -> 75% over 30 min (30%/h burst)
        var t0 = new DateTimeOffset(2026, 8, 27, 9, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddHours(1);
        var t2 = t1.AddHours(3); // 3h idle
        var t3 = t2.AddMinutes(30); // 30 min burst
        var pId = Guid.NewGuid();

        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, t0.AddHours(12), t0),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 90.0, t0.AddHours(12), t1),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 90.0, t0.AddHours(12), t2),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 75.0, t0.AddHours(12), t3)
        };

        var analysis = AnalyticsDataCalculator.AnalyzeWindow(pId, "UserA", AccountProvider.Codex, "5h", points);
        Assert.NotNull(analysis.TypicalBurnRatePerHour);
        Assert.NotNull(analysis.RecentBurnRatePerHour);

        // Typical: (10 + 15) / (1.0 + 0.5) = 25 / 1.5 = 16.67%/h
        Assert.Equal(25.0 / 1.5, analysis.TypicalBurnRatePerHour.Value, 2);
        // Recent burst: 15 / 0.5 = 30.0%/h
        Assert.Equal(30.0, analysis.RecentBurnRatePerHour.Value, 2);
    }

    [Fact]
    public void ForecastRemaining_CalculatesAccurately()
    {
        // 30% remaining, 10%/h active burn => 3 hours active work remaining
        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(30);
        var pId = Guid.NewGuid();

        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 35.0, t0.AddHours(5), t0),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 30.0, t0.AddHours(5), t1)
        };

        var analysis = AnalyticsDataCalculator.AnalyzeWindow(pId, "UserA", AccountProvider.Codex, "5h", points);
        Assert.NotNull(analysis.ActiveWorkRemaining);
        Assert.Equal(3.0, analysis.ActiveWorkRemaining.Value.TotalHours, 1);

        var formatted = AnalyticsDataCalculator.FormatActiveWorkRemaining(analysis.ActiveWorkRemaining, english: true);
        Assert.Equal("~3h 00m", formatted);
    }

    [Fact]
    public void InsufficientEvidence_ReturnsNoForecast()
    {
        // Flat/unchanged 100% quota -> 0 consuming segments
        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(30);
        var pId = Guid.NewGuid();

        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, t0.AddHours(5), t0),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, t0.AddHours(5), t1)
        };

        var analysis = AnalyticsDataCalculator.AnalyzeWindow(pId, "UserA", AccountProvider.Codex, "5h", points);
        Assert.Null(analysis.TypicalBurnRatePerHour);
        Assert.Null(analysis.ActiveWorkRemaining);
        Assert.Equal(ForecastConfidence.None, analysis.Confidence);

        var formatted = AnalyticsDataCalculator.FormatActiveWorkRemaining(analysis.ActiveWorkRemaining, english: true);
        Assert.Equal("Not enough data", formatted);
    }

    [Fact]
    public void ConfidenceLevels_ReflectSustainedEvidence()
    {
        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var pId = Guid.NewGuid();

        // 4 consistent segments spanning 2 hours and 20% consumed
        var pointsHigh = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, t0.AddHours(5), t0),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 95.0, t0.AddHours(5), t0.AddMinutes(30)),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 90.0, t0.AddHours(5), t0.AddMinutes(60)),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 85.0, t0.AddHours(5), t0.AddMinutes(90)),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 80.0, t0.AddHours(5), t0.AddMinutes(120))
        };

        var analysisHigh = AnalyticsDataCalculator.AnalyzeWindow(pId, "UserA", AccountProvider.Codex, "5h", pointsHigh);
        Assert.Equal(ForecastConfidence.High, analysisHigh.Confidence);

        // Small 1-segment history (2% consumed in 15m)
        var pointsLow = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, t0.AddHours(5), t0),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 98.0, t0.AddHours(5), t0.AddMinutes(15))
        };

        var analysisLow = AnalyticsDataCalculator.AnalyzeWindow(pId, "UserA", AccountProvider.Codex, "5h", pointsLow);
        Assert.Equal(ForecastConfidence.Low, analysisLow.Confidence);
    }

    [Fact]
    public void EachQuotaWindowAnalyzedSeparately()
    {
        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(30);
        var pId = Guid.NewGuid();

        // 5h window: 100% -> 90% in 30m (20%/h rate)
        // weekly window: 100% -> 98% in 30m (4%/h rate)
        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, t0.AddHours(5), t0),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 90.0, t0.AddHours(5), t1),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "weekly", 604800, 100.0, t0.AddDays(7), t0),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "weekly", 604800, 98.0, t0.AddDays(7), t1)
        };

        var result = AnalyticsDataCalculator.Calculate(
            points, "24h", AccountProvider.Codex, "UserA", null, t0.AddHours(-24), t1, true);

        Assert.Equal(2, result.WindowAnalyses.Count);

        var analysis5h = result.WindowAnalyses.First(w => w.Kind == "5h");
        var analysisWeekly = result.WindowAnalyses.First(w => w.Kind == "weekly");

        Assert.Equal(20.0, analysis5h.TypicalBurnRatePerHour!.Value, 2);
        Assert.Equal(4.0, analysisWeekly.TypicalBurnRatePerHour!.Value, 2);
    }

    [Fact]
    public void SmoothedInterpolatedPoints_NeverUsedByCalculator()
    {
        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(30);
        var pId = Guid.NewGuid();

        var rawPoints = new List<QuotaHistoryPoint>
        {
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, t0.AddHours(5), t0),
            new(pId, "UserA", AccountProvider.Codex, "#10A37F", "5h", 18000, 95.0, t0.AddHours(5), t1)
        };

        // Run calculation with raw points
        var result = AnalyticsDataCalculator.Calculate(
            rawPoints, "24h", AccountProvider.Codex, "UserA", null, t0.AddHours(-24), t1, true);

        // Visual spline points are generated separately for rendering
        Assert.Single(result.Series);
        var visualPoints = result.Series[0].Points;

        // The calculator's window analysis must operate strictly on raw input points (2 segments count = 1),
        // completely untouched by any visual spline interpolation geometry
        Assert.Single(result.WindowAnalyses);
        Assert.Single(result.WindowAnalyses[0].Segments);
        Assert.Equal(10.0, result.WindowAnalyses[0].TypicalBurnRatePerHour!.Value, 2);
    }

    [Fact]
    public async Task AnalyticsViewModel_InitializeFilters_RestoresSavedSettings()
    {
        var (repo, paths) = CreateRepository();
        await repo.InitializeAsync();

        var initialSettings = new AppSettings(
            paths.CodexHome, "Dark", false,
            AnalyticsRange: "7d",
            AnalyticsProvider: "Claude",
            AnalyticsAccount: "my_claude",
            AnalyticsWindows: "7d");

        await repo.SaveSettingsAsync(initialSettings);

        var vm = new AnalyticsViewModel(repo, () => true, (ru, en) => en);
        await vm.InitializeFiltersAsync(initialSettings);

        Assert.Equal("7d", vm.SelectedRange);
        Assert.Equal("Claude", vm.SelectedProvider);
        Assert.True(vm.IsRange7d);
        Assert.True(vm.IsProviderClaude);
    }

    [Fact]
    public async Task AnalyticsViewModel_FilterPersistence_SavesToSettings()
    {
        var (repo, paths) = CreateRepository();
        await repo.InitializeAsync();

        var vm = new AnalyticsViewModel(repo, () => true, (ru, en) => en);

        await vm.SetRangeAsync("30d");
        await vm.SetProviderAsync("Antigravity");

        var saved = await repo.GetSettingsAsync();
        Assert.Equal("30d", saved.AnalyticsRange);
        Assert.Equal("Antigravity", saved.AnalyticsProvider);
    }

    [Fact]
    public async Task AnalyticsViewModel_RemovedAccountFallback_GracefullyFallsBackToAll()
    {
        var (repo, paths) = CreateRepository();
        await repo.InitializeAsync();

        var pId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var p = new AccountProfile(pId, "ActiveUser", "user@example.com", "", "#10A37F", "fp1", AccountStatus.Available, true, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(p);
        await repo.SaveUsageAsync(new UsageSnapshot(pId, [new QuotaWindow("5h", 18000, 80, now.AddHours(2), QuotaSource.Automatic)], now, true, "ok"));

        var vm = new AnalyticsViewModel(repo, () => true, (ru, en) => en);
        vm.SelectedAccount = "DeletedOldUser";

        await vm.LoadAsync();

        // Since "DeletedOldUser" does not exist in points, it falls back gracefully to "ActiveUser" or "All"
        Assert.True(vm.SelectedAccount == "ActiveUser" || vm.SelectedAccount == "All");
    }

    [Fact]
    public async Task AnalyticsViewModel_StaleRequestProtection_IgnoresOutdatedResults()
    {
        var (repo, paths) = CreateRepository();
        await repo.InitializeAsync();

        var vm = new AnalyticsViewModel(repo, () => true, (ru, en) => en);

        // Fire multiple range switches rapidly
        var t1 = vm.SetRangeAsync("24h");
        var t2 = vm.SetRangeAsync("7d");
        var t3 = vm.SetRangeAsync("30d");

        await Task.WhenAll(t1, t2, t3);

        Assert.Equal("30d", vm.SelectedRange);
        Assert.False(vm.IsLoading);
        Assert.False(vm.HasError);
    }

    [Fact]
    public async Task AnalyticsViewModel_EventMarkers_MapsSwitchAndAutoFailoverEvents_AndExcludesNotificationOnly()
    {
        var (repo, paths) = CreateRepository();
        await repo.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var pId = Guid.NewGuid();
        var profile = new AccountProfile(pId, "WorkAccount", "work@example.com", "", "#10A37F", "fp1", AccountStatus.Available, true, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(profile);
        await repo.SaveUsageAsync(new UsageSnapshot(pId, [new QuotaWindow("5h", 18000, 80, now.AddHours(2), QuotaSource.Automatic)], now.AddHours(-1), true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(pId, [new QuotaWindow("5h", 18000, 60, now.AddHours(2), QuotaSource.Automatic)], now, true, "ok"));

        // Add 3 relevant switch events and 1 notification-only entry with distinct timestamps
        await repo.AddHistoryAsync("auto_failover", pId, "Auto-Failover: OldAcc → WorkAccount (Rate limit reached)", true, now.AddMinutes(-45));
        await repo.AddHistoryAsync("switch", pId, "Codex: WorkAccount → PersonalAcc", true, now.AddMinutes(-30));
        await repo.AddHistoryAsync("plan_changed", pId, "WorkAccount: Free → Plus", true, now.AddMinutes(-15));
        await repo.AddHistoryAsync("notification", null, "Hourly periodic status", true, now.AddMinutes(-5));

        var vm = new AnalyticsViewModel(repo, () => true, (ru, en) => en);
        await vm.SetRangeAsync("24h");

        // The all-accounts overview stays readable: only account transitions are shown.
        Assert.Equal(2, vm.EventMarkers.Count);
        Assert.Contains(vm.EventMarkers, e => e.Title == "Auto-Failover" && e.Glyph == "⚡");
        Assert.Contains(vm.EventMarkers, e => e.Title == "Manual switch" && e.Glyph == "⇄");
        Assert.DoesNotContain(vm.EventMarkers, e => e.Title == "Plan changed");
        Assert.DoesNotContain(vm.EventMarkers, e => e.Title.Contains("Hourly periodic status"));

        // Test hover HUD on event marker
        var failoverMarker = vm.EventMarkers.First(e => e.Title == "Auto-Failover");
        vm.UpdateHover(failoverMarker.X, 800.0);
        Assert.True(vm.IsHoverActive);
        Assert.True(vm.HasHoverEvent);
        Assert.Equal("Auto-Failover", vm.HoverEventTitle);
    }

    [Fact]
    public async Task AnalyticsViewModel_ConsumptionAndExplanation_PopulatesAccurately()
    {
        var (repo, paths) = CreateRepository();
        await repo.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var pId = Guid.NewGuid();
        var profile = new AccountProfile(pId, "Alice", "alice@example.com", "", "#10A37F", "fp1", AccountStatus.Available, true, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(profile);

        // 100% -> 90% (10% consumed over 30 mins)
        await repo.SaveUsageAsync(new UsageSnapshot(pId, [new QuotaWindow("5h", 18000, 100, now.AddHours(4), QuotaSource.Automatic)], now.AddMinutes(-30), true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(pId, [new QuotaWindow("5h", 18000, 90, now.AddHours(4), QuotaSource.Automatic)], now, true, "ok"));

        var vm = new AnalyticsViewModel(repo, () => true, (ru, en) => en);
        await vm.SetRangeAsync("24h");

        Assert.Equal("90%", vm.KpiLowestQuotaNow);
        Assert.Contains("10%", vm.KpiConsumptionInPeriod);
        Assert.Equal("20%/h", vm.KpiActiveBurnRate);
        Assert.Contains("Based on this account's recent 5h usage", vm.SelectedAccountExplanation);
        Assert.NotEqual("Not enough data", vm.KpiActiveWorkRemaining);
    }

    [Fact]
    public async Task AnalyticsViewModel_ChartModeSwitch_RebuildsVisibleSeries()
    {
        var (repo, _) = CreateRepository();
        await repo.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var profileId = Guid.NewGuid();
        await repo.UpsertProfileAsync(new AccountProfile(
            profileId, "DualWindow", "dual@example.com", "", "#4285F4", "fp-dual",
            AccountStatus.Available, true, now, null, now, AccountProvider.Codex));
        await repo.SaveUsageAsync(new UsageSnapshot(profileId,
        [
            new QuotaWindow("5h", 18000, 35, now.AddHours(4), QuotaSource.Automatic),
            new QuotaWindow("weekly", 604800, 82, now.AddDays(6), QuotaSource.Automatic)
        ], now, true, "ok"));

        var vm = new AnalyticsViewModel(repo, () => true, (ru, en) => en);
        await vm.SetProviderAsync("Codex");
        await vm.SetChartModeAsync("5h");

        Assert.True(vm.IsChartMode5h);
        Assert.Single(vm.ChartSeries);
        Assert.Contains("5h", vm.ChartSeries[0].Title);

        await vm.SetChartModeAsync("full");

        Assert.True(vm.IsChartModeFull);
        Assert.Single(vm.ChartSeries);
        Assert.Contains("7d", vm.ChartSeries[0].Title);
    }

    [Fact]
    public void Analytics_AllProvidersOverview_CollapsesToLowestQuotaPerProvider()
    {
        var now = new DateTimeOffset(2026, 8, 29, 12, 0, 0, TimeSpan.Zero);
        var points = new List<QuotaHistoryPoint>
        {
            new(Guid.NewGuid(), "Codex A", AccountProvider.Codex, "#4285F4", "weekly", 604800, 75, now.AddDays(6), now),
            new(Guid.NewGuid(), "Codex B", AccountProvider.Codex, "#10A37F", "weekly", 604800, 42, now.AddDays(6), now),
            new(Guid.NewGuid(), "Codex C", AccountProvider.Codex, "#3B82F6", "weekly", 604800, 68, now.AddDays(6), now),
            new(Guid.NewGuid(), "Claude A", AccountProvider.Claude, "#D97757", "weekly", 604800, 61, now.AddDays(6), now)
        };

        var overview = AnalyticsDataCalculator.Calculate(
            points, "24h", null, "All", null, now.AddHours(-24), now, english: true, chartMode: "full");

        Assert.Equal(2, overview.Series.Count);
        var codex = Assert.Single(overview.Series.Where(x => x.Title.StartsWith("Codex")));
        Assert.Contains("lowest quota", codex.Title);
        Assert.Equal(42, Assert.Single(codex.Points).PercentLeft);

        var detailed = AnalyticsDataCalculator.Calculate(
            points, "24h", AccountProvider.Codex, "All", null, now.AddHours(-24), now, english: true, chartMode: "full");
        Assert.Equal(3, detailed.Series.Count);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}
