using System.Text.Json;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.Tests;

public sealed class ResetDetectionAndUsageParsingTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 19, 12, 0, 0, TimeSpan.Zero);

    private static QuotaWindow Window(double? percent, DateTimeOffset? resetAt, string kind = "weekly", double seconds = 604800) =>
        new(kind, seconds, percent, resetAt, QuotaSource.Automatic);

    [Fact]
    public void Classify_RefillWellBeforeAnnouncedReset_IsUnscheduled()
    {
        var kind = QuotaResetClassifier.Classify(Window(35, Now.AddDays(3)), Window(100, Now.AddDays(7)), Now);
        Assert.Equal(QuotaResetKind.Unscheduled, kind);
    }

    [Fact]
    public void Classify_RefillAtAnnouncedReset_IsScheduled()
    {
        var kind = QuotaResetClassifier.Classify(Window(35, Now.AddMinutes(-4)), Window(100, Now.AddDays(7)), Now);
        Assert.Equal(QuotaResetKind.Scheduled, kind);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(9)]
    [InlineData(10)]
    public void Classify_5hRefillWithinTenMinutesOfReset_IsScheduled(int minutesEarly)
    {
        var kind = QuotaResetClassifier.Classify(Window(20, Now.AddMinutes(minutesEarly), "hourly", 18000), Window(100, Now.AddHours(5), "hourly", 18000), Now);
        Assert.Equal(QuotaResetKind.Scheduled, kind);
    }

    [Fact]
    public void Classify_5hRefillElevenMinutesEarly_IsUnscheduled()
    {
        var kind = QuotaResetClassifier.Classify(Window(20, Now.AddMinutes(11), "hourly", 18000), Window(100, Now.AddHours(5), "hourly", 18000), Now);
        Assert.Equal(QuotaResetKind.Unscheduled, kind);
    }

    [Fact]
    public void Classify_WeeklyRefillAFewHoursEarly_IsStillScheduled()
    {
        // 3% of a week is about 5 hours.
        Assert.Equal(QuotaResetKind.Scheduled, QuotaResetClassifier.Classify(Window(20, Now.AddHours(4)), Window(100, Now.AddDays(7)), Now));
        Assert.Equal(QuotaResetKind.Unscheduled, QuotaResetClassifier.Classify(Window(20, Now.AddHours(6)), Window(100, Now.AddDays(7)), Now));
    }

    [Fact]
    public void FirstRefreshAfterStart_ReportsFreeResetThatHappenedWhileClosed_ButNotStaleEvents()
    {
        var detector = new NotificationEventDetector();
        var profile = Profile();
        // Last reading before the app was closed, a day ago: weekly at 5%, reset announced in 3 days.
        var beforeClose = new UsageSnapshot(profile.Id, [Window(5, Now.AddDays(3))], Now.AddDays(-1), true, "");
        var afterStart = new UsageSnapshot(profile.Id, [Window(100, Now.AddDays(7))], Now, true, "");

        var events = detector.Detect(new UsageRefreshResult(profile, beforeClose, afterStart, AccountStatus.Active, AccountStatus.Active));

        Assert.Single(events, x => x.Type == NotificationEventType.UnscheduledResetWeekly);
        Assert.DoesNotContain(events, x => x.Type == NotificationEventType.QuotaRecovered);
    }

    [Fact]
    public void FirstRefreshAfterStart_RegularResetWhileClosed_IsSilent()
    {
        var detector = new NotificationEventDetector();
        var profile = Profile();
        // Closed for a week; the announced reset passed in the meantime.
        var beforeClose = new UsageSnapshot(profile.Id, [Window(5, Now.AddDays(-2))], Now.AddDays(-7), true, "");
        var afterStart = new UsageSnapshot(profile.Id, [Window(100, Now.AddDays(5))], Now, true, "");

        Assert.Empty(detector.Detect(new UsageRefreshResult(profile, beforeClose, afterStart, AccountStatus.Active, AccountStatus.Active)));
    }

    [Theory]
    [InlineData(80, 85)]   // small jitter, not a reset
    [InlineData(40, 70)]   // big gain but not refilled
    [InlineData(100, 100)] // nothing changed
    public void Classify_NoReset(double before, double after)
    {
        var kind = QuotaResetClassifier.Classify(Window(before, Now.AddDays(3)), Window(after, Now.AddDays(3)), Now);
        Assert.Equal(QuotaResetKind.None, kind);
    }

    [Fact]
    public void Classify_UnknownAnnouncedReset_NeverClaimsFreeReset()
    {
        var kind = QuotaResetClassifier.Classify(Window(10, null), Window(100, null), Now);
        Assert.Equal(QuotaResetKind.Scheduled, kind);
    }

    private static AccountProfile Profile() => new(Guid.NewGuid(), "Work", "w@example.com", "", "#2F80ED", "fp",
        AccountStatus.Active, true, Now, null, Now, AccountProvider.Codex);

    [Fact]
    public void Detector_ReportsUnscheduledReset_SeparatelyFor5hAndWeekly()
    {
        var detector = new NotificationEventDetector();
        var profile = Profile();
        var previous = new UsageSnapshot(profile.Id, [Window(40, Now.AddHours(2), "hourly", 18000), Window(30, Now.AddDays(4))], Now.AddMinutes(-5), true, "");
        var current = new UsageSnapshot(profile.Id, [Window(100, Now.AddHours(5), "hourly", 18000), Window(100, Now.AddDays(7))], Now, true, "");

        // The first refresh after start only primes the detector.
        detector.Detect(new UsageRefreshResult(profile, previous, previous, AccountStatus.Active, AccountStatus.Active));
        var events = detector.Detect(new UsageRefreshResult(profile, previous, current, AccountStatus.Active, AccountStatus.Active));

        var shortReset = Assert.Single(events, x => x.Type == NotificationEventType.UnscheduledReset);
        Assert.Equal("hourly", shortReset.Detail);
        var weeklyReset = Assert.Single(events, x => x.Type == NotificationEventType.UnscheduledResetWeekly);
        Assert.Equal("weekly", weeklyReset.Detail);
        Assert.Contains("Unscheduled weekly reset", NotificationMessageFormatter.Format(weeklyReset, english: true, 4096));
        Assert.DoesNotContain(events, x => x.Type.IsScheduledReset());
    }

    [Fact]
    public void ResetsOfOneRefresh_AreSentAsOneMessage()
    {
        var detector = new NotificationEventDetector();
        var profile = Profile();
        var previous = new UsageSnapshot(profile.Id, [Window(40, Now.AddHours(2), "hourly", 18000), Window(13, Now.AddDays(4))], Now.AddMinutes(-5), true, "");
        var current = new UsageSnapshot(profile.Id, [Window(100, Now.AddHours(5), "hourly", 18000), Window(100, Now.AddDays(7))], Now, true, "");
        detector.Detect(new UsageRefreshResult(profile, previous, previous, AccountStatus.Active, AccountStatus.Active));
        var events = detector.Detect(new UsageRefreshResult(profile, previous, current, AccountStatus.Active, AccountStatus.Active));

        var merged = Assert.Single(NotificationResetMerger.Merge(events));
        Assert.Equal(NotificationEventType.UnscheduledResetWeekly, merged.Type);
        var text = NotificationMessageFormatter.Format(merged, english: false, 4096);
        Assert.Contains("Внеплановый ресет (бесплатно)", text);
        Assert.Contains("5ч: 40% → 100% · бесплатно", text);
        Assert.Contains("Неделя: 13% → 100% · бесплатно", text);

        // A channel with only the 5h option on gets just that window, as a normal single message.
        var onlyShort = NotificationResetMerger.Merge(events.Where(x => x.Type == NotificationEventType.UnscheduledReset).ToList());
        Assert.Contains("Внеплановый ресет 5ч", NotificationMessageFormatter.Format(Assert.Single(onlyShort), english: false, 4096));
    }

    [Fact]
    public void Detector_ScheduledWeeklyReset_IsItsOwnEvent()
    {
        var detector = new NotificationEventDetector();
        var profile = Profile();
        var previous = new UsageSnapshot(profile.Id, [Window(80, Now.AddHours(3), "hourly", 18000), Window(20, Now.AddMinutes(-2))], Now.AddMinutes(-5), true, "");
        var current = new UsageSnapshot(profile.Id, [Window(78, Now.AddHours(3), "hourly", 18000), Window(100, Now.AddDays(7))], Now, true, "");

        detector.Detect(new UsageRefreshResult(profile, previous, previous, AccountStatus.Active, AccountStatus.Active));
        var events = detector.Detect(new UsageRefreshResult(profile, previous, current, AccountStatus.Active, AccountStatus.Active));

        Assert.Single(events, x => x.Type == NotificationEventType.ScheduledResetWeekly);
        Assert.DoesNotContain(events, x => x.Type == NotificationEventType.ScheduledReset);
    }

    [Fact]
    public void Detector_MarksRedeemedSavedReset()
    {
        var detector = new NotificationEventDetector();
        var profile = Profile();
        var previous = new UsageSnapshot(profile.Id, [Window(10, Now.AddDays(4))], Now.AddMinutes(-5), true, "");
        var current = new UsageSnapshot(profile.Id, [Window(100, Now.AddDays(7))], Now, true, "", ResetCreditsAvailable: 0);

        detector.Detect(new UsageRefreshResult(profile, previous, previous, AccountStatus.Active, AccountStatus.Active));
        var events = detector.Detect(new UsageRefreshResult(profile, previous, current, AccountStatus.Active, AccountStatus.Active, PreviousResetCredits: 1));

        var reset = Assert.Single(events, x => x.Type.IsUnscheduledReset());
        Assert.Contains("credit-used", reset.Detail);
        Assert.Contains("Saved reset redeemed", NotificationMessageFormatter.Format(reset, english: true, 4096));
    }

    [Fact]
    public void Detector_ReportsNewSavedResetEvenOnFirstRefresh()
    {
        var detector = new NotificationEventDetector();
        var profile = Profile();
        var current = new UsageSnapshot(profile.Id, [Window(50, Now.AddDays(4))], Now, true, "", ResetCreditsAvailable: 2);

        var events = detector.Detect(new UsageRefreshResult(profile, null, current, AccountStatus.Active, AccountStatus.Active, PreviousResetCredits: 1));

        var credit = Assert.Single(events);
        Assert.Equal(NotificationEventType.ResetCreditAvailable, credit.Type);
        Assert.Equal("2", credit.Detail);
    }

    [Fact]
    public void Detector_DoesNotRepeatKnownSavedResets()
    {
        var detector = new NotificationEventDetector();
        var profile = Profile();
        var current = new UsageSnapshot(profile.Id, [Window(50, Now.AddDays(4))], Now, true, "", ResetCreditsAvailable: 1);

        var events = detector.Detect(new UsageRefreshResult(profile, null, current, AccountStatus.Active, AccountStatus.Active, PreviousResetCredits: 1));

        Assert.Empty(events);
    }

    [Fact]
    public async Task NotificationSettingsUpgrade_EnablesWeeklyResetsWhereFiveHourOnesWereOn()
    {
        var root = Path.Combine(Path.GetTempPath(), "reset-upgrade-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root, Path.Combine(root, "app.db"), Path.Combine(root, "vault"), Path.Combine(root, "backups"), Path.Combine(root, ".codex"));
        try
        {
            var repository = new SqliteNotificationSettingsRepository(paths);
            await repository.InitializeAsync();
            // Saved by the previous version: 5h options only, no events_version yet.
            var stored = NotificationEventType.ReauthenticationRequired | NotificationEventType.UnscheduledReset |
                NotificationEventType.ScheduledReset | NotificationEventType.ResetCreditAvailable;
            await repository.SaveAsync(NotificationChannelSettings.Default(NotificationChannelKind.Telegram) with { Destination = "1", EnabledEvents = stored });
            // Saved before reset alerts existed at all.
            await repository.SaveAsync(NotificationChannelSettings.Default(NotificationChannelKind.Discord) with { EnabledEvents = NotificationEventType.QuotaExhausted });
            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={paths.Database};Pooling=False"))
            {
                await connection.OpenAsync();
                var reset = connection.CreateCommand();
                reset.CommandText = "UPDATE notification_settings SET events_version=0";
                await reset.ExecuteNonQueryAsync();
            }

            await repository.InitializeAsync();
            var telegram = (await repository.GetAsync(NotificationChannelKind.Telegram)).EnabledEvents;
            var discord = (await repository.GetAsync(NotificationChannelKind.Discord)).EnabledEvents;

            Assert.True(telegram.HasFlag(NotificationEventType.UnscheduledResetWeekly));
            Assert.True(telegram.HasFlag(NotificationEventType.ScheduledResetWeekly));
            Assert.True(discord.HasFlag(NotificationEventType.UnscheduledResetWeekly));
            Assert.True(discord.HasFlag(NotificationEventType.UnscheduledReset));
            Assert.False(discord.HasFlag(NotificationEventType.ScheduledReset));

            // Runs once: a later explicit choice is kept.
            await repository.SaveAsync((await repository.GetAsync(NotificationChannelKind.Telegram)) with { EnabledEvents = NotificationEventType.UnscheduledReset });
            await repository.InitializeAsync();
            Assert.Equal(NotificationEventType.UnscheduledReset, (await repository.GetAsync(NotificationChannelKind.Telegram)).EnabledEvents);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void ClaudeUsage_ParsesLimitsArray()
    {
        using var doc = JsonDocument.Parse("""
            {"limits":[
              {"kind":"session","percent":25,"resets_at":"2026-10-19T15:00:00+00:00"},
              {"kind":"weekly_all","percent":60,"resets_at":"2026-10-22T00:00:00+00:00"},
              {"kind":"weekly_scoped","percent":90,"scope":{"model":{"display_name":"Opus"}}}
            ]}
            """);

        var windows = ClaudeUsageProvider.ParseWindows(doc.RootElement);

        Assert.Equal(2, windows.Count);
        Assert.Equal("five_hour", windows[0].Kind);
        Assert.Equal(75, windows[0].PercentLeft);
        Assert.Equal("seven_day", windows[1].Kind);
        Assert.Equal(40, windows[1].PercentLeft);
    }

    [Fact]
    public void ClaudeUsage_FallsBackToFlatKeysAndToleratesNullUtilization()
    {
        using var doc = JsonDocument.Parse("""
            {"five_hour":{"utilization":10,"resets_at":"2026-10-19T15:00:00Z"},
             "seven_day":{"utilization":null,"resets_at":null}}
            """);

        var window = Assert.Single(ClaudeUsageProvider.ParseWindows(doc.RootElement));

        Assert.Equal("five_hour", window.Kind);
        Assert.Equal(90, window.PercentLeft);
    }

    [Fact]
    public void Settings_IsTracked_FollowsPerProviderToggles()
    {
        var settings = new AppSettings(TrackCodex: true, TrackClaude: false, TrackAntigravity: true);

        Assert.True(settings.IsTracked(AccountProvider.Codex));
        Assert.False(settings.IsTracked(AccountProvider.Claude));
        Assert.True(settings.IsTracked(AccountProvider.Antigravity));
    }

    [Fact]
    public void ProviderDisplay_NamesAntigravityAsIde()
    {
        Assert.Equal("Antigravity IDE", ProviderDisplay.Name(AccountProvider.Antigravity));
        Assert.Equal("Antigravity IDE", ProviderDisplay.Name("Antigravity"));
        Assert.Equal("Codex", ProviderDisplay.Name(AccountProvider.Codex));
    }
}
