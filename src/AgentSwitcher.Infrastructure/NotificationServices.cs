using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class NotificationEventDetector : INotificationEventDetector
{
    private readonly ConcurrentDictionary<Guid, bool> _initialized = new();
    private readonly ConcurrentDictionary<Guid, bool> _apiInitialized = new();
    private readonly ConcurrentDictionary<Guid, int> _failures = new();

    public IReadOnlyList<NotificationEvent> Detect(UsageRefreshResult refresh)
    {
        // The saved-reset count is persisted on the profile, so a reset granted while the app
        // was closed is still reported on the first refresh after start.
        var creditEvent = DetectResetCredit(refresh);
        IReadOnlyList<NotificationEvent> events;
        if (!_initialized.TryAdd(refresh.Profile.Id, true)) events = DetectTransitions(refresh);
        else
        {
            // First refresh after start: the previous reading may be hours or days old, so quota
            // transitions and regular resets are stale news and stay silent. A free reset is
            // still reported — it is judged against the reset time announced back then, which
            // stays valid however long the app was closed.
            _failures[refresh.Profile.Id] = refresh.Current?.Success == false ? 1 : 0;
            events = refresh.Current?.Success == true && refresh.Previous?.Success == true &&
                     refresh.CurrentStatus is not (AccountStatus.ReauthRequired or AccountStatus.MissingCredentials)
                ? DetectResets(refresh, refresh.Current.FetchedAt, unscheduledOnly: true)
                : [];
        }
        return creditEvent is null ? events : [.. events, creditEvent];
    }

    private static NotificationEvent? DetectResetCredit(UsageRefreshResult refresh)
    {
        if (refresh.Current is not { Success: true, ResetCreditsAvailable: int available }) return null;
        var before = refresh.PreviousResetCredits ?? 0;
        if (available <= before) return null;
        var now = refresh.Current.FetchedAt;
        return new NotificationEvent(NotificationEventType.ResetCreditAvailable,
            $"{refresh.Profile.Id:N}:reset-credit:{available}:{now.UtcTicks}", refresh.Profile.Id,
            refresh.Profile.Provider.ToString(), refresh.Profile.DisplayName, "", before, available, null, now,
            available.ToString(CultureInfo.InvariantCulture));
    }

    public NotificationEvent? DetectAccountSwitch(AccountProfile profile, DateTimeOffset occurredAt) => new(
        NotificationEventType.AccountSwitched,
        $"switch:{profile.Id:N}:{occurredAt.UtcTicks}",
        profile.Id,
        profile.Provider.ToString(),
        profile.DisplayName,
        "",
        null,
        null,
        null,
        occurredAt);

    public IReadOnlyList<NotificationEvent> DetectApiBudget(ApiConnectionProfile previous, ApiUsageSnapshot current)
    {
        if (!current.Success) return [];
        if (_apiInitialized.TryAdd(previous.Id, true)) return [];
        {
            var beforeExhausted = IsApiExhausted(previous.MonthlyTokenLimit, previous.MonthlyTokensUsed, previous.BalanceUsd);
            var afterExhausted = IsApiExhausted(previous.MonthlyTokenLimit, current.MonthlyTokensUsed, current.BalanceUsd);
            if (beforeExhausted == afterExhausted) return [];
            var type = afterExhausted ? NotificationEventType.ApiBudgetExhausted : NotificationEventType.ApiBudgetRecovered;
            var now = current.FetchedAt;
            return [new NotificationEvent(type, $"api:{previous.Id:N}:{type}:{now.UtcTicks}", previous.Id, "API", previous.DisplayName,
                "monthly", null, null, null, now, current.Message)];
        }
    }

    private IReadOnlyList<NotificationEvent> DetectTransitions(UsageRefreshResult refresh)
    {
        var events = new List<NotificationEvent>();
        var now = refresh.Current is { Success: true } currentSnapshot ? currentSnapshot.FetchedAt : DateTimeOffset.UtcNow;
        if (refresh.PreviousStatus != refresh.CurrentStatus)
        {
            if (refresh.CurrentStatus == AccountStatus.ReauthRequired)
                events.Add(Create(refresh.Profile, NotificationEventType.ReauthenticationRequired, now, detail: "login-required"));
            else if (refresh.PreviousStatus == AccountStatus.ReauthRequired)
                events.Add(Create(refresh.Profile, NotificationEventType.AuthenticationRecovered, now, detail: "login-restored"));
        }

        // Authentication state is authoritative. Cached quota values (especially 0%)
        // must not produce quota alerts while the account cannot be refreshed.
        if (refresh.CurrentStatus is AccountStatus.ReauthRequired or AccountStatus.MissingCredentials)
            return events;

        if (refresh.Current?.Success != true)
        {
            var failures = _failures.AddOrUpdate(refresh.Profile.Id, 1, (_, value) => value + 1);
            if (failures == 3)
                events.Add(Create(refresh.Profile, NotificationEventType.RefreshFailures, now, detail: "three-failures"));
            return events;
        }

        _failures.TryGetValue(refresh.Profile.Id, out var previousFailures);
        _failures[refresh.Profile.Id] = 0;
        if (previousFailures >= 3)
            events.Add(Create(refresh.Profile, NotificationEventType.RefreshFailures, now, detail: "refresh-restored"));

        if (refresh.Previous?.Success != true) return events;
        foreach (var current in refresh.Current.Windows.Where(x => x.Source == QuotaSource.Automatic && x.PercentLeft is not null))
        {
            var previous = refresh.Previous.Windows.FirstOrDefault(x => WindowKey(x) == WindowKey(current) && x.PercentLeft is not null);
            if (previous?.PercentLeft is not double before || current.PercentLeft is not double after) continue;
            if (before > 30 && after is > 0 and <= 30)
                events.Add(Create(refresh.Profile, NotificationEventType.QuotaLow, now, current, before, after));
            if (before > 0 && after <= 0)
                events.Add(Create(refresh.Profile, NotificationEventType.QuotaExhausted, now, current, before, after));
            if (before <= 0 && after > 0)
                events.Add(Create(refresh.Profile, NotificationEventType.QuotaRecovered, now, current, before, after));
        }
        events.AddRange(DetectResets(refresh, now, unscheduledOnly: false));
        return events;
    }

    private static List<NotificationEvent> DetectResets(UsageRefreshResult refresh, DateTimeOffset now, bool unscheduledOnly)
    {
        var events = new List<NotificationEvent>();
        if (refresh.Current is null || refresh.Previous is null) return events;
        // A provider-wide reset refills several windows at once; report it once per refresh.
        var resetWindows = new List<(QuotaResetKind Kind, QuotaWindow Previous, QuotaWindow Current)>();
        foreach (var current in refresh.Current.Windows.Where(x => x.Source == QuotaSource.Automatic && x.PercentLeft is not null))
        {
            var previous = refresh.Previous.Windows.FirstOrDefault(x => WindowKey(x) == WindowKey(current) && x.PercentLeft is not null);
            if (previous is null) continue;
            var resetKind = QuotaResetClassifier.Classify(previous, current, now);
            if (resetKind == QuotaResetKind.None || (unscheduledOnly && resetKind != QuotaResetKind.Unscheduled)) continue;
            resetWindows.Add((resetKind, previous, current));
        }
        // One event per (scheduled/unscheduled, 5-hour/weekly) so each can be switched on separately.
        foreach (var group in resetWindows.GroupBy(x => (x.Kind, Short: QuotaResetClassifier.IsShortWindow(x.Current))))
        {
            var first = group.First();
            var unscheduled = group.Key.Kind == QuotaResetKind.Unscheduled;
            var type = (unscheduled, group.Key.Short) switch
            {
                (true, true) => NotificationEventType.UnscheduledReset,
                (true, false) => NotificationEventType.UnscheduledResetWeekly,
                (false, true) => NotificationEventType.ScheduledReset,
                _ => NotificationEventType.ScheduledResetWeekly
            };
            // For a free reset, say whether it came from redeeming a saved reset.
            var creditUsed = unscheduled &&
                refresh.PreviousResetCredits is int creditsBefore && refresh.Current.ResetCreditsAvailable is int creditsAfter && creditsAfter < creditsBefore;
            var detail = string.Join(",", group.Select(x => x.Current.Kind)) + (creditUsed ? ";credit-used" : "");
            var evt = Create(refresh.Profile, type, now, first.Current, first.Previous.PercentLeft, first.Current.PercentLeft, detail);
            // Keep the announced reset time that was skipped, so the message can say how early it came.
            events.Add(unscheduled ? evt with { ResetAt = first.Previous.ResetAt } : evt);
        }
        return events;
    }

    private static NotificationEvent Create(AccountProfile profile, NotificationEventType type, DateTimeOffset at, QuotaWindow? window = null, double? before = null, double? after = null, string detail = "")
    {
        var windowKey = window is null ? "state" : WindowKey(window);
        var version = window?.ResetAt?.UtcTicks ?? at.UtcTicks;
        return new NotificationEvent(type, $"{profile.Id:N}:{type}:{windowKey}:{after?.ToString("0.###", CultureInfo.InvariantCulture)}:{version}", profile.Id,
            profile.Provider.ToString(), profile.DisplayName, window?.Kind ?? "", before, after, window?.ResetAt, at, detail);
    }

    private static string WindowKey(QuotaWindow window) => $"{window.Kind}:{window.WindowSeconds?.ToString("0", CultureInfo.InvariantCulture) ?? "unknown"}";
    internal static bool IsApiExhausted(long? limit, long? used, decimal? balance) =>
        (limit is not null && used is not null && used >= limit) || balance is <= 0;
}

