using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.App;

public sealed partial class AdvancedSettingsViewModel : ObservableObject
{
    private readonly IProfileRepository _repository;
    private readonly AppPaths _paths;
    private readonly ICredentialStoreConfigurator _credentialStore;
    private readonly Action<string>? _setStatusMessage;
    private readonly Action<bool>? _setBusy;

    [ObservableProperty] private string integrityStatus = "";
    [ObservableProperty] private string diagnosticsSummary = "";

    public AdvancedSettingsViewModel(
        IProfileRepository repository,
        AppPaths paths,
        ICredentialStoreConfigurator credentialStore,
        Action<string>? setStatusMessage = null,
        Action<bool>? setBusy = null)
    {
        _repository = repository;
        _paths = paths;
        _credentialStore = credentialStore;
        _setStatusMessage = setStatusMessage;
        _setBusy = setBusy;
    }

    public string AdvancedSettingsText => T("Дополнительно", "Advanced");
    public string AdvancedTitle => T("Расширенные настройки и обслуживание", "Advanced Settings & Maintenance");
    public string AdvancedHelp => T("Технические инструменты для проверки целостности, сжатия базы данных, просмотра логов и диагностики.", "Technical utilities for database maintenance, troubleshooting, logs inspection, and diagnostics.");

    public string DatabaseMaintenanceTitle => T("Обслуживание базы данных", "Database Maintenance");
    public string DatabaseMaintenanceHelp => T("Проверка целостности и физическая оптимизация (VACUUM) файлов SQLite для освобождения места.", "Integrity verification and compaction (VACUUM) for SQLite databases to reclaim disk space.");
    public string CheckIntegrityText => T("Проверить целостность БД", "Check database integrity");
    public string VacuumDatabaseText => T("Сжать базу данных (VACUUM)", "Compact database (VACUUM)");

    public string DiagnosticsTitle => T("Диагностика и системные папки", "Diagnostics & System Folders");
    public string DiagnosticsHelp => T("Быстрый доступ к папке приложения, журналам событий и диагностическому отчёту для поддержки.", "Quick access to application data folder, log files, and diagnostic reports.");
    public string CopyDiagnosticsText => T("Скопировать диагностику", "Copy diagnostics");
    public string OpenDataFolderText => T("Открыть папку данных", "Open data folder");
    public string OpenLogsFolderText => T("Открыть папку логов", "Open logs folder");

    public string LocalDataResetTitle => T("Очистка истории и телеметрии", "History & telemetry reset");
    public string LocalDataResetHelp => T("Сброс локальной истории лимитов или журнала переключений. Ваши аккаунты, ключи и активные сессии НЕ удаляются.", "Clearing local quota telemetry or switch history. Your accounts, credentials, and active sessions will NOT be deleted.");
    public string DangerZoneTitle => LocalDataResetTitle;
    public string DangerZoneHelp => LocalDataResetHelp;
    public string ResetUsageHistoryText => T("Сбросить историю лимитов", "Reset usage history");
    public string ClearSwitchHistoryText => T("Очистить историю переключений", "Clear switch history");

    public string AppDataPathLabel => T($"Папка данных: {_paths.Root}", $"Data path: {_paths.Root}");
    public string AppDbPathLabel => T($"База данных: {_paths.Database}", $"Database: {_paths.Database}");

