using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using AgentSwitcher.Core;

namespace AgentSwitcher.App;

public sealed class ApiConnectionRowViewModel
{
    private readonly bool _english;
    public ApiConnectionProfile Profile { get; }
    public ApiConnectionRowViewModel(ApiConnectionProfile profile, bool english) { Profile = profile; _english = english; }

    public string DisplayName => Profile.DisplayName;
    public string BaseUrl => Profile.BaseUrl;
    public string? CustomBalanceUrl => Profile.CustomBalanceUrl;
    public bool HasCustomBalanceUrl => !string.IsNullOrWhiteSpace(Profile.CustomBalanceUrl);
    public string CustomBalanceText => HasCustomBalanceUrl ? T($"Баланс: {Profile.CustomBalanceUrl}", $"Balance: {Profile.CustomBalanceUrl}") : "";

    public string TargetsText => Profile.Targets == (ApiTarget.Codex | ApiTarget.Claude) ? "Codex · Claude" : Profile.Targets.ToString();
    public string AuthText => Profile.AuthScheme == ApiAuthScheme.Bearer ? "Bearer" : "x-api-key";

    public string ConnectionStatusText => Profile.ConnectionStatus switch
    {
        ApiConnectionStatus.NotTested => _english ? "Saved · Not tested" : "Сохранено · Не проверялось",
        ApiConnectionStatus.Connected => Profile.UsageStatus switch
        {
            ApiUsageStatus.Available => _english ? "Connected" : "Подключено",
            ApiUsageStatus.Unsupported => _english ? "Connected · Usage unsupported" : "Подключено · Формат баланса не поддерживается",
            ApiUsageStatus.Unavailable or ApiUsageStatus.Failed => _english ? "Connected · Usage unavailable" : "Подключено · Баланс недоступен",
            _ => _english ? "Connected" : "Подключено"
        },
        ApiConnectionStatus.InvalidCredentials => _english ? "Invalid credentials" : "Неверные учетные данные",
        ApiConnectionStatus.Unreachable => _english ? "Gateway unreachable" : "Шлюз недоступен",
        ApiConnectionStatus.ValidationFailed => _english ? "Validation failed" : "Ошибка проверки",
        _ => _english ? "Saved" : "Сохранено"
    };

    public string ConnectionStatusColor => Profile.ConnectionStatus switch
    {
        ApiConnectionStatus.Connected => "#34D399",
        ApiConnectionStatus.InvalidCredentials => "#F87171",
        ApiConnectionStatus.Unreachable => "#F87171",
        ApiConnectionStatus.ValidationFailed => "#F87171",
        _ => "#94A3B8"
    };

    public string StatusText => ConnectionStatusText;

    public string AppliedTargetsText => (Profile.IsActiveCodex, Profile.IsActiveClaude) switch
    {
        (true, true) => "Codex · Claude",
        (true, false) => "Codex",
        (false, true) => "Claude",
        _ => _english ? "Not applied" : "Не применено"
    };

    public bool IsApplied => Profile.IsActiveCodex || Profile.IsActiveClaude;
    public bool IsActive => IsApplied;
    public bool IsLimitReached => Profile.MonthlyTokenLimit is not null && Profile.MonthlyTokensUsed >= Profile.MonthlyTokenLimit;

    public string BudgetText => Profile.MonthlyTokenLimit is null
        ? T("Лимит: ∞", "Limit: ∞")
        : T($"Лимит: {Profile.MonthlyTokenLimit:N0} токенов/мес.", $"Limit: {Profile.MonthlyTokenLimit:N0} tokens/month");

    public string UsageText
    {
        get
        {
            var parts = new List<string>();
            if (Profile.MonthlyTokensUsed is not null) parts.Add(T($"{Profile.MonthlyTokensUsed:N0} токенов в этом месяце", $"{Profile.MonthlyTokensUsed:N0} tokens this month"));
            if (Profile.MonthlyCostUsd is not null) parts.Add(T($"расход ${Profile.MonthlyCostUsd:0.00}", $"spent ${Profile.MonthlyCostUsd:0.00}"));
            if (Profile.BalanceUsd is not null) parts.Add(T($"остаток ${Profile.BalanceUsd:0.00}", $"${Profile.BalanceUsd:0.00} remaining"));
            return parts.Count > 0 ? string.Join("  ·  ", parts) : string.IsNullOrWhiteSpace(Profile.UsageMessage) ? T("Баланс ещё не проверялся", "Balance has not been checked") : L10n.ApiMessage(Profile.UsageMessage);
        }
    }

