using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class FeatureViewModelsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "feature-vm-tests-" + Guid.NewGuid().ToString("N"));

    private (SqliteProfileRepository Repo, DpapiCredentialVault Vault, AppPaths Paths) CreateHarness()
    {
        var paths = new AppPaths(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
        paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        var vault = new DpapiCredentialVault(paths);
        return (repo, vault, paths);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }
        catch { }
    }

    private sealed class FakeSwitcher : IAccountSwitchService
    {
        public Task<SessionDescriptor?> GetLiveSessionAsync(CancellationToken cancellationToken = default) => Task.FromResult<SessionDescriptor?>(null);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string email = "", string note = "", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> PrepareNewLoginAsync(CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(true, null, null, null, "ok"));
        public Task<SwitchResult> SwitchAsync(Guid profileId, bool launch, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SwitchResult(true, profileId, profileId, null, "Switched"));
        public Task<SwitchResult> SwitchAsync(Guid profileId, bool launch, IProgress<SwitchProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SwitchResult(true, profileId, profileId, null, "Switched"));
        public Task<SwitchResult> RestoreLatestAsync(CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(true, null, null, null, "Restored"));
    }

    private sealed class FakePackageService : IProfilePackageService
    {
        public Task<byte[]> ExportPackageBytesAsync(string password, PackageExportOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task ExportPackageFileAsync(string filePath, string password, PackageExportOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ProfilePackageManifest> InspectPackageFileAsync(string filePath, string password, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PackageImportPreview> GetImportPreviewAsync(string filePath, string password, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ProfilePackageManifest> ImportPackageFileAsync(string filePath, string password, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PackageImportResult> ImportPackageFileWithOptionsAsync(string filePath, string password, PackageImportOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    [Fact]
    public void AutomationSettingsViewModel_InitializeAndRebuildOptions()
    {
        var (repo, _, _) = CreateHarness();
        var vm = new AutomationSettingsViewModel(repo, () => () => new AppSettings("", "Dark", true, "Detailed", "Recommended", "en-US", true, true, true, true, true, true, "RoundRobin", 10, true, true, false, true, 15, false, false, true, false, "", "", "", "", true, "22:00", "07:00", true, false, true, true, false, "Resume."));

        var settings = new AppSettings("", "Dark", true, "Detailed", "Recommended", "en-US", true, true, true, true, true, true, "RoundRobin", 10, true, true, false, true, 15, false, false, true, false, "", "", "", "", true, "22:00", "07:00", true, false, true, true, false, "Resume.");

        vm.Initialize(settings);

        Assert.True(vm.AutoFailoverEnabled);
        Assert.Equal("RoundRobin", vm.AutoFailoverPolicy);
        Assert.Equal(10, vm.AutoFailoverThreshold);
        Assert.True(vm.AutoRefreshEnabled);
        Assert.Equal(15, vm.AutoRefreshIntervalMinutes);
        Assert.True(vm.QuietHoursEnabled);
        Assert.Equal("22:00", vm.QuietHoursStart);
        Assert.Equal("07:00", vm.QuietHoursEnd);
        Assert.True(vm.QuietHoursAllowCritical);

        Assert.NotEmpty(vm.AutoRefreshIntervalOptions);
        Assert.NotEmpty(vm.AutoFailoverPolicyOptions);
        Assert.NotEmpty(vm.AutoFailoverThresholdOptions);
    }

    [Fact]
    public async Task NotificationsSettingsViewModel_ChannelHealth_And_SecretOperations()
    {
        var (repo, _, paths) = CreateHarness();
        var secretStore = new DpapiNotificationSecretStore(paths);
        var settingsRepo = new SqliteNotificationSettingsRepository(paths);
        await settingsRepo.InitializeAsync();

        var dispatcher = new NotificationDispatcher(settingsRepo, secretStore, [], repo);
        var vm = new NotificationsSettingsViewModel(settingsRepo, secretStore, dispatcher);
        await vm.LoadAsync();

        // Initially not configured
        Assert.False(vm.TelegramEnabled);
        Assert.Equal("#94A3B8", vm.TelegramHealthColor);

        // Save secret and destination
        await secretStore.SaveAsync(NotificationChannelKind.Telegram, "123456:ABC-DEF1234ghIkl-zyx57W2v1u123ew11");
        await settingsRepo.SaveAsync(new NotificationChannelSettings(NotificationChannelKind.Telegram, true, "12345678", NotificationEventType.AccountSwitched | NotificationEventType.QuotaLow, IsVerified: true, HasSecret: true));

        await vm.LoadAsync();
        Assert.True(vm.TelegramHasSecret);
        Assert.True(vm.TelegramVerified);
        Assert.Equal("#34D399", vm.TelegramHealthColor);

        // Delete secret
        await vm.DeleteSecretAsync(NotificationChannelKind.Telegram);
        Assert.False(vm.TelegramHasSecret);
        Assert.False(vm.TelegramVerified);
        Assert.False(vm.TelegramEnabled);
    }

    [Fact]
    public async Task DataSettingsViewModel_HistoryAndMaintenanceOperations()
    {
        L10n.Apply("en-US");
        var (repo, vault, paths) = CreateHarness();
        await repo.InitializeAsync();
        await repo.AddHistoryAsync("switch", null, "Switched to Codex A", true);
        await repo.AddHistoryAsync("delete", null, "Deleted account", true);

        var migration = new LegacyMigrationService(repo, vault, new JsonAuthSessionInspector());
        var configurator = new CredentialStoreConfigurator(paths);

        var vm = new DataSettingsViewModel(repo, migration, configurator, new FakeSwitcher(), new FakePackageService());
        await vm.ReloadHistoryAsync();

        Assert.Equal(2, vm.History.Count);
        Assert.Equal("SWITCH", vm.History[1].BadgeText);
        Assert.Equal("DELETE", vm.History[0].BadgeText);

        // Clear history
        await vm.ClearHistoryAsync();
        Assert.Empty(vm.History);

        // Vacuum test
        await vm.VacuumDatabaseAsync();
    }

    [Fact]
    public async Task GeneralSettingsViewModel_ThemeAndLanguageChange()
    {
        var (repo, _, _) = CreateHarness();
        await repo.InitializeAsync();
        var themeService = new ThemeService();
        var vm = new GeneralSettingsViewModel(repo, themeService);

        var settings = new AppSettings("", "Dark", true, "Detailed", "Recommended", "en-US", true, true, true, true, true, false, "SmartHighestQuota", 5, true, true, true, true, 5, false, false, true, false, "", "", "", "", false, "23:00", "08:00", false, false, true, true, false, "Resume.");
        vm.Initialize(settings);

        Assert.True(vm.IsDarkTheme);
        Assert.Equal("English", vm.SelectedLanguage);

        await vm.SetThemeAsync(false, () => settings with { Theme = "Light" });
        Assert.False(vm.IsDarkTheme);
    }

    private IServiceProvider CreateServiceProvider()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var paths = new AppPaths(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
        paths.EnsureDirectories();
        services.AddSingleton(paths);
        services.AddSingleton<IProfileRepository, SqliteProfileRepository>();
        services.AddSingleton<ICredentialVault, DpapiCredentialVault>();
        services.AddSingleton<IAuthSessionInspector, JsonAuthSessionInspector>();
        services.AddSingleton<ILiveAuthStore, LiveAuthFileStore>();
        services.AddSingleton<ICodexProcessService, CodexProcessService>();
        services.AddSingleton<IBackupService, EncryptedBackupService>();
        services.AddSingleton<IAccountSwitchService, AccountSwitchService>();
        services.AddSingleton<IClaudeSessionService, ClaudeSessionService>();
        services.AddSingleton(AntigravityPaths.Default);
        services.AddSingleton<IAntigravityLiveClient, AntigravityLanguageServerClient>();
        services.AddSingleton<IAntigravityProcessController, AntigravityProcessController>();
        services.AddSingleton<IAntigravitySessionService, AntigravitySessionService>();
        services.AddSingleton<IContinuationProcessLauncher, DefaultContinuationProcessLauncher>();
        services.AddSingleton<IContinuationToolInspector, DefaultContinuationToolInspector>();
        services.AddSingleton<IConversationContinuationService, ConversationContinuationService>();
        services.AddSingleton<IApiConnectionService, ApiConnectionService>();
        services.AddSingleton<IMigrationService, LegacyMigrationService>();
        services.AddSingleton<ICredentialStoreConfigurator, CredentialStoreConfigurator>();
        services.AddSingleton(new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(12) });
        services.AddSingleton<IUsageProvider, CodexUsageProvider>();
        services.AddSingleton<IClaudeUsageProvider, ClaudeUsageProvider>();
        services.AddSingleton<IAntigravityUsageProvider, AntigravityUsageProvider>();
        services.AddSingleton<INotificationSettingsRepository, SqliteNotificationSettingsRepository>();
        services.AddSingleton<INotificationSecretStore, DpapiNotificationSecretStore>();
        services.AddSingleton<INotificationEventDetector, NotificationEventDetector>();
        services.AddSingleton<INotificationSender, TelegramNotificationSender>();
        services.AddSingleton<INotificationSender, DiscordNotificationSender>();
        services.AddSingleton<INotificationDispatcher, NotificationDispatcher>();
        services.AddSingleton<IAutoFailoverService, AutoFailoverService>();
        services.AddSingleton<IProfilePackageService, ProfilePackageService>();
        services.AddSingleton<IStateSyncService, StateSyncService>();
        services.AddSingleton<IUsageRefreshService, UsageRefreshService>();
        services.AddSingleton<ILiveSessionDetector, LiveSessionDetector>();
        services.AddSingleton<INotificationMonitor, NotificationMonitor>();
        services.AddSingleton<ThemeService>();
        services.AddSingleton<MainWindowViewModel>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task MainWindowViewModel_NavigationVisibilityIsMutuallyExclusive()
    {
        var sp = CreateServiceProvider();
        var repo = sp.GetRequiredService<IProfileRepository>();
        await repo.InitializeAsync();
        var apiService = sp.GetRequiredService<IApiConnectionService>();
        await apiService.InitializeAsync();
        var vm = sp.GetRequiredService<MainWindowViewModel>();

        // 1. Initial / Default: Accounts visible
        Assert.True(vm.ShowAccounts);
        Assert.False(vm.ShowApi);
        Assert.False(vm.ShowAnalytics);
        Assert.False(vm.ShowSettings);

        // 2. Navigate to API
        await vm.ShowApiAsync();
        Assert.False(vm.ShowAccounts);
        Assert.True(vm.ShowApi);
        Assert.False(vm.ShowAnalytics);
        Assert.False(vm.ShowSettings);

        // 3. Navigate to Analytics
        vm.ShowAnalyticsPage();
        Assert.False(vm.ShowAccounts);
        Assert.False(vm.ShowApi);
        Assert.True(vm.ShowAnalytics);
        Assert.False(vm.ShowSettings);

        // 4. Navigate to Settings
        vm.ShowSettingsPage();
        Assert.False(vm.ShowAccounts);
        Assert.False(vm.ShowApi);
        Assert.False(vm.ShowAnalytics);
        Assert.True(vm.ShowSettings);

        // 5. Navigate back to Codex
        await vm.SetProviderAsync(AccountProvider.Codex);
        Assert.True(vm.ShowAccounts);
        Assert.False(vm.ShowApi);
        Assert.False(vm.ShowAnalytics);
        Assert.False(vm.ShowSettings);

        vm.Shutdown();
    }

    [Fact]
    public void Analytics_ChartGeometriesAndBrushes_AreFrozenForCrossThreadSafety()
    {
        // 1. SplineCalculator with empty & non-empty points
        var (emptyLine, emptyArea) = SplineCalculator.BuildSplines([], 180, 0);
        Assert.True(emptyLine.IsFrozen);
        Assert.True(emptyArea.IsFrozen);

        var pts = new System.Windows.Point[] { new(0, 50), new(100, 80), new(200, 30) };
        var (lineGeo, areaGeo) = SplineCalculator.BuildSplines(pts, 180, 0);
        Assert.True(lineGeo.IsFrozen);
        Assert.True(areaGeo.IsFrozen);

        // 2. ChartDataPointViewModel
        var dp = new ChartDataPointViewModel(10, 20, 85.5, DateTimeOffset.Now, "12:00", "acc1", "5h", "#10B981");
        Assert.True(dp.PointBrush.IsFrozen);

        // 3. ChartSeriesViewModel
        var series = new ChartSeriesViewModel("codex", "Codex", "#3B82F6", lineGeo, areaGeo, [dp]);
        Assert.True(series.StrokeBrush.IsFrozen);
        Assert.True(series.FillBrush.IsFrozen);
        Assert.True(series.LineGeometry.IsFrozen);
        Assert.True(series.AreaGeometry.IsFrozen);

        // 4. ChartHoverItemViewModel
        var hover = new ChartHoverItemViewModel("Codex", "85%", "#3B82F6");
        Assert.True(hover.ColorBrush.IsFrozen);

        // 5. ChartEventMarkerViewModel
        var marker = new ChartEventMarkerViewModel(50, DateTimeOffset.Now, "12:00", "Switch", "Switched", "★", "#F59E0B");
        Assert.True(marker.MarkerBrush.IsFrozen);
    }
}
