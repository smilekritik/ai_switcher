using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.App;

public sealed class HistoryRowViewModel(HistoryEntry entry, bool english)
{
    public HistoryEntry Entry => entry;
    public DateTimeOffset OccurredAt => entry.OccurredAt;
    public bool Success => entry.Success;
    public string EventType => entry.EventType;

    public string Message => FormatMessage(entry.Message, entry.EventType, entry.Success, english);

    public string BadgeText => !entry.Success
        ? (english ? "ERROR" : "СБОЙ")
        : entry.EventType switch
        {
            "switch" or "claude-switch" or "antigravity-switch" => english ? "SWITCH" : "СМЕНА",
            "auto_failover" or "auto-failover" => english ? "FAILOVER" : "АВТОСМЕНА",
            "capture" or "claude-capture" or "antigravity-capture" or "session-saved" => english ? "SAVED" : "СОХРАНЕНО",
            "live-import" or "import" or "import_package" or "package-import" => english ? "IMPORT" : "ИМПОРТ",
            "package-export" => english ? "EXPORT" : "ЭКСПОРТ",
            "gateway-applied" => english ? "GATEWAY" : "ШЛЮЗ",
            "restore" => english ? "RESTORE" : "ОТКАТ",
            "delete" => english ? "DELETE" : "УДАЛЕНИЕ",
            "pause" => english ? "PAUSE" : "ПАУЗА",
            "resume" => english ? "RESUME" : "АКТИВЕН",
            "new-login" => english ? "AUTH" : "ВХОД",
            "plan_changed" => english ? "PLAN" : "ПОДПИСКА",
            "conversation_continuation" => english ? "RESUME" : "ПРОДОЛЖЕНИЕ",
            "free_reset" => english ? "FREE RESET" : "БЕСПЛ. РЕСЕТ",
            "reset_credit" => english ? "RESET CREDIT" : "РЕСЕТ В ЗАПАСЕ",
            _ => english ? "ACTION" : "ДЕЙСТВИЕ"
        };

    public System.Windows.Media.Brush BadgeBackground => !entry.Success
        ? CreateBrush("#2C1518")
        : entry.EventType switch
        {
            "switch" or "claude-switch" or "antigravity-switch" or "auto_failover" or "auto-failover" => CreateBrush("#152238"),
            "capture" or "claude-capture" or "antigravity-capture" or "session-saved" => CreateBrush("#122A22"),
            "plan_changed" or "conversation_continuation" or "free_reset" or "reset_credit" => CreateBrush("#221834"),
            "restore" or "package-export" or "package-import" or "import" or "import_package" or "live-import" or "new-login" or "gateway-applied" => CreateBrush("#2B2215"),
            "delete" => CreateBrush("#2C1518"),
            _ => CreateBrush("#1E242B")
        };

    public System.Windows.Media.Brush BadgeBorder => !entry.Success
        ? CreateBrush("#66262D")
        : entry.EventType switch
        {
            "switch" or "claude-switch" or "antigravity-switch" or "auto_failover" or "auto-failover" => CreateBrush("#26456E"),
            "capture" or "claude-capture" or "antigravity-capture" or "session-saved" => CreateBrush("#1C4D3B"),
            "plan_changed" or "conversation_continuation" or "free_reset" or "reset_credit" => CreateBrush("#4A2E73"),
            "restore" or "package-export" or "package-import" or "import" or "import_package" or "live-import" or "new-login" or "gateway-applied" => CreateBrush("#5A4320"),
            "delete" => CreateBrush("#66262D"),
            _ => CreateBrush("#323B47")
        };

    public System.Windows.Media.Brush BadgeForeground => !entry.Success
        ? CreateBrush("#F87171")
        : entry.EventType switch
        {
            "switch" or "claude-switch" or "antigravity-switch" or "auto_failover" or "auto-failover" => CreateBrush("#60A5FA"),
            "capture" or "claude-capture" or "antigravity-capture" or "session-saved" => CreateBrush("#34D399"),
            "plan_changed" or "conversation_continuation" or "free_reset" or "reset_credit" => CreateBrush("#C084FC"),
            "restore" or "package-export" or "package-import" or "import" or "import_package" or "live-import" or "new-login" or "gateway-applied" => CreateBrush("#FBBF24"),
            "delete" => CreateBrush("#F87171"),
            _ => CreateBrush("#94A3B8")
        };

