using CommunityToolkit.Mvvm.ComponentModel;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.App;

public sealed partial class GeneralSettingsViewModel : ObservableObject
{
    private readonly IProfileRepository _repository;
    private readonly ThemeService _themes;
    private readonly Action<string>? _setStatusMessage;
    private bool _initializing;

    public IReadOnlyList<string> LanguageOptions { get; } = ["English", "Русский"];
    public IReadOnlyList<KeyValuePair<string, string>> SortOptions =>
    [
        new(AccountSortModes.FiveHour, T("По остатку за 5 ч при доступном недельном лимите", "Most 5h remaining with weekly quota available")),
        new(AccountSortModes.Weekly, T("По остатку за неделю", "Most weekly quota remaining")),
        new(AccountSortModes.ActiveFirst, T("Сначала активный, затем рекомендованные", "Active first, then recommended")),
        new(AccountSortModes.Name, T("По имени", "Name")),
        new(AccountSortModes.Recent, T("Недавно использованные", "Recently used"))
    ];

    [ObservableProperty] private string codexHome = "";
    [ObservableProperty] private bool launchAfterSwitch = true;
    [ObservableProperty] private bool showSkydiveLimits;
    [ObservableProperty] private bool trayShowCodex = true;
    [ObservableProperty] private bool trayShowClaude = true;
    [ObservableProperty] private bool trayShowAntigravity = true;
    [ObservableProperty] private bool trayAntigravityShowGemini = true;
    [ObservableProperty] private bool trayAntigravityShowClaude;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDarkTheme), nameof(IsLightTheme), nameof(IsSystemTheme))]
    private string theme = "System";
    public bool IsSystemTheme => Theme == "System";
    public bool IsDarkTheme => Theme == "Dark";
    public bool IsLightTheme => Theme == "Light";
    [ObservableProperty] private string accountSort = AccountSortModes.FiveHour;
    [ObservableProperty] private string selectedLanguage = "English";
    [ObservableProperty] private bool startWithWindows;
    [ObservableProperty] private bool startMinimizedToTray;
    [ObservableProperty] private WindowCloseAction closeAction;
    [ObservableProperty] private bool showFullEmailAddresses;
    [ObservableProperty] private bool trackCodex = true;
    [ObservableProperty] private bool trackClaude = true;
    [ObservableProperty] private bool trackAntigravity = true;
    [ObservableProperty] private bool autoTrackNewAccounts = true;

    public event Action<bool>? ShowFullEmailAddressesChanged;
    public event Func<Task>? SettingsChanged;

    public GeneralSettingsViewModel(
        IProfileRepository repository,
        ThemeService themes,
        Action<string>? setStatusMessage = null)
    {
        _repository = repository;
        _themes = themes;
        _setStatusMessage = setStatusMessage;
    }

    partial void OnShowFullEmailAddressesChanged(bool value)
    {
        ShowFullEmailAddressesChanged?.Invoke(value);
        if (!_initializing && SettingsChanged is not null)
            _ = SettingsChanged.Invoke();
    }

    public string GeneralSettingsText => T("Общие", "General");
    public string WindowsIntegrationTitle => T("Интеграция с Windows", "Windows Integration");
    public string StartWithWindowsText => T("Запускать вместе с Windows", "Start with Windows");
    public string StartMinimizedToTrayText => T("Запускать свёрнутым в системный трей", "Start minimized to system tray");
    public string CloseActionText => T("При закрытии окна (×)", "When closing the window (×)");
    public IReadOnlyList<KeyValuePair<WindowCloseAction, string>> CloseOptions =>
    [
        new(WindowCloseAction.Ask, T("Спрашивать каждый раз", "Ask every time")),
        new(WindowCloseAction.MinimizeToTray, T("Свернуть в трей", "Minimize to tray")),
        new(WindowCloseAction.Quit, T("Закрыть полностью", "Quit Agent Switcher"))
    ];
    public string PrivacySettingsTitle => T("Конфиденциальность", "Privacy");
    public string ShowFullEmailAddressesText => T("Показывать полные email-адреса", "Show full email addresses");
    public string ShowFullEmailAddressesHelpText => T("Когда отключено, email-адреса маскируются в интерфейсе.", "When disabled, email addresses are masked in the interface.");
    public string ApplicationText => T("Приложение", "Application");
    public string LanguageText => T("Язык интерфейса", "Application language");
    public string AccountSortText => T("Порядок аккаунтов в приложении и трее", "Account order in the app and tray");
    public string SystemThemeText => T("Как в Windows", "Use Windows theme");
    public string AppearanceText => T("Оформление", "Appearance");
    public string DarkText => T("Тёмная", "Dark");
    public string LightText => T("Светлая", "Light");
    public string SelectedText => T("✓ Выбрано", "✓ Selected");
    public string LaunchAfterText => T("Запускать приложение после переключения", "Launch app after switching");
    public string SavedImmediatelyText => T("Настройка сохраняется сразу", "Applied immediately");
    public string TraySettingsText => T("Трей и Telegram", "Tray and Telegram");
    public string TraySettingsHelp => T("Выберите видимые сервисы. Эти настройки действуют для всех пользователей Telegram. Опрос лимитов продолжается.", "Choose which services to show. These settings apply to every Telegram user. Usage continues to update.");
    public string SkydiveText => T("Показывать лимиты Skydive", "Show Skydive limits");
    public string SkydiveHelp => T("Показывать остаток пробных 60 минут в карточках и трее, если Skydive сообщает лимит. Минуты рассчитаны по проценту расхода.",
        "Show remaining trial minutes on cards and in the tray when Skydive reports a 60-minute allowance. Minutes are estimated from usage.");
    public string TrayCodexText => T("Показывать Codex", "Show Codex");
    public string TrayClaudeText => T("Показывать Claude", "Show Claude");
    public string TrayAntigravityText => T("Показывать Antigravity IDE", "Show Antigravity IDE");
    public string TrayAntigravityGeminiText => T("Модели Gemini (5ч / 7д)", "Gemini models (5h / 7d)");
    public string TrayAntigravityClaudeText => T("Модели Claude / GPT (5ч / 7д)", "Claude / GPT models (5h / 7d)");
    public string TrayPerAccountHelp => T(
        "Для отдельного аккаунта Antigravity IDE настройки Gemini и Claude можно переопределить через меню ⋮.",
        "Override the Gemini and Claude defaults from each Antigravity IDE account's ⋮ menu.");
    public string TrackingSettingsTitle => T("Отслеживание провайдеров", "Provider tracking");
    public string AutoTrackText => T("Автоматически отслеживать новые аккаунты на ПК", "Automatically track new accounts on this PC");
    public string AutoTrackHelp => T("После входа показывать текущий аккаунт и его лимиты. Сохранить его для переключения можно отдельно.",
        "Show the current account and its limits after sign-in. Save it separately to enable switching.");
    public string TrackingSettingsHelp => T(
        "Отключённый провайдер полностью игнорируется: лимиты не запрашиваются, сессия на ПК не проверяется, авто-переключение и уведомления не работают, вкладка и раздел в трее скрываются. Сохранённые аккаунты остаются.",
        "A disabled provider is ignored completely: no usage requests, no live-session checks, no Auto-Failover or notifications, and its tab and tray section are hidden. Saved accounts are kept.");
    public string TrackCodexText => T("Отслеживать Codex", "Track Codex");
    public string TrackClaudeText => T("Отслеживать Claude", "Track Claude");
    public string TrackAntigravityText => T("Отслеживать Antigravity IDE", "Track Antigravity IDE");
    public string SettingsText => T("Настройки", "Settings");
    public string AboutText => T("О программе", "About");
    public string SettingsTitle => T("Настройки", "Settings");
    public string AccountsText => T("Аккаунты", "Accounts");

    public void Initialize(AppSettings settings)
    {
        CodexHome = settings.CodexHome;
        LaunchAfterSwitch = settings.LaunchCodexAfterSwitch;
        ShowSkydiveLimits = settings.ShowSkydiveLimits;
        TrayShowCodex = settings.TrayShowCodex;
        TrayShowClaude = settings.TrayShowClaude;
        TrayShowAntigravity = settings.TrayShowAntigravity;
        TrayAntigravityShowGemini = settings.TrayAntigravityShowGemini;
        TrayAntigravityShowClaude = settings.TrayAntigravityShowClaude;
        StartWithWindows = settings.StartWithWindows || WindowsAutostartManager.IsAutostartEnabled();
        StartMinimizedToTray = settings.StartMinimizedToTray;
        CloseAction = settings.CloseAction;
        _initializing = true;
        try { ShowFullEmailAddresses = settings.ShowFullEmailAddresses; }
        finally { _initializing = false; }
        TrackCodex = settings.TrackCodex;
        TrackClaude = settings.TrackClaude;
        TrackAntigravity = settings.TrackAntigravity;
        AutoTrackNewAccounts = settings.AutoTrackNewAccounts;
        Theme = settings.Theme;
        AccountSort = AccountSortModes.Normalize(settings.AccountSort);
        SelectedLanguage = settings.Language == "ru-RU" ? "Русский" : "English";
        L10n.Apply(SelectedLanguage);
        NotifyLanguageChanged();
        _themes.Apply(Theme);
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(GeneralSettingsText));
        OnPropertyChanged(nameof(WindowsIntegrationTitle));
        OnPropertyChanged(nameof(StartWithWindowsText));
        OnPropertyChanged(nameof(StartMinimizedToTrayText));
        OnPropertyChanged(nameof(CloseActionText));
        OnPropertyChanged(nameof(CloseOptions));
        OnPropertyChanged(nameof(CloseAction));
        OnPropertyChanged(nameof(PrivacySettingsTitle));
        OnPropertyChanged(nameof(ShowFullEmailAddressesText));
        OnPropertyChanged(nameof(ShowFullEmailAddressesHelpText));
        OnPropertyChanged(nameof(ApplicationText));
        OnPropertyChanged(nameof(LanguageText));
        OnPropertyChanged(nameof(AccountSortText));
        OnPropertyChanged(nameof(SortOptions));
        OnPropertyChanged(nameof(AccountSort));
        OnPropertyChanged(nameof(SystemThemeText));
        OnPropertyChanged(nameof(AppearanceText));
        OnPropertyChanged(nameof(DarkText));
        OnPropertyChanged(nameof(LightText));
        OnPropertyChanged(nameof(SelectedText));
        OnPropertyChanged(nameof(LaunchAfterText));
        OnPropertyChanged(nameof(SavedImmediatelyText));
        OnPropertyChanged(nameof(TraySettingsText));
        OnPropertyChanged(nameof(TraySettingsHelp));
        OnPropertyChanged(nameof(SkydiveText));
        OnPropertyChanged(nameof(SkydiveHelp));
        OnPropertyChanged(nameof(TrayCodexText));
        OnPropertyChanged(nameof(TrayClaudeText));
        OnPropertyChanged(nameof(TrayAntigravityText));
        OnPropertyChanged(nameof(TrayAntigravityGeminiText));
        OnPropertyChanged(nameof(TrayAntigravityClaudeText));
        OnPropertyChanged(nameof(TrayPerAccountHelp));
        OnPropertyChanged(nameof(TrackingSettingsTitle));
        OnPropertyChanged(nameof(AutoTrackText));
        OnPropertyChanged(nameof(AutoTrackHelp));
        OnPropertyChanged(nameof(TrackingSettingsHelp));
        OnPropertyChanged(nameof(TrackCodexText));
        OnPropertyChanged(nameof(TrackClaudeText));
        OnPropertyChanged(nameof(TrackAntigravityText));
        OnPropertyChanged(nameof(SettingsText));
        OnPropertyChanged(nameof(AboutText));
        OnPropertyChanged(nameof(SettingsTitle));
        OnPropertyChanged(nameof(AccountsText));
    }

    public async Task SetCloseActionAsync(WindowCloseAction action)
    {
        if (action == CloseAction) return;
        var saved = await _repository.GetSettingsAsync();
        await _repository.SaveSettingsAsync(saved with { CloseAction = action });
        CloseAction = action;
    }

    public async Task SetThemeAsync(string mode, Func<AppSettings> getSettings)
    {
        Theme = mode;
        _themes.Apply(Theme);
        await _repository.SaveSettingsAsync(getSettings());
        _setStatusMessage?.Invoke(T("Тема сохранена", "Theme saved"));
    }

    public async Task SaveGeneralSettingsAsync(Func<AppSettings> getSettings)
    {
        WindowsAutostartManager.SetAutostart(StartWithWindows, StartMinimizedToTray);
        await _repository.SaveSettingsAsync(getSettings());
        _themes.Apply(Theme);
        _setStatusMessage?.Invoke(T("Настройки сохранены", "Settings saved"));
    }

    public bool IsTracked(AccountProvider provider) => provider switch
    {
        AccountProvider.Codex => TrackCodex,
        AccountProvider.Claude => TrackClaude,
        AccountProvider.Antigravity => TrackAntigravity,
        _ => true
    };

    public AccountProvider? FirstTrackedProvider() =>
        new[] { AccountProvider.Codex, AccountProvider.Claude, AccountProvider.Antigravity }
            .Cast<AccountProvider?>()
            .FirstOrDefault(x => IsTracked(x!.Value));

    private string T(string ru, string en) => SelectedLanguage == "English" ? en : ru;
}
