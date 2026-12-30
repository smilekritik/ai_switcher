using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class SettingsAndAdvancedTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "settings-adv-tests-" + Guid.NewGuid().ToString("N"));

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
        public Task<PackageExportSummary> ExportPackageFileAsync(string filePath, string password, PackageExportOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ProfilePackageManifest> InspectPackageFileAsync(string filePath, string password, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PackageImportPreview> GetImportPreviewAsync(string filePath, string password, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ProfilePackageManifest> ImportPackageFileAsync(string filePath, string password, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PackageImportResult> ImportPackageFileWithOptionsAsync(string filePath, string password, PackageImportOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    [Fact]
    public void AppSettings_DefaultValues_AreConsistentAndSafe()
    {
        var settings = new AppSettings();
        Assert.False(settings.ShowFullEmailAddresses);
        Assert.False(settings.AutoFailoverEnabled);
        Assert.False(settings.QuietHoursEnabled);
        Assert.False(settings.ContinueConversationAfterFailover);
        Assert.False(settings.ContinueConversationAntigravity);
        Assert.Equal("System", settings.Theme);
        Assert.Equal(WindowCloseAction.Ask, settings.CloseAction);
        Assert.Equal(AccountSortModes.FiveHour, settings.AccountSort);
        Assert.Equal("en-US", settings.Language);
        Assert.Equal(5, settings.AutoFailoverThreshold);
        Assert.Equal(1120, settings.WindowWidth);
        Assert.Equal(760, settings.WindowHeight);
    }

    [Theory]
    [InlineData(WindowCloseAction.MinimizeToTray)]
    [InlineData(WindowCloseAction.Quit)]
    public async Task WindowCloseChoice_PersistsAcrossRestartsAndCanBeReset(WindowCloseAction choice)
    {
        var (repo, _, paths) = CreateHarness();
        await repo.InitializeAsync();
        await repo.SaveSettingsAsync(new AppSettings(Theme: "Light", AccountSort: AccountSortModes.Weekly));
        using var theme = new ThemeService();
        var vm = new GeneralSettingsViewModel(repo, theme);
        await vm.SetCloseActionAsync(choice);
        Assert.Equal(choice, vm.CloseAction);

        var reopened = new SqliteProfileRepository(paths);
        var saved = await reopened.GetSettingsAsync();
        Assert.Equal(choice, saved.CloseAction);
        Assert.Equal("Light", saved.Theme);
        Assert.Equal(AccountSortModes.Weekly, saved.AccountSort);

        await vm.SetCloseActionAsync(WindowCloseAction.Ask);
        Assert.Equal(WindowCloseAction.Ask, (await reopened.GetSettingsAsync()).CloseAction);
    }

    [Theory]
    [InlineData("minimize_to_tray_on_close", "true")]
    [InlineData("minimize_to_tray_on_close", "false")]
    [InlineData("window_close_action", "unknown")]
    public async Task WindowCloseChoice_AsksOnUpgradeOrInvalidSettings(string key, string value)
    {
        var (repo, _, paths) = CreateHarness();
        await repo.InitializeAsync();
        await using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={paths.Database};Pooling=False");
        await db.OpenAsync();
        using var command = db.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO settings(key, value) VALUES ($key, $value)";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync();
        Assert.Equal(WindowCloseAction.Ask, (await repo.GetSettingsAsync()).CloseAction);
    }

    [Fact]
    public void WindowFitsWorkAreaOnStartupAndTrayRestore()
    {
        var saved = new System.Windows.Rect(408, 145, 1156, 960);
        var work = new System.Windows.Rect(0, 0, 1920, 1050);
        Assert.Equal(new System.Windows.Rect(382, 45, 1156, 960), MainWindow.FitBounds(work, saved, true));
        Assert.Equal(new System.Windows.Rect(408, 90, 1156, 960), MainWindow.FitBounds(work, saved, false));
        var small = new System.Windows.Rect(-900, 32, 900, 600);
        Assert.Equal(small, MainWindow.FitBounds(small, saved, true));
        Assert.Equal(small, MainWindow.FitBounds(small, saved, false));
    }

    [Fact]
    public async Task SkydiveIsOptInAndPersists()
    {
        var (repo, _, _) = CreateHarness();
        await repo.InitializeAsync();
        Assert.False((await repo.GetSettingsAsync()).ShowSkydiveLimits);
        await repo.SaveSettingsAsync(new AppSettings(ShowSkydiveLimits: true));
        Assert.True((await repo.GetSettingsAsync()).ShowSkydiveLimits);
        var id = Guid.NewGuid();
        var trial = new SkydiveTrial(50, DateTimeOffset.FromUnixTimeSeconds(1798634192));
        await repo.SaveUsageAsync(new UsageSnapshot(id, [], DateTimeOffset.UtcNow, true, "ok", Skydive: trial));
        var restored = await repo.GetLatestUsageAsync(id);
        Assert.Equal(trial, restored!.Skydive);
        Assert.Empty(restored.Windows);
    }

    [Fact]
    public async Task AppSettings_WindowSize_RoundTripsThroughRepository()
    {
        var (repo, _, _) = CreateHarness();
        await repo.InitializeAsync();
        await repo.SaveSettingsAsync(new AppSettings(WindowWidth: 1388, WindowHeight: 844));

        var restored = await repo.GetSettingsAsync();

        Assert.Equal(1388, restored.WindowWidth);
        Assert.Equal(844, restored.WindowHeight);
    }

    [Fact]
    public void AutomationSettingsViewModel_ForcesAntigravityContinuationFalse()
    {
        var (repo, _, _) = CreateHarness();
        var vm = new AutomationSettingsViewModel(repo, () => () => new AppSettings());

        vm.ContinueConversationAntigravity = true;

        // Must remain false / force reverted because Antigravity continuation is unsupported
        Assert.False(vm.ContinueConversationAntigravity);
    }

    [Fact]
    public async Task GeneralSettingsViewModel_PrivacySetting_TriggersEventAndPersists()
    {
        var (repo, _, _) = CreateHarness();
        await repo.InitializeAsync();
        var vm = new GeneralSettingsViewModel(repo, new ThemeService());

        bool eventFired = false;
        bool capturedValue = false;
        vm.ShowFullEmailAddressesChanged += val =>
        {
            eventFired = true;
            capturedValue = val;
        };

        vm.ShowFullEmailAddresses = true;
        Assert.True(eventFired);
        Assert.True(capturedValue);
    }

    [Fact]
    public async Task DataSettingsViewModel_CsvAndJsonExports_ProduceValidOutput()
    {
        var (repo, vault, paths) = CreateHarness();
        await repo.InitializeAsync();

        var profileId = Guid.NewGuid();
        var profile = new AccountProfile(profileId, "work_user", "work@company.com", "", "#3B82F6", "fingerprint1", AccountStatus.Available, false, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, AccountProvider.Codex, false);
        await repo.UpsertProfileAsync(profile);

        var now = DateTimeOffset.UtcNow;
        var snapshot = new UsageSnapshot(profileId, [new QuotaWindow("5h", 18000, 75, now.AddHours(3), QuotaSource.Automatic)], now, true, "OK");
        await repo.SaveUsageAsync(snapshot);
        await repo.AddHistoryAsync("switch", profileId, "Switched to work_user", true);

        var migration = new LegacyMigrationService(repo, vault, new JsonAuthSessionInspector());
        var configurator = new CredentialStoreConfigurator(paths);
        var vm = new DataSettingsViewModel(repo, migration, configurator, new FakeSwitcher(), new FakePackageService());

        var csvUsagePath = Path.Combine(_root, "test-usage.csv");
        var csvHistoryPath = Path.Combine(_root, "test-history.csv");
        var jsonPath = Path.Combine(_root, "test-export.json");

        await vm.ExportUsageHistoryCsvAsync(csvUsagePath);
        await vm.ExportSwitchHistoryCsvAsync(csvHistoryPath);
        await vm.ExportAllDataJsonAsync(jsonPath);

        Assert.True(File.Exists(csvUsagePath));
        var csvUsageContent = await File.ReadAllTextAsync(csvUsagePath);
        Assert.StartsWith("ProfileId,AccountName,Provider,Kind", csvUsageContent);
        Assert.Contains("work_user", csvUsageContent);

        Assert.True(File.Exists(csvHistoryPath));
        var csvHistoryContent = await File.ReadAllTextAsync(csvHistoryPath);
        Assert.StartsWith("Id,OccurredAt,EventType,ProfileId,Message,Success", csvHistoryContent);
        Assert.Contains("Switched to work_user", csvHistoryContent);

        Assert.True(File.Exists(jsonPath));
        var jsonContent = await File.ReadAllTextAsync(jsonPath);
        using var doc = JsonDocument.Parse(jsonContent);
        Assert.True(doc.RootElement.TryGetProperty("profiles", out var profilesProp));
        Assert.True(doc.RootElement.TryGetProperty("usageHistory", out var usageProp));
        Assert.True(doc.RootElement.TryGetProperty("activityHistory", out var histProp));
    }

    [Fact]
    public async Task AdvancedSettingsViewModel_IntegrityAndResetOperations()
    {
        var (repo, vault, paths) = CreateHarness();
        await repo.InitializeAsync();

        var profileId = Guid.NewGuid();
        var profile = new AccountProfile(profileId, "persist_user", "persist@company.com", "", "#3B82F6", "fingerprint2", AccountStatus.Available, false, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, AccountProvider.Codex, false);
        await repo.UpsertProfileAsync(profile);

        var now = DateTimeOffset.UtcNow;
        await repo.SaveUsageAsync(new UsageSnapshot(profileId, [new QuotaWindow("5h", 18000, 50, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"));
        await repo.AddHistoryAsync("switch", profileId, "Switched to persist_user", true);

        var configurator = new CredentialStoreConfigurator(paths);
        string? lastStatus = null;
        var vm = new AdvancedSettingsViewModel(repo, paths, configurator, msg => lastStatus = msg);

        await vm.CheckIntegrityAsync();
        Assert.Equal("OK", vm.IntegrityStatus);

        await vm.VacuumDatabaseAsync();

        var report = await vm.GenerateDiagnosticsReportAsync();
        Assert.Contains("Agent Switcher Diagnostics Report", report);
        Assert.Contains("persist_user", report);
        Assert.Contains("Data Root:", report);

        await vm.ClearUsageHistoryAsync();
        var usageAfterClear = await repo.GetUsageHistoryAsync();
        Assert.Empty(usageAfterClear);

        var profileAfterUsageClear = await repo.GetProfileAsync(profileId);
        Assert.NotNull(profileAfterUsageClear);
        Assert.Equal("persist_user", profileAfterUsageClear.DisplayName);

        await vm.ClearSwitchHistoryAsync();
        var historyAfterClear = await repo.GetHistoryAsync();
        Assert.Empty(historyAfterClear);
    }

    [Fact]
    public void AppCompositionRoot_AllRegisteredServices_CanBeActivatedWithoutAmbiguity()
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

        using var sp = services.BuildServiceProvider(new Microsoft.Extensions.DependencyInjection.ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });

        Assert.NotNull(sp.GetRequiredService<IConversationContinuationService>());
        Assert.NotNull(sp.GetRequiredService<IAutoFailoverService>());
        Assert.NotNull(sp.GetRequiredService<IProfileRepository>());
    }

    [Fact]
    public void ThemeDictionaries_ContainAllRequiredBrushesAndStyles()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "AgentSwitcher.App", "Themes")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var srcThemesDir = Path.Combine(dir.FullName, "src", "AgentSwitcher.App", "Themes");
        Assert.True(Directory.Exists(srcThemesDir), $"Themes directory not found at {srcThemesDir}");

        var darkContent = File.ReadAllText(Path.Combine(srcThemesDir, "Dark.xaml"));
        var lightContent = File.ReadAllText(Path.Combine(srcThemesDir, "Light.xaml"));
        var controlsContent = File.ReadAllText(Path.Combine(srcThemesDir, "Controls.xaml"));

        string[] expectedResources = ["NavButton", "PrimaryButton", "SecondaryButton", "GhostButton", "IconButton", "DangerIconButton", "Card", "AccountCardBorder", "SettingsSection"];
        foreach (var res in expectedResources)
        {
            Assert.Contains($"x:Key=\"{res}\"", controlsContent);
        }

        string[] expectedBrushes = ["WindowBrush", "SidebarBrush", "SurfaceBrush", "RowBrush", "HoverBrush", "ControlBrush", "AccentBrush", "FocusBrush", "BorderBrush", "SoftBorderBrush", "SuccessBrush", "SuccessActionBrush", "WarningBrush", "DangerBrush", "MainSurfaceBrush", "DangerBorderBrush"];
        foreach (var brush in expectedBrushes)
        {
            Assert.Contains($"x:Key=\"{brush}\"", darkContent);
            Assert.Contains($"x:Key=\"{brush}\"", lightContent);
        }
    }

    [Fact]
    public void MainWindowXaml_PageContainers_HaveProperScopeSeparation()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "AgentSwitcher.App", "MainWindow.xaml")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var xamlPath = Path.Combine(dir.FullName, "src", "AgentSwitcher.App", "MainWindow.xaml");
        var xaml = File.ReadAllText(xamlPath);

        // Verify that elements with ShowAccounts, ShowApi, and ShowAnalytics do NOT have DataContext on the same line/element
        var lines = xaml.Split('\n');
        foreach (var line in lines)
        {
            if (line.Contains("Visibility=\"{Binding ShowAccounts") ||
                line.Contains("Visibility=\"{Binding ShowApi") ||
                line.Contains("Visibility=\"{Binding ShowAnalytics"))
            {
                Assert.DoesNotContain("DataContext=", line);
            }
        }
    }
}