    public string TechnicalDetailText => !string.IsNullOrWhiteSpace(Profile.StatusDetail) ? Profile.StatusDetail : "";
    public bool HasTechnicalDetail => !string.IsNullOrWhiteSpace(Profile.StatusDetail) && Profile.ConnectionStatus != ApiConnectionStatus.Connected && Profile.ConnectionStatus != ApiConnectionStatus.NotTested;

    public string UsageColor => IsLimitReached ? "#FF8A8A" : "#9AA4AA";
    private string T(string ru, string en) => _english ? en : ru;
}

public sealed partial class ApiConnectionsViewModel : ObservableObject
{
    private readonly IApiConnectionService _apiConnections;
    private readonly IProfileRepository _repository;
    private readonly INotificationDispatcher _notificationDispatcher;
    private readonly INotificationEventDetector _notificationDetector;
    private readonly ICodexProcessService _processes;
    private readonly IClaudeSessionService _claude;
    private readonly IAntigravitySessionService _antigravity;
    private readonly Action<string>? _setStatusMessage;
    private readonly Action<bool>? _setBusy;

    public ObservableCollection<ApiConnectionRowViewModel> ApiConnections { get; } = [];

    [ObservableProperty] private string officialApiUsageText = "";

    public IApiConnectionService Service => _apiConnections;

    public ApiConnectionsViewModel(
        IApiConnectionService apiConnections,
        IProfileRepository repository,
        INotificationDispatcher notificationDispatcher,
        INotificationEventDetector notificationDetector,
        ICodexProcessService processes,
        IClaudeSessionService claude,
        IAntigravitySessionService antigravity,
        Action<string>? setStatusMessage = null,
        Action<bool>? setBusy = null)
    {
        _apiConnections = apiConnections;
        _repository = repository;
        _notificationDispatcher = notificationDispatcher;
        _notificationDetector = notificationDetector;
        _processes = processes;
        _claude = claude;
        _antigravity = antigravity;
        _setStatusMessage = setStatusMessage;
        _setBusy = setBusy;
    }

    public string ApiTitle => T("API-шлюзы", "API gateways");
    public string ApiSubtitle => T("Неофициальные и универсальные подключения для Codex, Claude и Antigravity IDE", "Unofficial and universal connections for Codex, Claude, and Antigravity IDE");

    public async Task ReloadApiConnectionsAsync()
    {
        ApiConnections.Clear();
        foreach (var profile in (await _apiConnections.GetAllAsync()).Where(x => x.Kind == ApiConnectionKind.Gateway))
            ApiConnections.Add(new ApiConnectionRowViewModel(profile, L10n.IsEnglish));
    }

