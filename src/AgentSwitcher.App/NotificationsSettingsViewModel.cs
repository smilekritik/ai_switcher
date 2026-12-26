using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using AgentSwitcher.Core;

namespace AgentSwitcher.App;

public sealed partial class NotificationEventOptionViewModel(NotificationEventType type, string displayName, string category, bool isEnabled) : ObservableObject
{
    public NotificationEventType Type { get; } = type;
    public string DisplayName { get; } = displayName;
    public string Category { get; } = category;
    [ObservableProperty] private bool isEnabled = isEnabled;
}

public sealed class NotificationEventGroupViewModel(string categoryName, IEnumerable<NotificationEventOptionViewModel> items)
{
    public string CategoryName { get; } = categoryName;
    public ObservableCollection<NotificationEventOptionViewModel> Items { get; } = new(items);
}

public sealed record StatusIntervalOptionViewModel(int Hours, string Title) { public override string ToString() => Title; }

public sealed record DiscordModeOptionViewModel(DiscordDeliveryMode Mode, string Title) { public override string ToString() => Title; }

public sealed partial class NotificationsSettingsViewModel : ObservableObject
{
    private readonly INotificationSettingsRepository _notificationSettings;
    private readonly INotificationSecretStore _notificationSecrets;
    private readonly INotificationDispatcher _notificationDispatcher;
    private readonly Action<string>? _setStatusMessage;
    private readonly Action<bool>? _setBusy;

    public ObservableCollection<NotificationEventOptionViewModel> TelegramEvents { get; } = [];
    public ObservableCollection<NotificationEventOptionViewModel> DiscordEvents { get; } = [];
    public ObservableCollection<NotificationEventGroupViewModel> TelegramEventGroups { get; } = [];
    public ObservableCollection<NotificationEventGroupViewModel> DiscordEventGroups { get; } = [];
    public ObservableCollection<StatusIntervalOptionViewModel> StatusIntervalOptions { get; } = [];
    public ObservableCollection<DiscordModeOptionViewModel> DiscordModeOptions { get; } = [];
    [ObservableProperty] private DiscordModeOptionViewModel? selectedDiscordMode;

    // What was last saved, so re-focusing a field or rebuilding a list does not reset verification.
    private string _savedTelegramChatId = "";
    private string _savedDiscordChannelId = "";
    private DiscordDeliveryMode _savedDiscordMode = DiscordDeliveryMode.Webhook;

    [ObservableProperty] private bool telegramEnabled;
    [ObservableProperty] private bool desktopNotifyScheduledReset;
    [ObservableProperty] private bool desktopNotifyUnscheduledReset = true;
    [ObservableProperty] private bool desktopNotifyResetCredit = true;
    [ObservableProperty] private bool desktopNotifyScheduledResetWeekly;
    [ObservableProperty] private bool desktopNotifyUnscheduledResetWeekly = true;
    [ObservableProperty] private string telegramChatId = "";
    [ObservableProperty] private bool telegramHasSecret;
    [ObservableProperty] private bool telegramVerified;
    [ObservableProperty] private string telegramNotificationStatus = "";
    [ObservableProperty] private string telegramHealthText = "";
    [ObservableProperty] private string telegramHealthColor = "#94A3B8";

    [ObservableProperty] private bool discordEnabled;
    [ObservableProperty] private string discordChannelId = "";
    [ObservableProperty] private DiscordDeliveryMode discordMode = DiscordDeliveryMode.Webhook;
    [ObservableProperty] private bool discordHasSecret;
    [ObservableProperty] private bool discordVerified;
    [ObservableProperty] private string discordNotificationStatus = "";
    [ObservableProperty] private string discordHealthText = "";
    [ObservableProperty] private string discordHealthColor = "#94A3B8";

    [ObservableProperty] private int telegramStatusIntervalHours;
    [ObservableProperty] private int discordStatusIntervalHours;
    [ObservableProperty] private StatusIntervalOptionViewModel? selectedTelegramStatusInterval;
    [ObservableProperty] private StatusIntervalOptionViewModel? selectedDiscordStatusInterval;

