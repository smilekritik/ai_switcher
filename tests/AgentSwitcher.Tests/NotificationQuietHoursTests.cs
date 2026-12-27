using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class NotificationQuietHoursTests : IDisposable
{
    // The end of a quiet period is exclusive. Keep the test away from both boundaries.
    private readonly DateTime _now = DateTime.Now;
    private string QuietStart => _now.AddHours(-2).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    private string QuietEnd => _now.AddHours(2).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "AgentSwitcher_QH_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private AppPaths Paths() => new(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));

    [Fact]
    public void Scenario1_QuietHoursDisabled_AlwaysReturnsFalse()
    {
        var localTime = new DateTimeOffset(2026, 8, 27, 23, 30, 0, TimeSpan.FromHours(3));
        Assert.False(QuietHoursHelper.IsInQuietHours(localTime, enabled: false, "23:00", "08:00"));

        var daytime = new DateTimeOffset(2026, 8, 27, 14, 0, 0, TimeSpan.FromHours(3));
        Assert.False(QuietHoursHelper.IsInQuietHours(daytime, enabled: false, "13:00", "15:00"));
    }

    [Fact]
    public void Scenario2_SameDayInterval_EvaluatesCorrectly()
    {
        var start = new TimeSpan(13, 0, 0);
        var end = new TimeSpan(15, 0, 0);

        Assert.False(QuietHoursHelper.IsInQuietHours(new TimeSpan(12, 59, 59), start, end));
        Assert.True(QuietHoursHelper.IsInQuietHours(new TimeSpan(13, 0, 0), start, end));
        Assert.True(QuietHoursHelper.IsInQuietHours(new TimeSpan(14, 0, 0), start, end));
        Assert.True(QuietHoursHelper.IsInQuietHours(new TimeSpan(14, 59, 59), start, end));
        Assert.False(QuietHoursHelper.IsInQuietHours(new TimeSpan(15, 0, 0), start, end));
        Assert.False(QuietHoursHelper.IsInQuietHours(new TimeSpan(16, 0, 0), start, end));
    }

    [Fact]
    public void Scenario3_CrossMidnightInterval_EvaluatesCorrectly()
    {
        var start = new TimeSpan(23, 0, 0);
        var end = new TimeSpan(8, 0, 0);

        Assert.False(QuietHoursHelper.IsInQuietHours(new TimeSpan(22, 59, 59), start, end));
        Assert.True(QuietHoursHelper.IsInQuietHours(new TimeSpan(23, 0, 0), start, end));
        Assert.True(QuietHoursHelper.IsInQuietHours(new TimeSpan(23, 45, 0), start, end));
        Assert.True(QuietHoursHelper.IsInQuietHours(new TimeSpan(0, 0, 0), start, end));
        Assert.True(QuietHoursHelper.IsInQuietHours(new TimeSpan(3, 30, 0), start, end));
        Assert.True(QuietHoursHelper.IsInQuietHours(new TimeSpan(7, 59, 59), start, end));
        Assert.False(QuietHoursHelper.IsInQuietHours(new TimeSpan(8, 0, 0), start, end));
        Assert.False(QuietHoursHelper.IsInQuietHours(new TimeSpan(12, 0, 0), start, end));
    }

    [Fact]
    public void Scenario4_ExactBoundarySemantics()
    {
        var crossStart = new TimeSpan(23, 0, 0);
        var crossEnd = new TimeSpan(8, 0, 0);

        // Exact start is IN quiet hours
        Assert.True(QuietHoursHelper.IsInQuietHours(crossStart, crossStart, crossEnd));
        // 1 millisecond before start is OUT
        Assert.False(QuietHoursHelper.IsInQuietHours(crossStart - TimeSpan.FromMilliseconds(1), crossStart, crossEnd));
        // Exact end is OUT of quiet hours
        Assert.False(QuietHoursHelper.IsInQuietHours(crossEnd, crossStart, crossEnd));
        // 1 millisecond before end is IN
        Assert.True(QuietHoursHelper.IsInQuietHours(crossEnd - TimeSpan.FromMilliseconds(1), crossStart, crossEnd));

        var sameStart = new TimeSpan(13, 0, 0);
        var sameEnd = new TimeSpan(15, 0, 0);
        Assert.True(QuietHoursHelper.IsInQuietHours(sameStart, sameStart, sameEnd));
        Assert.False(QuietHoursHelper.IsInQuietHours(sameStart - TimeSpan.FromMilliseconds(1), sameStart, sameEnd));
        Assert.False(QuietHoursHelper.IsInQuietHours(sameEnd, sameStart, sameEnd));
        Assert.True(QuietHoursHelper.IsInQuietHours(sameEnd - TimeSpan.FromMilliseconds(1), sameStart, sameEnd));
    }

    [Fact]
    public async Task Scenario5_SuppressedTransientEvent_NotDeliveredAndNotReplayedLater()
    {
        var paths = Paths();
        var profileRepo = new SqliteProfileRepository(paths);
        await profileRepo.InitializeAsync();
        var notifRepo = new SqliteNotificationSettingsRepository(paths);
        await notifRepo.InitializeAsync();
        var secretStore = new DpapiNotificationSecretStore(paths);

        var settings = await profileRepo.GetSettingsAsync();
        await profileRepo.SaveSettingsAsync(settings with
        {
            QuietHoursEnabled = true,
            QuietHoursStart = QuietStart,
            QuietHoursEnd = QuietEnd,
            QuietHoursAllowCritical = false
        });

        var channel = NotificationChannelKind.Telegram;
        await secretStore.SaveAsync(channel, "123:token");
        await notifRepo.SaveAsync(new NotificationChannelSettings(
            channel,
            Enabled: true,
            Destination: "12345",
            EnabledEvents: NotificationEventType.AccountSwitched | NotificationEventType.QuotaLow,
            IsVerified: true,
            HasSecret: true));

        var handler = new TestCaptureHandler();
        var sender = new TelegramNotificationSender(new HttpClient(handler));
        var dispatcher = new NotificationDispatcher(notifRepo, secretStore, [sender], profileRepo);

        // Dispatch transient events during quiet hours
        var evt1 = new NotificationEvent(NotificationEventType.AccountSwitched, "switch-1", Guid.NewGuid(), "Codex", "Profile1", "", 0, 100, null, DateTimeOffset.UtcNow, "Switched");
        var evt2 = new NotificationEvent(NotificationEventType.QuotaLow, "low-1", Guid.NewGuid(), "Codex", "Profile1", "weekly", 20, 10, null, DateTimeOffset.UtcNow);

        await dispatcher.DispatchAsync([evt1, evt2]);

        // Transient events must NOT be delivered
        Assert.Empty(handler.Requests);

        // Pending outbox must NOT contain transient events for late replay
        var pending = await notifRepo.GetPendingAsync();
        Assert.Empty(pending);

        // Simulate quiet hours ending
        await profileRepo.SaveSettingsAsync(settings with { QuietHoursEnabled = false });
        await dispatcher.RetryPendingAsync();

        // Still nothing sent
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Scenario6_PersistentCriticalState_NotifiesAfterQuietHoursIfActive()
    {
        var paths = Paths();
        var profileRepo = new SqliteProfileRepository(paths);
        await profileRepo.InitializeAsync();
        var notifRepo = new SqliteNotificationSettingsRepository(paths);
        await notifRepo.InitializeAsync();
        var secretStore = new DpapiNotificationSecretStore(paths);

        var profileId = Guid.NewGuid();
        var profile = new AccountProfile(profileId, "WorkProfile", "", "", "#000", "fp", AccountStatus.ReauthRequired, true, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);
        await profileRepo.UpsertProfileAsync(profile);

        // Quiet hours covering all day
        var settings = await profileRepo.GetSettingsAsync();
        await profileRepo.SaveSettingsAsync(settings with
        {
            QuietHoursEnabled = true,
            QuietHoursStart = QuietStart,
            QuietHoursEnd = QuietEnd,
            QuietHoursAllowCritical = false
        });

        var channel = NotificationChannelKind.Telegram;
        await secretStore.SaveAsync(channel, "123:token");
        await notifRepo.SaveAsync(new NotificationChannelSettings(
            channel,
            Enabled: true,
            Destination: "12345",
            EnabledEvents: NotificationEventType.ReauthenticationRequired,
            IsVerified: true,
            HasSecret: true));

        var handler = new TestCaptureHandler();
        var sender = new TelegramNotificationSender(new HttpClient(handler));
        var dispatcher = new NotificationDispatcher(notifRepo, secretStore, [sender], profileRepo);

        var evt = new NotificationEvent(NotificationEventType.ReauthenticationRequired, "reauth-" + profileId, profileId, "Codex", "WorkProfile", "", null, null, null, DateTimeOffset.UtcNow);
        await dispatcher.DispatchAsync([evt]);

        // During quiet hours: suppressed
        Assert.Empty(handler.Requests);

        // Enqueued in outbox
        var pending = await notifRepo.GetPendingAsync();
        Assert.Single(pending);

        // Quiet hours end
        await profileRepo.SaveSettingsAsync(settings with { QuietHoursEnabled = false });

        // When RetryPending runs, condition is still ReauthRequired -> delivered!
        await dispatcher.RetryPendingAsync();
        Assert.Single(handler.Requests);
        Assert.True(await notifRepo.WasDeliveredAsync(channel, evt.DedupeKey));

        // Dedupe prevents second delivery
        await dispatcher.RetryPendingAsync();
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Scenario6b_PersistentCondition_DiscardedIfResolvedBeforeQuietHoursEnd()
    {
        var paths = Paths();
        var profileRepo = new SqliteProfileRepository(paths);
        await profileRepo.InitializeAsync();
        var notifRepo = new SqliteNotificationSettingsRepository(paths);
        await notifRepo.InitializeAsync();
        var secretStore = new DpapiNotificationSecretStore(paths);

        var profileId = Guid.NewGuid();
        var profile = new AccountProfile(profileId, "WorkProfile", "", "", "#000", "fp", AccountStatus.ReauthRequired, true, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);
        await profileRepo.UpsertProfileAsync(profile);

        var settings = await profileRepo.GetSettingsAsync();
        await profileRepo.SaveSettingsAsync(settings with
        {
            QuietHoursEnabled = true,
            QuietHoursStart = QuietStart,
            QuietHoursEnd = QuietEnd,
            QuietHoursAllowCritical = false
        });

        var channel = NotificationChannelKind.Telegram;
        await secretStore.SaveAsync(channel, "123:token");
        await notifRepo.SaveAsync(new NotificationChannelSettings(
            channel,
            Enabled: true,
            Destination: "12345",
            EnabledEvents: NotificationEventType.ReauthenticationRequired,
            IsVerified: true,
            HasSecret: true));

        var handler = new TestCaptureHandler();
        var sender = new TelegramNotificationSender(new HttpClient(handler));
        var dispatcher = new NotificationDispatcher(notifRepo, secretStore, [sender], profileRepo);

        var evt = new NotificationEvent(NotificationEventType.ReauthenticationRequired, "reauth-" + profileId, profileId, "Codex", "WorkProfile", "", null, null, null, DateTimeOffset.UtcNow);
        await dispatcher.DispatchAsync([evt]);
        Assert.Empty(handler.Requests);

        // Account gets fixed/re-authenticated during quiet hours
        await profileRepo.UpsertProfileAsync(profile with { Status = AccountStatus.Available });

        // Quiet hours end
        await profileRepo.SaveSettingsAsync(settings with { QuietHoursEnabled = false });
        await dispatcher.RetryPendingAsync();

        // Not delivered because condition resolved!
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Scenario7_CriticalOverride_AllowsDefinedCriticalEventsDuringQuietHours()
    {
        var paths = Paths();
        var profileRepo = new SqliteProfileRepository(paths);
        await profileRepo.InitializeAsync();
        var notifRepo = new SqliteNotificationSettingsRepository(paths);
        await notifRepo.InitializeAsync();
        var secretStore = new DpapiNotificationSecretStore(paths);

        var settings = await profileRepo.GetSettingsAsync();
        await profileRepo.SaveSettingsAsync(settings with
        {
            QuietHoursEnabled = true,
            QuietHoursStart = QuietStart,
            QuietHoursEnd = QuietEnd,
            QuietHoursAllowCritical = true // Critical override ON
        });

        var channel = NotificationChannelKind.Telegram;
        await secretStore.SaveAsync(channel, "123:token");
        await notifRepo.SaveAsync(new NotificationChannelSettings(
            channel,
            Enabled: true,
            Destination: "12345",
            EnabledEvents: NotificationEventType.ReauthenticationRequired | NotificationEventType.QuotaExhausted | NotificationEventType.QuotaLow,
            IsVerified: true,
            HasSecret: true));

        var handler = new TestCaptureHandler();
        var sender = new TelegramNotificationSender(new HttpClient(handler));
        var dispatcher = new NotificationDispatcher(notifRepo, secretStore, [sender], profileRepo);

        var criticalEvt = new NotificationEvent(NotificationEventType.ReauthenticationRequired, "crit-1", Guid.NewGuid(), "Codex", "Profile", "", null, null, null, DateTimeOffset.UtcNow);
        await dispatcher.DispatchAsync([criticalEvt]);

        // Critical event delivered immediately despite quiet hours
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Scenario8_NonCriticalEvent_RemainsSuppressedEvenWithCriticalOverride()
    {
        var paths = Paths();
        var profileRepo = new SqliteProfileRepository(paths);
        await profileRepo.InitializeAsync();
        var notifRepo = new SqliteNotificationSettingsRepository(paths);
        await notifRepo.InitializeAsync();
        var secretStore = new DpapiNotificationSecretStore(paths);

        var settings = await profileRepo.GetSettingsAsync();
        await profileRepo.SaveSettingsAsync(settings with
        {
            QuietHoursEnabled = true,
            QuietHoursStart = QuietStart,
            QuietHoursEnd = QuietEnd,
            QuietHoursAllowCritical = true // Critical override ON
        });

        var channel = NotificationChannelKind.Telegram;
        await secretStore.SaveAsync(channel, "123:token");
        await notifRepo.SaveAsync(new NotificationChannelSettings(
            channel,
            Enabled: true,
            Destination: "12345",
            EnabledEvents: NotificationEventType.QuotaLow | NotificationEventType.AccountSwitched,
            IsVerified: true,
            HasSecret: true));

        var handler = new TestCaptureHandler();
        var sender = new TelegramNotificationSender(new HttpClient(handler));
        var dispatcher = new NotificationDispatcher(notifRepo, secretStore, [sender], profileRepo);

        var nonCrit1 = new NotificationEvent(NotificationEventType.QuotaLow, "low-1", Guid.NewGuid(), "Codex", "Profile", "weekly", 15, 10, null, DateTimeOffset.UtcNow);
        var nonCrit2 = new NotificationEvent(NotificationEventType.AccountSwitched, "switch-1", Guid.NewGuid(), "Codex", "Profile", "", 0, 100, null, DateTimeOffset.UtcNow);

        await dispatcher.DispatchAsync([nonCrit1, nonCrit2]);

        // Non-critical events are suppressed
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Scenario9_PeriodicStatus_RespectsQuietHoursWithoutBacklog()
    {
        var paths = Paths();
        var profileRepo = new SqliteProfileRepository(paths);
        await profileRepo.InitializeAsync();
        var notifRepo = new SqliteNotificationSettingsRepository(paths);
        await notifRepo.InitializeAsync();
        var secretStore = new DpapiNotificationSecretStore(paths);

        var profile = new AccountProfile(Guid.NewGuid(), "User1", "", "", "#000", "fp", AccountStatus.Available, true, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);
        await profileRepo.UpsertProfileAsync(profile);

        var settings = await profileRepo.GetSettingsAsync();
        await profileRepo.SaveSettingsAsync(settings with
        {
            QuietHoursEnabled = true,
            QuietHoursStart = QuietStart,
            QuietHoursEnd = QuietEnd
        });

        var channel = NotificationChannelKind.Telegram;
        await secretStore.SaveAsync(channel, "123:token");
        await notifRepo.SaveAsync(new NotificationChannelSettings(
            channel,
            Enabled: true,
            Destination: "12345",
            EnabledEvents: NotificationEventType.QuotaLow,
            StatusIntervalHours: 1,
            LastStatusAt: DateTimeOffset.UtcNow.AddHours(-3), // Eligible by interval
            IsVerified: true,
            HasSecret: true));

        var handler = new TestCaptureHandler();
        var sender = new TelegramNotificationSender(new HttpClient(handler));
        var dispatcher = new NotificationDispatcher(notifRepo, secretStore, [sender], profileRepo);

        // During quiet hours: suppressed
        await dispatcher.SendPeriodicStatusIfNeededAsync();
        await dispatcher.SendPeriodicStatusIfNeededAsync();
        Assert.Empty(handler.Requests);

        // Quiet hours end
        await profileRepo.SaveSettingsAsync(settings with { QuietHoursEnabled = false });

        // Exactly one report sent when quiet hours end, not a flood
        await dispatcher.SendPeriodicStatusIfNeededAsync();
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Scenario10_TestNotification_DoesNotPolluteSwitchHistory()
    {
        var paths = Paths();
        var profileRepo = new SqliteProfileRepository(paths);
        await profileRepo.InitializeAsync();
        var notifRepo = new SqliteNotificationSettingsRepository(paths);
        await notifRepo.InitializeAsync();
        var secretStore = new DpapiNotificationSecretStore(paths);

        var channel = NotificationChannelKind.Telegram;
        var channelSettings = NotificationChannelSettings.Default(channel) with { Destination = "12345" };

        var handler = new TestCaptureHandler();
        var sender = new TelegramNotificationSender(new HttpClient(handler));
        var dispatcher = new NotificationDispatcher(notifRepo, secretStore, [sender], profileRepo);

        var result = await dispatcher.TestAsync(channel, channelSettings, "123456:ABC-DEF");
        Assert.True(result.Success);

        // History table must remain empty
        var history = await profileRepo.GetHistoryAsync();
        Assert.Empty(history);
    }

    [Fact]
    public void Scenario11_Secrets_NeverAppearInDiagnosticOrStatusStrings()
    {
        var token = "987654:ABC-DEF-GHI-SECRET";
        var webhookSecret = "https://discord.com/api/webhooks/123456789/my-super-secret-token";

        // Test error sanitization
        var rawError = $"Failed to post to https://api.telegram.org/bot{token}/sendMessage: Invalid token";
        var sanitized = TelegramNotificationSender.SanitizeMessage(rawError, token);

        Assert.DoesNotContain(token, sanitized);
        Assert.Contains("[REDACTED]", sanitized);

        var rawDiscordError = $"Error executing webhook at {webhookSecret}: 401 Unauthorized";
        var sanitizedDiscord = TelegramNotificationSender.SanitizeMessage(rawDiscordError, webhookSecret);

        Assert.DoesNotContain("my-super-secret-token", sanitizedDiscord);
        Assert.Contains("[REDACTED]", sanitizedDiscord);
    }

    private sealed class TestCaptureHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1}}", Encoding.UTF8, "application/json")
            });
        }
    }
}