public sealed class TelegramNotificationSender(HttpClient httpClient) : INotificationSender
{
    public NotificationChannelKind Channel => NotificationChannelKind.Telegram;

    public async Task<NotificationDeliveryResult> TestAsync(NotificationChannelSettings settings, string secret, CancellationToken cancellationToken = default)
    {
        var token = secret.Trim();
        var auth = await SendWithRetryAsync(() => httpClient.GetAsync($"https://api.telegram.org/bot{Uri.EscapeDataString(token)}/getMe", cancellationToken), cancellationToken);
        if (!auth.Success || string.IsNullOrWhiteSpace(settings.Destination))
            return auth with { Message = SanitizeMessage(auth.Message, token) };
        const string html = "✅ <b>Agent Switcher</b>\nTelegram connected · Telegram подключён";
        return await SendHtmlAsync(settings.Destination, token, html, cancellationToken);
    }

    public Task<NotificationDeliveryResult> SendAsync(NotificationChannelSettings settings, string secret, NotificationEvent notification, bool english, CancellationToken cancellationToken = default) =>
        SendHtmlAsync(settings.Destination, secret.Trim(), TelegramHtml.Render(NotificationMessageFormatter.Build(notification, english)), cancellationToken);

    public async Task<NotificationDeliveryResult> SendStatusAsync(NotificationChannelSettings settings, string secret, StatusReport report,
        CancellationToken cancellationToken = default)
    {
        NotificationDeliveryResult result = new(true, "OK");
        foreach (var page in TelegramHtml.RenderPages(report))
        {
            result = await SendHtmlAsync(settings.Destination, secret.Trim(), page, cancellationToken);
            if (!result.Success) break;
        }
        return result;
    }