    public NotificationsSettingsViewModel(
        INotificationSettingsRepository notificationSettings,
        INotificationSecretStore notificationSecrets,
        INotificationDispatcher notificationDispatcher,
        Action<string>? setStatusMessage = null,
        Action<bool>? setBusy = null)
    {
        _notificationSettings = notificationSettings;
        _notificationSecrets = notificationSecrets;
        _notificationDispatcher = notificationDispatcher;
        _setStatusMessage = setStatusMessage;
        _setBusy = setBusy;
    }

    partial void OnSelectedDiscordModeChanged(DiscordModeOptionViewModel? value)
    {
        if (value is not null) DiscordMode = value.Mode;
    }

    partial void OnDiscordModeChanged(DiscordDeliveryMode value)
    {
        OnPropertyChanged(nameof(IsDiscordBotMode));
        OnPropertyChanged(nameof(DiscordSecretLabel));
        OnPropertyChanged(nameof(DiscordSetupHelp));
    }

    partial void OnTelegramHasSecretChanged(bool value) => OnPropertyChanged(nameof(TelegramTokenState));
    partial void OnDiscordHasSecretChanged(bool value) => OnPropertyChanged(nameof(DiscordSecretState));

    public bool IsDiscordBotMode => DiscordMode == DiscordDeliveryMode.BotToken;
    public bool HasTelegramPrimary => !string.IsNullOrWhiteSpace(TelegramChatId);

    partial void OnTelegramChatIdChanged(string value) => OnPropertyChanged(nameof(HasTelegramPrimary));

    public string TelegramBotTokenText => T("Токен бота", "Bot token");
    public string TelegramSetupHelp => T(
        "Создайте бота у @BotFather, вставьте токен и нажмите «Проверить». Создайте код подключения и отправьте его боту в личном чате. Для отправки в уже настроенный чат можно указать его Chat ID.",
        "Create a bot with @BotFather, paste its token and click Test. Create an invite code and send it to the bot in a private chat. You can also enter an existing Chat ID for direct delivery.");
    public string TelegramProfilesTitle => T("Доступ к этому ПК", "Access to this PC");
    public string TelegramInviteText => T("Создать код", "Create code");
    public string TelegramRefreshProfilesText => T("Обновить список", "Refresh list");
    public string TelegramRevokeText => T("Отозвать доступ", "Revoke access");
    public string TelegramSwitchToPcText => T("Принимать команды на этом ПК", "Receive commands on this PC");
    public string TelegramPrimaryPreferencesText => T("Настройки основного чата", "Primary chat settings");
    public string TelegramProfileHelp => T("В личном чате /limits показывает лимиты, а /settings открывает личные настройки. Для каждого пользователя нужен отдельный код.",
        "In a private chat, /limits shows quota and /settings opens personal preferences. Create one invite code per user.");
    public string NotificationModeText => T("Способ отправки", "Delivery mode");
    public string DiscordSecretLabel => IsDiscordBotMode ? T("Токен бота", "Bot token") : "Webhook URL";
    public string DiscordSetupHelp => IsDiscordBotMode
        ? T("Создайте приложение на discord.com/developers, добавьте бота на сервер с правами View Channel, Send Messages и Embed Links. Channel ID: включите режим разработчика → ПКМ по каналу → «Копировать ID».",
            "Create an app at discord.com/developers and add the bot to your server with View Channel, Send Messages and Embed Links. Channel ID: enable Developer Mode → right-click the channel → Copy ID.")
        : T("Настройки канала → Интеграции → Вебхуки → «Новый вебхук» → «Копировать URL вебхука». Самый простой способ.",
            "Channel settings → Integrations → Webhooks → New Webhook → Copy Webhook URL. The simplest option.");
    public string TestShortText => T("Проверить", "Test");
    public string SetupTitle => T("Подключение", "Connection");
    public string SendEnabledHint => T("Включится после успешной проверки.", "Available after a successful test.");

