using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace AgentSwitcher.App;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private readonly Forms.NotifyIcon _trayIcon;
    private readonly Forms.ContextMenuStrip _trayMenu;
    private readonly Drawing.Icon _trayDrawingIcon;
    private readonly INotificationMonitor _notificationMonitor;
    private bool _settingsLoaded;
    private bool _trayHintShown;
    private bool _preventTrayMenuClose;
    private bool _isTrayRefreshing;
    private readonly System.Windows.Threading.DispatcherTimer _windowSizeSaveTimer;

    public MainWindow(MainWindowViewModel viewModel, INotificationMonitor notificationMonitor)
    {
        InitializeComponent();
        WindowTheme.Attach(this);
        _viewModel = viewModel;
        _notificationMonitor = notificationMonitor;
        _windowSizeSaveTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(650)
        };
        _windowSizeSaveTimer.Tick += async (_, _) =>
        {
            _windowSizeSaveTimer.Stop();
            if (_settingsLoaded && WindowState == WindowState.Normal)
                await _viewModel.SaveWindowSizeAsync(ActualWidth, ActualHeight);
        };
        DataContext = viewModel;
        _trayMenu = CreateTrayMenu();
        _trayDrawingIcon = CreateTrayIcon();
        _trayIcon = new Forms.NotifyIcon { Icon = _trayDrawingIcon, Text = "Agent Switcher", Visible = true, ContextMenuStrip = _trayMenu };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) HideToTray(); };
        SizeChanged += (_, _) =>
        {
            if (!_settingsLoaded || WindowState != WindowState.Normal) return;
            _windowSizeSaveTimer.Stop();
            _windowSizeSaveTimer.Start();
        };
        Closing += (_, e) =>
        {
            _windowSizeSaveTimer.Stop();
            if (_settingsLoaded && WindowState == WindowState.Normal)
                _ = _viewModel.SaveWindowSizeAsync(ActualWidth, ActualHeight);
            _viewModel.Shutdown();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayDrawingIcon.Dispose();
            // Fire-and-forget: blocking the UI thread here (GetResult) deadlocks with an
            // in-flight switch/refresh whose awaited continuations need this same thread,
            // which froze the app when Quit was pressed mid-operation. The monitor is a
            // background loop and process exit tears it down anyway.
            _ = _notificationMonitor.StopAsync();
        };
        UpdateNavigation();
        Loaded += async (_, _) =>
        {
            await EnsureInitializedAsync();
            var savedSize = _viewModel.SavedWindowSize;
            Width = Math.Min(Math.Max(MinWidth, savedSize.Width), SystemParameters.WorkArea.Width);
            Height = Math.Min(Math.Max(MinHeight, savedSize.Height), SystemParameters.WorkArea.Height);
            _settingsLoaded = true;
        };
        PreviewKeyDown += (_, e) => HandleGlobalShortcuts(e);
        LocalNotificationFeed.Published += OnLocalNotifications;
        Closed += (_, _) => LocalNotificationFeed.Published -= OnLocalNotifications;
    }

    // Tray pop-ups for limit resets. Raised from the refresh thread, so marshal to the UI.
    private void OnLocalNotifications(IReadOnlyList<NotificationEvent> events)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var shown = NotificationResetMerger.Merge(events.Where(x => _viewModel.Notifications.IsDesktopEnabled(x.Type)).ToList());
            if (shown.Count == 0) return;
            // Free resets matter most; show the most important one when several arrive at once.
            var top = shown.OrderBy(x => x.Type switch
            {
                NotificationEventType.UnscheduledReset or NotificationEventType.UnscheduledResetWeekly => 0,
                NotificationEventType.ResetCreditAvailable => 1,
                _ => 2
            }).First();
            var lines = NotificationMessageFormatter.Format(top, L10n.IsEnglish, 250).Split(Environment.NewLine);
            var body = string.Join(Environment.NewLine, lines.Skip(1).Take(3).Select(x => x.Trim()));
            if (shown.Count > 1) body += Environment.NewLine + L10n.T($"и ещё событий: {shown.Count - 1}", $"and {shown.Count - 1} more");
            _trayIcon.ShowBalloonTip(6000, lines[0], body, Forms.ToolTipIcon.Info);
        });
    }

    private async void RedeemResetCredit_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccountRowViewModel row) return;
        var message = L10n.T(
            $"Активировать сохранённый ресет для «{row.Profile.DisplayName}»?\n\nСчётчики 5ч и недельного лимита будут обнулены сразу. Если лимиты и так полные, ресет не потратится.",
            $"Redeem a saved reset for “{row.Profile.DisplayName}”?\n\nThe 5h and weekly counters are cleared right away. If the limits are already full, the reset is not spent.");
        if (!AppDialog.ShowConfirm(message, L10n.T("Бесплатный ресет", "Free reset"), false, this)) return;
        var result = await _viewModel.ProviderAccounts.RedeemResetCreditAsync(row);
        if (result.Success) AppDialog.ShowInfo(result.Message, L10n.T("Бесплатный ресет", "Free reset"), this);
        else ShowError(result.Message);
    }

    private Task? _initializeTask;

    // Loads data and starts background monitoring exactly once. Called from Loaded, and directly
    // by App when starting minimized: a window that is never shown never raises Loaded, which
    // previously left auto-refresh, Auto-Failover and notifications stopped until it was opened.
    public Task EnsureInitializedAsync() => _initializeTask ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        await _viewModel.LoadAsync();
        if (!IsVisible) _viewModel.SetWindowVisible(false);
        await EnsureTrackedProviderSelectedAsync();
        UpdateNavigation();
        _notificationMonitor.Start();
        await _viewModel.RefreshAllAsync();
        await PopulateTrayMenuAsync(_trayMenu);
    }

    private void HandleGlobalShortcuts(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape && (_viewModel.ShowSettings || _viewModel.ShowApi || _viewModel.ShowAnalytics || _viewModel.ShowStatistics))
        {
            _ = _viewModel.SetProviderAsync(_viewModel.ProviderAccounts.SelectedProvider);
            UpdateNavigation();
            e.Handled = true;
            return;
        }

        // Do not intercept keyboard combinations when user is typing in text controls
        var focused = System.Windows.Input.Keyboard.FocusedElement;
        if (focused is System.Windows.Controls.TextBox or System.Windows.Controls.PasswordBox)
        {
            return;
        }

        var isCtrl = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == System.Windows.Input.ModifierKeys.Control;
        if (!isCtrl) return;

        switch (e.Key)
        {
            case System.Windows.Input.Key.D1 or System.Windows.Input.Key.NumPad1:
                if (!_viewModel.GeneralSettings.TrackCodex) break;
                _ = _viewModel.SetProviderAsync(AccountProvider.Codex);
                UpdateNavigation();
                e.Handled = true;
                break;
            case System.Windows.Input.Key.D2 or System.Windows.Input.Key.NumPad2:
                if (!_viewModel.GeneralSettings.TrackClaude) break;
                _ = _viewModel.SetProviderAsync(AccountProvider.Claude);
                UpdateNavigation();
                e.Handled = true;
                break;
            case System.Windows.Input.Key.D3 or System.Windows.Input.Key.NumPad3:
                if (!_viewModel.GeneralSettings.TrackAntigravity) break;
                _ = _viewModel.SetProviderAsync(AccountProvider.Antigravity);
                UpdateNavigation();
                e.Handled = true;
                break;
            case System.Windows.Input.Key.D4 or System.Windows.Input.Key.NumPad4:
                _ = _viewModel.ShowApiAsync();
                UpdateNavigation();
                e.Handled = true;
                break;
            case System.Windows.Input.Key.D5 or System.Windows.Input.Key.NumPad5:
                _viewModel.ShowAnalyticsPage();
                UpdateNavigation();
                e.Handled = true;
                break;
            case System.Windows.Input.Key.D6 or System.Windows.Input.Key.NumPad6:
                _viewModel.ShowStatisticsPage();
                UpdateNavigation();
                e.Handled = true;
                break;
            case System.Windows.Input.Key.OemComma:
                _viewModel.ShowSettingsPage();
                UpdateNavigation();
                e.Handled = true;
                break;
            case System.Windows.Input.Key.R:
                _ = _viewModel.RefreshAllAsync();
                e.Handled = true;
                break;
        }
    }

    private async void CodexNav_Click(object sender, RoutedEventArgs e) { await _viewModel.SetProviderAsync(AccountProvider.Codex); UpdateNavigation(); }
    private async void ClaudeNav_Click(object sender, RoutedEventArgs e) { await _viewModel.SetProviderAsync(AccountProvider.Claude); UpdateNavigation(); }
    private async void AntigravityNav_Click(object sender, RoutedEventArgs e) { await _viewModel.SetProviderAsync(AccountProvider.Antigravity); UpdateNavigation(); }
    private async void ApiNav_Click(object sender, RoutedEventArgs e) { await _viewModel.ShowApiAsync(); UpdateNavigation(); }
    // Show*Page already starts the page load; awaiting a second LoadAsync here ran every query twice.
    private void AnalyticsNav_Click(object sender, RoutedEventArgs e) { _viewModel.ShowAnalyticsPage(); UpdateNavigation(); }
    private void StatisticsNav_Click(object sender, RoutedEventArgs e) { _viewModel.ShowStatisticsPage(); UpdateNavigation(); }
    private void SettingsNav_Click(object sender, RoutedEventArgs e) { _viewModel.ShowSettingsPage(); UpdateNavigation(); }

    private async void ChartModeFull_Click(object sender, RoutedEventArgs e) => await _viewModel.Analytics.SetChartModeAsync("full");
    private async void ChartMode5h_Click(object sender, RoutedEventArgs e) => await _viewModel.Analytics.SetChartModeAsync("5h");
    private async void ChartModeAll_Click(object sender, RoutedEventArgs e) => await _viewModel.Analytics.SetChartModeAsync("all");

    private async void RefreshAnalytics_Click(object sender, RoutedEventArgs e) => await _viewModel.Analytics.LoadAsync();
    private async void Range24h_Click(object sender, RoutedEventArgs e) => await _viewModel.Analytics.SetRangeAsync("24h");
    private async void Range7d_Click(object sender, RoutedEventArgs e) => await _viewModel.Analytics.SetRangeAsync("7d");
    private async void Range30d_Click(object sender, RoutedEventArgs e) => await _viewModel.Analytics.SetRangeAsync("30d");
    private async void RangeAll_Click(object sender, RoutedEventArgs e) => await _viewModel.Analytics.SetRangeAsync("all");

    private async void ProviderAll_Click(object sender, RoutedEventArgs e) => await _viewModel.Analytics.SetProviderAsync("all");
    private async void ProviderCodex_Click(object sender, RoutedEventArgs e) => await _viewModel.Analytics.SetProviderAsync("Codex");
    private async void ProviderClaude_Click(object sender, RoutedEventArgs e) => await _viewModel.Analytics.SetProviderAsync("Claude");
    private async void ProviderAntigravity_Click(object sender, RoutedEventArgs e) => await _viewModel.Analytics.SetProviderAsync("Antigravity");

    private async void RefreshStatistics_Click(object sender, RoutedEventArgs e) => await _viewModel.Statistics.LoadAsync();
    private void StatsRange24h_Click(object sender, RoutedEventArgs e) => _viewModel.Statistics.SelectedRange = "24h";
    private void StatsRange7d_Click(object sender, RoutedEventArgs e) => _viewModel.Statistics.SelectedRange = "7d";
    private void StatsRange30d_Click(object sender, RoutedEventArgs e) => _viewModel.Statistics.SelectedRange = "30d";
    private void StatsRangeAll_Click(object sender, RoutedEventArgs e) => _viewModel.Statistics.SelectedRange = "all";

    private void StatsProviderAll_Click(object sender, RoutedEventArgs e) => _viewModel.Statistics.SelectedProvider = "all";
    private void StatsProviderCodex_Click(object sender, RoutedEventArgs e) => _viewModel.Statistics.SelectedProvider = "Codex";
    private void StatsProviderClaude_Click(object sender, RoutedEventArgs e) => _viewModel.Statistics.SelectedProvider = "Claude";
    private void StatsProviderAntigravity_Click(object sender, RoutedEventArgs e) => _viewModel.Statistics.SelectedProvider = "Antigravity";

    private async void AnalyticsAccount_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsLoaded && !_viewModel.Analytics.IsUpdatingDropdowns && (sender as ComboBox)?.SelectedItem is string account)
            await _viewModel.Analytics.SetAccountAsync(account);
    }

    private void ChartCanvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is FrameworkElement el)
        {
            var pos = e.GetPosition(el);
            _viewModel.Analytics.UpdateHover(pos.X, el.ActualWidth > 0 ? el.ActualWidth : 800);
        }
    }

    private void ChartCanvas_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _viewModel.Analytics.ClearHover();
    }

    private async void AutoRefreshInterval_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsLoaded && (sender as ComboBox)?.SelectedValue is int minutes)
        {
            _viewModel.Automation.AutoRefreshIntervalMinutes = minutes;
            await _viewModel.SaveSettingsAsync();
            _viewModel.Automation.RebuildAutoRefreshOptions();
        }
    }

    private async void AutoFailoverPolicy_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsLoaded)
        {
            await _viewModel.SaveSettingsAsync();
            _viewModel.Automation.RebuildAutoFailoverOptions();
        }
    }

    private async void AutoFailoverThreshold_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsLoaded)
        {
            await _viewModel.SaveSettingsAsync();
            _viewModel.Automation.RebuildAutoFailoverOptions();
        }
    }

    private void UpdateNavigation()
    {
        var active = (System.Windows.Media.Brush)FindResource("HoverBrush");
        var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var general = _viewModel.GeneralSettings;
        CodexNavButton.Visibility = general.TrackCodex ? Visibility.Visible : Visibility.Collapsed;
        ClaudeNavButton.Visibility = general.TrackClaude ? Visibility.Visible : Visibility.Collapsed;
        AntigravityNavButton.Visibility = general.TrackAntigravity ? Visibility.Visible : Visibility.Collapsed;
        ApplyNav(CodexNavButton, _viewModel.ShowAccounts && _viewModel.ProviderAccounts.IsCodexSelected, active, accent);
        ApplyNav(ClaudeNavButton, _viewModel.ShowAccounts && _viewModel.ProviderAccounts.IsClaudeSelected, active, accent);
        ApplyNav(AntigravityNavButton, _viewModel.ShowAccounts && _viewModel.ProviderAccounts.IsAntigravitySelected, active, accent);
        ApplyNav(ApiNavButton, _viewModel.ShowApi, active, accent);
        ApplyNav(AnalyticsNavButton, _viewModel.ShowAnalytics, active, accent);
        ApplyNav(StatisticsNavButton, _viewModel.ShowStatistics, active, accent);
        ApplyNav(SettingsNavButton, _viewModel.ShowSettings, active, accent);
    }

    public void RefreshThemeVisuals() => UpdateNavigation();

    // Keeps the accounts page off a provider whose tracking is disabled.
    private async Task EnsureTrackedProviderSelectedAsync()
    {
        var general = _viewModel.GeneralSettings;
        if (general.IsTracked(_viewModel.ProviderAccounts.SelectedProvider)) return;
        if (general.FirstTrackedProvider() is not { } provider) return;
        if (_viewModel.ShowAccounts) await _viewModel.SetProviderAsync(provider);
        else await _viewModel.ProviderAccounts.SetProviderAsync(provider);
    }

    private async void TrackingChanged_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.SaveSettingsAsync();
            await EnsureTrackedProviderSelectedAsync();
            UpdateNavigation();
            await PopulateTrayMenuAsync(_trayMenu);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void OfficialApi_Click(object sender, RoutedEventArgs e)
    {
        var kind = _viewModel.ProviderAccounts.IsCodexSelected ? ApiConnectionKind.OfficialOpenAi : ApiConnectionKind.OfficialAnthropic;
        var existing = (await _viewModel.ApiConnectionService.GetAllAsync()).FirstOrDefault(x => x.Kind == kind);
        var dialog = new ApiConnectionDialog(_viewModel.ApiConnectionService, kind, existing) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.SavedProfile is { } saved)
        {
            if (!ConfirmApiApply(saved.Targets)) return;
            try { await _viewModel.ApiConnectionsVm.ApplyOfficialApiAsync(saved); }
            catch (Exception ex) { ShowError(L10n.ApiMessage(ex.Message)); }
        }
    }

    private async void AddApi_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ApiConnectionDialog(_viewModel.ApiConnectionService, ApiConnectionKind.Gateway) { Owner = this };
        if (dialog.ShowDialog() == true) await _viewModel.ApiConnectionsVm.ReloadApiConnectionsAsync();
    }

    private async void ApplyApi_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ApiConnectionRowViewModel row) return;
        var dialog = new ApplyApiDialog(_viewModel.ApiConnectionsVm, row.Profile, ConfirmApiApply) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            await _viewModel.ApiConnectionsVm.ReloadApiConnectionsAsync();
            await _viewModel.ApiConnectionsVm.ReloadOfficialApiUsageAsync(_viewModel.ProviderAccounts.SelectedProvider);
            await _viewModel.ProviderAccounts.ReloadProfilesAsync();
            await _viewModel.Data.ReloadHistoryAsync();
        }
    }

    private async void TestApi_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ApiConnectionRowViewModel row) return;
        try
        {
            var result = await _viewModel.ApiConnectionsVm.TestApiAsync(row);
            AppDialog.ShowInfo(L10n.ApiMessage(result.Message), L10n.T("Проверка подключения", "Connection Test"), owner: this);
        }
        catch (Exception ex)
        {
            ShowError(L10n.ApiMessage(ex.Message));
        }
    }

    private bool ConfirmApiApply(ApiTarget targets)
    {
        var running = _viewModel.ApiConnectionsVm.GetRunningApiTargets(targets);
        if (running == ApiTarget.None) return true;
        var appList = new List<string>();
        if (running.HasFlag(ApiTarget.Codex)) appList.Add("Codex/ChatGPT");
        if (running.HasFlag(ApiTarget.Claude)) appList.Add("Claude");
        if (running.HasFlag(ApiTarget.Antigravity)) appList.Add("Antigravity IDE");
        var apps = string.Join(" " + L10n.T("и", "and") + " ", appList);
        var message = L10n.T($"Для применения API приложение принудительно закроет {apps}. Несохранённая работа может быть потеряна. Продолжить?", $"To apply the API connection, the app will forcibly close {apps}. Unsaved work may be lost. Continue?");
        return new SafeSwitchDialog(message) { Owner = this }.ShowDialog() == true;
    }

    private async void EditApi_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ApiConnectionRowViewModel row)
        {
            var dialog = new ApiConnectionDialog(_viewModel.ApiConnectionService, ApiConnectionKind.Gateway, row.Profile) { Owner = this };
            if (dialog.ShowDialog() == true) await _viewModel.ApiConnectionsVm.ReloadApiConnectionsAsync();
        }
    }

    private async void RefreshApiUsage_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ApiConnectionRowViewModel row)
        {
            try { await _viewModel.ApiConnectionsVm.RefreshApiUsageAsync(row); }
            catch (Exception ex) { ShowError(L10n.ApiMessage(ex.Message)); }
        }
    }

    private async void DeleteApi_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ApiConnectionRowViewModel row &&
            AppDialog.ShowConfirm(L10n.T($"Удалить API-профиль «{row.Profile.DisplayName}»?", $"Delete API profile “{row.Profile.DisplayName}”?"), L10n.T("Удаление API", "Delete API"), isDestructive: true, owner: this))
        {
            try { await _viewModel.ApiConnectionsVm.DeleteApiAsync(row); }
            catch (Exception ex) { ShowError(L10n.ApiMessage(ex.Message)); }
        }
    }

    private static void ApplyNav(System.Windows.Controls.Button button, bool selected, System.Windows.Media.Brush active, System.Windows.Media.Brush accent)
    {
        button.Background = selected ? active : System.Windows.Media.Brushes.Transparent;
        button.BorderBrush = selected ? accent : System.Windows.Media.Brushes.Transparent;
        button.BorderThickness = selected ? new Thickness(3, 0, 0, 0) : new Thickness(0);
    }

    private const string CodexSvgPath = "M9.205,8.658V6.398C9.205,6.208 9.277,6.065 9.443,5.97L13.986,3.354C14.605,2.997 15.342,2.831 16.103,2.831C18.957,2.831 20.765,5.043 20.765,7.397C20.765,7.564 20.765,7.754 20.741,7.944L16.031,5.185A0.797,0.797 0 0 0 15.175,5.185L9.205,8.658M19.814,17.458V12.06C19.814,11.727 19.671,11.49 19.385,11.323L13.415,7.85L15.365,6.732A0.433,0.433 0 0 1 15.841,6.732L20.384,9.349C21.693,10.109 22.573,11.727 22.573,13.298C22.573,15.106 21.503,16.771 19.814,17.461M7.802,12.703L5.852,11.561C5.685,11.466 5.613,11.323 5.613,11.133V5.899C5.613,3.354 7.563,1.427 10.204,1.427C11.204,1.427 12.131,1.76 12.916,2.355L8.23,5.067C7.945,5.233 7.802,5.471 7.802,5.804V12.703M12,15.128L9.205,13.558V10.228L12,8.658L14.795,10.228V13.558L12,15.128M13.796,22.358C12.796,22.358 11.869,22.026 11.084,21.431L15.77,18.719C16.055,18.553 16.198,18.315 16.198,17.982V11.084L18.172,12.226C18.339,12.321 18.41,12.464 18.41,12.654V17.887C18.41,20.432 16.436,22.359 13.796,22.359M8.159,17.055L3.615,14.438C2.307,13.677 1.427,12.06 1.427,10.49A4.482,4.482 0 0 1 4.21,6.327V11.75C4.21,12.083 4.353,12.321 4.638,12.488L10.585,15.937L8.635,17.055A0.432,0.432 0 0 1 8.159,17.055M7.897,20.955C5.209,20.955 3.235,18.934 3.235,16.436C3.235,16.246 3.259,16.056 3.282,15.866L7.968,18.576C8.254,18.743 8.539,18.743 8.824,18.576L14.794,15.128V17.388C14.794,17.578 14.724,17.721 14.557,17.816L10.014,20.432C9.395,20.789 8.658,20.955 7.897,20.955";
    private const string ClaudeSvgPath = "M20.998,10.949H24V14.051H21V17.079H19.513V20H18V17.079H16.513V20H15V17.079H9V20H7.488V17.079H6V20H4.487V17.079H3V14.05H0V10.95H3V5H20.998V10.949M6,10.949H7.488V8.102H6V10.949M16.51,10.949H18V8.102H16.51V10.949Z";
    private const string AntigravitySvgPath = "M12,2L14.4,9.6L22,12L14.4,14.4L12,22L9.6,14.4L2,12L9.6,9.6L12,2Z";

    private static Drawing.Bitmap? _codexIcon;
    private static Drawing.Bitmap? _claudeIcon;
    private static Drawing.Bitmap? _antigravityIcon;

    private static Drawing.Bitmap GetProviderIcon(AccountProvider provider)
    {
        return provider switch
        {
            AccountProvider.Codex => _codexIcon ??= CreateGeometryBitmap(CodexSvgPath, new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(226, 232, 240)), 16, 16),
            AccountProvider.Claude => _claudeIcon ??= CreateGeometryBitmap(ClaudeSvgPath, new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(217, 119, 87)), 16, 16),
            _ => _antigravityIcon ??= CreateGeometryBitmap(AntigravitySvgPath, new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(66, 133, 244)), 16, 16)
        };
    }

    private static Drawing.Bitmap CreateGeometryBitmap(string pathData, System.Windows.Media.Brush brush, int width = 16, int height = 16)
    {
        if (!brush.IsFrozen) brush.Freeze();
        var geometry = System.Windows.Media.Geometry.Parse(pathData);
        if (!geometry.IsFrozen) geometry.Freeze();
        var drawingVisual = new System.Windows.Media.DrawingVisual();
        using (var dc = drawingVisual.RenderOpen())
        {
            var bounds = geometry.Bounds;
            if (bounds.Width > 0 && bounds.Height > 0)
            {
                var scale = Math.Min((width - 2.0) / bounds.Width, (height - 2.0) / bounds.Height);
                var offsetX = (width - bounds.Width * scale) / 2.0 - bounds.X * scale;
                var offsetY = (height - bounds.Height * scale) / 2.0 - bounds.Y * scale;
                var transform = new System.Windows.Media.TransformGroup();
                transform.Children.Add(new System.Windows.Media.ScaleTransform(scale, scale));
                transform.Children.Add(new System.Windows.Media.TranslateTransform(offsetX, offsetY));
                dc.PushTransform(transform);
                dc.DrawGeometry(brush, null, geometry);
                dc.Pop();
            }
        }
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(drawingVisual);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        using var ms = new System.IO.MemoryStream();
        encoder.Save(ms);
        ms.Seek(0, System.IO.SeekOrigin.Begin);
        return new Drawing.Bitmap(ms);
    }

    private Forms.ContextMenuStrip CreateTrayMenu()
    {
        var menu = new Forms.ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = false,
            Renderer = new TrayMenuRenderer(new TrayColorTable())
        };
        menu.ForeColor = Drawing.Color.FromArgb(242, 244, 245);
        menu.BackColor = Drawing.Color.FromArgb(28, 31, 32);
        menu.ItemAdded += (_, e) =>
        {
            if (e.Item is not null)
            {
                e.Item.BackColor = Drawing.Color.FromArgb(28, 31, 32);
                if (e.Item is Forms.ToolStripMenuItem mi)
                {
                    mi.ForeColor = mi.Enabled
                        ? Drawing.Color.FromArgb(242, 244, 245)
                        : Drawing.Color.FromArgb(154, 164, 170);
                }
            }
        };
        menu.ItemClicked += (_, e) =>
        {
            if (e.ClickedItem?.Tag is "RefreshUsage")
            {
                _preventTrayMenuClose = true;
            }
        };
        menu.Closing += (_, e) =>
        {
            if (_preventTrayMenuClose && e.CloseReason == Forms.ToolStripDropDownCloseReason.ItemClicked)
            {
                e.Cancel = true;
                _preventTrayMenuClose = false;
            }
        };
        menu.Opening += async (_, _) => await PopulateTrayMenuAsync(menu);
        return menu;
    }

    private string? _switchingTargetName;

    private async Task PopulateTrayMenuAsync(Forms.ContextMenuStrip menu)
    {
        var wasVisible = menu.Visible;
        var bottom = menu.Bottom;
        var left = menu.Left;

        // Load data off UI thread to avoid blocking on SQLite queries
        var rows = await Task.Run(async () => await _viewModel.ProviderAccounts.GetAllRowsAsync());
        var trayData = TrayMenuDataBuilder.Build(
            rows,
            _viewModel.GeneralSettings.TrayShowCodex && _viewModel.GeneralSettings.TrackCodex,
            _viewModel.GeneralSettings.TrayShowClaude && _viewModel.GeneralSettings.TrackClaude,
            _viewModel.GeneralSettings.TrayShowAntigravity && _viewModel.GeneralSettings.TrackAntigravity,
            _viewModel.GeneralSettings.TrayAntigravityShowGemini,
            _viewModel.GeneralSettings.TrayAntigravityShowClaude,
            _viewModel.GeneralSettings.ShowFullEmailAddresses,
            _viewModel.Automation.AutoFailoverEnabled,
            _isTrayRefreshing,
            _switchingTargetName,
            L10n.IsEnglish);

        menu.SuspendLayout();
        menu.Items.Clear();

        var title = new Forms.ToolStripMenuItem("Agent Switcher") { Enabled = false, Font = new Drawing.Font("Segoe UI", 10, Drawing.FontStyle.Bold) };
        title.ForeColor = Drawing.Color.FromArgb(242, 244, 245);
        menu.Items.Add(title);

        if (!string.IsNullOrEmpty(trayData.SwitchingTargetName))
        {
            var switchingItem = new TrayTextItem(
                string.Format(L10n.Get("SwitchingTo"), trayData.SwitchingTargetName),
                Drawing.Color.FromArgb(247, 201, 92),
                Drawing.FontStyle.Bold);
            menu.Items.Add(switchingItem);
        }

        menu.Items.Add(new Forms.ToolStripSeparator());

        void AddOpenIdeItem()
        {
            var openIde = new Forms.ToolStripMenuItem("       " + L10n.T("Открыть Antigravity IDE", "Open Antigravity IDE"));
            openIde.Click += async (_, _) =>
            {
                try { await _viewModel.Antigravity.LaunchAsync(); } catch { }
                _trayIcon.ShowBalloonTip(2500, "Agent Switcher",
                    L10n.T("Antigravity IDE запускается — лимиты обновятся автоматически.",
                           "Antigravity IDE is starting — limits will refresh automatically."),
                    Forms.ToolTipIcon.Info);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(14));
                    await Dispatcher.InvokeAsync(async () => await _viewModel.RefreshAllAsync());
                    await Dispatcher.InvokeAsync(async () => await PopulateTrayMenuAsync(menu));
                });
            };
            menu.Items.Add(openIde);
            openIde.ForeColor = Drawing.Color.FromArgb(255, 138, 138);
        }

        var isSwitchBusy = !string.IsNullOrEmpty(trayData.SwitchingTargetName);
        var groupAdded = false;

        foreach (var section in trayData.Sections)
        {
            if (groupAdded) menu.Items.Add(new Forms.ToolStripSeparator());
            groupAdded = true;

            var header = new TrayHeaderItem(section.Title, GetProviderIcon(section.Provider));
            menu.Items.Add(header);

            foreach (var acc in section.Accounts)
            {
                var item = new Forms.ToolStripMenuItem(acc.MenuItemTitle)
                {
                    Tag = acc.Row,
                    Enabled = !isSwitchBusy
                };

                item.Click += async (_, _) =>
                {
                    if (acc.IsCurrentlyUsed)
                    {
                        try
                        {
                            await LaunchProviderAsync(acc.Provider);
                        }
                        catch (Exception ex)
                        {
                            _trayIcon.ShowBalloonTip(2500, "Agent Switcher", ex.Message, Forms.ToolTipIcon.Error);
                        }
                        return;
                    }

                    if (!ConfirmManualSwitch(acc.Row))
                        return;

                    _switchingTargetName = acc.DisplayName;
                    await PopulateTrayMenuAsync(menu);

                    try
                    {
                        var result = await _viewModel.ProviderAccounts.SwitchAsync(acc.Row);
                        _trayIcon.ShowBalloonTip(2500, "Agent Switcher", result.Message, result.Success ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Error);
                    }
                    catch (Exception ex)
                    {
                        _trayIcon.ShowBalloonTip(2500, "Agent Switcher", ex.Message, Forms.ToolTipIcon.Error);
                    }
                    finally
                    {
                        _switchingTargetName = null;
                        await PopulateTrayMenuAsync(menu);
                    }
                };
                menu.Items.Add(item);

                foreach (var sub in acc.SubItems)
                {
                    if (sub.IsOpenIde)
                    {
                        AddOpenIdeItem();
                    }
                    else if (sub.IsRepair)
                    {
                        var loginRequired = new Forms.ToolStripMenuItem(sub.Text)
                        {
                            ForeColor = Drawing.ColorTranslator.FromHtml(sub.ColorHex),
                            Font = new Drawing.Font("Segoe UI", 8.5f, Drawing.FontStyle.Bold),
                            Enabled = !isSwitchBusy
                        };
                        loginRequired.Click += async (_, _) =>
                        {
                            try
                            {
                                await _viewModel.ProviderAccounts.RepairSessionAsync(acc.Row);
                                _trayIcon.ShowBalloonTip(2500, "Agent Switcher", _viewModel.StatusMessage, Forms.ToolTipIcon.Info);
                            }
                            catch (Exception ex)
                            {
                                _trayIcon.ShowBalloonTip(2500, "Agent Switcher", ex.Message, Forms.ToolTipIcon.Error);
                            }
                            await PopulateTrayMenuAsync(menu);
                        };
                        menu.Items.Add(loginRequired);
                    }
                    else if (sub.IsQuota)
                    {
                        var color = Drawing.ColorTranslator.FromHtml(sub.ColorHex);
                        var style = sub.IsBold ? Drawing.FontStyle.Bold : Drawing.FontStyle.Regular;
                        var quotaItem = new TrayQuotaItem(
                            sub.Text,
                            sub.QuotaPercentText!,
                            sub.QuotaDetailText!,
                            sub.ForecastText ?? "",
                            color,
                            style)
                        {
                            ToolTipText = sub.Tooltip ?? ""
                        };
                        menu.Items.Add(quotaItem);
                    }
                    else
                    {
                        var color = Drawing.ColorTranslator.FromHtml(sub.ColorHex);
                        var style = sub.IsBold ? Drawing.FontStyle.Bold : Drawing.FontStyle.Regular;
                        var textItem = new TrayTextItem(sub.Text, color, style)
                        {
                            ToolTipText = sub.Tooltip ?? ""
                        };
                        menu.Items.Add(textItem);
                    }
                }
            }
        }

        menu.Items.Add(new Forms.ToolStripSeparator());

        // Add account submenu
        var addAccountMenu = CreateTrayActionItem(L10n.Get("AddAccount"));
        var addCodex = new Forms.ToolStripMenuItem(L10n.Get("AddAccountCodex"), null, (_, _) => Dispatcher.Invoke(() => TriggerAddAccount(AccountProvider.Codex)));
        var addClaude = new Forms.ToolStripMenuItem(L10n.Get("AddAccountClaude"), null, (_, _) => Dispatcher.Invoke(() => TriggerAddAccount(AccountProvider.Claude)));
        var addAntigravity = new Forms.ToolStripMenuItem(L10n.Get("AddAccountAntigravity"), null, (_, _) => Dispatcher.Invoke(() => TriggerAddAccount(AccountProvider.Antigravity)));
        addAccountMenu.DropDownItems.Add(addCodex);
        addCodex.Visible = _viewModel.GeneralSettings.TrackCodex;
        addClaude.Visible = _viewModel.GeneralSettings.TrackClaude;
        addAntigravity.Visible = _viewModel.GeneralSettings.TrackAntigravity;
        addAccountMenu.DropDownItems.Add(addClaude);
        addAccountMenu.DropDownItems.Add(addAntigravity);
        menu.Items.Add(addAccountMenu);

        var refreshItem = CreateTrayActionItem(
            _isTrayRefreshing
                ? L10n.T("⏳  Обновляем лимиты...", "⏳  Refreshing usage...")
                : L10n.T("Обновить лимиты", "Refresh usage"));
        refreshItem.Tag = "RefreshUsage";
        refreshItem.Enabled = !_isTrayRefreshing && !isSwitchBusy;
        refreshItem.Click += async (_, _) =>
        {
            if (_isTrayRefreshing) return;
            _isTrayRefreshing = true;

            refreshItem.Enabled = false;
            refreshItem.Text = L10n.T("⏳  Обновляем лимиты...", "⏳  Refreshing usage...");

            foreach (var label in menu.Items.OfType<TrayTextItem>())
            {
                label.Text = "       ⏳ " + L10n.T("загрузка...", "loading...");
                label.ForeColor = Drawing.Color.FromArgb(154, 164, 170);
            }

            try
            {
                await _viewModel.RefreshAllAsync();
            }
            finally
            {
                _isTrayRefreshing = false;
            }

            await PopulateTrayMenuAsync(menu);
        };
        menu.Items.Add(refreshItem);

        if (trayData.AutoFailoverEnabled)
        {
            var autoFailoverItem = new TrayTextItem(trayData.AutoFailoverText, Drawing.Color.FromArgb(117, 214, 156));
            menu.Items.Add(autoFailoverItem);
        }

        var openAppItem = CreateTrayActionItem(L10n.T("Открыть Agent Switcher", "Open Agent Switcher"));
        openAppItem.Click += (_, _) => RestoreFromTray();
        menu.Items.Add(openAppItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        var quitItem = CreateTrayActionItem(L10n.T("Выход", "Quit"));
        quitItem.Click += (_, _) => Dispatcher.Invoke(Close);
        menu.Items.Add(quitItem);

        NormalizeItemWidths(menu);
        menu.ResumeLayout(true);

        if (wasVisible)
        {
            var workingArea = Forms.Screen.FromPoint(new Drawing.Point(left, bottom)).WorkingArea;
            var newTop = bottom - menu.Height;
            if (newTop < workingArea.Top) newTop = workingArea.Top;
            if (left + menu.Width > workingArea.Right) left = workingArea.Right - menu.Width;
            menu.Location = new Drawing.Point(left, newTop);
        }
    }

    private Task LaunchProviderAsync(AccountProvider provider) => provider switch
    {
        AccountProvider.Antigravity => _viewModel.Antigravity.LaunchAsync(),
        AccountProvider.Claude => _viewModel.Claude.LaunchAsync(),
        _ => _viewModel.Processes.LaunchAsync()
    };

    // Logical (96-DPI) minimum width; scaled to the menu's actual DPI at layout time so the
    // menu never balloons on high-DPI displays from an unscaled pixel floor.
    private const int TrayMinWidth = 210;

    private static Forms.ToolStripMenuItem CreateTrayActionItem(string text) => new(text)
    {
        Padding = new Forms.Padding(8, 0, 0, 0)
    };

    // WinForms dropdown items are not stretched to a common width: shorter rows leave a
    // non-clickable gap on the right, and when the strip shrinks to its menu items the
    // wider label rows get clipped. Give every row the same width (at least TrayMinWidth)
    // so the whole strip is clickable edge-to-edge and no content is cut off.
    private static void NormalizeItemWidths(Forms.ContextMenuStrip menu)
    {
        var scale = menu.DeviceDpi / 96f;
        var width = (int)(TrayMinWidth * scale);
        foreach (Forms.ToolStripItem item in menu.Items)
        {
            if (item is Forms.ToolStripSeparator) continue;
            width = Math.Max(width, item.GetPreferredSize(Drawing.Size.Empty).Width + item.Margin.Horizontal);
        }
        foreach (Forms.ToolStripItem item in menu.Items)
        {
            if (item is Forms.ToolStripSeparator) continue;
            var height = item.GetPreferredSize(Drawing.Size.Empty).Height;
            item.AutoSize = false;
            item.Size = new Drawing.Size(width - item.Margin.Horizontal, height);
        }
    }

    private void HideToTray()
    {
        ShowInTaskbar = false; Hide();
        _viewModel.SetWindowVisible(false);
        if (!_trayHintShown) { _trayIcon.ShowBalloonTip(1800, "Agent Switcher", L10n.T("Приложение продолжает работать в системном трее.", "Agent Switcher is still running in the system tray."), Forms.ToolTipIcon.Info); _trayHintShown = true; }
    }

    private static Drawing.Icon CreateTrayIcon()
    {
        var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/AgentSwitcher.ico"))
            ?? throw new InvalidOperationException("Application icon resource is missing.");
        using var stream = resource.Stream;
        using var icon = new Drawing.Icon(stream);
        return (Drawing.Icon)icon.Clone();
    }

    public void RestoreFromTray()
    {
        Dispatcher.Invoke(() => { ShowInTaskbar = true; Show(); WindowState = WindowState.Normal; Activate(); Topmost = true; Topmost = false; Focus(); _viewModel.SetWindowVisible(true); });
    }

    private sealed class TrayColorTable : Forms.ProfessionalColorTable
    {
        private static readonly Drawing.Color Surface = Drawing.Color.FromArgb(28, 31, 32);
        private static readonly Drawing.Color Hover = Drawing.Color.FromArgb(42, 46, 48);
        private static readonly Drawing.Color Pressed = Drawing.Color.FromArgb(47, 52, 54);
        public TrayColorTable() => UseSystemColors = false;
        public override Drawing.Color ToolStripDropDownBackground => Surface;
        public override Drawing.Color ToolStripBorder => Drawing.Color.FromArgb(61, 67, 71);
        public override Drawing.Color ImageMarginGradientBegin => Surface;
        public override Drawing.Color ImageMarginGradientMiddle => Surface;
        public override Drawing.Color ImageMarginGradientEnd => Surface;
        public override Drawing.Color MenuItemSelected => Hover;
        public override Drawing.Color MenuItemSelectedGradientBegin => Hover;
        public override Drawing.Color MenuItemSelectedGradientEnd => Hover;
        public override Drawing.Color MenuItemPressedGradientBegin => Pressed;
        public override Drawing.Color MenuItemPressedGradientMiddle => Pressed;
        public override Drawing.Color MenuItemPressedGradientEnd => Pressed;
        public override Drawing.Color MenuItemBorder => Drawing.Color.FromArgb(74, 82, 87);
        public override Drawing.Color ButtonSelectedHighlight => Hover;
        public override Drawing.Color ButtonSelectedHighlightBorder => Drawing.Color.FromArgb(74, 82, 87);
        public override Drawing.Color CheckBackground => Hover;
        public override Drawing.Color CheckSelectedBackground => Hover;
        public override Drawing.Color CheckPressedBackground => Pressed;
        public override Drawing.Color SeparatorDark => Drawing.Color.FromArgb(55, 60, 63);
        public override Drawing.Color SeparatorLight => Drawing.Color.FromArgb(55, 60, 63);
    }

    // Paints the hover/pressed highlight across the full width of a menu item; the
    // default professional renderer insets it, leaving a visible gap on each side.
    private sealed class TrayMenuRenderer(Forms.ProfessionalColorTable colors) : Forms.ToolStripProfessionalRenderer(colors)
    {
        private static readonly Drawing.Color Hover = Drawing.Color.FromArgb(42, 46, 48);
        private static readonly Drawing.Color Pressed = Drawing.Color.FromArgb(47, 52, 54);

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            var item = e.Item;
            if (!item.Selected && !item.Pressed)
            {
                base.OnRenderMenuItemBackground(e);
                return;
            }
            using var brush = new Drawing.SolidBrush(item.Pressed ? Pressed : Hover);
            e.Graphics.FillRectangle(brush, new Drawing.Rectangle(0, 0, item.Width, item.Height));
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            if (e.Vertical)
            {
                base.OnRenderSeparator(e);
                return;
            }
            var y = e.Item.Height / 2;
            using var pen = new Drawing.Pen(Drawing.Color.FromArgb(150, 255, 255, 255));
            e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
        }
    }

    private sealed class TrayHeaderItem : Forms.ToolStripLabel
    {
        private readonly Drawing.Image _icon;

        public TrayHeaderItem(string text, Drawing.Image icon) : base(text)
        {
            _icon = icon;
            Font = new Drawing.Font("Segoe UI", 9f, Drawing.FontStyle.Bold);
            ForeColor = Drawing.Color.FromArgb(242, 244, 245);
            Margin = new Forms.Padding(8, 6, 8, 2);
        }

        public override bool CanSelect => false;

        public override Drawing.Size GetPreferredSize(Drawing.Size constrainingSize)
        {
            var size = base.GetPreferredSize(constrainingSize);
            var scale = (Owner?.DeviceDpi ?? 96) / 96f;
            return new Drawing.Size(size.Width + (int)(16 * scale), Math.Max(size.Height, (int)(20 * scale)));
        }

        protected override void OnPaint(Forms.PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;

            var iconY = (Height - 16) / 2;
            e.Graphics.DrawImage(_icon, 6, iconY, 16, 16);

            var textRect = new Drawing.Rectangle(26, 0, Width - 26, Height);
            Forms.TextRenderer.DrawText(
                e.Graphics,
                Text,
                Font,
                textRect,
                ForeColor,
                Forms.TextFormatFlags.Left | Forms.TextFormatFlags.VerticalCenter | Forms.TextFormatFlags.NoPrefix);
        }
    }

    private sealed class TrayTextItem : Forms.ToolStripLabel
    {
        public TrayTextItem(string text, Drawing.Color? foreColor = null, Drawing.FontStyle style = Drawing.FontStyle.Regular) : base(text)
        {
            ForeColor = foreColor ?? Drawing.Color.FromArgb(184, 192, 197);
            Font = new Drawing.Font("Segoe UI", 8.5f, style);
            Margin = new Forms.Padding(4, 1, 14, 1);
            // Keep left alignment once NormalizeItemWidths turns AutoSize off (labels
            // otherwise default to MiddleCenter and appear centered).
            TextAlign = Drawing.ContentAlignment.MiddleLeft;
        }

        public override bool CanSelect => false;

        public override Drawing.Size GetPreferredSize(Drawing.Size constrainingSize)
        {
            var size = base.GetPreferredSize(constrainingSize);
            var scale = (Owner?.DeviceDpi ?? 96) / 96f;
            return new Drawing.Size(size.Width + (int)(20 * scale), size.Height);
        }
    }

    private sealed class TrayQuotaItem : Forms.ToolStripLabel
    {
        private static readonly Drawing.Color ForecastColor = Drawing.Color.FromArgb(143, 153, 159);
        private readonly string _percentText;
        private readonly string _detailText;
        private readonly string _forecastText;
        private readonly Drawing.Font _numericFont;

        public TrayQuotaItem(
            string legacyText,
            string percentText,
            string detailText,
            string forecastText,
            Drawing.Color foreColor,
            Drawing.FontStyle style) : base(legacyText)
        {
            _percentText = percentText;
            _detailText = "— " + detailText;
            _forecastText = forecastText;
            ForeColor = foreColor;
            Font = new Drawing.Font("Segoe UI", 8.5f, style);
            _numericFont = new Drawing.Font("Cascadia Mono", 8.25f, style);
            Margin = new Forms.Padding(4, 1, 14, 1);
        }

        public override bool CanSelect => false;

        public override Drawing.Size GetPreferredSize(Drawing.Size constrainingSize)
        {
            var measured = base.GetPreferredSize(constrainingSize);
            var scale = (Owner?.DeviceDpi ?? 96) / 96f;
            return new Drawing.Size(measured.Width + (int)(20 * scale), Math.Max(measured.Height, (int)(18 * scale)));
        }

        protected override void OnPaint(Forms.PaintEventArgs e)
        {
            var scale = (Owner?.DeviceDpi ?? 96) / 96f;
            var left = (int)(24 * scale);
            var right = (int)(6 * scale);
            var percentWidth = Forms.TextRenderer.MeasureText(
                "100%",
                _numericFont,
                Drawing.Size.Empty,
                Forms.TextFormatFlags.NoPadding | Forms.TextFormatFlags.NoPrefix | Forms.TextFormatFlags.SingleLine).Width;
            var gap = (int)(8 * scale);
            var forecastWidth = Forms.TextRenderer.MeasureText(
                "~99h 59m",
                _numericFont,
                Drawing.Size.Empty,
                Forms.TextFormatFlags.NoPadding | Forms.TextFormatFlags.NoPrefix | Forms.TextFormatFlags.SingleLine).Width;

            var percentRect = new Drawing.Rectangle(left, 0, percentWidth, Height);
            var forecastRect = new Drawing.Rectangle(
                Math.Max(left + percentWidth + gap, Width - right - forecastWidth),
                0,
                forecastWidth,
                Height);
            var detailLeft = percentRect.Right + gap;
            var detailRight = forecastRect.Left - gap;
            var detailRect = new Drawing.Rectangle(detailLeft, 0, Math.Max(0, detailRight - detailLeft), Height);

            const Forms.TextFormatFlags common = Forms.TextFormatFlags.NoPadding |
                Forms.TextFormatFlags.NoPrefix |
                Forms.TextFormatFlags.SingleLine |
                Forms.TextFormatFlags.VerticalCenter;
            Forms.TextRenderer.DrawText(e.Graphics, _percentText, _numericFont, percentRect, ForeColor, common | Forms.TextFormatFlags.Right);
            Forms.TextRenderer.DrawText(e.Graphics, _detailText, Font, detailRect, ForeColor, common | Forms.TextFormatFlags.Left | Forms.TextFormatFlags.EndEllipsis);
            if (!string.IsNullOrWhiteSpace(_forecastText))
                Forms.TextRenderer.DrawText(e.Graphics, _forecastText, _numericFont, forecastRect, ForecastColor, common | Forms.TextFormatFlags.Right);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _numericFont.Dispose();
            base.Dispose(disposing);
        }
    }

    private async void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        await AddAccountWorkflowAsync(_viewModel.ProviderAccounts.SelectedProvider);
    }

    private async void TriggerAddAccount(AccountProvider provider)
    {
        _viewModel.ProviderAccounts.SelectedProvider = provider;
        await AddAccountWorkflowAsync(provider);
    }

    private async Task AddAccountWorkflowAsync(AccountProvider requestedProvider)
    {
        try
        {
            var target = requestedProvider switch
            {
                AccountProvider.Antigravity => ApiTarget.Antigravity,
                AccountProvider.Claude => ApiTarget.Claude,
                _ => ApiTarget.Codex
            };

            var wasUnsaved = _viewModel.ProviderAccounts.HasUnsavedLiveSession;
            var detected = await DetectSessionForAddAsync(requestedProvider);
            if (requestedProvider != _viewModel.ProviderAccounts.SelectedProvider)
                return;

            if (detected is not null && detected.IsSaveable && detected.MatchedProfile is null)
            {
                await SaveDetectedLiveSessionAsync(detected, target);
                return;
            }

            if (wasUnsaved)
            {
                await _viewModel.ProviderAccounts.CheckLiveMismatchAsync();
                if (detected is not null && detected.MatchedProfile is not null)
                {
                    _viewModel.StatusMessage = L10n.Get("SessionAlreadySaved");
                }
                else
                {
                    _viewModel.StatusMessage = L10n.Get("SessionChangedTryAgain");
                }
                return;
            }

            if (requestedProvider == AccountProvider.Antigravity)
            {
                var knownAntigravity = await _viewModel.Antigravity.GetLiveProfileAsync();
                if (knownAntigravity is not null)
                {
                    var displayEmail = IdentityMasker.FormatEmail(knownAntigravity.Email, _viewModel.GeneralSettings.ShowFullEmailAddresses);
                    var accInfo = string.IsNullOrWhiteSpace(displayEmail) ? $"«{knownAntigravity.DisplayName}»" : $"«{knownAntigravity.DisplayName}» ({displayEmail})";
                    var msg = L10n.T(
                        $"Текущая сессия {accInfo} уже сохранена в Agent Switcher.\n\nТекущая сессия будет сохранена перед началом входа в новый аккаунт.\n\nОткрыть Antigravity IDE для входа в другой аккаунт?",
                        $"The current session {accInfo} is already saved in Agent Switcher.\n\nYour current session will be saved before the new sign-in flow starts.\n\nOpen Antigravity IDE to sign in to another account?");
                    if (!AppDialog.ShowConfirm(msg, "Antigravity IDE", false, this))
                        return;
                    // Signing into another account replaces the live Antigravity session; re-save the
                    // freshest bundle first so the current account stays fully restorable.
                    try
                    {
                        var userNote = AccountProfileExtensions.ParseMetadata(knownAntigravity.Note).GetValueOrDefault("note") ?? "";
                        await _viewModel.Antigravity.CaptureCurrentAsync(knownAntigravity.DisplayName, knownAntigravity.Email, userNote);
                    }
                    catch { }
                }
                else
                {
                    if (_viewModel.Antigravity.IsRunning())
                    {
                        _viewModel.StatusMessage = L10n.T(
                            "Antigravity IDE ещё сохраняет данные входа. Авторизация не изменена — подождите несколько секунд и нажмите «Добавить аккаунт» ещё раз.",
                            "Antigravity IDE is still saving the signed-in session. Nothing was logged out—wait a few seconds and click Add account again.");
                        AppDialog.ShowInfo(_viewModel.StatusMessage, "Antigravity IDE", this);
                        return;
                    }
                    if (!AppDialog.ShowConfirm(L10n.T("Открыть Antigravity IDE для входа в аккаунт? После входа снова нажмите «Добавить аккаунт», чтобы сохранить сессию.", "Open Antigravity IDE to sign in? After signing in, click Add account again to save the session."), "Antigravity IDE", false, this))
                        return;
                }
                await _viewModel.ApiConnectionsVm.DeactivateApiAsync(target);
                await _viewModel.Antigravity.LaunchLoginAsync();
                return;
            }

            if (requestedProvider == AccountProvider.Claude)
            {
                var knownClaude = await _viewModel.Claude.GetLiveProfileAsync();
                if (knownClaude is not null)
                {
                    var displayEmail = IdentityMasker.FormatEmail(knownClaude.Email, _viewModel.GeneralSettings.ShowFullEmailAddresses);
                    var accInfo = string.IsNullOrWhiteSpace(displayEmail) ? $"«{knownClaude.DisplayName}»" : $"«{knownClaude.DisplayName}» ({displayEmail})";
                    var msg = L10n.T(
                        $"Текущая сессия {accInfo} уже сохранена в Agent Switcher.\n\nТекущая сессия будет сохранена перед началом входа в новый аккаунт.\n\nОткрыть Claude для входа в другой аккаунт?",
                        $"The current session {accInfo} is already saved in Agent Switcher.\n\nYour current session will be saved before the new sign-in flow starts.\n\nOpen Claude to sign in to another account?");
                    if (!AppDialog.ShowConfirm(msg, "Claude", false, this))
                        return;
                    // Re-save the freshest Claude bundle before the user signs into another account.
                    try
                    {
                        var userNote = AccountProfileExtensions.ParseMetadata(knownClaude.Note).GetValueOrDefault("note") ?? "";
                        await _viewModel.Claude.CaptureCurrentAsync(knownClaude.DisplayName, userNote);
                    }
                    catch { }
                }
                else
                {
                    if (!AppDialog.ShowConfirm(L10n.T("Открыть Claude для входа в аккаунт? После входа снова нажмите «Добавить аккаунт», чтобы сохранить сессию.", "Open Claude to sign in? After signing in, click Add account again to save the session."), "Claude", false, this))
                        return;
                }
                await _viewModel.ApiConnectionsVm.DeactivateApiAsync(target);
                await _viewModel.Claude.LaunchAsync();
                return;
            }

            var known = await _viewModel.Switcher.GetLiveProfileAsync();
            if (known is not null)
            {
                var displayEmail = IdentityMasker.FormatEmail(known.Email, _viewModel.GeneralSettings.ShowFullEmailAddresses);
                var accInfo = string.IsNullOrWhiteSpace(displayEmail) ? $"«{known.DisplayName}»" : $"«{known.DisplayName}» ({displayEmail})";
                var msg = L10n.T(
                    $"Текущая сессия {accInfo} уже сохранена в Agent Switcher.\n\nПеред входом в новый аккаунт Codex будет закрыт, а свежие токены текущего аккаунта сохранены.\n\nОткрыть вход в новый аккаунт Codex?",
                    $"The current session {accInfo} is already saved in Agent Switcher.\n\nBefore the new sign-in, Codex is closed and the current account's latest tokens are saved.\n\nOpen sign-in for a new Codex account?");
                if (!AppDialog.ShowConfirm(msg, "Codex", false, this))
                    return;
            }
            else
            {
                if (!AppDialog.ShowConfirm(L10n.T("Открыть вход в аккаунт Codex? После входа снова нажмите «Добавить аккаунт», чтобы сохранить сессию.", "Open Codex sign-in? After signing in, click Add account again to save the session."), "Codex", false, this))
                    return;
            }
            await _viewModel.ApiConnectionsVm.DeactivateApiAsync(target);
            // `codex login` overwrites ~/.codex/auth.json. PrepareNewLogin saves the current account's
            // freshest tokens (after closing Codex, which could otherwise write rotated tokens back),
            // keeps a backup, and refuses outright if the current session is not saved anywhere.
            var prepared = await _viewModel.Switcher.PrepareNewLoginAsync();
            if (!prepared.Success)
            {
                ShowError(prepared.RequiresCurrentSessionCapture
                    ? L10n.T("Текущая сессия Codex ещё не сохранена. Сначала сохраните её («Добавить аккаунт» ещё раз), чтобы не потерять.", "The current Codex session is not saved yet. Save it first (click Add account again) so it is not lost.")
                    : prepared.Message);
                await _viewModel.ProviderAccounts.CheckLiveMismatchAsync();
                return;
            }
            await _viewModel.ProviderAccounts.ReloadProfilesAsync();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async Task<DetectedLiveSession?> DetectSessionForAddAsync(AccountProvider provider)
    {
        if (provider != AccountProvider.Antigravity)
            return await _viewModel.ProviderAccounts.LiveDetector.DetectAsync(provider);

        _viewModel.StatusMessage = L10n.T(
            "Проверяем сессию Antigravity IDE...",
            "Checking the Antigravity IDE session...");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var detected = await _viewModel.ProviderAccounts.LiveDetector.DetectAsync(
                provider,
                fetchUsage: attempt == 2);
            if (detected is not null) return detected;
            if (!_viewModel.Antigravity.IsRunning()) break;
            await Task.Delay(TimeSpan.FromMilliseconds(800 + attempt * 600));
        }
        return null;
    }

    private async Task SaveDetectedLiveSessionAsync(DetectedLiveSession detected, ApiTarget target)
    {
        if (!detected.IsSaveable)
        {
            _viewModel.StatusMessage = L10n.T("Активная авторизованная сессия не обнаружена.", "No signed-in session was detected.");
            return;
        }

        var defaultName = detected.Provider switch
        {
            AccountProvider.Antigravity => L10n.T("Antigravity IDE — текущая сессия", "Antigravity IDE — current session"),
            AccountProvider.Claude => L10n.T("Claude — текущая сессия", "Claude — current session"),
            _ => L10n.T("Codex — текущая сессия", "Codex — current session")
        };
        var dialogTitle = detected.Provider switch
        {
            AccountProvider.Antigravity => L10n.T("Сохранить сессию Antigravity IDE", "Save Antigravity IDE session"),
            AccountProvider.Claude => L10n.T("Сохранить Claude-сессию", "Save Claude session"),
            _ => L10n.T("Сохранить сессию Codex", "Save Codex session")
        };

        var capture = new SessionEditorDialog(detected.Email, defaultName, "", dialogTitle) { Owner = this };
        if (capture.ShowDialog() != true) return;

        await _viewModel.ApiConnectionsVm.DeactivateApiAsync(target);
        switch (detected.Provider)
        {
            case AccountProvider.Antigravity:
                await _viewModel.Antigravity.CaptureCurrentAsync(capture.AccountName, capture.Email, capture.Note);
                break;
            case AccountProvider.Claude:
                await _viewModel.Claude.CaptureCurrentAsync(capture.AccountName, capture.Note);
                break;
            case AccountProvider.Codex:
            default:
                await _viewModel.Switcher.CaptureCurrentAsync(capture.AccountName, capture.Email, capture.Note);
                break;
        }

        await _viewModel.ProviderAccounts.ReloadProfilesAsync();
        await _viewModel.ProviderAccounts.RefreshIdentityByFingerprintAsync(detected.Fingerprint);
        await _viewModel.RefreshAllAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.RefreshAllAsync();
    }

    private async void ImportLiveSession_Click(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.ProviderAccounts.ImportLiveMismatchAsync(); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void DismissLiveMismatch_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ProviderAccounts.DismissLiveMismatch();
    }

    private async void RefreshOne_Click(object sender, RoutedEventArgs e)
    {
        var row = ContextRow(sender);
        if (row is not null) await _viewModel.ProviderAccounts.RefreshOneAsync(row);
    }

    private async void RepairSession_Click(object sender, RoutedEventArgs e)
    {
        var row = ((sender as FrameworkElement)?.DataContext as AccountRowViewModel) ?? ContextRow(sender);
        if (row is null) return;
        try { await _viewModel.ProviderAccounts.RepairSessionAsync(row); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void OpenAntigravityIde_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.Antigravity.LaunchAsync();
            _viewModel.StatusMessage = L10n.T("Antigravity IDE запускается — лимиты обновятся автоматически.",
                "Antigravity IDE is starting — limits will refresh automatically.");
            // The language server needs a few seconds to come up before it answers.
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(14));
                await Dispatcher.InvokeAsync(async () => await _viewModel.RefreshAllAsync());
            });
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private bool ConfirmManualSwitch(AccountRowViewModel targetRow)
    {
        var current = _viewModel.ProviderAccounts.Accounts.FirstOrDefault(x =>
            x.Profile.Provider == targetRow.Profile.Provider && x.IsCurrentlyUsed);
        var providerName = ProviderDisplay.Name(targetRow.Profile.Provider);

        string message;
        if (targetRow.IsPaused)
        {
            message = L10n.T(
                $"Аккаунт «{targetRow.Profile.DisplayName}» находится на паузе.\n\nВсё равно переключиться на него в {providerName}?",
                $"Account “{targetRow.Profile.DisplayName}” is paused.\n\nSwitch to it anyway in {providerName}?");
        }
        else if (current is null)
        {
            message = L10n.T(
                $"Переключиться на аккаунт «{targetRow.Profile.DisplayName}» в {providerName}?",
                $"Switch to account “{targetRow.Profile.DisplayName}” in {providerName}?");
        }
        else
        {
            message = L10n.T(
                $"Сменить аккаунт {providerName} с «{current.Profile.DisplayName}» на «{targetRow.Profile.DisplayName}»?",
                $"Switch {providerName} account from “{current.Profile.DisplayName}” to “{targetRow.Profile.DisplayName}”?");
        }

        return AppDialog.ShowConfirm(message, L10n.T("Смена аккаунта", "Switch account"), false, this);
    }

    private async void Switch_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccountRowViewModel row) return;
        try
        {
            if (!ConfirmManualSwitch(row)) return;

            var result = await _viewModel.ProviderAccounts.SwitchAsync(row);
            if (result.RequiresCurrentSessionCapture)
            {
                if (row.Profile.Provider == AccountProvider.Antigravity)
                {
                    var live = await _viewModel.Antigravity.InspectCurrentAsync();
                    var dialog = new SessionEditorDialog(live?.SuggestedEmail ?? "", L10n.T("Antigravity IDE — текущая сессия", "Antigravity IDE — current session"), "", L10n.T("Текущая сессия Antigravity IDE не сохранена", "Current Antigravity IDE session is not saved")) { Owner = this };
                    if (dialog.ShowDialog() == true) { await _viewModel.Antigravity.CaptureCurrentAsync(dialog.AccountName, dialog.Email, dialog.Note); await _viewModel.ProviderAccounts.SwitchAsync(row); }
                }
                else if (row.Profile.Provider == AccountProvider.Claude)
                {
                    var dialog = new SessionEditorDialog("", L10n.T("Claude — текущая сессия", "Claude — current session"), "", L10n.T("Текущая Claude-сессия не сохранена", "Current Claude session is not saved")) { Owner = this };
                    if (dialog.ShowDialog() == true) { await _viewModel.Claude.CaptureCurrentAsync(dialog.AccountName, dialog.Note); await _viewModel.ProviderAccounts.SwitchAsync(row); }
                }
                else
                {
                    var live = await _viewModel.Switcher.GetLiveSessionAsync();
                    var dialog = new SessionEditorDialog(live?.SuggestedEmail ?? "") { Owner = this };
                    if (dialog.ShowDialog() == true) { await _viewModel.Switcher.CaptureCurrentAsync(dialog.AccountName, dialog.Email, dialog.Note); await _viewModel.ProviderAccounts.SwitchAsync(row); }
                }
            }
            else if (!result.Success) ShowError(result.Message);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.ContextMenu is not null)
        {
            button.ContextMenu.PlacementTarget = button;
            foreach (var item in button.ContextMenu.Items.OfType<MenuItem>()) item.DataContext = button.DataContext;
            button.ContextMenu.IsOpen = true;
        }
    }

    private static AccountRowViewModel? ContextRow(object sender) => (sender as MenuItem)?.DataContext as AccountRowViewModel;

    private async void Rename_Click(object sender, RoutedEventArgs e)
    {
        var row = ContextRow(sender); if (row is null) return;
        var dialog = new SessionEditorDialog(row.Profile.Email, row.Profile.DisplayName, row.Profile.Note, L10n.T("Изменить аккаунт", "Edit account")) { Owner = this };
        if (dialog.ShowDialog() == true) await _viewModel.ProviderAccounts.RenameAsync(row, dialog.AccountName, dialog.Email, dialog.Note);
    }

    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        var row = ContextRow(sender); if (row is null) return;
        try { await _viewModel.ProviderAccounts.TogglePauseAsync(row); } catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void ToggleAutoFailoverExclusion_Click(object sender, RoutedEventArgs e)
    {
        var row = ContextRow(sender); if (row is null) return;
        try { await _viewModel.ProviderAccounts.ToggleExcludeFromAutoFailoverAsync(row); } catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void ToggleTrayVisibility_Click(object sender, RoutedEventArgs e)
    {
        var row = ContextRow(sender); if (row is null) return;
        try
        {
            await _viewModel.ProviderAccounts.ToggleTrayVisibilityAsync(row);
            await PopulateTrayMenuAsync(_trayMenu);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void ToggleTrayQuotaVisibility_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is not TrayQuotaVisibilityOptionViewModel option) return;
        try
        {
            await _viewModel.ProviderAccounts.ToggleTrayQuotaVisibilityAsync(option);
            await PopulateTrayMenuAsync(_trayMenu);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void ToggleAppQuotaVisibility_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is not AppQuotaVisibilityOptionViewModel option) return;
        try { await _viewModel.ProviderAccounts.ToggleAppQuotaVisibilityAsync(option); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void AutoFailoverSwitchNow_Click(object sender, RoutedEventArgs e) => _viewModel.Automation.SwitchNowAutoFailover();
    private void AutoFailoverCancel_Click(object sender, RoutedEventArgs e) => _viewModel.CancelAutoFailover();

    private async void ManualUsage_Click(object sender, RoutedEventArgs e)
    {
        var row = ContextRow(sender); if (row is null) return;
        var dialog = new ManualUsageDialog(row) { Owner = this };
        if (dialog.ShowDialog() == true)
            await _viewModel.ProviderAccounts.SaveManualUsageAsync(row, dialog.Windows);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var row = ContextRow(sender); if (row is null) return;
        if (!AppDialog.ShowConfirm(
            L10n.T(
                $"Полностью удалить «{row.Profile.DisplayName}»? Будут безвозвратно удалены сохранённая сессия, лимиты, точки графиков, прогнозы и журнал этого аккаунта.",
                $"Completely delete “{row.Profile.DisplayName}”? Its saved session, quota snapshots, chart points, forecasts, and account history will be permanently removed."),
            L10n.T("Полное удаление аккаунта", "Delete account completely"),
            isDestructive: true,
            owner: this)) return;
        try { await _viewModel.ProviderAccounts.DeleteAsync(row); } catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void SettingChanged_Click(object sender, RoutedEventArgs e) => await _viewModel.SaveSettingsAsync();
    private async void TraySettingChanged_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.SaveSettingsAsync();
        await PopulateTrayMenuAsync(_trayMenu);
    }
    private async void Language_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && sender is ComboBox { SelectedItem: string language }) await _viewModel.SetLanguageAsync(language);
    }
    private async void DarkTheme_Click(object sender, RoutedEventArgs e) => await _viewModel.GeneralSettings.SetThemeAsync(true, () => _viewModel.CurrentSettings());
    private async void LightTheme_Click(object sender, RoutedEventArgs e) => await _viewModel.GeneralSettings.SetThemeAsync(false, () => _viewModel.CurrentSettings());
    private async void ListPreference_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        await _viewModel.ProviderAccounts.ReloadProfilesAsync();
    }

    private async void ConfigureStorage_Click(object sender, RoutedEventArgs e) { try { await _viewModel.Data.ConfigureCredentialStoreAsync(); } catch (Exception ex) { ShowError(ex.Message); } }
    private async void TelegramStatusInterval_SelectionChanged(object sender, SelectionChangedEventArgs e) { try { if (_settingsLoaded && _viewModel.Notifications.SelectedTelegramStatusInterval is not null) { _viewModel.Notifications.TelegramStatusIntervalHours = _viewModel.Notifications.SelectedTelegramStatusInterval.Hours; await _viewModel.Notifications.SaveAsync(NotificationChannelKind.Telegram); } } catch (Exception ex) { ShowError(ex.Message); } }
    private async void DiscordStatusInterval_SelectionChanged(object sender, SelectionChangedEventArgs e) { try { if (_settingsLoaded && _viewModel.Notifications.SelectedDiscordStatusInterval is not null) { _viewModel.Notifications.DiscordStatusIntervalHours = _viewModel.Notifications.SelectedDiscordStatusInterval.Hours; await _viewModel.Notifications.SaveAsync(NotificationChannelKind.Discord); } } catch (Exception ex) { ShowError(ex.Message); } }
    private async void TelegramSettingChanged_Click(object sender, RoutedEventArgs e) { try { if (_settingsLoaded) await _viewModel.Notifications.SaveAsync(NotificationChannelKind.Telegram); } catch (Exception ex) { ShowError(ex.Message); } }
    private async void DiscordSettingChanged_Click(object sender, RoutedEventArgs e) { try { if (_settingsLoaded) await _viewModel.Notifications.SaveAsync(NotificationChannelKind.Discord); } catch (Exception ex) { ShowError(ex.Message); } }
    private async void TelegramDestinationChanged_Click(object sender, RoutedEventArgs e) { try { if (_settingsLoaded) await _viewModel.Notifications.InvalidateConfigurationAsync(NotificationChannelKind.Telegram); } catch (Exception ex) { ShowError(ex.Message); } }
    private async void DiscordDestinationChanged_Click(object sender, RoutedEventArgs e) { try { if (_settingsLoaded) await _viewModel.Notifications.InvalidateConfigurationAsync(NotificationChannelKind.Discord); } catch (Exception ex) { ShowError(ex.Message); } }
    private async void DiscordMode_SelectionChanged(object sender, SelectionChangedEventArgs e) { try { if (_settingsLoaded) await _viewModel.Notifications.InvalidateConfigurationAsync(NotificationChannelKind.Discord); } catch (Exception ex) { ShowError(ex.Message); } }
    private async void TestTelegram_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.Notifications.TestNotificationAsync(NotificationChannelKind.Telegram, TelegramTokenBox.Password);
            if (_viewModel.Notifications.TelegramHasSecret) TelegramTokenBox.Clear();
        }
        catch (Exception ex)
        {
            _viewModel.Notifications.TelegramNotificationStatus = L10n.T("Ошибка: ", "Error: ") + ex.Message;
        }
    }
    private async void TestDiscord_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.Notifications.TestNotificationAsync(NotificationChannelKind.Discord, DiscordSecretBox.Password);
            if (_viewModel.Notifications.DiscordHasSecret) DiscordSecretBox.Clear();
        }
        catch (Exception ex)
        {
            _viewModel.Notifications.DiscordNotificationStatus = L10n.T("Ошибка: ", "Error: ") + ex.Message;
        }
    }
    private async void DeleteTelegramSecret_Click(object sender, RoutedEventArgs e) { try { TelegramTokenBox.Clear(); await _viewModel.Notifications.DeleteSecretAsync(NotificationChannelKind.Telegram); } catch (Exception ex) { ShowError(ex.Message); } }
    private async void DeleteDiscordSecret_Click(object sender, RoutedEventArgs e) { try { DiscordSecretBox.Clear(); await _viewModel.Notifications.DeleteSecretAsync(NotificationChannelKind.Discord); } catch (Exception ex) { ShowError(ex.Message); } }

    private async void ExportAllPackage_Click(object sender, RoutedEventArgs e)
    {
        await RunExportPackageWorkflowAsync(null);
    }

    private async void ExportSelectedPackage_Click(object sender, RoutedEventArgs e)
    {
        await RunExportPackageWorkflowAsync(null, forceSelectedScope: true);
    }

    private async void ExportSingleAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AccountRowViewModel row })
        {
            await RunExportPackageWorkflowAsync(row.Profile.Id, row.Profile.DisplayName);
        }
    }

    private async Task RunExportPackageWorkflowAsync(Guid? preselectedProfileId, string? accountName = null, bool forceSelectedScope = false)
    {
        var profiles = (await _viewModel.Repository.GetProfilesAsync()).ToList();
        if (profiles.Count == 0)
        {
            AppDialog.ShowInfo(L10n.T("Нет доступных профилей для экспорта.", "No profiles available to export."), "Agent Switcher", this);
            return;
        }

        var saveDialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "AgentSwitcher Package (*.agpack)|*.agpack",
            FileName = string.IsNullOrWhiteSpace(accountName)
                ? $"agentswitcher-backup-{DateTime.Now:yyyy-MM-dd}.agpack"
                : $"agentswitcher-{accountName.Replace(" ", "_")}-{DateTime.Now:yyyy-MM-dd}.agpack",
            Title = L10n.T("Экспорт профилей в .agpack", "Export profiles to .agpack")
        };

        if (saveDialog.ShowDialog(this) != true) return;

        var exportDialog = new PackageExportDialog(profiles, preselectedProfileId, showFullEmail: _viewModel.GeneralSettings.ShowFullEmailAddresses) { Owner = this };
        if (forceSelectedScope && exportDialog.ScopeSelectedRadio != null)
        {
            exportDialog.ScopeSelectedRadio.IsChecked = true;
        }

        if (exportDialog.ShowDialog() != true) return;

        _viewModel.IsBusy = true;
        _viewModel.StatusMessage = L10n.T("Экспорт профилей в зашифрованный пакет...", "Exporting profiles to encrypted package...");
        try
        {
            await _viewModel.Data.PackageService.ExportPackageFileAsync(saveDialog.FileName, exportDialog.Password, exportDialog.ExportOptions);
            _viewModel.StatusMessage = L10n.T("Экспорт завершён успешно", "Export completed successfully");
            AppDialog.ShowInfo(L10n.T($"Зашифрованный пакет успешно экспортирован:{Environment.NewLine}{saveDialog.FileName}", $"Encrypted package exported successfully:{Environment.NewLine}{saveDialog.FileName}"), "Agent Switcher", this);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            _viewModel.IsBusy = false;
        }
    }

    private async void ImportPackage_Click(object sender, RoutedEventArgs e)
    {
        var openDialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "AgentSwitcher Package (*.agpack)|*.agpack",
            Title = L10n.T("Импорт профилей из .agpack", "Import profiles from .agpack")
        };

        if (openDialog.ShowDialog(this) != true) return;

        var pwdDialog = new PasswordPromptDialog(isExport: false) { Owner = this };
        if (pwdDialog.ShowDialog() != true) return;

        _viewModel.IsBusy = true;
        _viewModel.StatusMessage = L10n.T("Расшифровка и проверка пакета...", "Decrypting and inspecting package...");
        try
        {
            var preview = await _viewModel.Data.PackageService.GetImportPreviewAsync(openDialog.FileName, pwdDialog.Password);
            _viewModel.IsBusy = false;

            var previewDialog = new PackageImportPreviewDialog(preview, showFullEmail: _viewModel.GeneralSettings.ShowFullEmailAddresses) { Owner = this };
            if (previewDialog.ShowDialog() != true) return;

            _viewModel.IsBusy = true;
            _viewModel.StatusMessage = L10n.T("Импорт выбранных профилей...", "Importing selected profiles...");

            var result = await _viewModel.Data.PackageService.ImportPackageFileWithOptionsAsync(openDialog.FileName, pwdDialog.Password, previewDialog.ImportOptions);
            await _viewModel.ProviderAccounts.ReloadProfilesAsync();
            await _viewModel.ApiConnectionsVm.ReloadApiConnectionsAsync();
            await _viewModel.Data.ReloadHistoryAsync();

            _viewModel.StatusMessage = L10n.T("Импорт завершён успешно", "Import completed successfully");
            if (result.FailedCount > 0)
            {
                AppDialog.ShowWarning(L10n.T($"Импортировано {result.SucceededCount} элементов, но {result.FailedCount} завершились с ошибкой.", $"Imported {result.SucceededCount} items, but {result.FailedCount} failed."), "Agent Switcher", this);
            }
            else
            {
                AppDialog.ShowInfo(L10n.T($"Успешно импортировано {result.ProfileResults.Count(x => x.Success)} профилей и {result.ApiResults.Count(x => x.Success)} API-шлюзов.", $"Successfully imported {result.ProfileResults.Count(x => x.Success)} profiles and {result.ApiResults.Count(x => x.Success)} API connections."), "Agent Switcher", this);
            }
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            _viewModel.IsBusy = false;
        }
    }

    private async void ExportUsageCsv_Click(object sender, RoutedEventArgs e)
    {
        var saveDialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV files (*.csv)|*.csv",
            FileName = $"agentswitcher-usage-{DateTime.Now:yyyy-MM-dd}.csv",
            Title = L10n.T("Экспорт истории лимитов в CSV", "Export Quota History to CSV")
        };
        if (saveDialog.ShowDialog(this) == true)
        {
            try
            {
                await _viewModel.Data.ExportUsageHistoryCsvAsync(saveDialog.FileName);
                AppDialog.ShowInfo(L10n.T("История лимитов успешно экспортирована в CSV.", "Quota history successfully exported to CSV."), "Agent Switcher", this);
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
        }
    }

    private async void ExportSwitchLogCsv_Click(object sender, RoutedEventArgs e)
    {
        var saveDialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV files (*.csv)|*.csv",
            FileName = $"agentswitcher-activity-{DateTime.Now:yyyy-MM-dd}.csv",
            Title = L10n.T("Экспорт журнала активности в CSV", "Export Activity Log to CSV")
        };
        if (saveDialog.ShowDialog(this) == true)
        {
            try
            {
                await _viewModel.Data.ExportSwitchHistoryCsvAsync(saveDialog.FileName);
                AppDialog.ShowInfo(L10n.T("Журнал активности успешно экспортирован в CSV.", "Activity log successfully exported to CSV."), "Agent Switcher", this);
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
        }
    }

    private async void ExportAllJson_Click(object sender, RoutedEventArgs e)
    {
        var saveDialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "JSON files (*.json)|*.json",
            FileName = $"agentswitcher-export-{DateTime.Now:yyyy-MM-dd}.json",
            Title = L10n.T("Экспорт всех данных в JSON", "Export All Data to JSON")
        };
        if (saveDialog.ShowDialog(this) == true)
        {
            try
            {
                await _viewModel.Data.ExportAllDataJsonAsync(saveDialog.FileName);
                AppDialog.ShowInfo(L10n.T("Все данные успешно экспортированы в JSON.", "All data successfully exported to JSON."), "Agent Switcher", this);
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
        }
    }

    private async void CheckIntegrity_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.Advanced.CheckIntegrityAsync();
    }

    private async void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.Advanced.CopyDiagnosticsAsync();
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.Advanced.OpenDataFolder();
    }

    private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.Advanced.OpenLogsFolder();
    }

    private async void ResetUsageHistory_Click(object sender, RoutedEventArgs e)
    {
        if (AppDialog.ShowConfirm(
            L10n.T("Сбросить всю локальную историю лимитов и точек графиков?\n\nВаши аккаунты, ключи и сессии НЕ будут удалены.", "Reset all local quota telemetry and chart data points?\n\nYour accounts, credentials, and sessions will NOT be deleted."),
            L10n.T("Сброс аналитики", "Reset Telemetry"),
            isDestructive: true,
            owner: this))
        {
            await _viewModel.Advanced.ClearUsageHistoryAsync();
        }
    }

    private async void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (AppDialog.ShowConfirm(
            L10n.T("Вы уверены, что хотите полностью очистить историю всех переключений и событий?", "Are you sure you want to completely clear the entire switch and event history?"),
            L10n.T("Очистка истории", "Clear History"),
            isDestructive: true,
            owner: this))
        {
            await _viewModel.Data.ClearHistoryAsync();
        }
    }

    private async void VacuumDatabase_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.Advanced.VacuumDatabaseAsync();
    }

    private async void Import_Click(object sender, RoutedEventArgs e) { try { await _viewModel.Data.ImportAsync(); } catch (Exception ex) { ShowError(ex.Message); } }
    private async void Restore_Click(object sender, RoutedEventArgs e) { if (AppDialog.ShowConfirm(L10n.T("Восстановить последнюю резервную копию auth.json?", "Restore the latest auth.json backup?"), L10n.T("Восстановление", "Restore"), isDestructive: false, owner: this)) await _viewModel.Data.RestoreAsync(); }
    private void About_Click(object sender, RoutedEventArgs e) => new AboutDialog { Owner = this }.ShowDialog();
    private void ShowError(string message) => AppDialog.ShowError(message, owner: this);
}
