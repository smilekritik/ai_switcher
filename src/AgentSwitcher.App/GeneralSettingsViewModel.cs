using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.App;

public sealed partial class GeneralSettingsViewModel : ObservableObject
{
    private readonly IProfileRepository _repository;
    private readonly ThemeService _themes;
    private readonly Action<string>? _setStatusMessage;

    public IReadOnlyList<string> LanguageOptions { get; } = ["English", "Русский"];
    public ObservableCollection<string> SortOptions { get; } = ["Рекомендованные", "По имени", "Недавно использованные", "По остатку"];

    [ObservableProperty] private string codexHome = "";
    [ObservableProperty] private bool launchAfterSwitch = true;
    [ObservableProperty] private bool trayShowCodex = true;
    [ObservableProperty] private bool trayShowClaude = true;
    [ObservableProperty] private bool trayShowAntigravity = true;
    [ObservableProperty] private bool trayAntigravityShowGemini = true;
    [ObservableProperty] private bool trayAntigravityShowClaude;
    [ObservableProperty] private bool isDarkTheme = true;
    [ObservableProperty] private string accountSort = "Рекомендованные";
    [ObservableProperty] private string selectedLanguage = "English";
    [ObservableProperty] private bool startWithWindows;
    [ObservableProperty] private bool startMinimizedToTray;
    [ObservableProperty] private bool minimizeToTrayOnClose = true;
    [ObservableProperty] private bool showFullEmailAddresses;
    [ObservableProperty] private bool trackCodex = true;
    [ObservableProperty] private bool trackClaude = true;
    [ObservableProperty] private bool trackAntigravity = true;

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
        if (SettingsChanged is not null)
            _ = SettingsChanged.Invoke();
    }

    public string GeneralSettingsText => T("Общие", "General");
    public string WindowsIntegrationTitle => T("Интеграция с Windows", "Windows Integration");
    public string StartWithWindowsText => T("Запускать вместе с Windows", "Start with Windows");
    public string StartMinimizedToTrayText => T("Запускать свёрнутым в системный трей", "Start minimized to system tray");
    public string MinimizeToTrayOnCloseText => T("Сворачивать в трей при закрытии окна (крестик)", "Minimize to tray when closing window (X)");
    public string PrivacySettingsTitle => T("Конфиденциальность", "Privacy");
    public string ShowFullEmailAddressesText => T("Показывать полные email-адреса", "Show full email addresses");
    public string ShowFullEmailAddressesHelpText => T("Когда отключено, email-адреса маскируются в интерфейсе.", "When disabled, email addresses are masked in the interface.");
    public string ApplicationText => T("Приложение", "Application");
    public string LanguageText => T("Язык интерфейса", "Application language");
    public string AppearanceText => T("Оформление", "Appearance");
    public string DarkText => T("Тёмная", "Dark");
    public string LightText => T("Светлая", "Light");
    public string SelectedText => T("✓ Выбрано", "✓ Selected");
    public string LaunchAfterText => T("Запускать приложение после переключения", "Launch app after switching");
    public string SavedImmediatelyText => T("Настройка сохраняется сразу", "Applied immediately");
    public string TraySettingsText => T("Системный трей", "System tray");
    public string TraySettingsHelp => T("Выберите, какие разделы и аккаунты показывать в меню трея. API-профили туда не добавляются.", "Choose which sections and accounts appear in the tray menu. API profiles are never added there.");
    public string TrayCodexText => T("Показывать Codex", "Show Codex");
    public string TrayClaudeText => T("Показывать Claude", "Show Claude");
    public string TrayAntigravityText => T("Показывать Antigravity IDE", "Show Antigravity IDE");
    public string TrayAntigravityGeminiText => T("Модели Gemini (5ч / 7д)", "Gemini models (5h / 7d)");
    public string TrayAntigravityClaudeText => T("Модели Claude / GPT (5ч / 7д)", "Claude / GPT models (5h / 7d)");
    public string TrayPerAccountHelp => T(
        "Видимость Gemini и Claude настраивается отдельно в меню ⋮ каждого аккаунта Antigravity IDE.",
        "Configure Gemini and Claude visibility from each Antigravity IDE account's ⋮ menu.");
    public string TrackingSettingsTitle => T("Отслеживание провайдеров", "Provider tracking");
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
        TrayShowCodex = settings.TrayShowCodex;
        TrayShowClaude = settings.TrayShowClaude;
        TrayShowAntigravity = settings.TrayShowAntigravity;
        TrayAntigravityShowGemini = settings.TrayAntigravityShowGemini;
        TrayAntigravityShowClaude = settings.TrayAntigravityShowClaude;
        StartWithWindows = settings.StartWithWindows || WindowsAutostartManager.IsAutostartEnabled();
        StartMinimizedToTray = settings.StartMinimizedToTray;
        MinimizeToTrayOnClose = settings.MinimizeToTrayOnClose;
        ShowFullEmailAddresses = settings.ShowFullEmailAddresses;
        TrackCodex = settings.TrackCodex;
        TrackClaude = settings.TrackClaude;
        TrackAntigravity = settings.TrackAntigravity;
        IsDarkTheme = settings.Theme != "Light";
        AccountSort = FromSortSetting(settings.AccountSort);
        SelectedLanguage = settings.Language == "ru-RU" ? "Русский" : "English";
        L10n.Apply(SelectedLanguage);
        RebuildSortOptions(settings.AccountSort);
        _themes.Apply(IsDarkTheme ? "Dark" : "Light");
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(GeneralSettingsText));
        OnPropertyChanged(nameof(WindowsIntegrationTitle));
        OnPropertyChanged(nameof(StartWithWindowsText));
        OnPropertyChanged(nameof(StartMinimizedToTrayText));
        OnPropertyChanged(nameof(MinimizeToTrayOnCloseText));
        OnPropertyChanged(nameof(PrivacySettingsTitle));
        OnPropertyChanged(nameof(ShowFullEmailAddressesText));
        OnPropertyChanged(nameof(ShowFullEmailAddressesHelpText));
        OnPropertyChanged(nameof(ApplicationText));
        OnPropertyChanged(nameof(LanguageText));
        OnPropertyChanged(nameof(AppearanceText));
        OnPropertyChanged(nameof(DarkText));
        OnPropertyChanged(nameof(LightText));
        OnPropertyChanged(nameof(SelectedText));
        OnPropertyChanged(nameof(LaunchAfterText));
        OnPropertyChanged(nameof(SavedImmediatelyText));
        OnPropertyChanged(nameof(TraySettingsText));
        OnPropertyChanged(nameof(TraySettingsHelp));
        OnPropertyChanged(nameof(TrayCodexText));
        OnPropertyChanged(nameof(TrayClaudeText));
        OnPropertyChanged(nameof(TrayAntigravityText));
        OnPropertyChanged(nameof(TrayAntigravityGeminiText));
        OnPropertyChanged(nameof(TrayAntigravityClaudeText));
        OnPropertyChanged(nameof(TrayPerAccountHelp));
        OnPropertyChanged(nameof(TrackingSettingsTitle));
        OnPropertyChanged(nameof(TrackingSettingsHelp));
        OnPropertyChanged(nameof(TrackCodexText));
        OnPropertyChanged(nameof(TrackClaudeText));
        OnPropertyChanged(nameof(TrackAntigravityText));
        OnPropertyChanged(nameof(SettingsText));
        OnPropertyChanged(nameof(AboutText));
        OnPropertyChanged(nameof(SettingsTitle));
        OnPropertyChanged(nameof(AccountsText));
    }

    public async Task SetThemeAsync(bool dark, Func<AppSettings> getSettings)
    {
        IsDarkTheme = dark;
        _themes.Apply(dark ? "Dark" : "Light");
        await _repository.SaveSettingsAsync(getSettings());
        _setStatusMessage?.Invoke(dark ? T("Включена тёмная тема", "Dark theme enabled") : T("Включена светлая тема", "Light theme enabled"));
    }

    public async Task SaveGeneralSettingsAsync(Func<AppSettings> getSettings)
    {
        WindowsAutostartManager.SetAutostart(StartWithWindows, StartMinimizedToTray);
        await _repository.SaveSettingsAsync(getSettings());
        _themes.Apply(IsDarkTheme ? "Dark" : "Light");
        _setStatusMessage?.Invoke(T("Настройки сохранены", "Settings saved"));
    }

    public void RebuildSortOptions(string selectedSetting)
    {
        SortOptions.Clear();
        foreach (var item in new[] { T("Рекомендованные", "Recommended"), T("По имени", "Name"), T("Недавно использованные", "Recently used"), T("По остатку", "Remaining usage") })
            SortOptions.Add(item);
        AccountSort = FromSortSetting(selectedSetting);
    }

    public string FromSortSetting(string value) => value switch
    {
        "Name" => T("По имени", "Name"),
        "Recent" => T("Недавно использованные", "Recently used"),
        "Remaining" => T("По остатку", "Remaining usage"),
        _ => T("Рекомендованные", "Recommended")
    };

    public static string ToSortSetting(string value) => value switch
    {
        "По имени" or "Name" => "Name",
        "Недавно использованные" or "Recently used" => "Recent",
        "По остатку" or "Remaining usage" => "Remaining",
        _ => "Recommended"
    };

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