    public string NotificationsText => T("Уведомления", "Notifications");
    public string NotificationsHelp => T("События проверяются при каждом автообновлении лимитов (интервал — в настройках автоматизации), пока Agent Switcher запущен, включая работу в трее.", "Events are checked on every automatic usage refresh (interval in Automation settings) while Agent Switcher is running, including in the tray.");
    public string TelegramTokenState => TelegramHasSecret ? T("Токен сохранён и зашифрован", "Token is saved and encrypted") : T("Токен не сохранён", "Token is not saved");
    public string DiscordSecretState => DiscordHasSecret ? T("Секрет сохранён и зашифрован", "Secret is saved and encrypted") : T("Секрет не сохранён", "Secret is not saved");
    public string TestNotificationText => T("Проверить и отправить тест", "Test and send message");
    public string DeleteSecretText => T("Удалить секрет", "Delete secret");
    public string EventTypesText => T("Какие сообщения отправлять", "Messages to send");
    public string EnableNotificationsText => T("Включить отправку сообщений", "Enable message delivery");
    public string StatusIntervalText => T("Периодический статус", "Status report interval");
    public string TelegramChatIdText => T("Chat ID основного чата (необязательно)", "Primary Chat ID (optional)");
    public string SecretInputText => T("Новый токен / Webhook URL", "New token / Webhook URL");
    public string DiscordModeText => T("Способ отправки", "Delivery mode");
    public string DiscordChannelIdText => T("Channel ID (только для Bot token)", "Channel ID (Bot token only)");

    public string DesktopNotificationsTitle => T("Уведомления Windows о ресетах", "Windows notifications about resets");
    public string DesktopNotificationsHelp => T(
        "Всплывающие уведомления из трея — работают без Telegram и Discord. «Внеплановый» — лимит восстановился раньше объявленного времени сброса: это бесплатный ресет (общий ресет от провайдера или использованный сохранённый ресет).",
        "Tray pop-ups that work without Telegram or Discord. “Unscheduled” means a limit refilled before its announced reset time: a free reset (a provider-wide reset or a redeemed saved reset).");
    public string DesktopNotifyUnscheduledResetText => T("Внеплановый ресет 5ч (бесплатный)", "Unscheduled 5h reset (free)");
    public string DesktopNotifyUnscheduledResetWeeklyText => T("Внеплановый недельный ресет (бесплатный)", "Unscheduled weekly reset (free)");
    public string DesktopNotifyResetCreditText => T("Выдан сохранённый ресет, который можно активировать (Codex)", "A saved reset is ready to redeem (Codex)");
    public string DesktopNotifyScheduledResetText => T("Плановый ресет 5ч (каждые 5 часов — часто)", "Scheduled 5h reset (every 5 hours — frequent)");
    public string DesktopNotifyScheduledResetWeeklyText => T("Плановый недельный ресет", "Scheduled weekly reset");

    public void InitializeDesktop(AppSettings settings)
    {
        DesktopNotifyScheduledReset = settings.DesktopNotifyScheduledReset;
        DesktopNotifyUnscheduledReset = settings.DesktopNotifyUnscheduledReset;
        DesktopNotifyResetCredit = settings.DesktopNotifyResetCredit;
        DesktopNotifyScheduledResetWeekly = settings.DesktopNotifyScheduledResetWeekly;
        DesktopNotifyUnscheduledResetWeekly = settings.DesktopNotifyUnscheduledResetWeekly;
    }

    public bool IsDesktopEnabled(NotificationEventType type) => type switch
    {
        NotificationEventType.ScheduledReset => DesktopNotifyScheduledReset,
        NotificationEventType.UnscheduledReset => DesktopNotifyUnscheduledReset,
        NotificationEventType.ScheduledResetWeekly => DesktopNotifyScheduledResetWeekly,
        NotificationEventType.UnscheduledResetWeekly => DesktopNotifyUnscheduledResetWeekly,
        NotificationEventType.ResetCreditAvailable => DesktopNotifyResetCredit,
        _ => false
    };

