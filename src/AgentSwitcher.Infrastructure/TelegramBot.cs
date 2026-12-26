using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public enum TelegramCommandState
{
    Waiting,
    Listening,
    Webhook,
    Conflict,
    Error
}

public sealed class TelegramBot(
    HttpClient httpClient,
    TelegramNotificationSender sender,
    INotificationSettingsRepository settingsRepository,
    INotificationSecretStore secrets,
    IProfileRepository accounts,
    TelegramProfiles profiles)
{
    private const NotificationChannelKind Channel = NotificationChannelKind.Telegram;
    private static readonly int[] StatusIntervals = [0, 1, 2, 4, 6, 12, 24];
    private const int PageSize = 6;

    private static readonly (NotificationEventType Type, string Ru, string En)[] Events =
    [
        (NotificationEventType.QuotaLow, "Мало лимита", "Low quota"),
        (NotificationEventType.QuotaExhausted, "Лимит исчерпан", "Quota exhausted"),
        (NotificationEventType.QuotaRecovered, "Лимит восстановился", "Quota recovered"),
        (NotificationEventType.ReauthenticationRequired, "Требуется вход", "Sign-in required"),
        (NotificationEventType.AuthenticationRecovered, "Вход восстановлен", "Sign-in restored"),
        (NotificationEventType.ApiBudgetExhausted, "Бюджет API исчерпан", "API budget exhausted"),
        (NotificationEventType.ApiBudgetRecovered, "Бюджет API восстановился", "API budget recovered"),
        (NotificationEventType.AccountSwitched, "Смена аккаунта", "Account switch"),
        (NotificationEventType.RefreshFailures, "Ошибки опроса", "Refresh failures"),
        (NotificationEventType.AutoFailover, "Автопереключение", "Auto-Failover"),
        (NotificationEventType.ScheduledReset, "Плановый ресет 5ч", "Scheduled 5h reset"),
        (NotificationEventType.UnscheduledReset, "Внеплановый ресет 5ч", "Unscheduled 5h reset"),
        (NotificationEventType.ResetCreditAvailable, "Выдан сохранённый ресет", "Saved reset granted"),
        (NotificationEventType.ScheduledResetWeekly, "Плановый недельный ресет", "Scheduled weekly reset"),
        (NotificationEventType.UnscheduledResetWeekly, "Внеплановый недельный ресет", "Unscheduled weekly reset")
    ];

    public event Action? PrimaryPreferencesChanged;
    public event Action? GuestsChanged;
    public event Action? CommandStateChanged;
    public TelegramCommandState CommandState { get; private set; }

    private void SetCommandState(TelegramCommandState state)
    {
        if (CommandState == state) return;
        CommandState = state;
        CommandStateChanged?.Invoke();
    }

    public async Task CheckWebhookAsync(CancellationToken cancellationToken = default)
    {
        var (_, token) = await ReadConnectionAsync(cancellationToken);
        if (token is null)
        {
            SetCommandState(TelegramCommandState.Waiting);
            return;
        }
        var hasWebhook = await HasWebhookAsync(token, cancellationToken);
        if (hasWebhook == true) SetCommandState(TelegramCommandState.Webhook);
        else if (hasWebhook == false && CommandState == TelegramCommandState.Webhook) SetCommandState(TelegramCommandState.Waiting);
    }

    public async Task<bool> SwitchToLocalCommandsAsync(CancellationToken cancellationToken = default)
    {
        var (_, token) = await ReadConnectionAsync(cancellationToken);
        if (token is null) return false;
        var webhook = await HasWebhookAsync(token, cancellationToken);
        if (webhook is null) return false;
        if (webhook.Value)
        {
            using var response = await httpClient.PostAsJsonAsync(TelegramNotificationSender.TelegramUrl(token, "deleteWebhook"),
                new { drop_pending_updates = false }, cancellationToken);
            if (!response.IsSuccessStatusCode) return false;
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!body.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.True)
                return false;
        }
        SetCommandState(TelegramCommandState.Waiting);
        return true;
    }

    private async Task<bool?> HasWebhookAsync(string token, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(TelegramNotificationSender.TelegramUrl(token, "getWebhookInfo"), cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!body.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String) return null;
        return !string.IsNullOrWhiteSpace(url.GetString());
    }

    public async Task<string> CreateInviteAsync(CancellationToken cancellationToken = default)
    {
        var (_, token) = await ReadConnectionAsync(cancellationToken);
        return token is null ? "" : await profiles.CreateInviteAsync(TelegramProfiles.BotKey(token), cancellationToken);
    }

    public async Task<IReadOnlyList<TelegramProfile>> GetGuestsAsync(CancellationToken cancellationToken = default)
    {
        var (settings, token) = await ReadConnectionAsync(cancellationToken);
        return token is null ? [] : (await profiles.GetAsync(TelegramProfiles.BotKey(token), settings, cancellationToken))
            .Where(x => !x.IsPrimary).ToArray();
    }

    public async Task RevokeAsync(TelegramProfile profile, CancellationToken cancellationToken = default)
    {
        var (_, token) = await ReadConnectionAsync(cancellationToken);
        if (token is not null) await profiles.RevokeAsync(TelegramProfiles.BotKey(token), profile.Key, cancellationToken);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        string? activeToken = null;
        long offset = 0;
        bool registered = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var (_, token) = await ReadConnectionAsync(cancellationToken);
                if (token != activeToken)
                {
                    activeToken = token;
                    offset = 0;
                    registered = false;
                }
                if (token is null)
                {
                    SetCommandState(TelegramCommandState.Waiting);
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                    continue;
                }

                using var response = await httpClient.PostAsJsonAsync(TelegramNotificationSender.TelegramUrl(token, "getUpdates"),
                    new { offset, timeout = 8, allowed_updates = new[] { "message", "callback_query" } }, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    var state = (int)response.StatusCode == 409
                        ? await HasWebhookAsync(token, cancellationToken) == true
                            ? TelegramCommandState.Webhook
                            : TelegramCommandState.Conflict
                        : TelegramCommandState.Error;
                    SetCommandState(state);
                    var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);
                    await Task.Delay(delay > TimeSpan.FromSeconds(1) ? delay : TimeSpan.FromSeconds(1), cancellationToken);
                    continue;
                }

                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                if (!document.RootElement.TryGetProperty("result", out var updates) || updates.ValueKind != JsonValueKind.Array)
                    throw new JsonException();
                SetCommandState(TelegramCommandState.Listening);
                if (!registered)
                {
                    await RegisterCommandsAsync(token, cancellationToken);
                    registered = true;
                }
                foreach (var update in updates.EnumerateArray())
                {
                    if (!update.TryGetProperty("update_id", out var updateId) || !updateId.TryGetInt64(out var id)) continue;
                    await HandleUpdateAsync(update, token, cancellationToken);
                    offset = Math.Max(offset, id + 1);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception)
            {
                SetCommandState(TelegramCommandState.Error);
                try { await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            }
        }
    }

    internal async Task HandleUpdateAsync(JsonElement update, string token, CancellationToken cancellationToken)
    {
        var isCallback = update.TryGetProperty("callback_query", out var callback);
        var source = isCallback ? callback : update;
        if (!source.TryGetProperty("message", out var message) || !message.TryGetProperty("chat", out var chat) ||
            GetString(chat, "type") != "private" || !chat.TryGetProperty("id", out var chatValue) ||
            !chatValue.TryGetInt64(out var chatId) || chatId <= 0 ||
            !(isCallback ? callback : message).TryGetProperty("from", out var user) ||
            !user.TryGetProperty("id", out var userId) || !userId.TryGetInt64(out var from) || from != chatId) return;

        var (settings, currentToken) = await ReadConnectionAsync(cancellationToken);
        if (currentToken != token) return;
        var bot = TelegramProfiles.BotKey(token);
        var appSettings = await accounts.GetSettingsAsync(cancellationToken);
        var english = appSettings.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        string T(string ru, string en) => english ? en : ru;
        var profile = (await profiles.GetAsync(bot, settings, cancellationToken)).FirstOrDefault(x => x.ChatId == chatId);
        var chatText = chatId.ToString(CultureInfo.InvariantCulture);

        if (isCallback)
        {
            await PostAsync(token, "answerCallbackQuery", new
            {
                callback_query_id = GetString(callback, "id"),
                text = profile is null ? T("Доступ отключён", "Access revoked") : null
            }, cancellationToken);
            if (profile is null) return;
            if (!message.TryGetProperty("message_id", out var messageId) || !messageId.TryGetInt64(out var id)) return;
            await HandleButtonAsync(bot, token, profile, appSettings, english, id, GetString(callback, "data"), cancellationToken);
            return;
        }

        var text = GetString(message, "text").Trim();
        if (text.Length == 0) return;
        var parts = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var command = parts[0].Split('@', 2)[0].ToLowerInvariant();
        if (profile is null && parts.Length == 2 && command is "/join" or "/start")
        {
            var username = GetString(user, "username");
            var name = username.Length > 0 ? "@" + username : GetString(user, "first_name");
            if (await profiles.AcceptInviteAsync(bot, parts[1], chatId, NotificationMessageFormatter.Clean(name), cancellationToken))
            {
                GuestsChanged?.Invoke();
                profile = (await profiles.GetAsync(bot, settings, cancellationToken)).FirstOrDefault(x => x.ChatId == chatId);
            }
        }

        var asksForLimits = command is "/limits" or "/lim" or "/status" || IsLimitQuestion(text);
        if (profile is null)
        {
            if (command is "/start" or "/join" or "/help" or "/settings" || asksForLimits)
                await sender.SendHtmlAsync(chatText, token, T("Для доступа запросите код на ПК и отправьте /join КОД.",
                    "Get an invite code from the PC owner and send /join CODE."), cancellationToken);
            return;
        }

        if (asksForLimits)
        {
            await SendLimitsAsync(token, profile, cancellationToken);
            return;
        }
        if (command is "/start" or "/join" or "/help" or "/settings")
            await sender.SendHtmlAsync(chatText, token, MenuTitle(english), cancellationToken, Keyboard(Home(profile, english)));
    }

    private async Task HandleButtonAsync(string bot, string token, TelegramProfile profile, AppSettings appSettings,
        bool english, long messageId, string action, CancellationToken cancellationToken)
    {
        string T(string ru, string en) => english ? en : ru;
        if (action == "limits")
        {
            await SendLimitsAsync(token, profile, cancellationToken);
            return;
        }

        var parts = action.Split(':');
        var page = parts.Length == 2 && int.TryParse(parts[1], out var number) ? Math.Max(0, number) : 0;
        var title = MenuTitle(english);
        List<TelegramButton[]> rows;
        switch (parts[0])
        {
            case "alerts" when parts.Length == 2 && parts[1] is "0" or "1":
                profile = profile with { AlertsEnabled = parts[1] == "1" };
                await SavePreferencesAsync(bot, profile, cancellationToken, alerts: profile.AlertsEnabled);
                rows = Home(profile, english);
                break;
            case "hours":
                if (parts.Length == 2 && int.TryParse(parts[1], out var hours) && StatusIntervals.Contains(hours))
                {
                    profile = profile with { StatusHours = hours };
                    await SavePreferencesAsync(bot, profile, cancellationToken, hours: hours);
                }
                title = T("Расписание статуса для этого чата", "Status schedule for this chat");
                rows = StatusIntervals.Select(h => new TelegramButton(Check(profile.StatusHours == h) +
                    (h == 0 ? T("Выключено", "Off") : T($"Каждые {h} ч", $"Every {h}h")), $"hours:{h}")).Chunk(2).ToList();
                rows.Add([new(T("Назад", "Back"), "home")]);
                break;
            case "events":
                if (parts.Length == 4 && int.TryParse(parts[2], out var eventIndex) && eventIndex >= 0 && eventIndex < Events.Length &&
                    parts[3] is "0" or "1")
                {
                    var type = Events[eventIndex].Type;
                    profile = profile with { Events = parts[3] == "1" ? profile.Events | type : profile.Events & ~type };
                    await SavePreferencesAsync(bot, profile, cancellationToken, eventType: type, enableEvent: parts[3] == "1");
                    int.TryParse(parts[1], out page);
                }
                title = T("Какие события присылать", "Which events to send");
                page = Math.Clamp(page, 0, (Events.Length - 1) / PageSize);
                rows = Events.Select((item, i) => (item, i)).Skip(page * PageSize).Take(PageSize).Select(x =>
                {
                    var enabled = profile.Events.HasFlag(x.item.Type);
                    return new[] { new TelegramButton(Check(enabled) + T(x.item.Ru, x.item.En),
                        $"events:{page}:{x.i}:{(enabled ? 0 : 1)}") };
                }).ToList();
                AddNavigation(rows, "events", page, Events.Length, english);
                break;
            case "accounts":
                var visible = (await accounts.GetProfilesAsync(cancellationToken))
                    .Where(x => x.IsVisibleInTrayAndTelegram() && appSettings.IsVisibleInTrayAndTelegram(x.Provider))
                    .OrderBy(x => x.Provider).ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
                var selected = profile.Accounts;
                if (parts is ["accounts", "all"]) selected = null;
                else if (parts is ["accounts", "select"]) selected ??= [];
                else if (parts.Length == 4 && Guid.TryParseExact(parts[2], "N", out var id) && visible.Any(x => x.Id == id) &&
                         selected is not null && parts[3] is "0" or "1")
                {
                    selected = parts[3] == "1" ? selected.Append(id).Distinct().ToArray() : selected.Where(x => x != id).ToArray();
                    int.TryParse(parts[1], out page);
                }
                if (selected != profile.Accounts)
                    await profiles.SetAccountsAsync(bot, profile, selected, cancellationToken);
                title = T("Аккаунты для статуса и уведомлений. Режим «Все» включает новые аккаунты и события API.",
                    "Accounts for status and alerts. All includes new accounts and API events.");
                rows = [[new(Check(selected is null) + T("Все аккаунты", "All accounts"), "accounts:all"),
                    new(Check(selected is not null) + T("Только выбранные", "Selected only"), "accounts:select")]];
                if (selected is not null)
                {
                    page = Math.Clamp(page, 0, Math.Max(0, (visible.Count - 1) / PageSize));
                    rows.AddRange(visible.Skip(page * PageSize).Take(PageSize).Select(x =>
                    {
                        var enabled = selected.Contains(x.Id);
                        var name = NotificationMessageFormatter.Clean(x.DisplayName);
                        if (name.Length > 42) name = name[..42] + "…";
                        return new[] { new TelegramButton(Check(enabled) + ProviderDisplay.Name(x.Provider) + " · " + name,
                            $"accounts:{page}:{x.Id:N}:{(enabled ? 0 : 1)}") };
                    }));
                }
                AddNavigation(rows, "accounts", page, selected is null ? 0 : visible.Count, english);
                break;
            case "home":
                rows = Home(profile, english);
                break;
            default:
                return;
        }
        await PostAsync(token, "editMessageText", new { chat_id = profile.ChatId, message_id = messageId, text = title, reply_markup = Keyboard(rows) }, cancellationToken);
    }

    private async Task SavePreferencesAsync(string bot, TelegramProfile profile, CancellationToken cancellationToken,
        bool? alerts = null, int? hours = null, NotificationEventType eventType = NotificationEventType.None, bool enableEvent = false)
    {
        await profiles.SetPreferencesAsync(bot, profile, cancellationToken, alerts, hours, eventType, enableEvent);
        if (profile.IsPrimary) PrimaryPreferencesChanged?.Invoke();
    }

    private async Task SendLimitsAsync(string token, TelegramProfile profile, CancellationToken cancellationToken)
    {
        var report = await NotificationStatusFormatter.BuildAsync(accounts, null, cancellationToken);
        await sender.SendStatusAsync(profile.DeliverySettings, token, report.ForAccounts(profile.Accounts), cancellationToken);
    }

    private static List<TelegramButton[]> Home(TelegramProfile profile, bool english)
    {
        string T(string ru, string en) => english ? en : ru;
        return
        [
            [new(T("Лимиты сейчас", "Current limits"), "limits")],
            [new(profile.AlertsEnabled ? T("Уведомления: вкл · выключить", "Alerts: on · turn off") :
                T("Уведомления: выкл · включить", "Alerts: off · turn on"), profile.AlertsEnabled ? "alerts:0" : "alerts:1")],
            [new(profile.StatusHours == 0 ? T("Статус: выключен", "Status: off") :
                T($"Статус: каждые {profile.StatusHours} ч", $"Status: every {profile.StatusHours}h"), "hours")],
            [new(T("Типы событий", "Event types"), "events"), new(T("Аккаунты", "Accounts"), "accounts")]
        ];
    }

    private static void AddNavigation(List<TelegramButton[]> rows, string menu, int page, int count, bool english)
    {
        var links = new List<TelegramButton>();
        if (page > 0) links.Add(new("‹", $"{menu}:{page - 1}"));
        links.Add(new(english ? "Back" : "Назад", "home"));
        if ((page + 1) * PageSize < count) links.Add(new("›", $"{menu}:{page + 1}"));
        rows.Add(links.ToArray());
    }

    private static string Check(bool enabled) => enabled ? "✓ " : "○ ";
    private static string MenuTitle(bool english) => english
        ? "Agent Switcher · Your Telegram profile"
        : "Agent Switcher · Ваш профиль в Telegram";

    private static bool IsLimitQuestion(string text)
    {
        var normalized = string.Join(" ", text.TrimEnd('?', '!', '.').ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return normalized is "лимит" or "лимиты" or "статус" or "сколько осталось" or "покажи лимиты" or "quota" or "limits" ||
            normalized.Contains("сколько", StringComparison.Ordinal) && normalized.Contains("лимит", StringComparison.Ordinal);
    }

    private async Task<(NotificationChannelSettings Settings, string? Token)> ReadConnectionAsync(CancellationToken cancellationToken)
    {
        var settings = await settingsRepository.GetAsync(Channel, cancellationToken);
        var token = settings.IsVerified ? await secrets.ReadAsync(Channel, cancellationToken) : null;
        return (settings, string.IsNullOrWhiteSpace(token) ? null : token);
    }

    private async Task RegisterCommandsAsync(string token, CancellationToken cancellationToken)
    {
        foreach (var language in new[] { "", "ru" })
        {
            var english = language.Length == 0;
            await PostAsync(token, "setMyCommands", new
            {
                language_code = language,
                commands = new[]
                {
                    new { command = "limits", description = english ? "Show quota remaining" : "Показать остаток лимитов" },
                    new { command = "settings", description = english ? "Edit your notifications" : "Настроить свои уведомления" },
                    new { command = "join", description = english ? "Connect with an invite code" : "Подключиться по коду" }
                }
            }, cancellationToken);
        }
    }

    private async Task PostAsync(string token, string method, object payload, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(TelegramNotificationSender.TelegramUrl(token, method), payload, cancellationToken);
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static object Keyboard(IEnumerable<TelegramButton[]> rows) => new
    {
        inline_keyboard = rows.Select(row => row.Select(button => new { text = button.Label, callback_data = button.Action }))
    };

    private sealed record TelegramButton(string Label, string Action);
}
