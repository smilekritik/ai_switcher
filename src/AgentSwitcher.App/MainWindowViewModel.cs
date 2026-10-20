using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.App;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private double _windowWidth = 1120;
    private double _windowHeight = 760;
    private readonly IProfileRepository _repository;
    private readonly IUsageRefreshService _usageRefresh;
    private readonly ThemeService _themes;
    private readonly ICredentialStoreConfigurator _credentialStore;
    private readonly IAutoFailoverService? _autoFailover;

    public ProviderAccountsViewModel ProviderAccounts { get; }
    public ApiConnectionsViewModel ApiConnectionsVm { get; }
    public NotificationsSettingsViewModel Notifications { get; }
    public AutomationSettingsViewModel Automation { get; }
    public DataSettingsViewModel Data { get; }
    public AdvancedSettingsViewModel Advanced { get; }
    public GeneralSettingsViewModel GeneralSettings { get; }
    public AnalyticsViewModel Analytics { get; }
    public StatisticsViewModel Statistics { get; }

    // Top-Level Window & Navigation State
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private bool showSettings;
    [ObservableProperty] private bool showApi;
    [ObservableProperty] private bool showAnalytics;
    [ObservableProperty] private bool showStatistics;
    [ObservableProperty] private string statusMessage = "Ready";

    public bool ShowAccounts => !ShowSettings && !ShowApi && !ShowAnalytics && !ShowStatistics;

    partial void OnShowSettingsChanged(bool value) => OnPropertyChanged(nameof(ShowAccounts));
    partial void OnShowApiChanged(bool value) => OnPropertyChanged(nameof(ShowAccounts));
    partial void OnShowAnalyticsChanged(bool value) => OnPropertyChanged(nameof(ShowAccounts));
    partial void OnShowStatisticsChanged(bool value) => OnPropertyChanged(nameof(ShowAccounts));

    private bool _refreshedSubscribed;
    private bool _shuttingDown;
    private DispatcherTimer? _tickTimer;
    private volatile bool _windowVisible = true;
    private volatile bool _reloadPending;
    private int _backgroundReloadQueued;

    public MainWindowViewModel(
        IProfileRepository repository,
        ICredentialVault vault,
        IAccountSwitchService switcher,
        IUsageRefreshService usageRefresh,
        IMigrationService migration,
        ICredentialStoreConfigurator credentialStore,
        ICodexProcessService processes,
        IClaudeSessionService claude,
        IAntigravitySessionService antigravity,
        IApiConnectionService apiConnections,
        INotificationSettingsRepository notificationSettings,
        INotificationSecretStore notificationSecrets,
        INotificationDispatcher notificationDispatcher,
        INotificationEventDetector notificationDetector,
        ThemeService themes,
        IProfilePackageService packageService,
        IStateSyncService stateSync,
        ILiveSessionDetector liveSessionDetector,
        AppPaths paths,
        IProfileIdentityService? identityService = null,
        IAutoFailoverService? autoFailover = null,
        ICodexResetCreditService? resetCredits = null)
    {
        _repository = repository;
        _usageRefresh = usageRefresh;
        _themes = themes;
        _credentialStore = credentialStore;
        _autoFailover = autoFailover;

        GeneralSettings = new GeneralSettingsViewModel(repository, themes, msg => StatusMessage = msg);
        Analytics = new AnalyticsViewModel(repository);
        Statistics = new StatisticsViewModel(repository);
        Notifications = new NotificationsSettingsViewModel(
            notificationSettings,
            notificationSecrets,
            notificationDispatcher,
            msg => StatusMessage = msg,
            busy => IsBusy = busy);
        Automation = new AutomationSettingsViewModel(
            repository,
            () => CurrentSettings);
        Data = new DataSettingsViewModel(
            repository,
            migration,
            credentialStore,
            switcher,
            packageService,
            msg => StatusMessage = msg,
            busy => IsBusy = busy);
        Advanced = new AdvancedSettingsViewModel(
            repository,
            paths,
            credentialStore,
            msg => StatusMessage = msg,
            busy => IsBusy = busy);
        ApiConnectionsVm = new ApiConnectionsViewModel(
            apiConnections,
            repository,
            notificationDispatcher,
            notificationDetector,
            processes,
            claude,
            antigravity,
            msg => StatusMessage = msg,
            busy => IsBusy = busy);
        ProviderAccounts = new ProviderAccountsViewModel(
            repository,
            vault,
            switcher,
            usageRefresh,
            processes,
            claude,
            antigravity,
            apiConnections,
            notificationDispatcher,
            notificationDetector,
            liveSessionDetector,
            stateSync,
            () => GeneralSettings.ShowFullEmailAddresses,
            () => GeneralSettings.LaunchAfterSwitch,
            msg => StatusMessage = msg,
            busy => IsBusy = busy,
            () => Automation.CancelAutoFailover(),
            () => Data.ReloadHistoryAsync(),
            identityService,
            resetCredits);

        // Wire up cross-feature event subscriptions
        GeneralSettings.ShowFullEmailAddressesChanged += _ => ProviderAccounts.UpdateEmailMasking();
        GeneralSettings.SettingsChanged += async () => await _repository.SaveSettingsAsync(CurrentSettings());
        Automation.SettingsChanged += async () => await _repository.SaveSettingsAsync(CurrentSettings());
    }

    public MainWindowViewModel(
        IProfileRepository repository,
        IUsageRefreshService usageRefresh,
        ThemeService themes,
        ICredentialStoreConfigurator credentialStore,
        ProviderAccountsViewModel providerAccounts,
        ApiConnectionsViewModel apiConnections,
        NotificationsSettingsViewModel notifications,
        AutomationSettingsViewModel automation,
        DataSettingsViewModel data,
        GeneralSettingsViewModel generalSettings,
        AnalyticsViewModel analytics,
        AdvancedSettingsViewModel? advanced = null,
        IAutoFailoverService? autoFailover = null,
        StatisticsViewModel? statistics = null)
    {
        _repository = repository;
        _usageRefresh = usageRefresh;
        _themes = themes;
        _credentialStore = credentialStore;
        _autoFailover = autoFailover;

        ProviderAccounts = providerAccounts;
        ApiConnectionsVm = apiConnections;
        Notifications = notifications;
        Automation = automation;
        Data = data;
        GeneralSettings = generalSettings;
        Analytics = analytics;
        Statistics = statistics ?? new StatisticsViewModel(repository);
        Advanced = advanced ?? new AdvancedSettingsViewModel(repository, AppPaths.ForCurrentUser(), credentialStore);

        GeneralSettings.ShowFullEmailAddressesChanged += _ => ProviderAccounts.UpdateEmailMasking();
        GeneralSettings.SettingsChanged += async () => await _repository.SaveSettingsAsync(CurrentSettings());
        Automation.SettingsChanged += async () => await _repository.SaveSettingsAsync(CurrentSettings());
    }

    // Lifecycle
    public async Task LoadAsync()
    {
        if (!_refreshedSubscribed)
        {
            _refreshedSubscribed = true;
            _usageRefresh.Refreshed += OnBackgroundRefreshed;
        }
        if (_tickTimer is null)
        {
            _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _tickTimer.Tick += OnUiTick;
            _tickTimer.Start();
        }

        IsBusy = true;
        StatusMessage = T("Загрузка профилей...", "Loading profiles...");
        try
        {
            await _repository.InitializeAsync();
            var settings = await _repository.GetSettingsAsync();
            _windowWidth = settings.WindowWidth;
            _windowHeight = settings.WindowHeight;
            GeneralSettings.Initialize(settings);
            Data.Initialize();
            Automation.Initialize(settings);
            Notifications.InitializeDesktop(settings);
            await Notifications.LoadAsync();

            _themes.Apply(settings.Theme);
            L10n.Apply(settings.Language);

            await ProviderAccounts.ReloadProfilesAsync();
            _ = ProviderAccounts.TryRefreshDueIdentitiesAsync();
            await ApiConnectionsVm.ReloadApiConnectionsAsync();
            await ApiConnectionsVm.ReloadOfficialApiUsageAsync(ProviderAccounts.SelectedProvider);
            ProviderAccounts.OfficialApiUsageText = ApiConnectionsVm.OfficialApiUsageText;
            await Data.ReloadHistoryAsync();
            StatusMessage = "Ready";
        }
        catch (Exception ex)
        {
            StatusMessage = T("Ошибка загрузки: ", "Load error: ") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void Shutdown()
    {
        _shuttingDown = true;
        if (_tickTimer is not null)
        {
            _tickTimer.Stop();
            _tickTimer.Tick -= OnUiTick;
            _tickTimer = null;
        }
        if (_refreshedSubscribed)
        {
            _refreshedSubscribed = false;
            _usageRefresh.Refreshed -= OnBackgroundRefreshed;
        }
    }

    private void OnUiTick(object? sender, EventArgs e)
    {
        if (_shuttingDown) return;
        ProviderAccounts.OnUiTick(_shuttingDown);
    }

    // Pause the per-second-ish UI tick while the window is hidden in the tray: its only work is
    // refreshing on-screen countdown labels and spotting elapsed quota resets, neither of which is
    // visible in the tray. Background refresh/failover stay on the NotificationMonitor, so nothing
    // functional depends on this timer running while hidden. On restore we tick once so labels are
    // current immediately instead of after the next interval.
    public void SetWindowVisible(bool visible)
    {
        _windowVisible = visible;
        if (_shuttingDown || _tickTimer is null) return;
        if (visible)
        {
            if (_reloadPending)
            {
                _reloadPending = false;
                OnBackgroundRefreshed();
            }
            if (!_tickTimer.IsEnabled)
            {
                _tickTimer.Start();
                OnUiTick(null, EventArgs.Empty);
            }
        }
        else
        {
            _tickTimer.Stop();
        }
    }

    private void OnBackgroundRefreshed()
    {
        if (_shuttingDown) return;
        // Background refreshes keep running while the window sits in the tray; rebuilding the
        // hidden account list each time is wasted work, so defer it until the window is shown.
        // The tray menu reads its own data when it opens.
        if (!_windowVisible)
        {
            _reloadPending = true;
            return;
        }
        try
        {
            var app = System.Windows.Application.Current;
            if (app?.Dispatcher is not null && !app.Dispatcher.HasShutdownStarted && !app.Dispatcher.HasShutdownFinished)
            {
                // Several refreshes can land back to back (a full cycle plus per-reset refreshes);
                // coalesce them into one queued reload instead of rebuilding the list for each.
                if (Interlocked.Exchange(ref _backgroundReloadQueued, 1) == 1) return;
                app.Dispatcher.BeginInvoke(DispatcherPriority.Background, async () =>
                {
                    Interlocked.Exchange(ref _backgroundReloadQueued, 0);
                    try
                    {
                        ProviderAccounts.LastUpdatedText = T("Данные обновлены: ", "Updated: ") + DateTime.Now.ToString("HH:mm");
                        _ = ProviderAccounts.TryRefreshDueIdentitiesAsync();
                        await ProviderAccounts.ReloadProfilesAsync();
                        await ApiConnectionsVm.ReloadOfficialApiUsageAsync(ProviderAccounts.SelectedProvider);
                        ProviderAccounts.OfficialApiUsageText = ApiConnectionsVm.OfficialApiUsageText;
                        await Data.ReloadHistoryAsync();
                    }
                    catch
                    {
                        // A failed background reload must not surface as an interface error dialog;
                        // the next refresh or user action reloads again.
                    }
                });
            }
            else
            {
                ProviderAccounts.LastUpdatedText = T("Данные обновлены: ", "Updated: ") + DateTime.Now.ToString("HH:mm");
            }
        }
        catch { }
    }

    public async Task RefreshAllAsync()
    {
        IsBusy = true;
        StatusMessage = T("Обновляем лимиты...", "Refreshing usage...");
        try
        {
            // Blocking SQLite/vault/session-file work runs before the first network await.
            await Task.Run(() => _usageRefresh.RefreshAllAsync());
            await ApiConnectionsVm.RefreshAllGatewaysAsync();
            await ProviderAccounts.TouchLiveProfilesAsync();
            ProviderAccounts.LastUpdatedText = T("Данные обновлены: ", "Updated: ") + DateTime.Now.ToString("HH:mm");
            StatusMessage = T("Лимиты обновлены", "Usage updated");
            await ProviderAccounts.ReloadProfilesAsync();
            await ApiConnectionsVm.ReloadOfficialApiUsageAsync(ProviderAccounts.SelectedProvider);
            ProviderAccounts.OfficialApiUsageText = ApiConnectionsVm.OfficialApiUsageText;
            if (ShowAnalytics) await Analytics.LoadAsync();
            if (ShowStatistics) await Statistics.LoadAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = T("Не удалось обновить лимиты: ", "Could not refresh usage: ") + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    // Navigation & Page Switching
    public async Task SetProviderAsync(AccountProvider provider)
    {
        ShowApi = false;
        ShowSettings = false;
        ShowAnalytics = false;
        ShowStatistics = false;
        OnPropertyChanged(nameof(ShowAccounts));

        await ProviderAccounts.SetProviderAsync(provider);
        await ApiConnectionsVm.ReloadOfficialApiUsageAsync(provider);
        ProviderAccounts.OfficialApiUsageText = ApiConnectionsVm.OfficialApiUsageText;
    }

    public async Task ShowApiAsync()
    {
        ShowSettings = false;
        ShowAnalytics = false;
        ShowStatistics = false;
        ShowApi = true;
        OnPropertyChanged(nameof(ShowAccounts));
        await ApiConnectionsVm.ReloadApiConnectionsAsync();
        StatusMessage = T("API-профили не показываются в трее", "API profiles are not shown in the tray");
    }

    public void ShowSettingsPage()
    {
        ShowApi = false;
        ShowAnalytics = false;
        ShowStatistics = false;
        ShowSettings = true;
        OnPropertyChanged(nameof(ShowAccounts));
    }

    public void ShowApiPage() => _ = ShowApiAsync();

    public void ShowAnalyticsPage()
    {
        ShowSettings = false;
        ShowApi = false;
        ShowStatistics = false;
        ShowAnalytics = true;
        OnPropertyChanged(nameof(ShowAccounts));
        _ = Analytics.LoadAsync();
    }

    public void ShowStatisticsPage()
    {
        ShowSettings = false;
        ShowApi = false;
        ShowAnalytics = false;
        ShowStatistics = true;
        OnPropertyChanged(nameof(ShowAccounts));
        _ = Statistics.LoadAsync();
    }

    // Settings Coordination
    public async Task SetLanguageAsync(string language)
    {
        var sortSetting = GeneralSettingsViewModel.ToSortSetting(GeneralSettings.AccountSort);
        GeneralSettings.SelectedLanguage = language;
        L10n.Apply(language);

        GeneralSettings.NotifyLanguageChanged();
        GeneralSettings.RebuildSortOptions(sortSetting);
        Analytics.NotifyLanguageChanged();
        Statistics.NotifyLanguageChanged();
        Automation.NotifyLanguageChanged();
        Notifications.NotifyLanguageChanged();
        Data.NotifyLanguageChanged();
        Advanced.NotifyLanguageChanged();
        ProviderAccounts.NotifyLanguageChanged();
        ApiConnectionsVm.NotifyLanguageChanged();

        await _repository.SaveSettingsAsync(CurrentSettings());
        await ProviderAccounts.ReloadProfilesAsync();
        await ApiConnectionsVm.ReloadApiConnectionsAsync();
        await ApiConnectionsVm.ReloadOfficialApiUsageAsync(ProviderAccounts.SelectedProvider);
        await Data.ReloadHistoryAsync();
        StatusMessage = T("Язык интерфейса изменён", "Interface language changed");
    }

    public async Task SaveSettingsAsync() => await _repository.SaveSettingsAsync(CurrentSettings());

    public (double Width, double Height) SavedWindowSize => (_windowWidth, _windowHeight);

    public async Task SaveWindowSizeAsync(double width, double height)
    {
        if (width < 920 || height < 620) return;
        _windowWidth = width;
        _windowHeight = height;
        await _repository.SaveSettingsAsync(CurrentSettings());
    }

    public void CancelAutoFailover()
    {
        Automation.CancelAutoFailover();
        StatusMessage = T("Авто-переключение отменено (пауза 15 мин)", "Auto-Failover cancelled (15 min cooldown)");
    }

    public AppSettings CurrentSettings() => new(
        GeneralSettings.CodexHome,
        GeneralSettings.IsDarkTheme ? "Dark" : "Light",
        GeneralSettings.LaunchAfterSwitch,
        "Detailed",
        GeneralSettingsViewModel.ToSortSetting(GeneralSettings.AccountSort),
        GeneralSettings.SelectedLanguage == "English" ? "en-US" : "ru-RU",
        GeneralSettings.TrayShowCodex,
        GeneralSettings.TrayShowClaude,
        GeneralSettings.TrayShowAntigravity,
        GeneralSettings.TrayAntigravityShowGemini,
        GeneralSettings.TrayAntigravityShowClaude,
        Automation.AutoFailoverEnabled,
        Automation.AutoFailoverPolicy,
        Automation.AutoFailoverThreshold,
        Automation.AutoFailoverCodex,
        Automation.AutoFailoverClaude,
        Automation.AutoFailoverAntigravity,
        Automation.AutoRefreshEnabled,
        Automation.AutoRefreshIntervalMinutes,
        GeneralSettings.StartWithWindows,
        GeneralSettings.StartMinimizedToTray,
        GeneralSettings.MinimizeToTrayOnClose,
        GeneralSettings.ShowFullEmailAddresses,
        Analytics.SelectedRange,
        Analytics.SelectedProvider,
        Analytics.SelectedAccount,
        "",
        Automation.QuietHoursEnabled,
        Automation.QuietHoursStart,
        Automation.QuietHoursEnd,
        Automation.QuietHoursAllowCritical,
        Automation.ContinueConversationAfterFailover,
        Automation.ContinueConversationCodex,
        Automation.ContinueConversationClaude,
        false,
        Automation.ContinueConversationPrompt,
        _windowWidth,
        _windowHeight,
        GeneralSettings.TrackCodex,
        GeneralSettings.TrackClaude,
        GeneralSettings.TrackAntigravity,
        Notifications.DesktopNotifyScheduledReset,
        Notifications.DesktopNotifyUnscheduledReset,
        Notifications.DesktopNotifyResetCredit,
        Notifications.DesktopNotifyScheduledResetWeekly,
        Notifications.DesktopNotifyUnscheduledResetWeekly);

    private string T(string ru, string en) => GeneralSettings.SelectedLanguage == "English" ? en : ru;

    // Service Accessors for App, Dialogs, and Tray
    public IProfileRepository Repository => _repository;
    public IAccountSwitchService Switcher => ProviderAccounts.Switcher;
    public ICodexProcessService Processes => ProviderAccounts.Processes;
    public IClaudeSessionService Claude => ProviderAccounts.Claude;
    public IAntigravitySessionService Antigravity => ProviderAccounts.Antigravity;
    public IApiConnectionService ApiConnectionService => ApiConnectionsVm.Service;
    public IProfilePackageService PackageService => Data.PackageService;
    public ILiveSessionDetector LiveDetector => ProviderAccounts.LiveDetector;
}