    public async Task LoadAsync()
    {
        var telegram = await _notificationSettings.GetAsync(NotificationChannelKind.Telegram);
        var discord = await _notificationSettings.GetAsync(NotificationChannelKind.Discord);
        TelegramEnabled = telegram.Enabled;
        TelegramChatId = telegram.Destination;
        _savedTelegramChatId = telegram.Destination.Trim();
        _savedDiscordChannelId = discord.DiscordMode == DiscordDeliveryMode.Webhook ? "" : discord.Destination.Trim();
        _savedDiscordMode = discord.DiscordMode;
        TelegramHasSecret = await _notificationSecrets.ExistsAsync(NotificationChannelKind.Telegram);
        TelegramVerified = telegram.IsVerified && TelegramHasSecret;
        TelegramNotificationStatus = StatusText(telegram);
        UpdateChannelHealth(NotificationChannelKind.Telegram, telegram, TelegramHasSecret);

        DiscordEnabled = discord.Enabled;
        DiscordChannelId = discord.DiscordMode == DiscordDeliveryMode.Webhook ? "" : discord.Destination;
        DiscordMode = discord.DiscordMode;
        RebuildDiscordModeOptions();
        DiscordHasSecret = await _notificationSecrets.ExistsAsync(NotificationChannelKind.Discord);
        DiscordVerified = discord.IsVerified && DiscordHasSecret;
        DiscordNotificationStatus = StatusText(discord);
        UpdateChannelHealth(NotificationChannelKind.Discord, discord, DiscordHasSecret);

        TelegramStatusIntervalHours = telegram.StatusIntervalHours;
        DiscordStatusIntervalHours = discord.StatusIntervalHours;
        RebuildStatusIntervalOptions();
        SelectedTelegramStatusInterval = StatusIntervalOptions.FirstOrDefault(x => x.Hours == telegram.StatusIntervalHours) ?? StatusIntervalOptions[0];
        SelectedDiscordStatusInterval = StatusIntervalOptions.FirstOrDefault(x => x.Hours == discord.StatusIntervalHours) ?? StatusIntervalOptions[0];
        RebuildNotificationOptions(TelegramEvents, TelegramEventGroups, telegram.EnabledEvents);
        RebuildNotificationOptions(DiscordEvents, DiscordEventGroups, discord.EnabledEvents);
        OnPropertyChanged(nameof(TelegramTokenState));
        OnPropertyChanged(nameof(DiscordSecretState));
    }

    public void UpdateChannelHealth(NotificationChannelKind channel, NotificationChannelSettings settings, bool hasSecret)
    {
        if (channel == NotificationChannelKind.Telegram)
        {
            if (!hasSecret || string.IsNullOrWhiteSpace(settings.Destination))
            {
                TelegramHealthText = T("Не настроено", "Not configured");
                TelegramHealthColor = "#94A3B8";
            }
            else if (!settings.IsVerified)
            {
                TelegramHealthText = T("Ошибка проверки", "Verification failed");
                TelegramHealthColor = "#F87171";
            }
            else if (!string.IsNullOrWhiteSpace(settings.LastError))
            {
                TelegramHealthText = T("Ошибка последней отправки", "Last delivery failed");
                TelegramHealthColor = "#F87171";
            }
            else
            {
                TelegramHealthText = T("Готово к отправке", "Ready");
                TelegramHealthColor = "#34D399";
            }
        }
        else
        {
            if (!hasSecret || (settings.DiscordMode == DiscordDeliveryMode.BotToken && string.IsNullOrWhiteSpace(settings.Destination)))
            {
                DiscordHealthText = T("Не настроено", "Not configured");
                DiscordHealthColor = "#94A3B8";
            }
            else if (!settings.IsVerified)
            {
                DiscordHealthText = T("Ошибка проверки", "Verification failed");
                DiscordHealthColor = "#F87171";
            }
            else if (!string.IsNullOrWhiteSpace(settings.LastError))
            {
                DiscordHealthText = T("Ошибка последней отправки", "Last delivery failed");
                DiscordHealthColor = "#F87171";
            }
            else
            {
                DiscordHealthText = T("Готово к отправке", "Ready");
                DiscordHealthColor = "#34D399";
            }
        }
    }

    public void RebuildDiscordModeOptions()
    {
        var mode = DiscordMode;
        DiscordModeOptions.Clear();
        DiscordModeOptions.Add(new(DiscordDeliveryMode.Webhook, T("Вебхук (рекомендуется)", "Webhook (recommended)")));
        DiscordModeOptions.Add(new(DiscordDeliveryMode.BotToken, T("Бот (токен + Channel ID)", "Bot (token + Channel ID)")));
        SelectedDiscordMode = DiscordModeOptions.First(x => x.Mode == mode);
    }

