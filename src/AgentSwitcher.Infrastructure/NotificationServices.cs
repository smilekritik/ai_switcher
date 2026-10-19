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
            _failures[refresh.Profile.Id] = refresh.Current?.Success == false ? 1 : 0;
            events = [];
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
        var now = refresh.Current?.FetchedAt ?? DateTimeOffset.UtcNow;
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
        // A provider-wide reset refills several windows at once; report it once per refresh.
        var resetWindows = new List<(QuotaResetKind Kind, QuotaWindow Previous, QuotaWindow Current)>();
        foreach (var current in refresh.Current.Windows.Where(x => x.Source == QuotaSource.Automatic && x.PercentLeft is not null))
        {
            var previous = refresh.Previous.Windows.FirstOrDefault(x => WindowKey(x) == WindowKey(current) && x.PercentLeft is not null);
            if (previous?.PercentLeft is not double before || current.PercentLeft is not double after) continue;
            var resetKind = QuotaResetClassifier.Classify(previous, current, now);
            if (resetKind != QuotaResetKind.None) resetWindows.Add((resetKind, previous, current));
            if (before > 30 && after is > 0 and <= 30)
                events.Add(Create(refresh.Profile, NotificationEventType.QuotaLow, now, current, before, after));
            if (before > 0 && after <= 0)
                events.Add(Create(refresh.Profile, NotificationEventType.QuotaExhausted, now, current, before, after));
            if (before <= 0 && after > 0)
                events.Add(Create(refresh.Profile, NotificationEventType.QuotaRecovered, now, current, before, after));
        }
        foreach (var group in resetWindows.GroupBy(x => x.Kind))
        {
            var first = group.First();
            var type = group.Key == QuotaResetKind.Unscheduled ? NotificationEventType.UnscheduledReset : NotificationEventType.ScheduledReset;
            // For a free reset, say whether it came from redeeming a saved reset.
            var creditUsed = group.Key == QuotaResetKind.Unscheduled &&
                refresh.PreviousResetCredits is int creditsBefore && refresh.Current.ResetCreditsAvailable is int creditsAfter && creditsAfter < creditsBefore;
            var detail = string.Join(",", group.Select(x => x.Current.Kind)) + (creditUsed ? ";credit-used" : "");
            var evt = Create(refresh.Profile, type, now, first.Current, first.Previous.PercentLeft, first.Current.PercentLeft, detail);
            // Keep the announced reset time that was skipped, so the message can say how early it came.
            events.Add(type == NotificationEventType.UnscheduledReset ? evt with { ResetAt = first.Previous.ResetAt } : evt);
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
    private static bool IsApiExhausted(long? limit, long? used, decimal? balance) =>
        (limit is not null && used is not null && used >= limit) || balance is <= 0;
}

public sealed class TelegramNotificationSender(HttpClient httpClient, IProfileRepository? profileRepository = null) : INotificationSender
{
    public NotificationChannelKind Channel => NotificationChannelKind.Telegram;

    public async Task<NotificationDeliveryResult> TestAsync(NotificationChannelSettings settings, string secret, CancellationToken cancellationToken = default)
    {
        var auth = await SendWithRetryAsync(() => httpClient.GetAsync($"https://api.telegram.org/bot{Uri.EscapeDataString(secret)}/getMe", cancellationToken), cancellationToken);
        if (!auth.Success) return auth;
        var text = profileRepository is null
            ? "Agent Switcher\nПодключение Telegram работает."
            : await NotificationStatusFormatter.FormatAsync(profileRepository, cancellationToken);
        return await SendTextAsync(settings.Destination, secret, text, cancellationToken);
    }

    public Task<NotificationDeliveryResult> SendAsync(NotificationChannelSettings settings, string secret, NotificationEvent notification, bool english, CancellationToken cancellationToken = default) =>
        SendTextAsync(settings.Destination, secret, NotificationMessageFormatter.Format(notification, english, 4096), cancellationToken);

    public Task<NotificationDeliveryResult> SendStatusAsync(NotificationChannelSettings settings, string secret, string text, CancellationToken cancellationToken = default) =>
        SendTextAsync(settings.Destination, secret, text, cancellationToken);