    public async Task CheckIntegrityAsync()
    {
        _setBusy?.Invoke(true);
        _setStatusMessage?.Invoke(T("Проверка целостности базы данных...", "Checking database integrity..."));
        try
        {
            var result = await _repository.CheckIntegrityAsync();
            IntegrityStatus = result;
            if (result.Equals("OK", StringComparison.OrdinalIgnoreCase))
            {
                _setStatusMessage?.Invoke(T("Целостность базы данных в порядке (OK)", "Database integrity is OK"));
            }
            else
            {
                _setStatusMessage?.Invoke(T("Обнаружены проблемы целостности: ", "Integrity issues detected: ") + result);
            }
        }
        catch (Exception ex)
        {
            IntegrityStatus = "Error: " + ex.Message;
            _setStatusMessage?.Invoke(T("Ошибка проверки целостности: ", "Integrity check error: ") + ex.Message);
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task VacuumDatabaseAsync()
    {
        _setBusy?.Invoke(true);
        _setStatusMessage?.Invoke(T("Сжатие базы данных...", "Compacting database..."));
        try
        {
            await _repository.VacuumDatabaseAsync();
            _setStatusMessage?.Invoke(T("База данных успешно оптимизирована (VACUUM)", "Database successfully compacted (VACUUM)"));
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Ошибка оптимизации: ", "Compaction failed: ") + ex.Message);
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task ClearUsageHistoryAsync()
    {
        _setBusy?.Invoke(true);
        _setStatusMessage?.Invoke(T("Очистка истории использования и графиков...", "Clearing usage history and chart data..."));
        try
        {
            await _repository.ClearUsageHistoryAsync();
            _setStatusMessage?.Invoke(T("История использования успешно очищена", "Usage history cleared successfully"));
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Ошибка очистки истории: ", "Clear failed: ") + ex.Message);
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task ClearSwitchHistoryAsync(Func<Task>? onHistoryCleared = null)
    {
        _setBusy?.Invoke(true);
        _setStatusMessage?.Invoke(T("Очистка журнала активности...", "Clearing activity logs..."));
        try
        {
            await _repository.ClearHistoryAsync();
            if (onHistoryCleared is not null) await onHistoryCleared();
            _setStatusMessage?.Invoke(T("История переключений очищена", "Switch history cleared"));
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Ошибка очистки: ", "Clear failed: ") + ex.Message);
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task<string> GenerateDiagnosticsReportAsync()
    {
        var profiles = await _repository.GetProfilesAsync();
        var settings = await _repository.GetSettingsAsync();
        var history = await _repository.GetHistoryAsync(10);

        var appDbInfo = File.Exists(_paths.Database) ? new FileInfo(_paths.Database).Length : 0;
        var usageDbInfo = File.Exists(_paths.UsageDatabase) ? new FileInfo(_paths.UsageDatabase).Length : 0;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== Agent Switcher Diagnostics Report ===");
        sb.AppendLine($"Generated At: {DateTimeOffset.UtcNow:u}");
        sb.AppendLine($"OS Version: {Environment.OSVersion}");
        sb.AppendLine($"64-bit OS: {Environment.Is64BitOperatingSystem}, 64-bit Process: {Environment.Is64BitProcess}");
        sb.AppendLine($".NET Runtime: {Environment.Version}");
        sb.AppendLine();
        sb.AppendLine("--- Paths ---");
        sb.AppendLine($"Data Root: {_paths.Root}");
        sb.AppendLine($"App Database: {_paths.Database} ({appDbInfo / 1024.0:F1} KB)");
        sb.AppendLine($"Usage Database: {_paths.UsageDatabase} ({usageDbInfo / 1024.0:F1} KB)");
        sb.AppendLine($"Vault Path: {_paths.Vault}");
        sb.AppendLine($"Backups Path: {_paths.Backups}");
        sb.AppendLine($"Codex Home: {_paths.CodexHome}");
        sb.AppendLine($"Credential Store State: {_credentialStore.GetState()}");
        sb.AppendLine();
        sb.AppendLine("--- Profiles ---");
        sb.AppendLine($"Total Profiles: {profiles.Count}");
        sb.AppendLine($"Codex: {profiles.Count(p => p.Provider == AccountProvider.Codex)}");
        sb.AppendLine($"Claude: {profiles.Count(p => p.Provider == AccountProvider.Claude)}");
        sb.AppendLine($"Antigravity IDE: {profiles.Count(p => p.Provider == AccountProvider.Antigravity)}");
        sb.AppendLine($"Active Profile: {profiles.FirstOrDefault(p => p.IsActive)?.DisplayName ?? "None"}");
        sb.AppendLine($"Paused Profiles: {profiles.Count(p => p.IsPaused)}");
        sb.AppendLine($"Excluded from Auto-Failover: {profiles.Count(p => p.IsExcludedFromAutoFailover())}");
        sb.AppendLine();
        sb.AppendLine("--- Settings ---");
        sb.AppendLine($"Theme: {settings.Theme}");
        sb.AppendLine($"Language: {settings.Language}");
        sb.AppendLine($"Auto-Failover Enabled: {settings.AutoFailoverEnabled} (Policy: {settings.AutoFailoverPolicy}, Threshold: {settings.AutoFailoverThreshold}%)");
        sb.AppendLine($"Auto-Refresh Enabled: {settings.AutoRefreshEnabled} (Interval: {settings.AutoRefreshIntervalMinutes} min)");
        sb.AppendLine($"Quiet Hours: {settings.QuietHoursEnabled} ({settings.QuietHoursStart} - {settings.QuietHoursEnd}, AllowCritical: {settings.QuietHoursAllowCritical})");
        sb.AppendLine($"Show Full Emails: {settings.ShowFullEmailAddresses}");
        sb.AppendLine($"Start With Windows: {settings.StartWithWindows}, Minimized: {settings.StartMinimizedToTray}");
        sb.AppendLine();
        sb.AppendLine("--- Recent History (Top 5) ---");
        foreach (var h in history.Take(5))
        {
            sb.AppendLine($"[{h.OccurredAt:yyyy-MM-dd HH:mm:ss}] [{h.EventType}] (Success={h.Success}): {h.Message}");
        }

        return sb.ToString();
    }

    public async Task CopyDiagnosticsAsync()
    {
        try
        {
            var report = await GenerateDiagnosticsReportAsync();
            System.Windows.Clipboard.SetText(report);
            _setStatusMessage?.Invoke(T("Диагностический отчёт скопирован в буфер обмена", "Diagnostics report copied to clipboard"));
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Ошибка копирования: ", "Copy failed: ") + ex.Message);
        }
    }

    public void OpenDataFolder()
    {
        try
        {
            if (!Directory.Exists(_paths.Root)) Directory.CreateDirectory(_paths.Root);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = _paths.Root, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Не удалось открыть папку: ", "Failed to open folder: ") + ex.Message);
        }
    }

    public void OpenLogsFolder()
    {
        try
        {
            var logsDir = Path.Combine(_paths.Root, "logs");
            if (!Directory.Exists(logsDir)) Directory.CreateDirectory(logsDir);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = logsDir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Не удалось открыть папку: ", "Failed to open folder: ") + ex.Message);
        }
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(AdvancedSettingsText));
        OnPropertyChanged(nameof(AdvancedTitle));
        OnPropertyChanged(nameof(AdvancedHelp));
        OnPropertyChanged(nameof(DatabaseMaintenanceTitle));
        OnPropertyChanged(nameof(DatabaseMaintenanceHelp));
        OnPropertyChanged(nameof(CheckIntegrityText));
        OnPropertyChanged(nameof(VacuumDatabaseText));
        OnPropertyChanged(nameof(DiagnosticsTitle));
        OnPropertyChanged(nameof(DiagnosticsHelp));
        OnPropertyChanged(nameof(CopyDiagnosticsText));
        OnPropertyChanged(nameof(OpenDataFolderText));
        OnPropertyChanged(nameof(OpenLogsFolderText));
        OnPropertyChanged(nameof(LocalDataResetTitle));
        OnPropertyChanged(nameof(LocalDataResetHelp));
        OnPropertyChanged(nameof(DangerZoneTitle));
        OnPropertyChanged(nameof(DangerZoneHelp));
        OnPropertyChanged(nameof(ResetUsageHistoryText));
        OnPropertyChanged(nameof(ClearSwitchHistoryText));
        OnPropertyChanged(nameof(AppDataPathLabel));
        OnPropertyChanged(nameof(AppDbPathLabel));
    }

    private static string T(string ru, string en) => L10n.IsEnglish ? en : ru;
}