    public async Task SaveAsync(NotificationChannelKind channel)
    {
        var settings = CurrentNotificationSettings(channel);
        if (settings.Enabled && (!settings.HasSecret || !settings.IsVerified || string.IsNullOrWhiteSpace(settings.Destination)))
        {
            settings = settings with { Enabled = false };
            if (channel == NotificationChannelKind.Telegram)
            {
                TelegramEnabled = false;
                TelegramNotificationStatus = T("Сначала укажите Chat ID и проверьте токен.", "Enter a Chat ID and test the token first.");
            }
            else
            {
                DiscordEnabled = false;
                DiscordNotificationStatus = T("Сначала укажите получателя и проверьте секрет.", "Enter a destination and test the secret first.");
            }
        }
        await _notificationSettings.SaveAsync(settings);
        UpdateChannelHealth(channel, settings, channel == NotificationChannelKind.Telegram ? TelegramHasSecret : DiscordHasSecret);
    }

    public async Task ReloadTelegramPreferencesAsync()
    {
        var settings = await _notificationSettings.GetAsync(NotificationChannelKind.Telegram);
        TelegramEnabled = settings.Enabled;
        TelegramStatusIntervalHours = settings.StatusIntervalHours;
        SelectedTelegramStatusInterval = StatusIntervalOptions.FirstOrDefault(x => x.Hours == settings.StatusIntervalHours);
        foreach (var item in TelegramEvents) item.IsEnabled = settings.EnabledEvents.HasFlag(item.Type);
        UpdateChannelHealth(NotificationChannelKind.Telegram, settings, TelegramHasSecret);
    }