    public async Task RefreshApiUsageAsync(ApiConnectionRowViewModel row)
    {
        _setBusy?.Invoke(true);
        try
        {
            var result = await _apiConnections.RefreshUsageAsync(row.Profile.Id);
            await _notificationDispatcher.DispatchAsync(_notificationDetector.DetectApiBudget(row.Profile, result));
            _setStatusMessage?.Invoke(L10n.ApiMessage(result.Message));
            await ReloadApiConnectionsAsync();
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task ReloadOfficialApiUsageAsync(AccountProvider selectedProvider)
    {
        var kind = selectedProvider == AccountProvider.Codex ? ApiConnectionKind.OfficialOpenAi : ApiConnectionKind.OfficialAnthropic;
        var profile = (await _apiConnections.GetAllAsync()).FirstOrDefault(x => x.Kind == kind);
        OfficialApiUsageText = profile is null ? "" : new ApiConnectionRowViewModel(profile, L10n.IsEnglish).UsageText;
    }

    public async Task<ApiConnectionTestResult> TestApiAsync(ApiConnectionRowViewModel row)
    {
        _setBusy?.Invoke(true);
        try
        {
            var result = await _apiConnections.TestAsync(row.Profile, null);
            await ReloadApiConnectionsAsync();
            _setStatusMessage?.Invoke(L10n.ApiMessage(result.Message));
            return result;
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task DeleteApiAsync(ApiConnectionRowViewModel row, Func<Task>? onHistoryChanged = null)
    {
        _setBusy?.Invoke(true);
        try
        {
            await _apiConnections.DeleteAsync(row.Profile.Id);
            await _repository.AddHistoryAsync("delete", null, $"Deleted API gateway \"{row.Profile.DisplayName}\"", true);
            _setStatusMessage?.Invoke(T($"API-профиль «{row.Profile.DisplayName}» удалён.", $"API profile \"{row.Profile.DisplayName}\" deleted."));
            await ReloadApiConnectionsAsync();
            if (onHistoryChanged is not null) await onHistoryChanged();
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task ApplyOfficialApiAsync(ApiConnectionProfile profile, Func<Task>? onStateChanged = null)
    {
        _setBusy?.Invoke(true);
        try
        {
            await EnsureApiBudgetAsync(profile);
            var runningTargets = GetRunningApiTargets(profile.Targets);
            if (runningTargets != ApiTarget.None)
                _setStatusMessage?.Invoke(T("Закрываем приложение...", "Closing app..."));
            await StopApiTargetsAsync(profile.Targets);
            await _apiConnections.ApplyAsync(profile.Id, profile.Targets);
            await _repository.AddHistoryAsync("gateway-applied", null, $"Applied official API ({profile.Targets})", true);
            await LaunchApiTargetsAsync(profile.Targets);
            _setStatusMessage?.Invoke(T("Официальный API применён. Приложение запущено.", "Official API applied. The app was launched."));
            await ReloadApiConnectionsAsync();
            if (onStateChanged is not null) await onStateChanged();
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task<ApiApplyResult?> ApplyGatewayAsync(ApiConnectionProfile profile, ApiTarget selectedTargets)
    {
        _setBusy?.Invoke(true);
        var targetsToDeactivate = ApiTarget.None;
        if (profile.IsActiveCodex && !selectedTargets.HasFlag(ApiTarget.Codex))
            targetsToDeactivate |= ApiTarget.Codex;
        if (profile.IsActiveClaude && !selectedTargets.HasFlag(ApiTarget.Claude))
            targetsToDeactivate |= ApiTarget.Claude;

        var affectedTargets = selectedTargets | targetsToDeactivate;
        var runningTargets = GetRunningApiTargets(affectedTargets);
        var stoppedTargets = ApiTarget.None;

        try
        {
            if (selectedTargets != ApiTarget.None)
                await EnsureApiBudgetAsync(profile);

            if (runningTargets != ApiTarget.None)
            {
                _setStatusMessage?.Invoke(T("Закрываем приложение перед сменой API...", "Closing the app before switching APIs..."));
                await StopApiTargetsAsync(runningTargets);
                stoppedTargets = runningTargets;
            }

            if (targetsToDeactivate != ApiTarget.None)
                await _apiConnections.DeactivateAsync(targetsToDeactivate);

            ApiApplyResult? result = null;
            if (selectedTargets != ApiTarget.None)
            {
                result = await _apiConnections.ApplyAsync(profile.Id, selectedTargets);
                if (!result.OverallSuccess)
                    return result;
            }

            await VerifyGatewayStateAsync(profile.Id, selectedTargets, targetsToDeactivate);

            await _repository.AddHistoryAsync(
                selectedTargets == ApiTarget.None ? "gateway-deactivated" : "gateway-applied",
                null,
                selectedTargets == ApiTarget.None
                    ? $"Deactivated API gateway \"{profile.DisplayName}\" ({targetsToDeactivate})"
                    : $"Applied API gateway \"{profile.DisplayName}\" ({selectedTargets})",
                true);

            _setStatusMessage?.Invoke(selectedTargets == ApiTarget.None
                ? T("API-шлюз отключён.", "API gateway disconnected.")
                : T($"API-шлюз «{profile.DisplayName}» применён.", $"API gateway \"{profile.DisplayName}\" applied."));
            return result;
        }
        finally
        {
            try
            {
                if (stoppedTargets != ApiTarget.None)
                {
                    _setStatusMessage?.Invoke(T("Запускаем приложение с новой конфигурацией...", "Launching the app with the new configuration..."));
                    await LaunchApiTargetsAsync(stoppedTargets);
                }
            }
            finally
            {
                _setBusy?.Invoke(false);
            }
        }
    }

    public async Task EnsureApiBudgetAsync(ApiConnectionProfile profile)
    {
        if (profile.MonthlyTokenLimit is null) return;
        _setStatusMessage?.Invoke(T("Проверяем месячный токен-лимит...", "Checking the monthly token limit..."));
        var usage = await _apiConnections.RefreshUsageAsync(profile.Id);
        var tokens = usage.MonthlyTokensUsed ?? profile.MonthlyTokensUsed;
        if (tokens is not null && tokens >= profile.MonthlyTokenLimit)
            throw new InvalidOperationException(T($"Лимит {profile.MonthlyTokenLimit:N0} токенов исчерпан. Приложение не закрывалось.", $"The {profile.MonthlyTokenLimit:N0}-token limit is exhausted. The app was not closed."));
    }

    public async Task StopApiTargetsAsync(ApiTarget targets)
    {
        if (targets.HasFlag(ApiTarget.Codex))
        {
            if (_processes.IsRunning()) await _processes.StopAsync();
            if (_processes.IsRunning()) throw new InvalidOperationException(T("Не удалось закрыть Codex/ChatGPT. API не применён.", "Could not close Codex/ChatGPT. API was not applied."));
        }
        if (targets.HasFlag(ApiTarget.Claude))
        {
            if (_claude.IsRunning()) await _claude.StopAsync();
            if (_claude.IsRunning()) throw new InvalidOperationException(T("Не удалось закрыть Claude. API не применён.", "Could not close Claude. API was not applied."));
        }
        if (targets.HasFlag(ApiTarget.Antigravity))
        {
            if (_antigravity.IsRunning()) await _antigravity.StopAsync();
            if (_antigravity.IsRunning()) throw new InvalidOperationException(T("Не удалось закрыть Antigravity IDE. API не применён.", "Could not close Antigravity IDE. API was not applied."));
        }
    }

    public async Task LaunchApiTargetsAsync(ApiTarget targets)
    {
        if (targets.HasFlag(ApiTarget.Codex)) await _processes.LaunchAsync();
        if (targets.HasFlag(ApiTarget.Claude)) await _claude.LaunchAsync();
        if (targets.HasFlag(ApiTarget.Antigravity)) await _antigravity.LaunchAsync();
    }

    public ApiTarget GetOpenApiTargets(ApiTarget targets)
    {
        var running = ApiTarget.None;
        if (targets.HasFlag(ApiTarget.Codex) && _processes.IsOpen()) running |= ApiTarget.Codex;
        if (targets.HasFlag(ApiTarget.Claude) && _claude.IsOpen()) running |= ApiTarget.Claude;
        if (targets.HasFlag(ApiTarget.Antigravity) && _antigravity.IsOpen()) running |= ApiTarget.Antigravity;
        return running;
    }

    public ApiTarget GetRunningApiTargets(ApiTarget targets)
    {
        var running = ApiTarget.None;
        if (targets.HasFlag(ApiTarget.Codex) && _processes.IsRunning()) running |= ApiTarget.Codex;
        if (targets.HasFlag(ApiTarget.Claude) && _claude.IsRunning()) running |= ApiTarget.Claude;
        if (targets.HasFlag(ApiTarget.Antigravity) && _antigravity.IsRunning()) running |= ApiTarget.Antigravity;
        return running;
    }

    public Task DeactivateApiAsync(ApiTarget target) => _apiConnections.DeactivateAsync(target);

    private async Task VerifyGatewayStateAsync(Guid profileId, ApiTarget selectedTargets, ApiTarget deactivatedTargets)
    {
        var profiles = await _apiConnections.GetAllAsync();
        var applied = profiles.FirstOrDefault(x => x.Id == profileId)
            ?? throw new InvalidOperationException(T("Применённый API-профиль не найден при проверке.", "The applied API profile could not be found during verification."));

        var codexValid = selectedTargets.HasFlag(ApiTarget.Codex)
            ? applied.IsActiveCodex && profiles.Count(x => x.IsActiveCodex) == 1
            : !deactivatedTargets.HasFlag(ApiTarget.Codex) || profiles.All(x => !x.IsActiveCodex);
        var claudeValid = selectedTargets.HasFlag(ApiTarget.Claude)
            ? applied.IsActiveClaude && profiles.Count(x => x.IsActiveClaude) == 1
            : !deactivatedTargets.HasFlag(ApiTarget.Claude) || profiles.All(x => !x.IsActiveClaude);

        if (!codexValid || !claudeValid)
            throw new InvalidOperationException(T(
                "Проверка переключения API не пройдена. Приложение будет запущено с последней сохранённой конфигурацией.",
                "API switch verification failed. The app will launch with the last saved configuration."));
    }

    public async Task RefreshAllGatewaysAsync()
    {
        var refreshed = await Task.Run(async () =>
        {
            var apiProfiles = await _apiConnections.GetAllAsync();
            await Task.WhenAll(apiProfiles.Select(async p =>
            {
                try { await _apiConnections.RefreshUsageAsync(p.Id); } catch { }
            }));
            return apiProfiles.Count > 0;
        });
        if (refreshed) await ReloadApiConnectionsAsync();
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(ApiTitle));
        OnPropertyChanged(nameof(ApiSubtitle));
    }

    private static string T(string ru, string en) => L10n.IsEnglish ? en : ru;
}