    public Task<NotificationDeliveryResult> SendStatusAsync(NotificationChannelSettings settings, string secret, string text, CancellationToken cancellationToken = default) =>
        SendHtmlAsync(settings.Destination, secret.Trim(), TelegramHtml.E(text), cancellationToken);

    internal async Task<NotificationDeliveryResult> SendHtmlAsync(string chatId, string token, string html, CancellationToken cancellationToken,
        object? keyboard = null)
    {
        try
        {
            var url = TelegramUrl(token, "sendMessage");
            var payload = new Dictionary<string, object>
            {
                ["chat_id"] = chatId.Trim(), ["text"] = html, ["parse_mode"] = "HTML",
                ["link_preview_options"] = new { is_disabled = true }
            };
            if (keyboard is not null) payload["reply_markup"] = keyboard;
            var result = await SendWithRetryAsync(() => httpClient.PostAsJsonAsync(url, payload, cancellationToken), cancellationToken);

            // Should formatting ever be rejected, still deliver the message as plain text.
            if (!result.Success && result.Message.Contains("can't parse entities", StringComparison.OrdinalIgnoreCase))
            {
                payload["text"] = WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", ""));
                payload.Remove("parse_mode");
                result = await SendWithRetryAsync(() => httpClient.PostAsJsonAsync(url, payload, cancellationToken), cancellationToken);
            }

            return result with { Message = SanitizeMessage(result.Message, token) };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, SanitizeMessage(ex.Message, token));
        }
    }

    internal static string TelegramUrl(string token, string method) =>
        $"https://api.telegram.org/bot{Uri.EscapeDataString(token)}/{method}";

    internal static async Task<NotificationDeliveryResult> SendWithRetryAsync(Func<Task<HttpResponseMessage>> send, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var response = await send();
                if (response.IsSuccessStatusCode) return new(true, "OK", (int)response.StatusCode);
                var status = (int)response.StatusCode;
                var retryAfter = GetRetryAfter(response);

                string? errorDetails = null;
                try
                {
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("description", out var desc))
                            errorDetails = desc.GetString();
                        else if (doc.RootElement.TryGetProperty("message", out var msg))
                            errorDetails = msg.GetString();
                        if (retryAfter is null && doc.RootElement.TryGetProperty("parameters", out var parameters) &&
                            parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("retry_after", out var delay) &&
                            delay.TryGetInt32(out var seconds) && seconds > 0)
                            retryAfter = TimeSpan.FromSeconds(seconds);
                    }
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested) { }

                if (status == 429 && attempt < 3 && retryAfter.GetValueOrDefault() <= TimeSpan.FromSeconds(5))
                {
                    await Task.Delay(retryAfter ?? TimeSpan.FromSeconds(attempt), cancellationToken);
                    continue;
                }
                if (status >= 500 && attempt < 3)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
                    continue;
                }
                return new(false, SanitizeMessage(errorDetails ?? $"HTTP {status}", null), status, retryAfter is null ? null : DateTimeOffset.UtcNow + retryAfter);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt == 3) return new(false, "Request timed out.");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt == 3) return new(false, SanitizeMessage(ex.Message, null));
            }
            if (attempt < 3) await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
        }
        return new(false, "Network request failed after 3 attempts.");
    }

    internal static string SanitizeMessage(string message, string? secret)
    {
        if (string.IsNullOrWhiteSpace(message)) return "";
        if (!string.IsNullOrWhiteSpace(secret) && secret.Length >= 4)
        {
            message = message.Replace(secret, "[REDACTED]", StringComparison.OrdinalIgnoreCase);
        }
        message = System.Text.RegularExpressions.Regex.Replace(message, @"bot\d+:[a-zA-Z0-9_\-]+", "bot[REDACTED]");
        message = System.Text.RegularExpressions.Regex.Replace(message, @"webhooks/\d+/[a-zA-Z0-9_\-]+", "webhooks/[REDACTED]");
        return message;
    }

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta) return delta;
        return null;
    }
}

public sealed class DiscordNotificationSender(HttpClient httpClient, IProfileRepository? profileRepository = null) : INotificationSender
{
    public NotificationChannelKind Channel => NotificationChannelKind.Discord;