    public async Task TestNotificationAsync(NotificationChannelKind channel, string? newSecret)
    {
        _setBusy?.Invoke(true);
        _setStatusMessage?.Invoke(T("Отправляем тестовое уведомление...", "Sending test notification..."));
        try
        {
            var settings = CurrentNotificationSettings(channel);
            settings = settings with
            {
                Enabled = (settings.Enabled || !settings.IsVerified) &&
                    (channel != NotificationChannelKind.Telegram || !string.IsNullOrWhiteSpace(settings.Destination))
            };
            var result = await _notificationDispatcher.TestAsync(channel, settings, newSecret);
            if (result.Success)
            {
                if (channel == NotificationChannelKind.Telegram)
                {
                    TelegramHasSecret = true;
                    TelegramVerified = true;
                    TelegramEnabled = settings.Enabled;
                    _savedTelegramChatId = TelegramChatId.Trim();
                    TelegramNotificationStatus = string.IsNullOrWhiteSpace(settings.Destination)
                        ? T("Бот подключён. Теперь можно создать код.", "Bot connected. You can now create an invite.")
                        : T("Тестовое сообщение доставлено.", "Test message delivered.");
                }
                else
                {
                    DiscordHasSecret = true;
                    DiscordVerified = true;
                    DiscordEnabled = settings.Enabled;
                    _savedDiscordChannelId = DiscordChannelId.Trim();
                    _savedDiscordMode = DiscordMode;
                    DiscordNotificationStatus = T("Тестовое сообщение доставлено.", "Test message delivered.");
                }
                _setStatusMessage?.Invoke(T("Подключение проверено", "Connection verified"));
            }
            else
            {
                if (channel == NotificationChannelKind.Telegram)
                    TelegramNotificationStatus = T("Ошибка отправки: ", "Test failed: ") + result.Message;
                else
                    DiscordNotificationStatus = T("Ошибка отправки: ", "Test failed: ") + result.Message;
                _setStatusMessage?.Invoke(T("Ошибка отправки: ", "Delivery failed: ") + result.Message);
            }
            OnPropertyChanged(nameof(TelegramTokenState));
            OnPropertyChanged(nameof(DiscordSecretState));
            UpdateChannelHealth(channel, await _notificationSettings.GetAsync(channel),
                channel == NotificationChannelKind.Telegram ? TelegramHasSecret : DiscordHasSecret);
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Ошибка: ", "Error: ") + ex.Message);
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task DeleteSecretAsync(NotificationChannelKind channel)
    {
        await _notificationSecrets.DeleteAsync(channel);
        if (channel == NotificationChannelKind.Telegram)
        {
            TelegramHasSecret = false;
            TelegramVerified = false;
            TelegramEnabled = false;
            TelegramNotificationStatus = T("Токен удалён.", "Token deleted.");
        }
        else
        {
            DiscordHasSecret = false;
            DiscordVerified = false;
            DiscordEnabled = false;
            DiscordNotificationStatus = T("Секрет удалён.", "Secret deleted.");
        }
        OnPropertyChanged(nameof(TelegramTokenState));
        OnPropertyChanged(nameof(DiscordSecretState));
        await SaveAsync(channel);
    }

    public async Task InvalidateConfigurationAsync(NotificationChannelKind channel)
    {
        // Only a real change of the destination or mode needs a new test.
        var changed = channel == NotificationChannelKind.Telegram
            ? !string.Equals(TelegramChatId.Trim(), _savedTelegramChatId, StringComparison.Ordinal)
            : DiscordMode != _savedDiscordMode ||
              (DiscordMode == DiscordDeliveryMode.BotToken && !string.Equals(DiscordChannelId.Trim(), _savedDiscordChannelId, StringComparison.Ordinal));
        if (!changed) return;

        if (channel == NotificationChannelKind.Telegram)
        {
            TelegramVerified = false;
            TelegramEnabled = false;
            TelegramNotificationStatus = T("Получатель изменён — отправьте тестовое сообщение.", "Destination changed — send a test message.");
        }
        else
        {
            DiscordVerified = false;
            DiscordEnabled = false;
            DiscordNotificationStatus = T("Настройки изменены — отправьте тестовое сообщение.", "Configuration changed — send a test message.");
        }
        await SaveAsync(channel);
    }

    public NotificationChannelSettings CurrentNotificationSettings(NotificationChannelKind channel)
    {
        var options = channel == NotificationChannelKind.Telegram ? TelegramEvents : DiscordEvents;
        var enabledEvents = options.Where(x => x.IsEnabled).Aggregate(NotificationEventType.None, (value, item) => value | item.Type);
        var interval = channel == NotificationChannelKind.Telegram
            ? (SelectedTelegramStatusInterval?.Hours ?? TelegramStatusIntervalHours)
            : (SelectedDiscordStatusInterval?.Hours ?? DiscordStatusIntervalHours);

        return channel == NotificationChannelKind.Telegram
            ? new(channel, TelegramEnabled, TelegramChatId, enabledEvents, IsVerified: TelegramVerified, HasSecret: TelegramHasSecret, StatusIntervalHours: interval)
            : new(channel, DiscordEnabled, DiscordMode == DiscordDeliveryMode.Webhook ? "webhook" : DiscordChannelId, enabledEvents, DiscordMode, IsVerified: DiscordVerified, HasSecret: DiscordHasSecret, StatusIntervalHours: interval);
    }

    public void RebuildNotificationOptions(ObservableCollection<NotificationEventOptionViewModel> target, ObservableCollection<NotificationEventGroupViewModel> groupTarget, NotificationEventType enabled)
    {
        target.Clear();
        groupTarget.Clear();

        var usageItems = new List<NotificationEventOptionViewModel>
        {
            new(NotificationEventType.QuotaLow, T("Осталось 30% токенов", "Low quota (30% remaining)"), T("Использование и лимиты", "Usage"), enabled.HasFlag(NotificationEventType.QuotaLow)),
            new(NotificationEventType.QuotaExhausted, T("Токены закончились", "Quota exhausted (0%)"), T("Использование и лимиты", "Usage"), enabled.HasFlag(NotificationEventType.QuotaExhausted)),
            new(NotificationEventType.QuotaRecovered, T("Токены восстановились", "Quota restored"), T("Использование и лимиты", "Usage"), enabled.HasFlag(NotificationEventType.QuotaRecovered)),
            new(NotificationEventType.ApiBudgetExhausted, T("API-бюджет исчерпан", "API budget exhausted"), T("Использование и лимиты", "Usage"), enabled.HasFlag(NotificationEventType.ApiBudgetExhausted)),
            new(NotificationEventType.ApiBudgetRecovered, T("API-бюджет восстановлен", "API budget restored"), T("Использование и лимиты", "Usage"), enabled.HasFlag(NotificationEventType.ApiBudgetRecovered))
        };

        var resetItems = new List<NotificationEventOptionViewModel>
        {
            new(NotificationEventType.UnscheduledReset, T("Внеплановый ресет 5ч (бесплатный)", "Unscheduled 5h reset (free)"), T("Ресеты лимитов", "Limit resets"), enabled.HasFlag(NotificationEventType.UnscheduledReset)),
            new(NotificationEventType.UnscheduledResetWeekly, T("Внеплановый недельный ресет (бесплатный)", "Unscheduled weekly reset (free)"), T("Ресеты лимитов", "Limit resets"), enabled.HasFlag(NotificationEventType.UnscheduledResetWeekly)),
            new(NotificationEventType.ResetCreditAvailable, T("Выдан сохранённый ресет (Codex)", "Saved reset granted (Codex)"), T("Ресеты лимитов", "Limit resets"), enabled.HasFlag(NotificationEventType.ResetCreditAvailable)),
            new(NotificationEventType.ScheduledReset, T("Плановый ресет 5ч (каждые 5 часов)", "Scheduled 5h reset (every 5 hours)"), T("Ресеты лимитов", "Limit resets"), enabled.HasFlag(NotificationEventType.ScheduledReset)),
            new(NotificationEventType.ScheduledResetWeekly, T("Плановый недельный ресет", "Scheduled weekly reset"), T("Ресеты лимитов", "Limit resets"), enabled.HasFlag(NotificationEventType.ScheduledResetWeekly))
        };

        var authItems = new List<NotificationEventOptionViewModel>
        {
            new(NotificationEventType.ReauthenticationRequired, T("Требуется повторный вход", "Sign-in required"), T("Авторизация", "Authentication"), enabled.HasFlag(NotificationEventType.ReauthenticationRequired)),
            new(NotificationEventType.AuthenticationRecovered, T("Авторизация восстановлена", "Sign-in restored"), T("Авторизация", "Authentication"), enabled.HasFlag(NotificationEventType.AuthenticationRecovered))
        };

        var accountItems = new List<NotificationEventOptionViewModel>
        {
            new(NotificationEventType.AccountSwitched, T("Ручное переключение аккаунта", "Manual account switch"), T("Аккаунты и переключения", "Accounts"), enabled.HasFlag(NotificationEventType.AccountSwitched)),
            new(NotificationEventType.AutoFailover, T("Автоматическое переключение (Auto-Failover)", "Auto-Failover executed"), T("Аккаунты и переключения", "Accounts"), enabled.HasFlag(NotificationEventType.AutoFailover))
        };

        var systemItems = new List<NotificationEventOptionViewModel>
        {
            new(NotificationEventType.RefreshFailures, T("Ошибки обновления лимитов", "Usage refresh failures"), T("Система", "System"), enabled.HasFlag(NotificationEventType.RefreshFailures))
        };

        foreach (var item in usageItems.Concat(resetItems).Concat(authItems).Concat(accountItems).Concat(systemItems))
            target.Add(item);

        groupTarget.Add(new(T("Использование и лимиты", "Usage"), usageItems));
        groupTarget.Add(new(T("Ресеты лимитов", "Limit resets"), resetItems));
        groupTarget.Add(new(T("Авторизация", "Authentication"), authItems));
        groupTarget.Add(new(T("Аккаунты и переключения", "Accounts"), accountItems));
        groupTarget.Add(new(T("Система", "System"), systemItems));
    }

    public void RebuildStatusIntervalOptions()
    {
        var currentTg = SelectedTelegramStatusInterval?.Hours ?? TelegramStatusIntervalHours;
        var currentDc = SelectedDiscordStatusInterval?.Hours ?? DiscordStatusIntervalHours;

        StatusIntervalOptions.Clear();
        StatusIntervalOptions.Add(new(0, T("Отключено", "Disabled")));
        StatusIntervalOptions.Add(new(1, T("Раз в 1 час", "Every 1 hour")));
        StatusIntervalOptions.Add(new(2, T("Раз в 2 часа", "Every 2 hours")));
        StatusIntervalOptions.Add(new(4, T("Раз в 4 часа", "Every 4 hours")));
        StatusIntervalOptions.Add(new(6, T("Раз в 6 часов", "Every 6 hours")));
        StatusIntervalOptions.Add(new(12, T("Раз в 12 часов", "Every 12 hours")));
        StatusIntervalOptions.Add(new(24, T("Раз в 24 часа", "Every 24 hours")));

        SelectedTelegramStatusInterval = StatusIntervalOptions.FirstOrDefault(x => x.Hours == currentTg) ?? StatusIntervalOptions[0];
        SelectedDiscordStatusInterval = StatusIntervalOptions.FirstOrDefault(x => x.Hours == currentDc) ?? StatusIntervalOptions[0];
    }

    public void NotifyLanguageChanged()
    {
        RebuildDiscordModeOptions();
        OnPropertyChanged(nameof(TelegramBotTokenText));
        OnPropertyChanged(nameof(TelegramSetupHelp));
        OnPropertyChanged(nameof(TelegramProfilesTitle));
        OnPropertyChanged(nameof(TelegramInviteText));
        OnPropertyChanged(nameof(TelegramRefreshProfilesText));
        OnPropertyChanged(nameof(TelegramRevokeText));
        OnPropertyChanged(nameof(TelegramSwitchToPcText));
        OnPropertyChanged(nameof(TelegramPrimaryPreferencesText));
        OnPropertyChanged(nameof(TelegramProfileHelp));
        OnPropertyChanged(nameof(NotificationModeText));
        OnPropertyChanged(nameof(DiscordSecretLabel));
        OnPropertyChanged(nameof(DiscordSetupHelp));
        OnPropertyChanged(nameof(TestShortText));
        OnPropertyChanged(nameof(SetupTitle));
        OnPropertyChanged(nameof(SendEnabledHint));
        OnPropertyChanged(nameof(DesktopNotificationsTitle));
        OnPropertyChanged(nameof(DesktopNotificationsHelp));
        OnPropertyChanged(nameof(DesktopNotifyUnscheduledResetText));
        OnPropertyChanged(nameof(DesktopNotifyResetCreditText));
        OnPropertyChanged(nameof(DesktopNotifyScheduledResetText));
        OnPropertyChanged(nameof(DesktopNotifyUnscheduledResetWeeklyText));
        OnPropertyChanged(nameof(DesktopNotifyScheduledResetWeeklyText));
        OnPropertyChanged(nameof(NotificationsText));
        OnPropertyChanged(nameof(NotificationsHelp));
        OnPropertyChanged(nameof(TelegramTokenState));
        OnPropertyChanged(nameof(DiscordSecretState));
        OnPropertyChanged(nameof(TestNotificationText));
        OnPropertyChanged(nameof(DeleteSecretText));
        OnPropertyChanged(nameof(EventTypesText));
        OnPropertyChanged(nameof(EnableNotificationsText));
        OnPropertyChanged(nameof(StatusIntervalText));
        OnPropertyChanged(nameof(TelegramChatIdText));
        OnPropertyChanged(nameof(SecretInputText));
        OnPropertyChanged(nameof(DiscordModeText));
        OnPropertyChanged(nameof(DiscordChannelIdText));

        var telegramEnabledEvents = TelegramEvents.Where(x => x.IsEnabled).Aggregate(NotificationEventType.None, (value, item) => value | item.Type);
        var discordEnabledEvents = DiscordEvents.Where(x => x.IsEnabled).Aggregate(NotificationEventType.None, (value, item) => value | item.Type);
        RebuildNotificationOptions(TelegramEvents, TelegramEventGroups, telegramEnabledEvents);
        RebuildNotificationOptions(DiscordEvents, DiscordEventGroups, discordEnabledEvents);
        RebuildStatusIntervalOptions();
    }

    private string StatusText(NotificationChannelSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.LastError)) return T("Последняя ошибка: ", "Last error: ") + settings.LastError;
        return settings.LastSuccessfulDeliveryAt is null ? T("Сообщения ещё не отправлялись", "No messages have been sent") :
            T("Последняя успешная отправка: ", "Last successful delivery: ") + settings.LastSuccessfulDeliveryAt.Value.ToLocalTime().ToString("dd MMM, HH:mm");
    }

    private static string T(string ru, string en) => L10n.IsEnglish ? en : ru;
}