    private static string FormatMessage(string rawMessage, string eventType, bool success, bool english)
    {
        if (string.IsNullOrWhiteSpace(rawMessage))
        {
            return english
                ? (success ? "Operation completed" : "Operation failed")
                : (success ? "Операция завершена" : "Сбой операции");
        }

        var msg = rawMessage.Trim();

        // Reset entries are written in English by the refresh service.
        if (eventType is "free_reset" or "reset_credit")
        {
            if (english) return msg;
            return msg.Replace("saved reset redeemed", "использован сохранённый ресет")
                .Replace("saved reset redeem", "активация сохранённого ресета")
                .Replace("unscheduled reset", "внеплановый ресет")
                .Replace("saved resets available", "доступно сохранённых ресетов")
                .Replace("(hourly ", "(5ч ").Replace("(five_hour ", "(5ч ")
                .Replace("(weekly ", "(неделя ").Replace("(seven_day ", "(неделя ");
        }

        // 1. Auto-Failover
        if (msg.StartsWith("Auto-Failover:", StringComparison.OrdinalIgnoreCase) || msg.StartsWith("Автосмена:", StringComparison.OrdinalIgnoreCase))
        {
            var body = msg.Contains(':') ? msg[(msg.IndexOf(':') + 1)..].Trim() : msg;
            if (english)
                return "Auto-Failover: " + body.Replace("осталось", "remaining");
            return "Автосмена: " + body.Replace("remaining", "осталось");
        }

        // 2. Saved session
        foreach (var prov in new[] { "Codex", "Claude", "Antigravity" })
        {
            var enPrefix = $"{prov}: Saved session";
            var ruPrefix = $"{prov}: сохранена сессия";
            if (msg.StartsWith(enPrefix, StringComparison.OrdinalIgnoreCase) || msg.StartsWith(ruPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var body = msg.Contains("сессия", StringComparison.OrdinalIgnoreCase)
                    ? msg[(msg.IndexOf("сессия", StringComparison.OrdinalIgnoreCase) + "сессия".Length)..].Trim()
                    : msg[(msg.IndexOf("Saved session", StringComparison.OrdinalIgnoreCase) + "Saved session".Length)..].Trim();
                return english ? $"{prov}: Saved session {body}" : $"{prov}: сохранена сессия {body}";
            }
        }

        // 3. Delete account / profile
        if (msg.StartsWith("Deleted account", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Deleted profile", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Удалён аккаунт", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Удален аккаунт", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Удалён профиль", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Удален профиль", StringComparison.OrdinalIgnoreCase))
        {
            var body = msg.Contains(' ') ? msg[(msg.IndexOf(' ') + 1)..].Trim() : "";
            if (body.StartsWith("account ", StringComparison.OrdinalIgnoreCase)) body = body[8..].Trim();
            else if (body.StartsWith("profile ", StringComparison.OrdinalIgnoreCase)) body = body[8..].Trim();
            else if (body.StartsWith("аккаунт ", StringComparison.OrdinalIgnoreCase)) body = body[8..].Trim();
            else if (body.StartsWith("профиль ", StringComparison.OrdinalIgnoreCase)) body = body[8..].Trim();

            return english ? $"Deleted account {body}" : $"Удалён аккаунт {body}";
        }

        // 4. Pause / Resume
        if (msg.StartsWith("Paused account", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Paused profile", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Приостановлен аккаунт", StringComparison.OrdinalIgnoreCase))
        {
            var body = msg.Contains(' ') ? msg[(msg.LastIndexOf(' ') + 1)..].Trim() : "";
            return english ? $"Paused account {body}" : $"Приостановлен аккаунт {body}";
        }
        if (msg.StartsWith("Resumed account", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Resumed profile", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Возобновлен аккаунт", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Возобновлён аккаунт", StringComparison.OrdinalIgnoreCase))
        {
            var body = msg.Contains(' ') ? msg[(msg.LastIndexOf(' ') + 1)..].Trim() : "";
            return english ? $"Resumed account {body}" : $"Возобновлён аккаунт {body}";
        }

        // 5. Package export / import
        if (msg.StartsWith("Exported package", StringComparison.OrdinalIgnoreCase) || msg.StartsWith("Экспортирован пакет", StringComparison.OrdinalIgnoreCase))
        {
            if (english)
                return msg.Replace("Экспортирован пакет с", "Exported package with").Replace("профилями", "profiles").Replace("API-шлюзами", "API gateways");
            return msg.Replace("Exported package with", "Экспортирован пакет с").Replace("profiles", "профилями").Replace("API gateways", "API-шлюзами");
        }
        if (msg.StartsWith("Imported package", StringComparison.OrdinalIgnoreCase) || msg.StartsWith("Импортирован пакет", StringComparison.OrdinalIgnoreCase))
        {
            if (english)
                return msg.Replace("Импортирован пакет:", "Imported package:").Replace("профилей", "profiles").Replace("API-шлюзов", "API gateways");
            return msg.Replace("Imported package:", "Импортирован пакет:").Replace("profiles", "профилей").Replace("API gateways", "API-шлюзов");
        }

        // 6. Live import / profile import
        if (msg.Contains("Imported live session", StringComparison.OrdinalIgnoreCase) || msg.Contains("Импортирована активная сессия", StringComparison.OrdinalIgnoreCase))
        {
            if (english)
                return msg.Replace("Импортирована активная сессия", "Imported live session");
            return msg.Replace("Imported live session", "Импортирована активная сессия");
        }
        if (msg.StartsWith("Imported profile", StringComparison.OrdinalIgnoreCase) || msg.StartsWith("Импортирован профиль", StringComparison.OrdinalIgnoreCase))
        {
            var body = msg.Contains(' ') ? msg[(msg.LastIndexOf(' ') + 1)..].Trim() : "";
            return english ? $"Imported profile {body}" : $"Импортирован профиль {body}";
        }

        // 7. Applied gateway
        if (msg.StartsWith("Applied official API", StringComparison.OrdinalIgnoreCase) || msg.StartsWith("Применён официальный API", StringComparison.OrdinalIgnoreCase))
        {
            var body = msg.Contains('(') ? msg[msg.IndexOf('(')..].Trim() : "";
            return english ? $"Applied official API {body}" : $"Применён официальный API {body}";
        }
        if (msg.StartsWith("Applied API gateway", StringComparison.OrdinalIgnoreCase) || msg.StartsWith("Применён API-шлюз", StringComparison.OrdinalIgnoreCase))
        {
            var body = msg.Contains(' ') ? msg[(msg.LastIndexOf(' ') + 1)..].Trim() : "";
            return english ? $"Applied API gateway {body}" : $"Применён API-шлюз {body}";
        }

        // 8. Restore / New Login / Conversation Continuation
        if (msg.StartsWith("Codex: Restored latest backup", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Restored latest backup", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Восстановлена последняя резервная копия", StringComparison.OrdinalIgnoreCase))
        {
            return english ? "Codex: Restored latest backup" : "Codex: восстановлена последняя резервная копия";
        }
        if (msg.StartsWith("Codex: Opened sign-in for new account", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Codex: открыт вход для нового аккаунта", StringComparison.OrdinalIgnoreCase))
        {
            return english ? "Codex: Opened sign-in for new account" : "Codex: открыт вход для нового аккаунта";
        }
        if (msg.StartsWith("Conversation continuation", StringComparison.OrdinalIgnoreCase) ||
            msg.StartsWith("Продолжение диалога", StringComparison.OrdinalIgnoreCase))
        {
            if (msg.Contains("unavailable", StringComparison.OrdinalIgnoreCase) || msg.Contains("недоступно", StringComparison.OrdinalIgnoreCase))
                return english ? "Conversation continuation unavailable" : "Продолжение диалога недоступно";
            return english ? "Conversation continuation launched" : "Продолжение диалога запущено";
        }

        return msg;
    }

    private static System.Windows.Media.SolidColorBrush CreateBrush(string hex)
    {
        var brush = (System.Windows.Media.SolidColorBrush)new System.Windows.Media.BrushConverter().ConvertFrom(hex)!;
        brush.Freeze();
        return brush;
    }
}

public sealed partial class DataSettingsViewModel : ObservableObject
{
    private readonly IProfileRepository _repository;
    private readonly IMigrationService _migration;
    private readonly ICredentialStoreConfigurator _credentialStore;
    private readonly IAccountSwitchService _switcher;
    private readonly IProfilePackageService _packageService;
    private readonly Action<string>? _setStatusMessage;
    private readonly Action<bool>? _setBusy;

    public ObservableCollection<HistoryRowViewModel> History { get; } = [];

    [ObservableProperty] private string credentialStoreState = "Checking...";
    partial void OnCredentialStoreStateChanged(string value) => OnPropertyChanged(nameof(CredentialStoreFullState));

    public IProfilePackageService PackageService => _packageService;

    public DataSettingsViewModel(
        IProfileRepository repository,
        IMigrationService migration,
        ICredentialStoreConfigurator credentialStore,
        IAccountSwitchService switcher,
        IProfilePackageService packageService,
        Action<string>? setStatusMessage = null,
        Action<bool>? setBusy = null)
    {
        _repository = repository;
        _migration = migration;
        _credentialStore = credentialStore;
        _switcher = switcher;
        _packageService = packageService;
        _setStatusMessage = setStatusMessage;
        _setBusy = setBusy;
    }

    public string DataAndBackupSettingsText => T("Данные и восстановление", "Data & Recovery");
    public string DataAndBackupText => T("Переносимость аккаунтов (.agpack)", "Account Portability (.agpack)");
    public string DataAndBackupHelpText => T("Зашифрованные пакеты .agpack предназначены для переноса выбранных аккаунтов, сессий и API-шлюзов между устройствами. Они НЕ содержат аналитику использования, журнал активности или настройки приложения.", "Encrypted .agpack packages are designed for transferring selected accounts, sessions, and API gateways between devices. They do NOT contain usage telemetry, activity logs, or app settings.");
    public string ExportPackageText => L10n.Get("ExportPackage");
    public string ImportPackageText => L10n.Get("ImportPackage");

    public string DataExportTitle => T("Экспорт данных и аналитики (CSV / JSON)", "Data & Telemetry Export (CSV / JSON)");
    public string DataExportHelp => T("Экспорт метрик лимитов и журнала активности в стандартные форматы CSV/JSON для внешнего анализа.", "Export quota metrics and activity logs to standard CSV/JSON formats for external reporting or analysis.");
    public string ExportUsageCsvText => T("Экспорт лимитов (CSV)", "Export Quotas (CSV)");
    public string ExportSwitchLogCsvText => T("Экспорт истории (CSV)", "Export Switch Log (CSV)");
    public string ExportAllJsonText => T("Экспорт всех данных (JSON)", "Export All Data (JSON)");

    public string DataRecoveryText => T("Локальное хранилище и восстановление", "Local Storage & Recovery");
    public string ImportText => T("Импортировать PowerShell-профили", "Import PowerShell profiles");
    public string RestoreText => T("Восстановить резервную копию auth.json", "Restore latest auth.json");
    public string HistoryText => T("Журнал активности", "Activity Log");
    public string HistoryEmptyText => T("Журнал пока пуст", "No activity yet");
    public string CredentialStoreFullState => T($"Хранилище сессий: {CredentialStoreState}", $"Session storage: {CredentialStoreState}");

    public void Initialize()
    {
        CredentialStoreState = LocalizeCredentialState(_credentialStore.GetState());
    }

    public async Task ExportUsageHistoryCsvAsync(string filePath)
    {
        _setBusy?.Invoke(true);
        try
        {
            var points = await _repository.GetUsageHistoryAsync();
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("ProfileId,AccountName,Provider,Kind,WindowSeconds,PercentLeft,ResetAt,FetchedAt,Source");
            foreach (var p in points)
            {
                var escName = "\"" + p.AccountName.Replace("\"", "\"\"") + "\"";
                var resetStr = p.ResetAt.HasValue ? p.ResetAt.Value.ToString("o") : "";
                var winSecStr = p.WindowSeconds.HasValue ? p.WindowSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
                var pctStr = p.PercentLeft.ToString(System.Globalization.CultureInfo.InvariantCulture);
                sb.AppendLine($"{p.ProfileId},{escName},{p.Provider},{p.Kind},{winSecStr},{pctStr},{resetStr},{p.FetchedAt:o},{p.Source}");
            }
            await File.WriteAllTextAsync(filePath, sb.ToString());
            _setStatusMessage?.Invoke(T("История лимитов экспортирована в CSV", "Usage history exported to CSV"));
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Ошибка экспорта CSV: ", "CSV export error: ") + ex.Message);
            throw;
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task ExportSwitchHistoryCsvAsync(string filePath)
    {
        _setBusy?.Invoke(true);
        try
        {
            var history = await _repository.GetHistoryAsync(1000);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Id,OccurredAt,EventType,ProfileId,Message,Success");
            foreach (var h in history)
            {
                var escMsg = "\"" + (h.Message ?? "").Replace("\"", "\"\"") + "\"";
                sb.AppendLine($"{h.Id},{h.OccurredAt:o},{h.EventType},{h.ProfileId},{escMsg},{(h.Success ? "true" : "false")}");
            }
            await File.WriteAllTextAsync(filePath, sb.ToString());
            _setStatusMessage?.Invoke(T("Журнал активности экспортирован в CSV", "Activity log exported to CSV"));
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Ошибка экспорта CSV: ", "CSV export error: ") + ex.Message);
            throw;
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task ExportAllDataJsonAsync(string filePath)
    {
        _setBusy?.Invoke(true);
        try
        {
            var profiles = await _repository.GetProfilesAsync();
            var usage = await _repository.GetUsageHistoryAsync();
            var history = await _repository.GetHistoryAsync(1000);

            var exportPayload = new
            {
                ExportedAt = DateTimeOffset.UtcNow,
                AppVersion = typeof(DataSettingsViewModel).Assembly.GetName().Version?.ToString() ?? "1.0.0",
                Profiles = profiles.Select(p => new
                {
                    p.Id,
                    p.DisplayName,
                    p.Email,
                    p.Note,
                    p.Provider,
                    Status = p.Status.ToString(),
                    p.IsActive,
                    p.IsPaused,
                    p.CreatedAt,
                    p.UpdatedAt
                }),
                UsageHistory = usage.Select(u => new
                {
                    u.ProfileId,
                    u.AccountName,
                    u.Provider,
                    u.Kind,
                    u.WindowSeconds,
                    u.PercentLeft,
                    u.ResetAt,
                    u.FetchedAt,
                    Source = u.Source.ToString()
                }),
                ActivityHistory = history.Select(h => new
                {
                    h.Id,
                    h.OccurredAt,
                    h.EventType,
                    h.ProfileId,
                    h.Message,
                    h.Success
                })
            };

            var json = System.Text.Json.JsonSerializer.Serialize(exportPayload, new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
            });
            await File.WriteAllTextAsync(filePath, json);
            _setStatusMessage?.Invoke(T("Все данные успешно экспортированы в JSON", "All data exported to JSON successfully"));
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Ошибка экспорта JSON: ", "JSON export error: ") + ex.Message);
            throw;
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public static bool IsUserActionHistory(HistoryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.EventType)) return false;
        var t = entry.EventType.ToLowerInvariant();
        if (t.StartsWith("notification") || t.StartsWith("notify") || t.StartsWith("refresh") || t.StartsWith("auto-refresh") ||
            t.StartsWith("diagnostics") || t == "test" || t.StartsWith("telegram") || t.StartsWith("discord") ||
            t.Contains("sync") || t.StartsWith("heartbeat") || t.StartsWith("ping") || t.StartsWith("poll") ||
            t.StartsWith("metrics_tick") || t.StartsWith("transport"))
            return false;
        return true;
    }

    public async Task ReloadHistoryAsync()
    {
        var english = L10n.IsEnglish;
        var rows = await Task.Run(async () => (await _repository.GetHistoryAsync())
            .Where(IsUserActionHistory)
            .Select(entry => new HistoryRowViewModel(entry, english))
            .ToList());
        History.Clear();
        foreach (var row in rows) History.Add(row);
    }

    public async Task ClearHistoryAsync()
    {
        _setBusy?.Invoke(true);
        try
        {
            await _repository.ClearHistoryAsync();
            History.Clear();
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

    public async Task VacuumDatabaseAsync()
    {
        _setBusy?.Invoke(true);
        try
        {
            await _repository.VacuumDatabaseAsync();
            _setStatusMessage?.Invoke(T("База данных успешно оптимизирована (VACUUM)", "Database successfully compacted (VACUUM)"));
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Ошибка оптимизации: ", "Optimization failed: ") + ex.Message);
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task ConfigureCredentialStoreAsync()
    {
        var result = await _credentialStore.EnableFileStorageAsync();
        _setStatusMessage?.Invoke(LocalizeCredentialState(result));
        CredentialStoreState = LocalizeCredentialState(_credentialStore.GetState());
    }

    public async Task ImportAsync(Func<Task>? onProfilesChanged = null)
    {
        var candidates = _migration.Discover();
        if (candidates.Count == 0)
        {
            _setStatusMessage?.Invoke(T("Старые PowerShell-профили не найдены", "No legacy PowerShell profiles found"));
            return;
        }
        var imported = await _migration.ImportAsync(candidates);
        _setStatusMessage?.Invoke(T($"Импортировано профилей: {imported.Count}", $"Profiles imported: {imported.Count}"));
        if (onProfilesChanged is not null) await onProfilesChanged();
        await ReloadHistoryAsync();
    }

    public async Task RestoreAsync(Func<Task>? onProfilesChanged = null)
    {
        var result = await _switcher.RestoreLatestAsync();
        _setStatusMessage?.Invoke(result.Message);
        if (onProfilesChanged is not null) await onProfilesChanged();
        await ReloadHistoryAsync();
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(DataAndBackupSettingsText));
        OnPropertyChanged(nameof(DataAndBackupText));
        OnPropertyChanged(nameof(DataAndBackupHelpText));
        OnPropertyChanged(nameof(ExportPackageText));
        OnPropertyChanged(nameof(ImportPackageText));
        OnPropertyChanged(nameof(DataExportTitle));
        OnPropertyChanged(nameof(DataExportHelp));
        OnPropertyChanged(nameof(ExportUsageCsvText));
        OnPropertyChanged(nameof(ExportSwitchLogCsvText));
        OnPropertyChanged(nameof(ExportAllJsonText));
        OnPropertyChanged(nameof(DataRecoveryText));
        OnPropertyChanged(nameof(ImportText));
        OnPropertyChanged(nameof(RestoreText));
        OnPropertyChanged(nameof(HistoryText));
        OnPropertyChanged(nameof(HistoryEmptyText));
        CredentialStoreState = LocalizeCredentialState(_credentialStore.GetState());

        var currentEntries = History.Select(h => h.Entry).ToList();
        History.Clear();
        foreach (var entry in currentEntries)
            History.Add(new HistoryRowViewModel(entry, L10n.IsEnglish));
    }

    private string LocalizeCredentialState(string value) => L10n.IsEnglish ? value switch
    {
        "Не настроено" => "Not configured",
        "Исправно" => "Configured",
        "Файловое хранение включено; config.toml сохранён с резервной копией." => "File storage enabled; config.toml was backed up.",
        _ when value.StartsWith("Используется ", StringComparison.Ordinal) => "Using " + value[13..],
        _ => value
    } : value switch
    {
        "Not configured" => "Не настроено",
        "Configured" => "Исправно",
        "File storage enabled; config.toml was backed up." => "Файловое хранение включено; config.toml сохранён с резервной копией.",
        _ when value.StartsWith("Using ", StringComparison.Ordinal) => "Используется " + value[6..],
        _ => value
    };

    private static string T(string ru, string en) => L10n.IsEnglish ? en : ru;
}