    private async Task<NotificationDeliveryResult> SendTextAsync(string chatId, string token, string text, CancellationToken cancellationToken)
    {
        try
        {
            var result = await SendWithRetryAsync(() => httpClient.PostAsJsonAsync($"https://api.telegram.org/bot{Uri.EscapeDataString(token)}/sendMessage", new
            {
                chat_id = chatId.Trim(),
                text = ToMarkdownV2(text),
                parse_mode = "MarkdownV2",
                disable_web_page_preview = true
            }, cancellationToken), cancellationToken);

            if (!result.Success && result.Message.Contains("can't parse entities", StringComparison.OrdinalIgnoreCase))
            {
                result = await SendWithRetryAsync(() => httpClient.PostAsJsonAsync($"https://api.telegram.org/bot{Uri.EscapeDataString(token)}/sendMessage", new
                {
                    chat_id = chatId.Trim(),
                    text = text,
                    disable_web_page_preview = true
                }, cancellationToken), cancellationToken);
            }

            return result;
        }
        catch (Exception ex)
        {
            return new(false, ex.Message);
        }
    }

    public static string ToMarkdownV2(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        try
        {
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var raw = lines[i];
                if (string.IsNullOrEmpty(raw)) continue;
                var quota = System.Text.RegularExpressions.Regex.Match(raw, @"^\s{2}(.+?) — (.+?) · (reset|сброс) (.+)$");
                if (quota.Success)
                {
                    lines[i] = $"  *{EscapeMarkdownV2(quota.Groups[1].Value)}* — `{EscapeCode(quota.Groups[2].Value)}` · " +
                        $"{EscapeMarkdownV2(quota.Groups[3].Value)} _{EscapeMarkdownV2(quota.Groups[4].Value)}_";
                    continue;
                }
                if (char.IsWhiteSpace(raw[0]))
                {
                    var trimmed = raw.Trim();
                    var arrowMatch = System.Text.RegularExpressions.Regex.Match(trimmed, @"^(.+?):\s*([0-9\.\—]+%?)\s*→\s*([0-9\.\—]+%?)$");
                    if (arrowMatch.Success)
                    {
                        lines[i] = $"  *{EscapeMarkdownV2(arrowMatch.Groups[1].Value)}*: `{EscapeCode(arrowMatch.Groups[2].Value)}` → `*{EscapeCode(arrowMatch.Groups[3].Value)}*`";
                        continue;
                    }
                    lines[i] = $"  _{EscapeMarkdownV2(trimmed)}_";
                    continue;
                }
                var separator = raw.LastIndexOf(" · ", StringComparison.Ordinal);
                lines[i] = separator > 0
                    ? $"*{EscapeMarkdownV2(raw[..separator])}* · _{EscapeMarkdownV2(raw[(separator + 3)..])}_"
                    : $"*{EscapeMarkdownV2(raw)}*";
            }
            return string.Join("\n", lines);
        }
        catch
        {
            return EscapeMarkdownV2(text);
        }
    }

    private static string EscapeMarkdownV2(string value) =>
        System.Text.RegularExpressions.Regex.Replace(value, @"([_\*\[\]\(\)~`>#+\-=|{}\.!\\])", @"\$1");

    private static string EscapeCode(string value) => value.Replace("\\", "\\\\").Replace("`", "\\`");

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
                        using var doc = System.Text.Json.JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("description", out var desc))
                            errorDetails = desc.GetString();
                        else if (doc.RootElement.TryGetProperty("message", out var msg))
                            errorDetails = msg.GetString();
                    }
                }
                catch { }

                if (status == 429 && attempt < 3)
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
            catch (Exception ex)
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
        var text = profileRepository is null
            ? "Agent Switcher\nПодключение Discord работает."
            : await NotificationStatusFormatter.FormatAsync(profileRepository, cancellationToken);
        return await SendTextAsync(settings, secret, text, cancellationToken);
    }

    public Task<NotificationDeliveryResult> SendStatusAsync(NotificationChannelSettings settings, string secret, string text, CancellationToken cancellationToken = default)
    {
        var validation = Validate(settings, secret);
        return validation is null ? SendTextAsync(settings, secret, text, cancellationToken) : Task.FromResult(validation);
    }

    public Task<NotificationDeliveryResult> SendAsync(NotificationChannelSettings settings, string secret, NotificationEvent notification, bool english, CancellationToken cancellationToken = default)
    {
        var validation = Validate(settings, secret);
        return validation is null ? SendTextAsync(settings, secret, NotificationMessageFormatter.Format(notification, english, 2000), cancellationToken) : Task.FromResult(validation);
    }

    private async Task<NotificationDeliveryResult> SendTextAsync(NotificationChannelSettings settings, string secret, string text, CancellationToken cancellationToken)
    {
        try
        {
            var result = await TelegramNotificationSender.SendWithRetryAsync(() =>
            {
                if (settings.DiscordMode == DiscordDeliveryMode.Webhook)
                {
                    var separator = secret.Contains('?') ? '&' : '?';
                    return httpClient.PostAsJsonAsync(secret + separator + "wait=true", Payload(text), cancellationToken);
                }
                var request = new HttpRequestMessage(HttpMethod.Post, $"https://discord.com/api/v10/channels/{Uri.EscapeDataString(settings.Destination.Trim())}/messages")
                {
                    Content = JsonContent.Create(Payload(text))
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bot", secret);
                return httpClient.SendAsync(request, cancellationToken);
            }, cancellationToken);

            return result with { Message = TelegramNotificationSender.SanitizeMessage(result.Message, secret) };
        }
        catch (Exception ex)
        {
            return new(false, TelegramNotificationSender.SanitizeMessage(ex.Message, secret));
        }
    }

    private static object Payload(string text) => new { content = text, allowed_mentions = new { parse = Array.Empty<string>() } };

    private static NotificationDeliveryResult? Validate(NotificationChannelSettings settings, string secret)
    {
        if (settings.DiscordMode == DiscordDeliveryMode.BotToken)
            return ulong.TryParse(settings.Destination, out _) ? null : new(false, "Discord Channel ID must be numeric.");
        if (!Uri.TryCreate(secret, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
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
    ILiveSessionDetector? liveSessionDetector = null) : INotificationDispatcher
{
    private readonly SemaphoreSlim _dispatchLock = new(1, 1);

    private static bool IsAllowedByTray(NotificationEvent n, AppSettings appSettings)
    {
        if (Enum.TryParse<AccountProvider>(n.Provider, true, out var provider) && !appSettings.IsTracked(provider)) return false;
        if (string.Equals(n.Provider, "Codex", StringComparison.OrdinalIgnoreCase) && !appSettings.TrayShowCodex) return false;
        if (string.Equals(n.Provider, "Claude", StringComparison.OrdinalIgnoreCase) && !appSettings.TrayShowClaude) return false;
        if (string.Equals(n.Provider, "Antigravity", StringComparison.OrdinalIgnoreCase))
        {
            if (!appSettings.TrayShowAntigravity) return false;
            var isGemini = n.WindowKind.Contains("gemini", StringComparison.OrdinalIgnoreCase);
            var isClaude = n.WindowKind.Contains("claude", StringComparison.OrdinalIgnoreCase) || n.WindowKind.Contains("gpt", StringComparison.OrdinalIgnoreCase);
            if (isGemini && !appSettings.TrayAntigravityShowGemini) return false;
            if (isClaude && !appSettings.TrayAntigravityShowClaude) return false;
        }
        return true;
    }

    public async Task DispatchAsync(IEnumerable<NotificationEvent> notifications, CancellationToken cancellationToken = default)
    {
        await _dispatchLock.WaitAsync(cancellationToken);
        try
        {
            var appSettings = await profileRepository.GetSettingsAsync(cancellationToken);
            var english = appSettings.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
            var allowed = notifications.Where(n => IsAllowedByTray(n, appSettings)).ToList();
            if (allowed.Count == 0) return;

            var inQuietHours = QuietHoursHelper.IsInQuietHours(DateTimeOffset.Now, appSettings);

            foreach (var settings in await settingsRepository.GetAllAsync(cancellationToken))
            {
                if (!IsConfigured(settings)) continue;
                foreach (var notification in allowed.Where(x => settings.EnabledEvents.HasFlag(x.Type)))
                {
                    var isCritical = QuietHoursHelper.IsCriticalEvent(notification.Type);
                    var isPersistent = QuietHoursHelper.IsPersistentCondition(notification.Type);

                    if (inQuietHours)
                    {
                        if (appSettings.QuietHoursAllowCritical && isCritical)
                        {
                            await settingsRepository.EnqueueAsync(settings.Channel, notification, cancellationToken);
                            await DeliverAsync(settings, notification, english, cancellationToken);
                        }
                        else if (isPersistent)
                        {
                            // Enqueue persistent critical state to outbox so it can be delivered when quiet hours end
                            await settingsRepository.EnqueueAsync(settings.Channel, notification, cancellationToken);
                        }
                        else
                        {
                            // Transient non-critical events are suppressed and discarded to prevent stale spam
                        }
                    }
                    else
                    {
                        await settingsRepository.EnqueueAsync(settings.Channel, notification, cancellationToken);
                        await DeliverAsync(settings, notification, english, cancellationToken);
                    }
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
            var appSettings = await profileRepository.GetSettingsAsync(cancellationToken);
            var english = appSettings.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
            var inQuietHours = QuietHoursHelper.IsInQuietHours(DateTimeOffset.Now, appSettings);
            var settings = (await settingsRepository.GetAllAsync(cancellationToken)).ToDictionary(x => x.Channel);
            var profiles = (await profileRepository.GetProfilesAsync(cancellationToken)).ToDictionary(p => p.Id);

            foreach (var pending in await settingsRepository.GetPendingAsync(cancellationToken))
            {
                var evt = pending.Event;
                if (!IsAllowedByTray(evt, appSettings))
                {
                    await settingsRepository.CompleteOutboxAsync(pending.Channel, evt.DedupeKey, false, cancellationToken);
                    continue;
                }
                if (!settings.TryGetValue(pending.Channel, out var channelSettings) || !IsConfigured(channelSettings) || !channelSettings.EnabledEvents.HasFlag(evt.Type))
                {
                    continue;
                }

                var isCritical = QuietHoursHelper.IsCriticalEvent(evt.Type);
                var isPersistent = QuietHoursHelper.IsPersistentCondition(evt.Type);

                if (inQuietHours)
                {
                    if (!appSettings.QuietHoursAllowCritical || !isCritical)
                    {
                        // Still within quiet hours; keep pending in outbox
                        continue;
                    }
                }

                // If condition is persistent, check whether the condition is still actively happening
                if (isPersistent && evt.ProfileId is { } pid)
                {
                    if (profiles.TryGetValue(pid, out var currentProfile))
                    {
                        var isStillActive = false;
                        if (evt.Type == NotificationEventType.ReauthenticationRequired && currentProfile.Status == AccountStatus.ReauthRequired)
                        {
                            isStillActive = true;
                        }
                        else if (evt.Type == NotificationEventType.QuotaExhausted)
                        {
                            if (currentProfile.Status == AccountStatus.RateLimited)
                            {
                                isStillActive = true;
                            }
                            else
                            {
                                var usage = await profileRepository.GetLatestUsageAsync(pid, cancellationToken);
                                var window = usage?.Windows.FirstOrDefault(w => w.Source == QuotaSource.Automatic && w.Kind == evt.WindowKind);
                                if (window?.PercentLeft is double p && p <= 0)
                                {
                                    isStillActive = true;
                                }
                            }
                        }
                        else if (evt.Type == NotificationEventType.ApiBudgetExhausted)
                        {
                            isStillActive = true;
                        }

                        if (!isStillActive)
                        {
                            // Condition resolved during quiet hours -> discard
                            await settingsRepository.CompleteOutboxAsync(pending.Channel, evt.DedupeKey, false, cancellationToken);
                            continue;
                        }
                    }
                }
                else if (!isPersistent)
                {
                    // Discard old transient event from pending outbox
                    await settingsRepository.CompleteOutboxAsync(pending.Channel, evt.DedupeKey, false, cancellationToken);
                    continue;
                }

                await DeliverAsync(channelSettings, evt, english, cancellationToken);
            }
        }
        finally { _dispatchLock.Release(); }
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

            var channels = await settingsRepository.GetAllAsync(cancellationToken);
            foreach (var settings in channels)
            {
                if (!IsConfigured(settings) || settings.StatusIntervalHours <= 0) continue;
                var now = DateTimeOffset.UtcNow;
                if (settings.LastStatusAt is not null && (now - settings.LastStatusAt.Value) < TimeSpan.FromHours(settings.StatusIntervalHours))
                    continue;

                var secret = await secretStore.ReadAsync(settings.Channel, cancellationToken);
                if (string.IsNullOrWhiteSpace(secret)) continue;

                var text = await NotificationStatusFormatter.FormatAsync(profileRepository, liveSessionDetector, cancellationToken);
                if (string.IsNullOrWhiteSpace(text)) continue;

                var sender = senders.FirstOrDefault(x => x.Channel == settings.Channel);
                if (sender is null) continue;

                NotificationDeliveryResult result;
                if (sender is TelegramNotificationSender telegramSender)
                    result = await telegramSender.SendStatusAsync(settings, secret, text, cancellationToken);
                else if (sender is DiscordNotificationSender discordSender)
                    result = await discordSender.SendStatusAsync(settings, secret, text, cancellationToken);
                else
                    result = await sender.TestAsync(settings, secret, cancellationToken);

                if (result.Success)
                {
                    await settingsRepository.SaveAsync(settings with
                    {
                        LastStatusAt = now,
                        LastSuccessfulDeliveryAt = now,
                        LastError = ""
                    }, cancellationToken);
                    await settingsRepository.SaveDeliveryAsync(settings.Channel, "periodic-status:" + now.UtcTicks, result, cancellationToken);
                }
                else
                {
                    await settingsRepository.SaveAsync(settings with { LastError = result.Message }, cancellationToken);
                    await settingsRepository.SaveDeliveryAsync(settings.Channel, "periodic-status:" + now.UtcTicks, result, cancellationToken);
                }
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
            if ((channel == NotificationChannelKind.Telegram || settings.DiscordMode == DiscordDeliveryMode.BotToken) && string.IsNullOrWhiteSpace(settings.Destination))
                return new(false, "Destination is required.");
            var sender = senders.FirstOrDefault(x => x.Channel == channel);
            if (sender is null) return new(false, $"Sender for {channel} not found.");
            var result = await sender.TestAsync(settings, secret, cancellationToken);
            if (result.Success && !string.IsNullOrWhiteSpace(newSecret)) await secretStore.SaveAsync(channel, secret, cancellationToken);
            await settingsRepository.SaveAsync(settings with { Enabled = result.Success && settings.Enabled, LastError = result.Success ? "" : result.Message, IsVerified = result.Success }, cancellationToken);
            await settingsRepository.SaveDeliveryAsync(channel, "connection-test:" + DateTimeOffset.UtcNow.UtcTicks, result, cancellationToken);
            return result with { Message = TelegramNotificationSender.SanitizeMessage(result.Message, secret) };
        }
        catch (Exception ex)
        {
            return new(false, TelegramNotificationSender.SanitizeMessage(ex.Message, newSecret));
        }
    }

    private async Task DeliverAsync(NotificationChannelSettings settings, NotificationEvent notification, bool english, CancellationToken cancellationToken)
    {
        if (await settingsRepository.WasDeliveredAsync(settings.Channel, notification.DedupeKey, cancellationToken))
        {
            await settingsRepository.CompleteOutboxAsync(settings.Channel, notification.DedupeKey, false, cancellationToken);
            return;
        }
        var secret = await secretStore.ReadAsync(settings.Channel, cancellationToken);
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

public static class NotificationMessageFormatter
{
    public static string Format(NotificationEvent value, bool english, int maxLength)
    {
        var title = value.Type switch
        {
            NotificationEventType.QuotaLow => english ? "⚠ Low quota" : "⚠ Заканчиваются токены",
            NotificationEventType.QuotaExhausted => english ? "⛔ Quota exhausted" : "⛔ Исчерпан лимит токенов",
            NotificationEventType.QuotaRecovered => english ? "✅ Quota restored" : "✅ Лимит токенов восстановлен",
            NotificationEventType.ReauthenticationRequired => english ? "🔐 Sign-in required" : "🔐 Требуется повторный вход",
            NotificationEventType.AuthenticationRecovered => english ? "✅ Sign-in restored" : "✅ Авторизация восстановлена",
            NotificationEventType.AccountSwitched => english ? "↔ Account switched" : "↔ Аккаунт переключён",
            NotificationEventType.AutoFailover => english ? "⚡ Auto-Failover executed" : "⚡ Выполнен Auto-Failover",
            NotificationEventType.RefreshFailures when value.Detail == "refresh-restored" => english ? "✅ Usage refresh restored" : "✅ Обновление лимитов восстановлено",
            NotificationEventType.RefreshFailures => english ? "⚠ Usage refresh failed" : "⚠ Не удалось обновить лимиты",
            NotificationEventType.ApiBudgetExhausted => english ? "⛔ API budget exhausted" : "⛔ API-бюджет исчерпан",
            NotificationEventType.ApiBudgetRecovered => english ? "✅ API budget restored" : "✅ API-бюджет восстановлен",
            NotificationEventType.ScheduledReset => english ? "🔄 Scheduled reset" : "🔄 Плановый ресет лимитов",
            NotificationEventType.UnscheduledReset when value.Detail.Contains("credit-used", StringComparison.Ordinal) =>
                english ? "🎁 Saved reset redeemed" : "🎁 Использован сохранённый ресет",
            NotificationEventType.UnscheduledReset => english ? "🎁 Unscheduled (free) reset" : "🎁 Внеплановый (бесплатный) ресет",
            NotificationEventType.ResetCreditAvailable => english ? "🎟 Free reset available to redeem" : "🎟 Доступен бесплатный ресет",
            _ => english ? "Agent Switcher notification" : "Уведомление Agent Switcher"
        };

        var windowLabel = ShortWindow(value.WindowKind, english);
        var lines = new List<string>
        {
            title,
            $"{ProviderDisplay.Name(value.Provider)} · {Clean(value.ProfileName)}"
        };

        if (!string.IsNullOrWhiteSpace(windowLabel))
        {
            if (value.PreviousPercent is not null || value.CurrentPercent is not null)
            {
                var prev = value.PreviousPercent?.ToString("0.#") ?? "—";
                var curr = value.CurrentPercent?.ToString("0.#") ?? "—";
                lines.Add($"  {windowLabel}: {prev}% → {curr}%");
            }
            else
            {
                lines.Add($"  {windowLabel}");
            }
        }
        else if (value.PreviousPercent is not null || value.CurrentPercent is not null)
        {
            var prev = value.PreviousPercent?.ToString("0.#") ?? "—";
            var curr = value.CurrentPercent?.ToString("0.#") ?? "—";
            lines.Add($"  {prev}% → {curr}%");
        }

        if (value.Type == NotificationEventType.ResetCreditAvailable)
        {
            lines.Add("  " + (english
                ? $"Saved resets ready: {value.Detail}. Redeem in Agent Switcher (account card) or with /usage in Codex."
                : $"Сохранённых ресетов: {value.Detail}. Активировать можно в Agent Switcher (кнопка в карточке аккаунта) или командой /usage в Codex."));
        }
        else if (value.Type == NotificationEventType.UnscheduledReset && value.ResetAt is not null)
        {
            var early = value.ResetAt.Value - value.OccurredAt;
            lines.Add("  " + (english
                ? $"came {FormatSpan(early, english)} before the regular reset"
                : $"на {FormatSpan(early, english)} раньше планового сброса"));
        }
        else if (value.ResetAt is not null)
        {
            var relative = NotificationStatusFormatter.FormatRelative(value.ResetAt.Value, english);
            lines.Add("  " + (english ? "reset " : "сброс ") + relative);
        }

        lines.Add("  " + (english ? "at " : "в ") + value.OccurredAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm"));
        var text = string.Join(Environment.NewLine, lines);
        return text[..Math.Min(text.Length, maxLength)];
    }

    private static string Clean(string value) => value.Replace("@everyone", "everyone", StringComparison.OrdinalIgnoreCase)
        .Replace("@here", "here", StringComparison.OrdinalIgnoreCase).Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string FormatSpan(TimeSpan span, bool english)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        if (span.TotalDays >= 1) return english ? $"{(int)span.TotalDays}d {span.Hours}h" : $"{(int)span.TotalDays}д {span.Hours}ч";
        if (span.TotalHours >= 1) return english ? $"{(int)span.TotalHours}h {span.Minutes}m" : $"{(int)span.TotalHours}ч {span.Minutes}м";
        return english ? $"{Math.Max(1, span.Minutes)}m" : $"{Math.Max(1, span.Minutes)}м";
    }

    private static string ShortWindow(string kind, bool english) => kind.ToLowerInvariant() switch
    {
        "gemini_5h" or "gemini_5_hour" or "gemini (5 ч)" or "gemini (5h)" or "gemini 5h" or "gemini: 5h" => english ? "Gemini 5h" : "Gemini 5ч",
        "gemini_weekly" or "gemini_7d" or "gemini (неделя)" or "gemini (weekly)" or "gemini 7d" or "gemini week" or "gemini: weekly" => english ? "Gemini 7d" : "Gemini 7д",
        "claude_gpt_5h" or "claude_5h" or "five_hour" or "5h" or "claude/gpt (5 ч)" or "claude/gpt (5h)" or "claude 5h" or "claude/gpt 5h" or "claude/gpt: 5h" => english ? "Claude 5h" : "Claude 5ч",
        "claude_gpt_weekly" or "claude_weekly" or "seven_day" or "7d" or "claude/gpt (неделя)" or "claude/gpt (weekly)" or "claude 7d" or "claude/gpt 7d" or "claude/gpt week" or "claude/gpt: weekly" => english ? "Claude 7d" : "Claude 7д",
        "monthly" or "30d" => english ? "30d" : "30д",
        _ when kind.StartsWith("gemini", StringComparison.OrdinalIgnoreCase) => english ? "Gemini" : "Gemini",
        _ when kind.StartsWith("claude", StringComparison.OrdinalIgnoreCase) => english ? "Claude" : "Claude",
        _ => Clean(kind)
    };
}

public static class NotificationStatusFormatter
{
    public static Task<string> FormatAsync(IProfileRepository repository, CancellationToken cancellationToken) =>
        FormatAsync(repository, null, cancellationToken);

    public static async Task<string> FormatAsync(IProfileRepository repository, ILiveSessionDetector? liveSessionDetector, CancellationToken cancellationToken)
    {
        var settings = await repository.GetSettingsAsync(cancellationToken);
        var english = settings.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        var profiles = await repository.GetProfilesAsync(cancellationToken);
        var rows = new List<(AccountProfile Profile, UsageSnapshot? Usage)>();
        foreach (var profile in profiles)
            rows.Add((profile, await repository.GetLatestUsageAsync(profile.Id, cancellationToken)));

        var lines = new List<string> { "Agent Switcher" };
        foreach (var provider in new[] { AccountProvider.Codex, AccountProvider.Claude, AccountProvider.Antigravity })
        {
            if (!settings.IsTracked(provider)) continue;
            if (provider == AccountProvider.Codex && !settings.TrayShowCodex) continue;
            if (provider == AccountProvider.Claude && !settings.TrayShowClaude) continue;
            if (provider == AccountProvider.Antigravity && !settings.TrayShowAntigravity) continue;

            var providerRows = rows.Where(x => x.Profile.Provider == provider)
                .OrderByDescending(x => x.Profile.IsActive)
                .ThenBy(x => x.Profile.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();

            var providerLines = new List<string>();
            foreach (var row in providerRows)
            {
                var plan = FriendlyPlan(row.Profile.Provider is AccountProvider.Claude or AccountProvider.Antigravity
                    ? Metadata(row.Profile.Note, "plan")
                    : row.Usage?.PlanType ?? "");
                var profileLines = new List<string>
                {
                    $"{(row.Profile.IsActive ? "✓ " : "")}{Clean(row.Profile.DisplayName)}{(plan.Length == 0 ? "" : " · " + plan)}"
                };

                if (row.Profile.Status == AccountStatus.MissingCredentials)
                {
                    profileLines.Add("  " + (english ? "token not added" : "токен не добавлен"));
                }
                else if (row.Profile.Status == AccountStatus.ReauthRequired)
                {
                    profileLines.Add("  " + (english ? "sign-in required" : "требуется вход"));
                }
                else if (row.Profile.Status == AccountStatus.RateLimited)
                {
                    profileLines.Add("  " + (english ? "rate limit reached" : "лимит исчерпан"));
                }
                else if (row.Profile.Status == AccountStatus.Paused)
                {
                    profileLines.Add("  " + (english ? "paused" : "приостановлен"));
                }
                else if (row.Usage?.Windows.Count > 0)
                {
                    var sortedWindows = row.Usage.Windows
                        .OrderBy(GetFamilyOrder)
                        .ThenBy(x => x.WindowSeconds ?? double.MaxValue);

                    int visibleCount = 0;
                    foreach (var window in sortedWindows)
                    {
                        if (row.Profile.Provider == AccountProvider.Antigravity)
                        {
                            var isGemini = window.Kind.Contains("gemini", StringComparison.OrdinalIgnoreCase);
                            var isClaude = window.Kind.Contains("claude", StringComparison.OrdinalIgnoreCase) || window.Kind.Contains("gpt", StringComparison.OrdinalIgnoreCase);
                            if (isGemini && !settings.TrayAntigravityShowGemini) continue;
                            if (isClaude && !settings.TrayAntigravityShowClaude) continue;
                        }

                        visibleCount++;
                        var percent = window.PercentLeft is null ? "—" : $"{window.PercentLeft:0}%";
                        profileLines.Add($"  {percent} — {WindowLabel(window, english)} · {(english ? "reset" : "сброс")} {FormatRelative(window.ResetAt, english)}");
                    }

                    if (visibleCount == 0 && row.Profile.Provider == AccountProvider.Antigravity)
                    {
                        continue;
                    }
                }
                else
                {
                    profileLines.Add("  " + (english ? "usage unavailable" : "лимиты недоступны"));
                }

                providerLines.AddRange(profileLines);
            }

            if (liveSessionDetector is not null)
            {
                try
                {
                    var live = await liveSessionDetector.DetectAsync(provider, fetchUsage: true, cancellationToken);
                    if (live is not null && live.IsMismatch)
                    {
                        var liveEmailOrName = !string.IsNullOrWhiteSpace(live.Email) ? live.Email : live.DisplayName;
                        var planStr = !string.IsNullOrWhiteSpace(live.PlanType) ? $" · {FriendlyPlan(live.PlanType)}" : "";
                        providerLines.Add($"  ⚠ {(english ? "Active on PC" : "На ПК авторизован")}: {Clean(liveEmailOrName)}{planStr} [{(english ? "different account" : "другой аккаунт")}]");
                        if (live.Usage?.Windows.Count > 0)
                        {
                            foreach (var window in live.Usage.Windows.OrderBy(GetFamilyOrder).ThenBy(x => x.WindowSeconds ?? double.MaxValue))
                            {
                                var percent = window.PercentLeft is null ? "—" : $"{window.PercentLeft:0}%";
                                providerLines.Add($"    {percent} — {WindowLabel(window, english)} · {(english ? "reset" : "сброс")} {FormatRelative(window.ResetAt, english)}");
                            }
                        }
                    }
                }
                catch { }
            }

            if (providerLines.Count > 0)
            {
                lines.Add("");
                lines.Add(provider.ToString());
                lines.AddRange(providerLines);
            }
        }
        return string.Join("\n", lines);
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
        if (remaining <= TimeSpan.Zero) return english ? "now" : "сейчас";
        if (remaining.TotalDays >= 1)
            return english ? $"{(int)remaining.TotalDays}d {remaining.Hours}h" : $"{(int)remaining.TotalDays}д {remaining.Hours}ч";
        if (remaining.TotalHours >= 1)
            return english ? $"{(int)remaining.TotalHours}h {remaining.Minutes}m" : $"{(int)remaining.TotalHours}ч {remaining.Minutes}м";
        return english ? $"{Math.Max(1, remaining.Minutes)}m" : $"{Math.Max(1, remaining.Minutes)}м";
    }

    private static string WindowLabel(QuotaWindow window, bool english)
    {
        if (window.Kind.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
        {
            if (window.WindowSeconds is <= 86400 and > 0 || window.Kind.Contains("5h", StringComparison.OrdinalIgnoreCase) || window.Kind.Contains("five", StringComparison.OrdinalIgnoreCase))
                return english ? "Gemini 5h" : "Gemini 5ч";
            return english ? "Gemini 7d" : "Gemini 7д";
        }
        if (window.Kind.StartsWith("claude", StringComparison.OrdinalIgnoreCase) || window.Kind.StartsWith("claude_gpt", StringComparison.OrdinalIgnoreCase))
        {
            if (window.WindowSeconds is <= 86400 and > 0 || window.Kind.Contains("5h", StringComparison.OrdinalIgnoreCase) || window.Kind.Contains("five", StringComparison.OrdinalIgnoreCase))
                return english ? "Claude 5h" : "Claude 5ч";
            return english ? "Claude 7d" : "Claude 7д";
        }
        if (window.WindowSeconds is > 0)
        {
            if (window.WindowSeconds <= 86400)
                return $"{Math.Max(1, Math.Round(window.WindowSeconds.Value / 3600)):0}{(english ? "h" : "ч")}";
            return $"{Math.Max(1, Math.Round(window.WindowSeconds.Value / 86400)):0}{(english ? "d" : "д")}";
        }
        return window.Kind.ToLowerInvariant() switch
        {
            "five_hour" or "5h" => english ? "5h" : "5ч",
            "seven_day" or "weekly" or "7d" => english ? "7d" : "7д",
            "monthly" or "30d" => english ? "30d" : "30д",
            _ => english ? "limit" : "лимит"
        };
    }

    private static string Metadata(string note, string key) => note.Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Select(x => x.Split('=', 2)).FirstOrDefault(x => x.Length == 2 && x[0].Equals(key, StringComparison.OrdinalIgnoreCase))?.ElementAtOrDefault(1) ?? "";
    private static string FriendlyPlan(string value) => value.Replace('_', ' ').Trim().ToLowerInvariant() switch
    {
        "pro" => "Pro", "plus" => "Plus", "max" => "Max", "team" => "Team", "business" => "Business",
        "enterprise" => "Enterprise", "free" => "Free",
        var plan => string.IsNullOrWhiteSpace(plan) ? "" : char.ToUpperInvariant(plan[0]) + plan[1..]
    };
    private static string Clean(string value) => value.Replace("@everyone", "everyone", StringComparison.OrdinalIgnoreCase)
        .Replace("@here", "here", StringComparison.OrdinalIgnoreCase).Replace('\r', ' ').Replace('\n', ' ').Trim();
}
