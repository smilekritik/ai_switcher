using System.Net.Http;
using System.IO;
using System.Windows;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using System.Windows.Threading;
using System.IO.Pipes;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace AgentSwitcher.App;

public partial class App : System.Windows.Application
{
    private const string InstanceMutexName = @"Local\AgentSwitcher.SingleInstance";
    private static readonly string InstancePipeName = "AgentSwitcher.SingleInstance." + Environment.UserName;
    private ServiceProvider? _services;
    private Mutex? _instanceMutex;
    private CancellationTokenSource? _instanceListenerCancellation;
    private Task? _instanceListener;
    private volatile bool _restoreRequested;
    internal const string CheckUpdatesFlag = "--check-updates";
    internal bool CheckOnLaunch { get; private set; }

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        EventManager.RegisterClassHandler(
            typeof(System.Windows.Controls.ComboBox),
            UIElement.PreviewMouseWheelEvent,
            new System.Windows.Input.MouseWheelEventHandler(OnComboBoxPreviewMouseWheel));
        EventManager.RegisterClassHandler(
            typeof(System.Windows.Controls.Slider),
            UIElement.PreviewMouseWheelEvent,
            new System.Windows.Input.MouseWheelEventHandler(OnControlPreviewMouseWheel));
    }

    private static void OnComboBoxPreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (sender is System.Windows.Controls.ComboBox comboBox && !comboBox.IsDropDownOpen)
        {
            e.Handled = true;
            var parent = System.Windows.Media.VisualTreeHelper.GetParent(comboBox) as UIElement;
            parent?.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = sender
            });
        }
    }

    private static void OnControlPreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (sender is DependencyObject dobj)
        {
            var parent = System.Windows.Media.VisualTreeHelper.GetParent(dobj) as UIElement;
            parent?.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = sender
            });
        }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        if (await TryRunCredentialHelperAsync(e.Args)) { Shutdown(); return; }
        if (e.Args is [UpdateInstaller.RestartFlag, var pid] && int.TryParse(pid, out var previous) && previous > 0 && previous != Environment.ProcessId)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(previous);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException) { }
        }
        CheckOnLaunch = e.Args.Contains(CheckUpdatesFlag, StringComparer.OrdinalIgnoreCase);
        _instanceMutex = new Mutex(true, InstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            var sent = await SignalExistingInstanceAsync(CheckOnLaunch ? "UPDATE" : "SHOW");
            L10n.Apply(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("en", StringComparison.OrdinalIgnoreCase)
                ? "English"
                : "Русский");
            if (!CheckOnLaunch) new AlreadyRunningDialog().ShowDialog();
            else if (!sent) AppDialog.ShowError(L10n.T("Не удалось связаться с Agent Switcher. Повторите попытку.", "Could not reach Agent Switcher. Please try again."));
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown();
            return;
        }
        StartInstanceListener();
        try { await StartAsync(e.Args); }
        catch (Exception ex)
        {
            var log = await WriteErrorAsync("startup-error.log", ex);
            AppDialog.ShowError(L10n.T($"Приложение не удалось запустить. Подробности сохранены в:{Environment.NewLine}{log}", $"Agent Switcher could not start. Details were saved to:{Environment.NewLine}{log}"), details: ex.ToString());
            Shutdown(1);
        }
    }

    private async Task StartAsync(string[] args)
    {
        var services = new ServiceCollection();
        var paths = AppPaths.ForCurrentUser();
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
        services.AddSingleton(new HttpClient { Timeout = TimeSpan.FromSeconds(12) });
        services.AddSingleton<GitHubUpdates>();
        services.AddSingleton<CodexUsageProvider>();
        services.AddSingleton<IUsageProvider>(sp => sp.GetRequiredService<CodexUsageProvider>());
        services.AddSingleton<ICodexResetCreditService>(sp => sp.GetRequiredService<CodexUsageProvider>());
        services.AddSingleton<IClaudeUsageProvider, ClaudeUsageProvider>();
        services.AddSingleton<IAntigravityUsageProvider, AntigravityUsageProvider>();
        services.AddSingleton<INotificationSettingsRepository, SqliteNotificationSettingsRepository>();
        services.AddSingleton<INotificationSecretStore, DpapiNotificationSecretStore>();
        services.AddSingleton<INotificationEventDetector, NotificationEventDetector>();
        services.AddSingleton<TelegramNotificationSender>();
        services.AddSingleton<INotificationSender>(sp => sp.GetRequiredService<TelegramNotificationSender>());
        services.AddSingleton<TelegramProfiles>();
        services.AddSingleton<TelegramBot>();
        services.AddSingleton<INotificationSender, DiscordNotificationSender>();
        services.AddSingleton<INotificationDispatcher, NotificationDispatcher>();
        services.AddSingleton<IAutoFailoverService, AutoFailoverService>();
        services.AddSingleton<IProfilePackageService, ProfilePackageService>();
        services.AddSingleton<IStateSyncService, StateSyncService>();
        services.AddSingleton<IUsageRefreshService, UsageRefreshService>();
        services.AddSingleton<CodexWindowService>();
        services.AddSingleton<IProfileIdentityService, ProfileIdentityService>();
        services.AddSingleton<ILiveSessionDetector, LiveSessionDetector>();
        services.AddSingleton<INotificationMonitor, NotificationMonitor>();
        services.AddSingleton<ThemeService>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<MainWindow>();
        _services = services.BuildServiceProvider();
        var repository = _services.GetRequiredService<IProfileRepository>();
        await repository.InitializeAsync();
        await _services.GetRequiredService<INotificationSettingsRepository>().InitializeAsync();
        await _services.GetRequiredService<TelegramProfiles>().InitializeAsync();
        // Before anything compares sessions: bring older Codex fingerprints in line with each
        // profile's own saved session so no saved account is mistaken for an unknown one.
        try { await _services.GetRequiredService<IAccountSwitchService>().RepairProfileIdentitiesAsync(); }
        catch { /* best effort; switching repairs lazily as well */ }
        var apiConnectionService = _services.GetRequiredService<IApiConnectionService>();
        await apiConnectionService.InitializeAsync();
        var startupSettings = await repository.GetSettingsAsync();
        _services.GetRequiredService<ThemeService>().Apply(startupSettings.Theme);
        L10n.Apply(startupSettings.Language);
        if (args.Any(x => string.Equals(x, "--refresh-api-usage", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var profile in await apiConnectionService.GetAllAsync())
                await apiConnectionService.RefreshUsageAsync(profile.Id);
            Shutdown();
            return;
        }
        if (args.Any(x => string.Equals(x, "--apply-latest-claude-api", StringComparison.OrdinalIgnoreCase)))
        {
            var profile = (await apiConnectionService.GetAllAsync()).FirstOrDefault(x => x.Targets.HasFlag(ApiTarget.Claude))
                ?? throw new InvalidOperationException("Профиль API для Claude не найден.");
            await apiConnectionService.ApplyAsync(profile.Id, ApiTarget.Claude);
            Shutdown();
            return;
        }
        if (args.Any(x => string.Equals(x, "--import-claude-current", StringComparison.OrdinalIgnoreCase)))
        {
            await _services.GetRequiredService<IClaudeSessionService>().CaptureCurrentAsync("Claude — текущая сессия", "Импортировано из Claude Desktop / Claude Code");
            Shutdown();
            return;
        }
        if (args.Any(x => string.Equals(x, "--import-legacy", StringComparison.OrdinalIgnoreCase)))
        {
            var migration = _services.GetRequiredService<IMigrationService>();
            await migration.ImportAsync(migration.Discover());
            var live = await _services.GetRequiredService<IAccountSwitchService>().GetLiveProfileAsync();
            if (live is not null) await _services.GetRequiredService<IProfileRepository>().SetActiveAsync(live.Id, DateTimeOffset.UtcNow);
            Shutdown();
            return;
        }
        var startMinimized = args.Any(x => string.Equals(x, "--minimized", StringComparison.OrdinalIgnoreCase) || string.Equals(x, "-minimized", StringComparison.OrdinalIgnoreCase) || string.Equals(x, "/minimized", StringComparison.OrdinalIgnoreCase));
        var window = _services.GetRequiredService<MainWindow>();
        MainWindow = window;
        if (startMinimized)
        {
            window.ShowInTaskbar = false;
            window.Hide();
            _ = window.EnsureInitializedAsync().ContinueWith(
                t => _ = WriteErrorAsync("startup-error.log", t.Exception!.GetBaseException()),
                TaskContinuationOptions.OnlyOnFaulted);
        }
        else
        {
            window.Show();
        }
        if (_restoreRequested) window.RestoreFromTray();
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        if (CheckOnLaunch) _ = Dispatcher.BeginInvoke(window.CheckForUpdates);
    }

    private static async Task<bool> TryRunCredentialHelperAsync(string[] args)
    {
        var index = Array.FindIndex(args, x => x.Equals("--credential-helper", StringComparison.OrdinalIgnoreCase));
        var isClaudeHelper = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLAUDE_HELPER_CONTEXT"));
        if (index < 0 && !isClaudeHelper) return false;
        Guid id;
        if (index >= 0)
        {
            if (index + 1 >= args.Length || !Guid.TryParse(args[index + 1], out id)) return true;
        }
        else
        {
            var appPaths = AppPaths.ForCurrentUser();
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = appPaths.Database, Mode = SqliteOpenMode.ReadOnly }.ToString());
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "SELECT id FROM api_connections WHERE is_active_claude=1 LIMIT 1";
            var active = await command.ExecuteScalarAsync();
            if (active is not string value || !Guid.TryParse(value, out id)) return true;
        }
        var bytes = await new DpapiCredentialVault(AppPaths.ForCurrentUser()).ReadAsync(id);
        try { await Console.Out.WriteAsync(System.Text.Encoding.UTF8.GetString(bytes)); await Console.Out.FlushAsync(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        return true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceListenerCancellation?.Cancel();
        try { _instanceListener?.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _instanceListenerCancellation?.Dispose();
        if (_instanceMutex is not null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch (ApplicationException) { }
            _instanceMutex.Dispose();
        }
        _services?.Dispose();
        base.OnExit(e);
    }

    private void StartInstanceListener()
    {
        _instanceListenerCancellation = new CancellationTokenSource();
        var cancellationToken = _instanceListenerCancellation.Token;
        _instanceListener = Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await using var pipe = new NamedPipeServerStream(
                        InstancePipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(cancellationToken);
                    using var reader = new StreamReader(pipe);
                    var command = await reader.ReadLineAsync(cancellationToken);
                    if (command is "SHOW" or "UPDATE")
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (MainWindow is MainWindow window)
                            {
                                if (command == "UPDATE") Dispatcher.BeginInvoke(window.CheckForUpdates);
                                else window.RestoreFromTray();
                            }
                            else if (command == "UPDATE") CheckOnLaunch = true;
                            else _restoreRequested = true;
                        });
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                catch (IOException) when (!cancellationToken.IsCancellationRequested) { await Task.Delay(150, cancellationToken); }
            }
        }, cancellationToken);
    }

    private static async Task<bool> SignalExistingInstanceAsync(string command)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", InstancePipeName, PipeDirection.Out, PipeOptions.Asynchronous);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await pipe.ConnectAsync(timeout.Token);
            await using var writer = new StreamWriter(pipe) { AutoFlush = true };
            await writer.WriteLineAsync(command);
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException) { return false; }
    }

    private async void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var log = await WriteErrorAsync("runtime-error.log", e.Exception);
        AppDialog.ShowError(L10n.T($"Произошла ошибка интерфейса. Подробности сохранены в:{Environment.NewLine}{log}", $"An interface error occurred. Details were saved to:{Environment.NewLine}{log}"), details: e.Exception.ToString());
        e.Handled = true;
    }

    private static async Task<string> WriteErrorAsync(string fileName, Exception exception)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentSwitcher");
        Directory.CreateDirectory(directory);
        var log = Path.Combine(directory, fileName);
        await File.WriteAllTextAsync(log, $"{DateTimeOffset.Now:O}{Environment.NewLine}{exception}");
        return log;
    }
}