    public async Task<NotificationDeliveryResult> TestAsync(NotificationChannelSettings settings, string secret, CancellationToken cancellationToken = default)
    {
        var validation = Validate(settings, secret);
        if (validation is not null) return validation;
        object[] embeds = profileRepository is null
            ? [new { title = "✅ Agent Switcher", description = "Подключение Discord работает.", color = DiscordEmbeds.Color(NotificationTone.Success) }]
            : DiscordEmbeds.Render(await NotificationStatusFormatter.BuildAsync(profileRepository, null, cancellationToken));
        return await SendPayloadAsync(settings, secret, embeds, null, cancellationToken);
    }

    public Task<NotificationDeliveryResult> SendAsync(NotificationChannelSettings settings, string secret, NotificationEvent notification, bool english, CancellationToken cancellationToken = default)
    {
        var validation = Validate(settings, secret);
        return validation is null
            ? SendPayloadAsync(settings, secret, [DiscordEmbeds.Render(NotificationMessageFormatter.Build(notification, english))], null, cancellationToken)
            : Task.FromResult(validation);
    }

    public Task<NotificationDeliveryResult> SendStatusAsync(NotificationChannelSettings settings, string secret, StatusReport report, CancellationToken cancellationToken = default)
    {
        var validation = Validate(settings, secret);
        return validation is null ? SendPayloadAsync(settings, secret, DiscordEmbeds.Render(report), null, cancellationToken) : Task.FromResult(validation);
    }

    public Task<NotificationDeliveryResult> SendStatusAsync(NotificationChannelSettings settings, string secret, string text, CancellationToken cancellationToken = default)
    {
        var validation = Validate(settings, secret);
        return validation is null
            ? SendPayloadAsync(settings, secret, [], text.Length <= 2000 ? text : text[..1999] + "…", cancellationToken)
            : Task.FromResult(validation);
    }

