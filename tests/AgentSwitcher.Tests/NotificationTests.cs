using System.Net;
using System.Text;
using System.Text.Json;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.Tests;

public sealed class NotificationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cas-notifications-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Detector_UsesBaselineAndEmitsQuotaTransitionsWithoutDuplicates()
    {
        var detector = new NotificationEventDetector();
        var profile = Profile();
        Assert.Empty(detector.Detect(Result(profile, null, Snapshot(profile.Id, 20))));

        var low = detector.Detect(Result(profile, Snapshot(profile.Id, 35), Snapshot(profile.Id, 30)));
        Assert.Single(low, x => x.Type == NotificationEventType.QuotaLow);
        Assert.Empty(detector.Detect(Result(profile, Snapshot(profile.Id, 30), Snapshot(profile.Id, 30))));

        var exhausted = detector.Detect(Result(profile, Snapshot(profile.Id, 1), Snapshot(profile.Id, 0)));
        Assert.Single(exhausted, x => x.Type == NotificationEventType.QuotaExhausted);
        var recovered = detector.Detect(Result(profile, Snapshot(profile.Id, 0), Snapshot(profile.Id, 100)));
        Assert.Single(recovered, x => x.Type == NotificationEventType.QuotaRecovered);
    }

    [Fact]
    public void Detector_ReportsThirdFailureAndRecovery()
    {
        var detector = new NotificationEventDetector();
        var profile = Profile();
        Assert.Empty(detector.Detect(Result(profile, null, Snapshot(profile.Id, 50))));
        var failed = Failed(profile.Id);
        Assert.Empty(detector.Detect(Result(profile, Snapshot(profile.Id, 50), failed)));
        Assert.Empty(detector.Detect(Result(profile, failed, failed)));
        Assert.Single(detector.Detect(Result(profile, failed, failed)), x => x.Type == NotificationEventType.RefreshFailures && x.Detail == "three-failures");
        Assert.Single(detector.Detect(Result(profile, failed, Snapshot(profile.Id, 50))), x => x.Type == NotificationEventType.RefreshFailures && x.Detail == "refresh-restored");
    }

    [Fact]
    public void Detector_EmitsAuthenticationAndApiBudgetTransitionsAfterBaseline()
    {
        var detector = new NotificationEventDetector();
        var profile = Profile();
        Assert.Empty(detector.Detect(Result(profile, null, Snapshot(profile.Id, 50))));
        var reauth = profile with { Status = AccountStatus.ReauthRequired };
        Assert.Single(detector.Detect(new UsageRefreshResult(reauth, Snapshot(profile.Id, 50), Failed(profile.Id), AccountStatus.Available, AccountStatus.ReauthRequired)),
            x => x.Type == NotificationEventType.ReauthenticationRequired);
        Assert.Single(detector.Detect(new UsageRefreshResult(profile, Failed(profile.Id), Snapshot(profile.Id, 50), AccountStatus.ReauthRequired, AccountStatus.Available)),
            x => x.Type == NotificationEventType.AuthenticationRecovered);

        var now = DateTimeOffset.UtcNow;
        var api = new ApiConnectionProfile(Guid.NewGuid(), "Gateway", "https://example.test", ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex, false, false, now, now, 100, 50);
        Assert.Empty(detector.DetectApiBudget(api, new(api.Id, true, 50, null, null, now, "ok")));
        Assert.Single(detector.DetectApiBudget(api, new(api.Id, true, 100, null, null, now.AddMinutes(1), "ok")), x => x.Type == NotificationEventType.ApiBudgetExhausted);
        var exhaustedApi = api with { MonthlyTokensUsed = 100 };
        Assert.Single(detector.DetectApiBudget(exhaustedApi, new(api.Id, true, 10, null, null, now.AddMinutes(2), "ok")), x => x.Type == NotificationEventType.ApiBudgetRecovered);
    }

    [Fact]
    public void Detector_DoesNotReportCachedZeroQuotaWhenLoginIsRequired()
    {
        var detector = new NotificationEventDetector();
        var profile = Profile();
        Assert.Empty(detector.Detect(Result(profile, null, Snapshot(profile.Id, 10))));

        var reauth = profile with { Status = AccountStatus.ReauthRequired };
        var events = detector.Detect(new UsageRefreshResult(reauth, Snapshot(profile.Id, 10), Snapshot(profile.Id, 0),
            AccountStatus.Available, AccountStatus.ReauthRequired));

        Assert.Single(events, x => x.Type == NotificationEventType.ReauthenticationRequired);
        Assert.DoesNotContain(events, x => x.Type == NotificationEventType.QuotaExhausted);
    }

    [Fact]
    public async Task TelegramSender_UsesGetMeAndSendMessage()
    {
        var handler = new CaptureHandler();
        var sender = new TelegramNotificationSender(new HttpClient(handler));
        var settings = NotificationChannelSettings.Default(NotificationChannelKind.Telegram) with { Destination = "-100123" };
        var result = await sender.TestAsync(settings, "123:secret");
        Assert.True(result.Success);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("/bot123%3Asecret/getMe", handler.Requests[0].Uri);
        Assert.Contains("sendMessage", handler.Requests[1].Uri);
        Assert.Contains("-100123", handler.Requests[1].Body);
        Assert.Contains("MarkdownV2", handler.Requests[1].Body);
        Assert.Contains("\"text\":\"*Agent Switcher", handler.Requests[1].Body);
    }

    [Fact]
    public void TelegramMarkdownV2_PreservesUnicodeAndFormatsTrayHeadings()
    {
        var markdown = TelegramNotificationSender.ToMarkdownV2("Agent Switcher\n\nCodex\n✓ Mulder · Plus\n  90% — 7d · сброс 6д 22ч");

        Assert.Contains("*Agent Switcher*", markdown);
        Assert.Contains("*Codex*", markdown);
        Assert.Contains("*✓ Mulder* · _Plus_", markdown);
        Assert.Contains("*90%* — `7d` · сброс _6д 22ч_", markdown);
        Assert.DoesNotContain("?", markdown);
    }

    [Fact]
    public async Task TelegramStatus_ShowsLoginRequiredInsteadOfCachedZeroQuota()
    {
        var repository = new SqliteProfileRepository(Paths());
        await repository.InitializeAsync();
        var settings = await repository.GetSettingsAsync();
        await repository.SaveSettingsAsync(settings with { Language = "en-US" });
        var now = DateTimeOffset.UtcNow;
        var profile = new AccountProfile(Guid.NewGuid(), "Needs login", "", "", "#000", "reauth-fp",
            AccountStatus.ReauthRequired, false, now, null, now);
        await repository.UpsertProfileAsync(profile);
        await repository.SaveUsageAsync(Snapshot(profile.Id, 0));
        var handler = new CaptureHandler();
        var sender = new TelegramNotificationSender(new HttpClient(handler), repository);

        Assert.True((await sender.TestAsync(NotificationChannelSettings.Default(NotificationChannelKind.Telegram) with { Destination = "42" }, "123:secret")).Success);
        using var json = JsonDocument.Parse(handler.Requests[1].Body);
        var text = json.RootElement.GetProperty("text").GetString()!;
        Assert.Contains("sign\\-in required", text);
        Assert.DoesNotContain("0%", text);
    }

    [Fact]
    public async Task DiscordSender_SupportsWebhookAndBotTokenWithoutMentions()
    {
        var handler = new CaptureHandler();
        var sender = new DiscordNotificationSender(new HttpClient(handler));
        var webhook = NotificationChannelSettings.Default(NotificationChannelKind.Discord) with { Destination = "webhook", DiscordMode = DiscordDeliveryMode.Webhook };
        Assert.True((await sender.TestAsync(webhook, "https://discord.com/api/webhooks/1/token")).Success);
        Assert.Contains("wait=true", handler.Requests[0].Uri);
        Assert.Contains("allowed_mentions", handler.Requests[0].Body);

        var bot = webhook with { Destination = "987654", DiscordMode = DiscordDeliveryMode.BotToken };
        Assert.True((await sender.TestAsync(bot, "bot-secret")).Success);
        Assert.Equal("Bot bot-secret", handler.Requests[1].Authorization);
        Assert.Contains("/channels/987654/messages", handler.Requests[1].Uri);
    }

    [Fact]
    public async Task SenderRetriesRateLimitButNotUnauthorizedResponse()
    {
        var rateLimited = new HttpResponseMessage((HttpStatusCode)429);
        rateLimited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
        var retryHandler = new SequenceHandler(rateLimited, new HttpResponseMessage(HttpStatusCode.OK));
        var sender = new DiscordNotificationSender(new HttpClient(retryHandler));
        var settings = NotificationChannelSettings.Default(NotificationChannelKind.Discord) with { Destination = "123", DiscordMode = DiscordDeliveryMode.BotToken };
        Assert.True((await sender.TestAsync(settings, "token")).Success);
        Assert.Equal(2, retryHandler.Count);

        var unauthorizedHandler = new SequenceHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Assert.False((await new DiscordNotificationSender(new HttpClient(unauthorizedHandler)).TestAsync(settings, "token")).Success);
        Assert.Equal(1, unauthorizedHandler.Count);
    }

    [Fact]
    public async Task SettingsAndSecretsPersistWithoutPlaintext()
    {
        var paths = Paths();
        var repository = new SqliteNotificationSettingsRepository(paths);
        await repository.InitializeAsync();
        var settings = NotificationChannelSettings.Default(NotificationChannelKind.Telegram) with
        {
            Enabled = true,
            IsVerified = true,
            Destination = "42",
            EnabledEvents = NotificationEventType.QuotaExhausted | NotificationEventType.QuotaRecovered
        };
        await repository.SaveAsync(settings);
        var loaded = await repository.GetAsync(NotificationChannelKind.Telegram);
        Assert.True(loaded.Enabled);
        Assert.True(loaded.IsVerified);
        Assert.Equal("42", loaded.Destination);

        var secrets = new DpapiNotificationSecretStore(paths);
        const string token = "plain-secret-must-not-leak";
        await secrets.SaveAsync(NotificationChannelKind.Telegram, token);
        Assert.Equal(token, await secrets.ReadAsync(NotificationChannelKind.Telegram));
        var encrypted = await File.ReadAllBytesAsync(Path.Combine(paths.Vault, "notifications", "telegram.dpapi"));
        Assert.DoesNotContain(token, Encoding.UTF8.GetString(encrypted));
        Assert.DoesNotContain(token, await File.ReadAllTextAsync(paths.Database));
    }

    [Fact]
    public async Task DeliveryLogSuppressesOnlySuccessfulDuplicate()
    {
        var repository = new SqliteNotificationSettingsRepository(Paths());
        await repository.InitializeAsync();
        Assert.False(await repository.WasDeliveredAsync(NotificationChannelKind.Telegram, "event-1"));
        await repository.SaveDeliveryAsync(NotificationChannelKind.Telegram, "event-1", new(false, "HTTP 500", 500));
        Assert.False(await repository.WasDeliveredAsync(NotificationChannelKind.Telegram, "event-1"));
        await repository.SaveDeliveryAsync(NotificationChannelKind.Telegram, "event-1", new(true, "OK", 200));
        Assert.True(await repository.WasDeliveredAsync(NotificationChannelKind.Telegram, "event-1"));
    }

    [Fact]
    public async Task OutboxRetainsTransientFailuresAndCompletesSuccessfulDelivery()
    {
        var repository = new SqliteNotificationSettingsRepository(Paths());
        await repository.InitializeAsync();
        var notification = new NotificationEvent(NotificationEventType.QuotaExhausted, "queued-1", null, "Codex", "Work", "weekly", 1, 0, null, DateTimeOffset.UtcNow);
        await repository.EnqueueAsync(NotificationChannelKind.Telegram, notification);
        Assert.Single(await repository.GetPendingAsync());
        await repository.CompleteOutboxAsync(NotificationChannelKind.Telegram, notification.DedupeKey, true);
        Assert.Single(await repository.GetPendingAsync());
        await repository.CompleteOutboxAsync(NotificationChannelKind.Telegram, notification.DedupeKey, false);
        Assert.Empty(await repository.GetPendingAsync());
    }

    [Fact]
    public void DefaultEvents_MatchesSpecifiedDefaults()
    {
        var defaults = NotificationChannelSettings.DefaultEvents;
        Assert.True(defaults.HasFlag(NotificationEventType.QuotaLow));
        Assert.True(defaults.HasFlag(NotificationEventType.QuotaExhausted));
        Assert.True(defaults.HasFlag(NotificationEventType.QuotaRecovered));
        Assert.True(defaults.HasFlag(NotificationEventType.ReauthenticationRequired));
        Assert.True(defaults.HasFlag(NotificationEventType.ApiBudgetExhausted));
        Assert.True(defaults.HasFlag(NotificationEventType.ApiBudgetRecovered));
        Assert.True(defaults.HasFlag(NotificationEventType.AutoFailover));

        Assert.False(defaults.HasFlag(NotificationEventType.AuthenticationRecovered));
        Assert.False(defaults.HasFlag(NotificationEventType.AccountSwitched));
        Assert.False(defaults.HasFlag(NotificationEventType.RefreshFailures));
    }

    [Fact]
    public async Task StatusFormatter_RespectsTraySettings()
    {
        var repository = new SqliteProfileRepository(Paths());
        await repository.InitializeAsync();
        var settings = await repository.GetSettingsAsync();
        await repository.SaveSettingsAsync(settings with { Language = "ru-RU", TrayShowCodex = false, TrayAntigravityShowGemini = false });

        var now = DateTimeOffset.UtcNow;
        var codexProfile = new AccountProfile(Guid.NewGuid(), "CodexAccount", "", "", "#000", "fp1", AccountStatus.Available, true, now, null, now, Provider: AccountProvider.Codex);
        var agProfile = new AccountProfile(Guid.NewGuid(), "AGAccount", "", "", "#000", "fp2", AccountStatus.Available, true, now, null, now, Provider: AccountProvider.Antigravity);
        await repository.UpsertProfileAsync(codexProfile);
        await repository.UpsertProfileAsync(agProfile);
        await repository.SaveUsageAsync(new UsageSnapshot(codexProfile.Id, [new QuotaWindow("weekly", 604800, 80, now.AddDays(1), QuotaSource.Automatic)], now, true, "ok"));
        await repository.SaveUsageAsync(new UsageSnapshot(agProfile.Id, [
            new QuotaWindow("gemini_5h", 18000, 50, now.AddHours(5), QuotaSource.Automatic),
            new QuotaWindow("claude_gpt_5h", 18000, 70, now.AddHours(5), QuotaSource.Automatic)
        ], now, true, "ok"));

        var status = await NotificationStatusFormatter.FormatAsync(repository, CancellationToken.None);
        Assert.DoesNotContain("CodexAccount", status);
        Assert.DoesNotContain("Gemini", status);
        Assert.Contains("AGAccount", status);
        Assert.Contains("Claude", status);
    }

    [Fact]
    public async Task StatusInterval_PersistsInRepository()
    {
        var repository = new SqliteNotificationSettingsRepository(Paths());
        await repository.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var settings = NotificationChannelSettings.Default(NotificationChannelKind.Telegram) with
        {
            Enabled = true,
            Destination = "12345",
            StatusIntervalHours = 2,
            LastStatusAt = now
        };
        await repository.SaveAsync(settings);
        var loaded = await repository.GetAsync(NotificationChannelKind.Telegram);
        Assert.Equal(2, loaded.StatusIntervalHours);
        Assert.NotNull(loaded.LastStatusAt);
    }

    private AccountProfile Profile() => new(Guid.NewGuid(), "Work", "", "", "#000", "fp", AccountStatus.Available, false, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);
    private static UsageSnapshot Snapshot(Guid id, double percent) => new(id, [new QuotaWindow("weekly", 604800, percent, DateTimeOffset.UtcNow.AddDays(1), QuotaSource.Automatic)], DateTimeOffset.UtcNow, true, "ok");
    private static UsageSnapshot Failed(Guid id) => new(id, [], DateTimeOffset.UtcNow, false, "failed");
    private static UsageRefreshResult Result(AccountProfile profile, UsageSnapshot? previous, UsageSnapshot current) => new(profile, previous, current, profile.Status, profile.Status);
    private AppPaths Paths() => new(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new(request.RequestUri!.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken), request.Headers.Authorization?.ToString() ?? ""));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
        }
    }

    private sealed record CapturedRequest(string Uri, string Body, string Authorization);

    private sealed class SequenceHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            return Task.FromResult(_responses.Dequeue());
        }
    }
}
