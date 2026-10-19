using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class PostRcUxAndStatisticsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "post-rc-ux-stats-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        L10n.Apply("English");
    }

    [Fact]
    public void PartA_NavigationAndSettingsLabels_AreFullyLocalizedInBothLanguages()
    {
        L10n.Apply("English");
        Assert.Equal("Codex", L10n.Get("NavCodex"));
        Assert.Equal("Claude", L10n.Get("NavClaude"));
        Assert.Equal("Antigravity IDE", L10n.Get("NavAntigravity"));
        Assert.Equal("General", L10n.Get("SettingsGeneral"));
        Assert.Equal("Automation", L10n.Get("SettingsAutomation"));
        Assert.Equal("Notifications", L10n.Get("SettingsNotifications"));
        Assert.Equal("Data & Recovery", L10n.Get("SettingsData"));
        Assert.Equal("History", L10n.Get("SettingsHistory"));
        Assert.Equal("Advanced", L10n.Get("SettingsAdvanced"));

        L10n.Apply("Russian");
        Assert.Equal("Codex", L10n.Get("NavCodex"));
        Assert.Equal("Claude", L10n.Get("NavClaude"));
        Assert.Equal("Antigravity IDE", L10n.Get("NavAntigravity"));
        Assert.Equal("Общие", L10n.Get("SettingsGeneral"));
        Assert.Equal("Автоматизация", L10n.Get("SettingsAutomation"));
        Assert.Equal("Уведомления", L10n.Get("SettingsNotifications"));
        Assert.Equal("Данные и восстановление", L10n.Get("SettingsData"));
        Assert.Equal("История", L10n.Get("SettingsHistory"));
        Assert.Equal("Дополнительно", L10n.Get("SettingsAdvanced"));
    }

    [Fact]
    public void PartB_HistoryNoiseFiltering_ExcludesNotificationTransportAndAutoRefreshEvents()
    {
        var now = DateTimeOffset.UtcNow;
        var validUserActions = new[]
        {
            new HistoryEntry(1, now, "switch", Guid.NewGuid(), "Codex: acc1 -> acc2", true),
            new HistoryEntry(2, now, "auto_failover", Guid.NewGuid(), "Claude: low quota failover", true),
            new HistoryEntry(3, now, "capture", Guid.NewGuid(), "Captured live session", true),
            new HistoryEntry(4, now, "delete", Guid.NewGuid(), "Deleted profile", true),
            new HistoryEntry(5, now, "pause", Guid.NewGuid(), "Paused account", true),
            new HistoryEntry(6, now, "resume", Guid.NewGuid(), "Resumed account", true),
            new HistoryEntry(7, now, "import", Guid.NewGuid(), "Imported account", true),
            new HistoryEntry(8, now, "package-export", Guid.NewGuid(), "Exported package", true),
            new HistoryEntry(9, now, "gateway-applied", Guid.NewGuid(), "Applied gateway", true),
            new HistoryEntry(10, now, "restore", Guid.NewGuid(), "Restored data", true),
            new HistoryEntry(11, now, "conversation_continuation", Guid.NewGuid(), "Continuation launched", true)
        };

        foreach (var action in validUserActions)
        {
            Assert.True(DataSettingsViewModel.IsUserActionHistory(action), $"Expected {action.EventType} to be user action history");
        }

        var noiseEvents = new[]
        {
            new HistoryEntry(12, now, "notification-sent", Guid.NewGuid(), "Telegram notification sent", true),
            new HistoryEntry(13, now, "notification-failed", Guid.NewGuid(), "Discord notification failed", false),
            new HistoryEntry(14, now, "notification", Guid.NewGuid(), "Transport message", true),
            new HistoryEntry(15, now, "telegram-sent", Guid.NewGuid(), "Sent to chat", true),
            new HistoryEntry(16, now, "discord-sent", Guid.NewGuid(), "Sent to webhook", true),
            new HistoryEntry(17, now, "auto-refresh", Guid.NewGuid(), "Refreshed usage in background", true),
            new HistoryEntry(18, now, "background-sync", Guid.NewGuid(), "Sync tick", true)
        };

        foreach (var noise in noiseEvents)
        {
            Assert.False(DataSettingsViewModel.IsUserActionHistory(noise), $"Expected {noise.EventType} to be filtered out as noise");
        }
    }

    [Fact]
    public void PartC_HistoryLocalization_DynamicallySwitchesBetweenRuAndEn()
    {
        var now = DateTimeOffset.UtcNow;
        var switchEntry = new HistoryEntry(1, now, "switch", Guid.NewGuid(), "Codex: acc1 → acc2", true);
        var failoverEntry = new HistoryEntry(2, now, "auto_failover", Guid.NewGuid(), "Claude: failover to acc3", true);
        var captureEntry = new HistoryEntry(3, now, "capture", Guid.NewGuid(), "Captured new account 'work@co.com'", true);
        var pauseEntry = new HistoryEntry(4, now, "pause", Guid.NewGuid(), "Account 'test' paused", true);
        var resumeEntry = new HistoryEntry(5, now, "resume", Guid.NewGuid(), "Account 'test' resumed", true);
        var deleteEntry = new HistoryEntry(6, now, "delete", Guid.NewGuid(), "Deleted profile 'old'", true);

        // English
        L10n.Apply("English");
        var rowSwitchEn = new HistoryRowViewModel(switchEntry, english: true);
        Assert.Equal("SWITCH", rowSwitchEn.BadgeText);
        Assert.Contains("acc1 → acc2", rowSwitchEn.Message);

        var rowFailoverEn = new HistoryRowViewModel(failoverEntry, english: true);
        Assert.Equal("FAILOVER", rowFailoverEn.BadgeText);

        var rowCaptureEn = new HistoryRowViewModel(captureEntry, english: true);
        Assert.Equal("SAVED", rowCaptureEn.BadgeText);

        var rowPauseEn = new HistoryRowViewModel(pauseEntry, english: true);
        Assert.Equal("PAUSE", rowPauseEn.BadgeText);

        // Russian
        L10n.Apply("Russian");
        var rowSwitchRu = new HistoryRowViewModel(switchEntry, english: false);
        Assert.Equal("СМЕНА", rowSwitchRu.BadgeText);
        Assert.Contains("acc1 → acc2", rowSwitchRu.Message);

        var rowFailoverRu = new HistoryRowViewModel(failoverEntry, english: false);
        Assert.Equal("АВТОСМЕНА", rowFailoverRu.BadgeText);

        var rowCaptureRu = new HistoryRowViewModel(captureEntry, english: false);
        Assert.Equal("СОХРАНЕНО", rowCaptureRu.BadgeText);

        var rowPauseRu = new HistoryRowViewModel(pauseEntry, english: false);
        Assert.Equal("ПАУЗА", rowPauseRu.BadgeText);
    }

    [Fact]
    public void PartE_AnalyticsV3_DualWindows_Calculates5hAndFullLimitCorrectly()
    {
        var pId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var t0 = now.AddHours(-1);

        // Account with both 5h window (100% -> 40% = 60% used) and 7d full limit window (100% -> 80% = 20% used)
        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "DualAcc", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, now.AddHours(2), t0),
            new(pId, "DualAcc", AccountProvider.Codex, "#10A37F", "5h", 18000, 40.0, now.AddHours(2), now),
            new(pId, "DualAcc", AccountProvider.Codex, "#10A37F", "7d", 604800, 100.0, now.AddDays(5), t0),
            new(pId, "DualAcc", AccountProvider.Codex, "#10A37F", "7d", 604800, 80.0, now.AddDays(5), now)
        };

        var result = AnalyticsDataCalculator.Calculate(points, "24h", null, "All", null, t0.AddHours(-1), now, english: true, chartMode: "full");

        Assert.Equal("60%", result.Kpis.Quota5hUsage);
        Assert.Equal("20%", result.Kpis.FullLimitUsage);
    }

    [Fact]
    public void PartE_AnalyticsV3_ChartModeFiltering_FiltersSeriesProperly()
    {
        var pId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow.AddHours(-1);
        var now = DateTimeOffset.UtcNow;

        var points = new List<QuotaHistoryPoint>
        {
            new(pId, "Acc1", AccountProvider.Claude, "#D97757", "5h", 18000, 100.0, now.AddHours(2), t0),
            new(pId, "Acc1", AccountProvider.Claude, "#D97757", "5h", 18000, 50.0, now.AddHours(2), now),
            new(pId, "Acc1", AccountProvider.Claude, "#D97757", "30d", 2592000, 100.0, now.AddDays(20), t0),
            new(pId, "Acc1", AccountProvider.Claude, "#D97757", "30d", 2592000, 90.0, now.AddDays(20), now)
        };

        // 1. ChartMode "full" should only keep 30d
        var fullResult = AnalyticsDataCalculator.Calculate(points, "30d", null, "All", null, t0.AddHours(-1), now, english: true, chartMode: "full");
        Assert.Single(fullResult.Series);
        Assert.Contains("30d", fullResult.Series[0].Title);

        // 2. ChartMode "5h" should only keep 5h
        var shortResult = AnalyticsDataCalculator.Calculate(points, "24h", null, "All", null, t0.AddHours(-1), now, english: true, chartMode: "5h");
        Assert.Single(shortResult.Series);
        Assert.Contains("5h", shortResult.Series[0].Title);

        // 3. ChartMode "all" should keep both
        var allResult = AnalyticsDataCalculator.Calculate(points, "30d", null, "All", null, t0.AddHours(-1), now, english: true, chartMode: "all");
        Assert.Equal(2, allResult.Series.Count);
    }

    [Fact]
    public void Analytics_Antigravity5hMode_UsesOnlyCanonicalGeminiWindow_AndShowsWorkEquivalents()
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var t0 = now.AddHours(-1);
        var points = new List<QuotaHistoryPoint>
        {
            new(id, "Anti", AccountProvider.Antigravity, "#4285F4", "gemini_5h", 18000, 100, now.AddHours(4), t0),
            new(id, "Anti", AccountProvider.Antigravity, "#4285F4", "gemini_5h", 18000, 50, now.AddHours(4), now),
            new(id, "Anti", AccountProvider.Antigravity, "#4285F4", "claude_gpt_5h", 18000, 100, now.AddHours(4), t0),
            new(id, "Anti", AccountProvider.Antigravity, "#4285F4", "claude_gpt_5h", 18000, 0, now.AddHours(4), now),
            new(id, "Anti", AccountProvider.Antigravity, "#4285F4", "gemini_weekly", 604800, 100, now.AddDays(6), t0),
            new(id, "Anti", AccountProvider.Antigravity, "#4285F4", "gemini_weekly", 604800, 90, now.AddDays(6), now)
        };

        var result = AnalyticsDataCalculator.Calculate(
            points, "24h", AccountProvider.Antigravity, "Anti", null,
            t0.AddMinutes(-1), now, english: true, chartMode: "5h");

        var series = Assert.Single(result.Series);
        Assert.Contains("Gemini (5h)", series.Title);
        Assert.Equal("50%", result.Kpis.Quota5hUsage);
        Assert.Equal("≈1h 00m", result.Kpis.Quota5hUsedActiveWork);
        Assert.Equal("100% ≈2h 00m", result.Kpis.Quota5hFullQuotaWork);
        Assert.Equal("≈1h 00m", result.Kpis.FullLimitUsedActiveWork);
        Assert.Equal("100% ≈10h 00m", result.Kpis.FullLimitFullQuotaWork);
    }

    [Fact]
    public void AccountVisualColor_ProducesStableDistinctProviderTint()
    {
        var first = AccountVisualColor.For(Guid.Parse("00000000-0000-0000-0000-000000000001"), AccountProvider.Antigravity);
        var second = AccountVisualColor.For(Guid.Parse("00000000-0000-0000-0000-000000000002"), AccountProvider.Antigravity);

        Assert.Equal(first, AccountVisualColor.For(Guid.Parse("00000000-0000-0000-0000-000000000001"), AccountProvider.Antigravity));
        Assert.NotEqual(first, second);
        Assert.Matches("^#[0-9A-F]{6}$", first);
    }

    [Fact]
    public void PartF_Statistics_MergedActiveWorkTime_DoesNotDoubleCountOverlappingWindows()
    {
        var pId = Guid.NewGuid();
        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(30); // 30 min active

        var profile = new AccountProfile(pId, "AccA", "acca@example.com", "", "#10A37F", "fp", AccountStatus.Active, true, t0, t1, t1, AccountProvider.Codex);

        // Account with two windows consuming at the same exact time
        var points = new List<QuotaHistoryPoint>
        {
            // 5h window: 100% -> 90% (30 min active)
            new(pId, "AccA", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, t0.AddHours(5), t0),
            new(pId, "AccA", AccountProvider.Codex, "#10A37F", "5h", 18000, 90.0, t0.AddHours(5), t1),

            // 7d window: 100% -> 95% at the exact same time
            new(pId, "AccA", AccountProvider.Codex, "#10A37F", "7d", 604800, 100.0, t0.AddDays(7), t0),
            new(pId, "AccA", AccountProvider.Codex, "#10A37F", "7d", 604800, 95.0, t0.AddDays(7), t1)
        };

        var stats = StatisticsDataCalculator.Calculate(new[] { profile }, points, new List<HistoryEntry>(), "24h", null, t0.AddHours(-1), t1.AddHours(1), english: true);

        // Active work should be 30 minutes, NOT 60 minutes
        Assert.Equal("30m", stats.Overall.TotalActiveWorkTime);

        var accRow = Assert.Single(stats.AccountRows);
        Assert.Equal(1800, accRow.ActiveWorkDurationSeconds, 1);
        Assert.Equal(100.0, accRow.SharePercentage, 1);
        Assert.Equal("30m", accRow.FormattedActiveWorkTime);
    }

    [Fact]
    public void PartF_Statistics_MultiAccountShareAndEfficiency_CalculatesAccurately()
    {
        var pId1 = Guid.NewGuid();
        var pId2 = Guid.NewGuid();

        var t0 = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddHours(1); // Acc1 active for 1h (100% -> 80% = 20% consumed)
        var t2 = t1.AddHours(2); // Acc2 active for 2h (100% -> 80% = 20% consumed)

        var profile1 = new AccountProfile(pId1, "Acc1", "acc1@example.com", "", "#10A37F", "fp1", AccountStatus.Active, true, t0, t1, t1, AccountProvider.Codex);
        var profile2 = new AccountProfile(pId2, "Acc2", "acc2@example.com", "", "#D97757", "fp2", AccountStatus.Available, false, t0, t2, t2, AccountProvider.Claude);

        var points = new List<QuotaHistoryPoint>
        {
            // Acc1 (Codex): 1h active (10:00 -> 11:00), 20% 5h consumed -> 30 min per 10%
            new(pId1, "Acc1", AccountProvider.Codex, "#10A37F", "5h", 18000, 100.0, t0.AddHours(5), t0),
            new(pId1, "Acc1", AccountProvider.Codex, "#10A37F", "5h", 18000, 80.0, t0.AddHours(5), t1),

            // Acc2 (Claude): 2h active with 1h consecutive intervals (11:00 -> 12:00 -> 13:00), 20% 5h consumed -> 60 min per 10%
            new(pId2, "Acc2", AccountProvider.Claude, "#D97757", "5h", 18000, 100.0, t1.AddHours(5), t1),
            new(pId2, "Acc2", AccountProvider.Claude, "#D97757", "5h", 18000, 90.0, t1.AddHours(5), t1.AddHours(1)),
            new(pId2, "Acc2", AccountProvider.Claude, "#D97757", "5h", 18000, 80.0, t1.AddHours(5), t2)
        };

        var history = new List<HistoryEntry>
        {
            new(1, t0, "switch", pId1, "Codex: switch to Acc1", true),
            new(2, t1, "auto_failover", pId2, "Claude: auto-failover to Acc2", true)
        };

        var stats = StatisticsDataCalculator.Calculate(new[] { profile1, profile2 }, points, history, "24h", null, t0.AddHours(-1), t2.AddHours(1), english: true);

        // Total active time = 1h + 2h = 3h = "3h 0m"
        Assert.Equal("3h 0m", stats.Overall.TotalActiveWorkTime);
        Assert.Equal(2, stats.Overall.TotalAccountsUsed);
        Assert.Equal(1, stats.Overall.TotalManualSwitches);
        Assert.Equal(1, stats.Overall.TotalAutoFailoverSwitches);
        Assert.Equal("Acc2", stats.Overall.MostUsedAccountName);

        // Check Account 1 (Codex)
        var row1 = Assert.Single(stats.AccountRows, r => r.AccountName == "Acc1");
        Assert.Equal(3600, row1.ActiveWorkDurationSeconds, 1);
        Assert.Equal(33.3, row1.SharePercentage, 1); // 1h / 3h = 33.3%
        Assert.Equal(1, row1.SwitchCount);
        Assert.Equal(0, row1.AutoFailoverCount);
        Assert.Equal("20%", row1.QuotaConsumed5h);
        Assert.Equal("30 min / 10% limit", row1.EfficiencyText);

        // Check Account 2 (Claude)
        var row2 = Assert.Single(stats.AccountRows, r => r.AccountName == "Acc2");
        Assert.Equal(7200, row2.ActiveWorkDurationSeconds, 1);
        Assert.Equal(66.7, row2.SharePercentage, 1); // 2h / 3h = 66.7%
        Assert.Equal(0, row2.SwitchCount);
        Assert.Equal(1, row2.AutoFailoverCount);
        Assert.Equal("20%", row2.QuotaConsumed5h);
        Assert.Equal("60 min / 10% limit", row2.EfficiencyText);

        // Provider summaries
        Assert.Equal(3, stats.ProviderSummaries.Count);
        var codexSummary = Assert.Single(stats.ProviderSummaries, s => s.Provider == AccountProvider.Codex);
        Assert.Equal(3600, codexSummary.ActiveWorkDurationSeconds, 1);
        Assert.Equal(33.3, codexSummary.SharePercentage, 1);

        var claudeSummary = Assert.Single(stats.ProviderSummaries, s => s.Provider == AccountProvider.Claude);
        Assert.Equal(7200, claudeSummary.ActiveWorkDurationSeconds, 1);
        Assert.Equal(66.7, claudeSummary.SharePercentage, 1);
    }

    private (SqliteProfileRepository Repo, DpapiCredentialVault Vault, AppPaths Paths) CreateHarness()
    {
        var paths = new AppPaths(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
        paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        var vault = new DpapiCredentialVault(paths);
        return (repo, vault, paths);
    }

    [Fact]
    public void PartG_DangerZoneCopy_HasBeenRenamedToNeutralDataResetInBothLanguages()
    {
        var (repo, _, paths) = CreateHarness();
        var configurator = new CredentialStoreConfigurator(paths);
        var vm = new AdvancedSettingsViewModel(repo, paths, configurator);

        L10n.Apply("English");
        vm.NotifyLanguageChanged();
        Assert.DoesNotContain("Danger Zone", vm.LocalDataResetTitle, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Danger Zone", vm.LocalDataResetHelp, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("History & telemetry reset", vm.LocalDataResetTitle);
        Assert.Contains("accounts, credentials, and active sessions will NOT be deleted", vm.LocalDataResetHelp);

        L10n.Apply("Russian");
        vm.NotifyLanguageChanged();
        Assert.DoesNotContain("Опасная зона", vm.LocalDataResetTitle, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Опасная зона", vm.LocalDataResetHelp, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Очистка истории и телеметрии", vm.LocalDataResetTitle);
        Assert.Contains("аккаунты, ключи и активные сессии НЕ удаляются", vm.LocalDataResetHelp);
    }

    [Fact]
    public void PartH_AnalyticsNavLabel_IsLocalizedAndVisible()
    {
        var (repo, _, _) = CreateHarness();
        var vm = new AnalyticsViewModel(repo);

        L10n.Apply("English");
        vm.NotifyLanguageChanged();
        Assert.Equal("Analytics", vm.AnalyticsText);
        Assert.False(string.IsNullOrWhiteSpace(vm.AnalyticsText));

        L10n.Apply("Russian");
        vm.NotifyLanguageChanged();
        Assert.Equal("Аналитика", vm.AnalyticsText);
        Assert.False(string.IsNullOrWhiteSpace(vm.AnalyticsText));
    }

    [Fact]
    public async Task PartI_StatisticsPage_LoadsDeterministicallyWithoutCrashingOnEmptyAndPopulatedData()
    {
        var (repo, _, _) = CreateHarness();
        await repo.InitializeAsync();
        var vm = new StatisticsViewModel(repo);

        // 1. Empty data load
        await vm.LoadAsync();
        Assert.False(vm.HasData);
        Assert.Empty(vm.AccountRows);
        Assert.Equal(3, vm.ProviderSummaries.Count);
        Assert.Equal("0m", vm.TotalActiveWorkTime);

        // 2. Add sample profile and history and load
        var now = DateTimeOffset.UtcNow;
        var p = new AccountProfile(Guid.NewGuid(), "TestAccount", "test@domain.com", "plan=pro;ide=True;desktop=True", "#4285F4", "fp", AccountStatus.Active, true, now, now, now, AccountProvider.Antigravity);
        await repo.UpsertProfileAsync(p);
        await repo.AddHistoryAsync("switch", p.Id, "Switched to TestAccount", true);

        await vm.LoadAsync();
        Assert.True(vm.HasData);
        var row = Assert.Single(vm.AccountRows);
        Assert.Equal("TestAccount", row.AccountName);
        Assert.Equal(1, row.SwitchCount);
        Assert.Equal(0, row.AutoFailoverCount);
        Assert.False(row.HasAutoFailovers);
        Assert.NotNull(row.ColorBrush);
    }

    [Fact]
    public void PartJ_IntToVisibilityConverter_ConvertsValuesCorrectly()
    {
        var converter = new IntToVisibilityConverter();
        Assert.Equal(System.Windows.Visibility.Visible, converter.Convert(1, typeof(System.Windows.Visibility), null!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(System.Windows.Visibility.Visible, converter.Convert(5, typeof(System.Windows.Visibility), null!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(System.Windows.Visibility.Collapsed, converter.Convert(0, typeof(System.Windows.Visibility), null!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(System.Windows.Visibility.Collapsed, converter.Convert(-1, typeof(System.Windows.Visibility), null!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(System.Windows.Visibility.Collapsed, converter.Convert(null!, typeof(System.Windows.Visibility), null!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(AccountProvider.Antigravity, "pro", "Pro", "Pro", "#4285F4", true)]
    [InlineData(AccountProvider.Antigravity, "google_ai_pro", "Google AI Pro", "Pro", "#4285F4", true)]
    [InlineData(AccountProvider.Antigravity, "advanced", "Advanced", "Advanced", "#8E75FF", true)]
    [InlineData(AccountProvider.Antigravity, "ultra", "Ultra", "Ultra", "#F59E0B", true)]
    [InlineData(AccountProvider.Antigravity, "free", "Free", "Free", "#8B949E", false)]
    [InlineData(AccountProvider.Claude, "pro", "Pro", "Pro", "#D97757", true)]
    [InlineData(AccountProvider.Claude, "claude_pro", "Claude Pro", "Pro", "#D97757", true)]
    [InlineData(AccountProvider.Claude, "team", "Team", "Team", "#E57B5A", true)]
    [InlineData(AccountProvider.Claude, "enterprise", "Enterprise", "Enterprise", "#9B72F2", true)]
    [InlineData(AccountProvider.Claude, "free", "Free", "Free", "#8B949E", false)]
    [InlineData(AccountProvider.Codex, "plus", "Plus", "Plus", "#10A37F", true)]
    [InlineData(AccountProvider.Codex, "chatgpt_plus", "ChatGPT Plus", "Plus", "#10A37F", true)]
    [InlineData(AccountProvider.Codex, "pro", "Pro", "Pro", "#388BFD", true)]
    [InlineData(AccountProvider.Codex, "team", "Team", "Team", "#22B8CF", true)]
    [InlineData(AccountProvider.Codex, "free", "Free", "Free", "#8B949E", false)]
    public void PartK_AccountPlanMapper_MapsRealProviderTiersAndDistinctAccentsTruthfully(
        AccountProvider provider, string rawPlan, string expectedName, string expectedBadge, string expectedColor, bool expectedPaid)
    {
        var presentation = AccountPlanMapper.GetPresentation(rawPlan, provider);

        Assert.Equal(expectedName, presentation.GetDisplayName(true));
        Assert.Equal(expectedBadge, presentation.BadgeText);
        Assert.Equal(expectedColor, presentation.BadgeColorHex);
        Assert.Equal(expectedPaid, presentation.IsPaid);
    }

    [Fact]
    public void PartL_AccountRowViewModel_Formats2LineMetadataAndPlanPresentationCleanly()
    {
        var now = DateTimeOffset.UtcNow;
        var p = new AccountProfile(Guid.NewGuid(), "Work Antigravity", "work@google.com", "plan=pro;ide=True;desktop=True", "#4285F4", "fp", AccountStatus.Active, true, now, now.AddHours(-2), now.AddHours(-2), AccountProvider.Antigravity);
        var vm = new AccountRowViewModel(p, null, english: true, activeWorkRemainingText: "~56m active work", activeWorkRemainingTooltip: "Estimated 56 minutes of active work remaining");

        Assert.Equal("Pro", vm.PlanBadgeText);
        Assert.Equal("#4285F4", vm.SubscriptionColor);
        Assert.Equal("Subscription: Pro", vm.SubscriptionText);
        Assert.True(vm.HasActiveWorkRemaining);
        Assert.Equal("~56m active work", vm.ActiveWorkRemainingText);
        Assert.Contains("Last used: 2h ago", vm.FormattedSessionInfo);
        Assert.Contains("IDE + Desktop", vm.FormattedSessionInfo);
    }

    [Fact]
    public void PartM_ActiveWorkRemaining_HonestSemantics_FormattingCoverage()
    {
        // 1. estimate null -> "Full: Not enough data" / "Полный лимит: недостаточно данных"
        Assert.Equal("Full: Not enough data", AnalyticsDataCalculator.FormatCardActiveWorkRemaining(null, english: true));
        Assert.Equal("Полный лимит: недостаточно данных", AnalyticsDataCalculator.FormatCardActiveWorkRemaining(null, english: false));

        // 2. estimate 0 < x < 1 min -> "<1m full-limit work"
        Assert.Equal("<1m full-limit work", AnalyticsDataCalculator.FormatCardActiveWorkRemaining(TimeSpan.FromSeconds(30), english: true));
        Assert.Equal("<1m full-limit work", AnalyticsDataCalculator.FormatCardActiveWorkRemaining(TimeSpan.FromSeconds(1), english: true));
        Assert.Equal("<1m full-limit work", AnalyticsDataCalculator.FormatCardActiveWorkRemaining(TimeSpan.FromSeconds(59.9), english: true));

        // 3. RU localization for <1 minute -> "<1 мин работы (полный лимит)"
        Assert.Equal("<1 мин работы (полный лимит)", AnalyticsDataCalculator.FormatCardActiveWorkRemaining(TimeSpan.FromSeconds(30), english: false));
        Assert.Equal("<1 мин работы (полный лимит)", AnalyticsDataCalculator.FormatCardActiveWorkRemaining(TimeSpan.FromSeconds(5), english: false));

        // 4. estimate 56 min -> "~56m full-limit work"
        Assert.Equal("~56m full-limit work", AnalyticsDataCalculator.FormatCardActiveWorkRemaining(TimeSpan.FromMinutes(56), english: true));
        Assert.Equal("~56 мин работы (полный лимит)", AnalyticsDataCalculator.FormatCardActiveWorkRemaining(TimeSpan.FromMinutes(56), english: false));

        // 5. estimate 2h 10m -> "~2h 10m full-limit work"
        Assert.Equal("~2h 10m full-limit work", AnalyticsDataCalculator.FormatCardActiveWorkRemaining(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(10), english: true));
        Assert.Equal("~2ч 10мин работы (полный лимит)", AnalyticsDataCalculator.FormatCardActiveWorkRemaining(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(10), english: false));

        // 6. UI never renders "~0m" or "~0м"
        var testSpans = new[]
        {
            TimeSpan.Zero,
            TimeSpan.FromSeconds(-10),
            TimeSpan.FromSeconds(0.1),
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(25),
            TimeSpan.FromSeconds(59.5)
        };

        foreach (var span in testSpans)
        {
            var en = AnalyticsDataCalculator.FormatCardActiveWorkRemaining(span, english: true);
            var ru = AnalyticsDataCalculator.FormatCardActiveWorkRemaining(span, english: false);

            Assert.DoesNotContain("~0m", en);
            Assert.DoesNotContain("~0м", ru);
            Assert.DoesNotContain("~0 мин", ru);
            Assert.DoesNotContain("~0 минут", ru);
        }

        // 7. Tooltips stay truthful on sufficient vs insufficient evidence
        var insufficientTooltipEn = AnalyticsDataCalculator.FormatActiveWorkTooltip(null, ForecastConfidence.None, null, english: true);
        var insufficientTooltipRu = AnalyticsDataCalculator.FormatActiveWorkTooltip(null, ForecastConfidence.None, null, english: false);
        Assert.Contains("Not enough", insufficientTooltipEn);
        Assert.Contains("Недостаточно", insufficientTooltipRu);

        var validTooltipEn = AnalyticsDataCalculator.FormatActiveWorkTooltip(TimeSpan.FromMinutes(45), ForecastConfidence.High, "Based on Gemini (7d) usage: 3 consuming intervals covering 45 minutes of active usage.", english: true);
        Assert.Equal("Based on Gemini (7d) usage: 3 consuming intervals covering 45 minutes of active usage.", validTooltipEn);
    }
}