    private async Task<NotificationDeliveryResult> SendPayloadAsync(NotificationChannelSettings settings, string secret, object[] embeds, string? content, CancellationToken cancellationToken)
    {
        var key = NormalizeSecret(settings, secret);
        try
        {
            var webhook = settings.DiscordMode == DiscordDeliveryMode.Webhook;
            // Mentions are always disabled so an account name can never ping anyone.
            var payload = new Dictionary<string, object>
            {
                ["embeds"] = embeds,
                ["allowed_mentions"] = new { parse = Array.Empty<string>() }
            };
            if (!string.IsNullOrEmpty(content)) payload["content"] = content;
            if (webhook) payload["username"] = "Agent Switcher";

            var result = await TelegramNotificationSender.SendWithRetryAsync(async () =>
            {
                if (webhook)
                {
                    var separator = key.Contains('?') ? '&' : '?';
                    return await httpClient.PostAsJsonAsync(key + separator + "wait=true", payload, cancellationToken);
                }
                using var request = new HttpRequestMessage(HttpMethod.Post, $"https://discord.com/api/v10/channels/{Uri.EscapeDataString(settings.Destination.Trim())}/messages")
                {
                    Content = JsonContent.Create(payload)
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bot", key);
                return await httpClient.SendAsync(request, cancellationToken);
            }, cancellationToken);

            return result with { Message = Explain(TelegramNotificationSender.SanitizeMessage(result.Message, key), result.StatusCode, webhook) };
        }
        catch (Exception ex)
        {
            return new(false, TelegramNotificationSender.SanitizeMessage(ex.Message, key));
        }
    }

    // Users often paste the token with its "Bot " prefix or stray whitespace.
    private static string NormalizeSecret(NotificationChannelSettings settings, string secret)
    {
        var value = secret.Trim();
        if (settings.DiscordMode == DiscordDeliveryMode.BotToken && value.StartsWith("Bot ", StringComparison.OrdinalIgnoreCase))
            value = value[4..].Trim();
        return value;
    }

    // Turns Discord's terse errors into an actionable hint.
    private static string Explain(string message, int? status, bool webhook) => status switch
    {
        401 => webhook ? "Webhook URL is invalid or was deleted (401)." : "Bot token is invalid (401).",
        403 => webhook ? message : "The bot has no access to this channel: add it to the server and allow View Channel, Send Messages and Embed Links (403).",
        404 => webhook ? "Webhook not found — it was deleted or the URL is incomplete (404)." : "Channel not found — check the Channel ID (404).",
        _ => message
    };

    private static NotificationDeliveryResult? Validate(NotificationChannelSettings settings, string secret)
    {
        var key = NormalizeSecret(settings, secret);
        if (settings.DiscordMode == DiscordDeliveryMode.BotToken)
        {
            if (key.Length == 0) return new(false, "Discord bot token is empty.");
            return ulong.TryParse(settings.Destination.Trim(), out _) ? null : new(false, "Discord Channel ID must be numeric.");
        }
        if (!Uri.TryCreate(key, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !(uri.Host.Equals("discord.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".discord.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.Equals("discordapp.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".discordapp.com", StringComparison.OrdinalIgnoreCase)) ||
            !uri.AbsolutePath.Contains("/api/webhooks/", StringComparison.OrdinalIgnoreCase))
            return new(false, "Invalid Discord webhook URL.");
        return null;
    }
}
public sealed class NotificationDispatcher(
    INotificationSettingsRepository settingsRepository,
    INotificationSecretStore secretStore,
    IEnumerable<INotificationSender> senders,
    IProfileRepository profileRepository,
    ILiveSessionDetector? liveSessionDetector = null,
    TelegramProfiles? telegramProfiles = null,
    IApiConnectionService? apiConnections = null) : INotificationDispatcher
{
    private readonly SemaphoreSlim _dispatchLock = new(1, 1);

    internal static bool IsAllowedByTray(NotificationEvent n, AppSettings settings, IReadOnlyDictionary<Guid, AccountProfile> profiles)
    {
        if (n.ProfileId is { } id && profiles.TryGetValue(id, out var profile))
            return settings.IsVisibleInTrayAndTelegram(profile.Provider) && profile.IsVisibleInTrayAndTelegram() &&
                settings.IsQuotaVisibleInTrayAndTelegram(profile, n.WindowKind);
        return !Enum.TryParse<AccountProvider>(n.Provider, true, out var provider) || settings.IsVisibleInTrayAndTelegram(provider);
    }

    private sealed record Target(NotificationChannelSettings Settings, TelegramProfile? Profile = null, string? Token = null)
    {
        public string? RecipientKey => Profile?.Key ??
            (Token is null ? null : $"primary:{TelegramProfiles.BotKey(Token)}:{Settings.Destination}");
    }

    private async Task<IReadOnlyList<Target>> GetTargetsAsync(CancellationToken cancellationToken)
    {
        var targets = new List<Target>();
        foreach (var settings in await settingsRepository.GetAllAsync(cancellationToken))
        {
            if (settings.Channel != NotificationChannelKind.Telegram || telegramProfiles is null)
            {
                if (IsConfigured(settings)) targets.Add(new Target(settings));
                continue;
            }

            if (!settings.IsVerified) continue;
            var token = await secretStore.ReadAsync(settings.Channel, cancellationToken);
            if (string.IsNullOrWhiteSpace(token)) continue;
            var profiles = await telegramProfiles.GetAsync(TelegramProfiles.BotKey(token), settings, cancellationToken);
            targets.AddRange(profiles.Select(x => new Target(x.DeliverySettings, x, token)));
            if (!profiles.Any(x => x.IsPrimary) && !string.IsNullOrWhiteSpace(settings.Destination))
                targets.Add(new Target(settings, Token: token));
        }
        return targets;
    }

    public async Task DispatchAsync(IEnumerable<NotificationEvent> notifications, CancellationToken cancellationToken = default)
    {
        var batch = notifications.ToList();
        if (batch.Count == 0) return;
        await _dispatchLock.WaitAsync(cancellationToken);
        try
        {
            var appSettings = await profileRepository.GetSettingsAsync(cancellationToken);
            var english = appSettings.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
            var profiles = (await profileRepository.GetProfilesAsync(cancellationToken)).ToDictionary(p => p.Id);
            var allowed = batch.Where(n => IsAllowedByTray(n, appSettings, profiles)).ToList();
            if (allowed.Count == 0) return;

            var inQuietHours = QuietHoursHelper.IsInQuietHours(DateTimeOffset.Now, appSettings);

            foreach (var target in await GetTargetsAsync(cancellationToken))
            {
                var settings = target.Settings;
                if (!settings.Enabled) continue;
                // Resets of one account from the same refresh go out as one message.
                var selected = allowed.Where(x => settings.EnabledEvents.HasFlag(x.Type) &&
                    (target.Profile?.Follows(x.ProfileId) ?? true)).ToList();
                foreach (var notification in NotificationResetMerger.Merge(selected))
                {
                    var isCritical = QuietHoursHelper.IsCriticalEvent(notification.Type);
                    var isPersistent = QuietHoursHelper.IsPersistentCondition(notification.Type);
                    var deliverNow = !inQuietHours || appSettings.QuietHoursAllowCritical && isCritical;
                    if (!deliverNow && !isPersistent) continue;
                    var outgoing = target.RecipientKey is { } key
                        ? notification with { DedupeKey = $"tg:{key}:{notification.DedupeKey}", TelegramRecipient = key }
                        : notification;
                    await settingsRepository.EnqueueAsync(settings.Channel, outgoing, cancellationToken);
                    if (deliverNow)
                        await DeliverAsync(target, WithoutHiddenSource(outgoing, target, appSettings, profiles), english, cancellationToken);
                }
            }
        }
        finally { _dispatchLock.Release(); }
    }

    public async Task RetryPendingAsync(CancellationToken cancellationToken = default)
    {
        await _dispatchLock.WaitAsync(cancellationToken);
        try
        {
            var pendingItems = await settingsRepository.GetPendingAsync(cancellationToken);
            if (pendingItems.Count == 0) return;
            var appSettings = await profileRepository.GetSettingsAsync(cancellationToken);
            var english = appSettings.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
            var inQuietHours = QuietHoursHelper.IsInQuietHours(DateTimeOffset.Now, appSettings);
            var targets = (await GetTargetsAsync(cancellationToken)).ToDictionary(x => (x.Settings.Channel, x.RecipientKey));
            var profiles = (await profileRepository.GetProfilesAsync(cancellationToken)).ToDictionary(p => p.Id);

            foreach (var pending in pendingItems)
            {
                var evt = pending.Event;
                var isPersistent = QuietHoursHelper.IsPersistentCondition(evt.Type);
                if (!IsAllowedByTray(evt, appSettings, profiles) ||
                    evt.ProfileId is { } removed && Enum.TryParse<AccountProvider>(evt.Provider, true, out _) && !profiles.ContainsKey(removed) ||
                    !targets.TryGetValue((pending.Channel, evt.TelegramRecipient), out var target) ||
                    !target.Settings.Enabled || !target.Settings.EnabledEvents.HasFlag(evt.Type) ||
                    target.Profile?.Follows(evt.ProfileId) == false ||
                    !isPersistent && DateTimeOffset.UtcNow - evt.OccurredAt > TimeSpan.FromMinutes(15))
                {
                    await settingsRepository.CompleteOutboxAsync(pending.Channel, evt.DedupeKey, false, cancellationToken);
                    continue;
                }
                var isCritical = QuietHoursHelper.IsCriticalEvent(evt.Type);

                if (inQuietHours)
                {
                    if (!appSettings.QuietHoursAllowCritical || !isCritical)
                    {
                        // Still within quiet hours; keep pending in outbox
                        continue;
                    }
                }

                if (isPersistent && !await IsStillActiveAsync(evt, profiles, cancellationToken))
                {
                    await settingsRepository.CompleteOutboxAsync(pending.Channel, evt.DedupeKey, false, cancellationToken);
                    continue;
                }
                await DeliverAsync(target, WithoutHiddenSource(evt, target, appSettings, profiles), english, cancellationToken);
            }
        }
        finally { _dispatchLock.Release(); }
    }

    private static NotificationEvent WithoutHiddenSource(NotificationEvent evt, Target target, AppSettings settings,
        IReadOnlyDictionary<Guid, AccountProfile> profiles)
    {
        if (target.Settings.Channel != NotificationChannelKind.Telegram || evt.Type != NotificationEventType.AutoFailover)
            return evt;
        return evt.RelatedProfileId is { } id && profiles.TryGetValue(id, out var source) &&
            source.IsVisibleInTrayAndTelegram() && settings.IsVisibleInTrayAndTelegram(source.Provider) &&
            target.Profile?.Follows(id) != false ? evt : evt with { Detail = "" };
    }

    private async Task<bool> IsStillActiveAsync(NotificationEvent evt, IReadOnlyDictionary<Guid, AccountProfile> profiles,
        CancellationToken cancellationToken)
    {
        if (evt.ProfileId is not { } id) return true;
        if (evt.Type == NotificationEventType.ApiBudgetExhausted)
        {
            if (apiConnections is null) return true;
            var api = await apiConnections.GetAsync(id, cancellationToken);
            return api is not null && NotificationEventDetector.IsApiExhausted(api.MonthlyTokenLimit, api.MonthlyTokensUsed, api.BalanceUsd);
        }
        if (!profiles.TryGetValue(id, out var account)) return false;
        if (evt.Type == NotificationEventType.ReauthenticationRequired) return account.Status == AccountStatus.ReauthRequired;
        var usage = await profileRepository.GetLatestUsageAsync(id, cancellationToken);
        if (usage is null) return account.Status == AccountStatus.RateLimited;
        return usage.Windows.Any(w => w.Source == QuotaSource.Automatic && w.Kind == evt.WindowKind && w.PercentLeft <= 0);
    }

    public async Task SendPeriodicStatusIfNeededAsync(CancellationToken cancellationToken = default)
    {
        await _dispatchLock.WaitAsync(cancellationToken);
        try
        {
            var appSettings = await profileRepository.GetSettingsAsync(cancellationToken);
            if (QuietHoursHelper.IsInQuietHours(DateTimeOffset.Now, appSettings))
            {
                // Respect quiet hours: suppress periodic status reports
                return;
            }

            StatusReport? report = null;
            foreach (var target in await GetTargetsAsync(cancellationToken))
            {
                var settings = target.Settings;
                if (settings.StatusIntervalHours <= 0) continue;
                var now = DateTimeOffset.UtcNow;
                if (settings.LastStatusAt is not null && (now - settings.LastStatusAt.Value) < TimeSpan.FromHours(settings.StatusIntervalHours))
                    continue;

                var secret = target.Token ?? await secretStore.ReadAsync(settings.Channel, cancellationToken);
                if (string.IsNullOrWhiteSpace(secret)) continue;

                report ??= await NotificationStatusFormatter.BuildAsync(profileRepository, liveSessionDetector, cancellationToken);

                var sender = senders.FirstOrDefault(x => x.Channel == settings.Channel);
                if (sender is null) continue;

                NotificationDeliveryResult result;
                if (sender is TelegramNotificationSender telegramSender)
                    result = await telegramSender.SendStatusAsync(settings, secret, report.ForAccounts(target.Profile?.Accounts), cancellationToken);
                else if (sender is DiscordNotificationSender discordSender)
                    result = await discordSender.SendStatusAsync(settings, secret, report, cancellationToken);
                else
                    result = await sender.TestAsync(settings, secret, cancellationToken);

                if (target is { Profile: { } profile, Token: { } token })
                {
                    if (result.Success)
                        await telegramProfiles!.MarkStatusSentAsync(TelegramProfiles.BotKey(token), profile, now, cancellationToken);
                    if (!profile.IsPrimary) continue;
                }
                else if (result.Success)
                    await settingsRepository.SaveAsync(settings with { LastStatusAt = now }, cancellationToken);
                await settingsRepository.SaveDeliveryAsync(settings.Channel, "periodic-status:" + now.UtcTicks, result, cancellationToken);
            }
        }
        catch { }
        finally { _dispatchLock.Release(); }
    }

    public async Task<NotificationDeliveryResult> TestAsync(NotificationChannelKind channel, NotificationChannelSettings settings, string? newSecret, CancellationToken cancellationToken = default)
    {
        try
        {
            var secret = string.IsNullOrWhiteSpace(newSecret) ? await secretStore.ReadAsync(channel, cancellationToken) : newSecret.Trim();
            if (string.IsNullOrWhiteSpace(secret)) return new(false, "Secret is required.");
            if (channel == NotificationChannelKind.Discord && settings.DiscordMode == DiscordDeliveryMode.BotToken && string.IsNullOrWhiteSpace(settings.Destination))
                return new(false, "Destination is required.");
            var sender = senders.FirstOrDefault(x => x.Channel == channel);
            if (sender is null) return new(false, $"Sender for {channel} not found.");
            var result = await sender.TestAsync(settings, secret, cancellationToken);
            if (result.Success)
            {
                if (!string.IsNullOrWhiteSpace(newSecret)) await secretStore.SaveAsync(channel, secret, cancellationToken);
                await settingsRepository.SaveAsync(settings with { LastError = "", IsVerified = true }, cancellationToken);
            }
            await settingsRepository.SaveDeliveryAsync(channel, "connection-test:" + DateTimeOffset.UtcNow.UtcTicks, result, cancellationToken);
            return result with { Message = TelegramNotificationSender.SanitizeMessage(result.Message, secret) };
        }
        catch (Exception ex)
        {
            return new(false, TelegramNotificationSender.SanitizeMessage(ex.Message, newSecret));
        }
    }

    private async Task DeliverAsync(Target target, NotificationEvent notification, bool english, CancellationToken cancellationToken)
    {
        var settings = target.Settings;
        if (await settingsRepository.WasDeliveredAsync(settings.Channel, notification.DedupeKey, cancellationToken))
        {
            await settingsRepository.CompleteOutboxAsync(settings.Channel, notification.DedupeKey, false, cancellationToken);
            return;
        }
        var secret = target.Token ?? await secretStore.ReadAsync(settings.Channel, cancellationToken);
        if (string.IsNullOrWhiteSpace(secret)) return;
        var sender = senders.Single(x => x.Channel == settings.Channel);
        var result = await sender.SendAsync(settings, secret, notification, english, cancellationToken);
        await settingsRepository.SaveDeliveryAsync(settings.Channel, notification.DedupeKey, result, cancellationToken);
        var retryable = !result.Success && (result.StatusCode is null or 429 || result.StatusCode >= 500);
        await settingsRepository.CompleteOutboxAsync(settings.Channel, notification.DedupeKey, retryable, cancellationToken);
    }

    private static bool IsConfigured(NotificationChannelSettings settings) => settings.Enabled && settings.IsVerified &&
        !(settings.Channel == NotificationChannelKind.Telegram && string.IsNullOrWhiteSpace(settings.Destination)) &&
        !(settings.Channel == NotificationChannelKind.Discord && settings.DiscordMode == DiscordDeliveryMode.BotToken && string.IsNullOrWhiteSpace(settings.Destination));
}

public static class NotificationStatusFormatter
{
    public static Task<string> FormatAsync(IProfileRepository repository, CancellationToken cancellationToken) =>
        FormatAsync(repository, null, cancellationToken);

    public static async Task<string> FormatAsync(IProfileRepository repository, ILiveSessionDetector? liveSessionDetector, CancellationToken cancellationToken) =>
        StatusReportText.ToPlainText(await BuildAsync(repository, liveSessionDetector, cancellationToken));

    public static async Task<StatusReport> BuildAsync(IProfileRepository repository, ILiveSessionDetector? liveSessionDetector, CancellationToken cancellationToken)
    {
        var settings = await repository.GetSettingsAsync(cancellationToken);
        var english = settings.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        var profiles = await repository.GetProfilesAsync(cancellationToken);
        var sections = new List<StatusSection>();
        foreach (var provider in new[] { AccountProvider.Codex, AccountProvider.Claude, AccountProvider.Antigravity })
        {
            if (!settings.IsVisibleInTrayAndTelegram(provider)) continue;

            var accounts = new List<StatusAccount>();
            foreach (var profile in profiles.Where(x => x.Provider == provider && x.IsVisibleInTrayAndTelegram())
                         .OrderByDescending(x => x.IsActive)
                         .ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            {
                var usage = await repository.GetLatestUsageAsync(profile.Id, cancellationToken);
                var plan = FriendlyPlan(provider is AccountProvider.Claude or AccountProvider.Antigravity
                    ? Metadata(profile.Note, "plan")
                    : usage?.PlanType ?? "");
                var effectiveStatus = AccountStatusMapper.ResolveQuotaStatus(profile, usage);
                var state = effectiveStatus switch
                {
                    AccountStatus.MissingCredentials => english ? "🔑 token not added" : "🔑 токен не добавлен",
                    AccountStatus.ReauthRequired => english ? "🔐 sign-in required" : "🔐 требуется вход",
                    AccountStatus.RateLimited => english ? "⛔ rate limit reached" : "⛔ лимит исчерпан",
                    _ => ""
                };
                var quotas = new List<StatusQuota>();
                // An account that cannot be refreshed shows its state, never cached (often 0%) numbers.
                if (effectiveStatus is not (AccountStatus.MissingCredentials or AccountStatus.ReauthRequired))
                {
                    if (usage?.Windows.Count > 0)
                    {
                        foreach (var window in usage.Windows.OrderBy(GetFamilyOrder).ThenBy(x => x.WindowSeconds ?? double.MaxValue))
                        {
                            if (!settings.IsQuotaVisibleInTrayAndTelegram(profile, window.Kind)) continue;
                            quotas.Add(new StatusQuota(WindowLabel(window, english), window.PercentLeft, FormatRelative(window.ResetAt, english)));
                        }
                        if (quotas.Count == 0 && state.Length == 0)
                            state = english ? "quota display is off" : "показ лимитов отключён";
                        else if (state.Length == 0 && (!usage.Success || usage.Windows.Any(x => x.Source == QuotaSource.Cached) ||
                                 DateTimeOffset.UtcNow - usage.FetchedAt > TimeSpan.FromMinutes(Math.Max(2, settings.AutoRefreshIntervalMinutes * 2))))
                            state = (english ? "last saved quota · " : "сохранённые лимиты · ") +
                                usage.FetchedAt.ToLocalTime().ToString("dd.MM HH:mm");
                    }
                    else
                    {
                        state = english ? "usage unavailable" : "лимиты недоступны";
                    }
                }
                accounts.Add(new StatusAccount(Clean(profile.DisplayName), plan, profile.IsActive, state, quotas, profile.Id));
            }

            var liveWarning = "";
            if (liveSessionDetector is not null)
            {
                try
                {
                    var live = await liveSessionDetector.DetectAsync(provider, fetchUsage: false, cancellationToken);
                    if (live is not null && live.IsMismatch &&
                        (live.MatchedProfile is null || live.MatchedProfile.IsVisibleInTrayAndTelegram()))
                    {
                        var who = Clean(live.MatchedProfile?.DisplayName
                            ?? (!string.IsNullOrWhiteSpace(live.Email) ? IdentityMasker.MaskEmail(live.Email) : live.DisplayName));
                        liveWarning = live.MatchedProfile is not null
                            ? (english ? $"On this PC another saved account is signed in: {who}" : $"На ПК сейчас активен другой сохранённый аккаунт: {who}")
                            : (english ? $"On this PC you are signed in as {who} — this account is not saved" : $"На ПК выполнен вход как {who} — этот аккаунт не сохранён");
                    }
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
            }

            if (accounts.Count > 0 || liveWarning.Length > 0)
                sections.Add(new StatusSection(provider, ProviderDisplay.Name(provider), accounts, liveWarning));
        }
        return new StatusReport(english ? "Agent Switcher status" : "Статус Agent Switcher", sections, english);
    }

    private static int GetFamilyOrder(QuotaWindow window)
    {
        var kind = window.Kind.ToLowerInvariant();
        if (kind.StartsWith("gemini")) return 0;
        if (kind.StartsWith("claude")) return 1;
        if (kind.StartsWith("gpt") || kind.StartsWith("openai")) return 2;
        return 3;
    }

    internal static string FormatRelative(DateTimeOffset? resetAt, bool english)
    {
        if (resetAt is null) return "—";
        var normalized = resetAt.Value.RoundToNearestMinute();
        var remaining = normalized - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return "—";
        return NotificationMessageFormatter.FormatSpan(remaining, english);
    }

    private static string WindowLabel(QuotaWindow window, bool english)
    {
        var label = NotificationMessageFormatter.WindowLabel(window.Kind, english);
        if (!string.Equals(label, window.Kind.Trim(), StringComparison.Ordinal)) return label;
        // Unknown kind name: fall back to the window length.
        if (window.WindowSeconds is > 0)
        {
            if (window.WindowSeconds <= 86400)
                return $"{Math.Max(1, Math.Round(window.WindowSeconds.Value / 3600)):0}{(english ? "h" : "ч")}";
            return $"{Math.Max(1, Math.Round(window.WindowSeconds.Value / 86400)):0}{(english ? "d" : "д")}";
        }
        return english ? "Limit" : "Лимит";
    }

    private static string Metadata(string note, string key) => note.Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Select(x => x.Split('=', 2)).FirstOrDefault(x => x.Length == 2 && x[0].Equals(key, StringComparison.OrdinalIgnoreCase))?.ElementAtOrDefault(1) ?? "";
    private static string FriendlyPlan(string value) => value.Replace('_', ' ').Trim().ToLowerInvariant() switch
    {
        "pro" => "Pro", "plus" => "Plus", "max" => "Max", "team" => "Team", "business" => "Business",
        "enterprise" => "Enterprise", "free" => "Free",
        var plan => string.IsNullOrWhiteSpace(plan) ? "" : char.ToUpperInvariant(plan[0]) + plan[1..]
    };
    private static string Clean(string value) => NotificationMessageFormatter.Clean(value);
}
