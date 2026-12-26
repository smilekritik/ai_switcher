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
        using var body = JsonDocument.Parse(handler.Requests[1].Body);
        Assert.Equal("HTML", body.RootElement.GetProperty("parse_mode").GetString());
        Assert.Contains("<b>Agent Switcher</b>", body.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public void TelegramHtml_StatusReport_RendersSectionsBarsAndEscapesNames()
    {
        var report = new StatusReport("Статус Agent Switcher",
        [
            new StatusSection(AccountProvider.Codex, "Codex",
            [
                new StatusAccount("Mulder <&>", "Plus", true, "", [new StatusQuota("Неделя", 90, "6д 22ч")]),
                new StatusAccount("Scully", "", false, "🔐 требуется вход", [])
            ], "")
        ], English: false);

        var html = TelegramHtml.Render(report);

        Assert.Contains("<b>Codex</b>", html);
        Assert.Contains("<b>Mulder &lt;&amp;&gt;</b> · Plus", html);
        Assert.Contains("<code>▰▰▰▰▰▰▰▰▰▱</code> <b>90%</b> · сброс через 6д 22ч", html);
        Assert.Contains("<i>🔐 требуется вход</i>", html);
        Assert.DoesNotContain("Mulder <&>", html);
    }

    [Fact]
    public void EventMessage_HasNoDateLine_AndUsesProviderAwareWindowNames()
    {
        var profile = Profile();
        var evt = new NotificationEvent(NotificationEventType.QuotaLow, "k", profile.Id, "Codex", "Work",
            "weekly", 45, 28, DateTimeOffset.UtcNow.AddDays(2), new DateTimeOffset(2026, 10, 20, 12, 34, 0, TimeSpan.Zero));

        var text = NotificationMessageFormatter.Format(evt, english: false, 4096);

        Assert.Contains("Лимит заканчивается", text);
        Assert.Contains("Codex · Work", text);
        Assert.Contains("Неделя: 45% → 28%", text);
        Assert.DoesNotContain("2026", text);
        Assert.DoesNotContain("12:34", text);
    }

    [Fact]
    public async Task DiscordSender_SendsColoredEmbed_ForEvents()
    {
        var handler = new CaptureHandler();
        var sender = new DiscordNotificationSender(new HttpClient(handler));
        var settings = NotificationChannelSettings.Default(NotificationChannelKind.Discord) with { DiscordMode = DiscordDeliveryMode.Webhook };
        var evt = new NotificationEvent(NotificationEventType.QuotaExhausted, "k", Guid.NewGuid(), "Claude", "Main *bold*",
            "five_hour", 12, 0, DateTimeOffset.UtcNow.AddHours(2), DateTimeOffset.UtcNow);

        Assert.True((await sender.SendAsync(settings, " https://discord.com/api/webhooks/1/token ", evt, english: true)).Success);

        using var json = JsonDocument.Parse(handler.Requests[0].Body);
        var embed = json.RootElement.GetProperty("embeds")[0];
        Assert.Equal("⛔ Quota exhausted", embed.GetProperty("title").GetString());
        Assert.Equal(0xE74C3C, embed.GetProperty("color").GetInt32());
        Assert.Contains("Main \\*bold\\*", embed.GetProperty("description").GetString());
        Assert.Equal("5h", embed.GetProperty("fields")[0].GetProperty("name").GetString());
        Assert.Equal("Agent Switcher", json.RootElement.GetProperty("username").GetString());
        Assert.Empty(json.RootElement.GetProperty("allowed_mentions").GetProperty("parse").EnumerateArray());
    }

    [Fact]
    public async Task DiscordBot_AcceptsTokenWithPrefixAndPaddedChannelId()
    {
        var handler = new CaptureHandler();
        var sender = new DiscordNotificationSender(new HttpClient(handler));
        var bot = NotificationChannelSettings.Default(NotificationChannelKind.Discord) with { Destination = " 987654 ", DiscordMode = DiscordDeliveryMode.BotToken };

        Assert.True((await sender.TestAsync(bot, "Bot abc.def")).Success);
        Assert.Equal("Bot abc.def", handler.Requests[0].Authorization);
        Assert.DoesNotContain("username", handler.Requests[0].Body);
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
        var sender = new TelegramNotificationSender(new HttpClient(handler));
        var report = await NotificationStatusFormatter.BuildAsync(repository, null, CancellationToken.None);

        Assert.True((await sender.SendStatusAsync(NotificationChannelSettings.Default(NotificationChannelKind.Telegram) with { Destination = "42" }, "123:secret", report)).Success);
        using var json = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        var text = json.RootElement.GetProperty("text").GetString()!;
        Assert.Contains("sign-in required", text);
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
        await repository.SaveSettingsAsync(settings with { Language = "ru-RU", TrayShowCodex = false, TrayAntigravityShowGemini = false, TrayAntigravityShowClaude = true });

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

    [Fact]
    public async Task TelegramProfiles_RequireSingleUseInvite_AndIsolateReportsAndDelivery()
    {
        const string token = "123:secret";
        var botKey = TelegramProfiles.BotKey(token);
        var repository = new SqliteProfileRepository(Paths());
        var settings = new SqliteNotificationSettingsRepository(Paths());
        var profiles = new TelegramProfiles(Paths());
        var secrets = new DpapiNotificationSecretStore(Paths());
        await repository.InitializeAsync();
        await settings.InitializeAsync();
        await profiles.InitializeAsync();
        await secrets.SaveAsync(NotificationChannelKind.Telegram, token);
        await settings.SaveAsync(NotificationChannelSettings.Default(NotificationChannelKind.Telegram) with { IsVerified = true });
        var work = Profile() with { DisplayName = "Work quota" };
        var other = Profile() with { Id = Guid.NewGuid(), Fingerprint = "other", DisplayName = "Other quota" };
        var hidden = Profile() with { Id = Guid.NewGuid(), Fingerprint = "hidden", DisplayName = "Hidden quota", IsPaused = true };
        foreach (var account in new[] { work, other, hidden })
        {
            await repository.UpsertProfileAsync(account);
            await repository.SaveUsageAsync(Snapshot(account.Id, 27));
        }

        var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        var sender = new TelegramNotificationSender(client);
        var bot = new TelegramBot(client, sender, settings, secrets, repository, profiles);
        async Task Message(long id, string text, string type = "private")
        {
            var update = JsonSerializer.SerializeToElement(new { message = new { chat = new { id, type }, from = new { id }, text } });
            await bot.HandleUpdateAsync(update, token, CancellationToken.None);
        }
        async Task Click(long id, string data)
        {
            var update = JsonSerializer.SerializeToElement(new
            {
                callback_query = new { id = "click", from = new { id }, data, message = new { message_id = 1, chat = new { id, type = "private" } } }
            });
            await bot.HandleUpdateAsync(update, token, CancellationToken.None);
        }

        var firstCode = await bot.CreateInviteAsync();
        var secondCode = await bot.CreateInviteAsync();
        await Message(101, "/join " + firstCode, "group");
        await Message(101, "/join " + firstCode);
        await Message(102, "/join " + firstCode);
        Assert.Equal(101L, Assert.Single(await bot.GetGuestsAsync()).ChatId);
        await Message(102, "/join " + secondCode);
        Assert.Equal(2, (await bot.GetGuestsAsync()).Count);

        await Click(101, "accounts:select");
        await Click(101, $"accounts:0:{work.Id:N}:1");
        await Click(101, "alerts:0");
        await Click(101, "hours:2");
        handler.Requests.Clear();
        await Message(101, "Сколько осталось лимитов?");
        await Message(102, "/lim");
        var reports = handler.Requests.Select(x => JsonSerializer.Deserialize<JsonElement>(x.Body).GetProperty("text").GetString()!).ToArray();
        Assert.Equal(2, reports.Length);
        Assert.Contains("27%", reports[0]);
        Assert.DoesNotContain(other.DisplayName, reports[0]);
        Assert.Contains(other.DisplayName, reports[1]);
        Assert.All(reports, report => Assert.DoesNotContain(hidden.DisplayName, report));

        var dispatcher = new NotificationDispatcher(settings, secrets, [sender], repository, telegramProfiles: profiles);
        var evt = new NotificationEvent(NotificationEventType.QuotaLow, "low", work.Id, "Codex", work.DisplayName,
            "weekly", 50, 27, null, DateTimeOffset.UtcNow);
        handler.Requests.Clear();
        await dispatcher.DispatchAsync([evt]);
        await dispatcher.DispatchAsync([evt]);
        var delivered = Assert.Single(handler.Requests);
        Assert.Contains("\"102\"", delivered.Body);
        handler.Requests.Clear();
        await dispatcher.DispatchAsync([evt with
        {
            Type = NotificationEventType.AutoFailover, DedupeKey = "switch", RelatedProfileId = hidden.Id,
            Detail = $"Auto-Failover: {hidden.DisplayName} → {work.DisplayName} · 5-hour quota exhausted"
        }]);
        Assert.DoesNotContain(hidden.DisplayName, Assert.Single(handler.Requests).Body);
        await Click(101, "alerts:1");
        handler.Requests.Clear();
        await dispatcher.DispatchAsync([evt]);
        Assert.Contains("\"101\"", Assert.Single(handler.Requests).Body);

        await Click(101, "alerts:0");
        handler.Requests.Clear();
        await dispatcher.SendPeriodicStatusIfNeededAsync();
        await dispatcher.SendPeriodicStatusIfNeededAsync();
        Assert.Contains("\"101\"", Assert.Single(handler.Requests).Body);
        var guest = (await bot.GetGuestsAsync()).Single(x => x.ChatId == 101);
        Assert.NotNull(guest.LastStatusAt);
        await profiles.RevokeAsync(botKey, guest.Key);
        handler.Requests.Clear();
        await Message(101, "/limits");
        Assert.DoesNotContain(work.DisplayName, Assert.Single(handler.Requests).Body);
    }

    [Fact]
    public async Task TelegramWebhookCheck_OnlyDetachesOnExplicitSwitch()
    {
        var settings = new SqliteNotificationSettingsRepository(Paths());
        var secrets = new DpapiNotificationSecretStore(Paths());
        await settings.InitializeAsync();
        await settings.SaveAsync(NotificationChannelSettings.Default(NotificationChannelKind.Telegram) with { IsVerified = true });
        await secrets.SaveAsync(NotificationChannelKind.Telegram, "123:secret");
        const string webhook = """{"ok":true,"result":{"url":"https://example.org/bot"}}""";
        var handler = new CaptureHandler(webhook, webhook, """{"ok":true,"result":true}""");
        using var client = new HttpClient(handler);
        var bot = new TelegramBot(client, new TelegramNotificationSender(client), settings, secrets,
            new SqliteProfileRepository(Paths()), new TelegramProfiles(Paths()));

        await bot.CheckWebhookAsync();
        Assert.Equal(TelegramCommandState.Webhook, bot.CommandState);
        Assert.EndsWith("/getWebhookInfo", Assert.Single(handler.Requests).Uri);

        Assert.True(await bot.SwitchToLocalCommandsAsync());
        Assert.Equal(TelegramCommandState.Waiting, bot.CommandState);
        Assert.EndsWith("/deleteWebhook", handler.Requests[2].Uri);
        using var json = JsonDocument.Parse(handler.Requests[2].Body);
        Assert.False(json.RootElement.GetProperty("drop_pending_updates").GetBoolean());
    }

    private AccountProfile Profile() => new(Guid.NewGuid(), "Work", "", "", "#000", "fp", AccountStatus.Available, false, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);
    private static UsageSnapshot Snapshot(Guid id, double percent) => new(id, [new QuotaWindow("weekly", 604800, percent, DateTimeOffset.UtcNow.AddDays(1), QuotaSource.Automatic)], DateTimeOffset.UtcNow, true, "ok");
    private static UsageSnapshot Failed(Guid id) => new(id, [], DateTimeOffset.UtcNow, false, "failed");
    private static UsageRefreshResult Result(AccountProfile profile, UsageSnapshot? previous, UsageSnapshot current) => new(profile, previous, current, profile.Status, profile.Status);
    private AppPaths Paths() => new(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private sealed class CaptureHandler(params string[] responses) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new(request.RequestUri!.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken), request.Headers.Authorization?.ToString() ?? ""));
            var body = Requests.Count <= responses.Length ? responses[Requests.Count - 1] : "{\"ok\":true}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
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
