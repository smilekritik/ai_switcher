using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.App;

public sealed partial class ProviderAccountsViewModel : ObservableObject
{
    private readonly IProfileRepository _repository;
    private readonly ICredentialVault _vault;
    private readonly IAccountSwitchService _switcher;
    private readonly IUsageRefreshService _usageRefresh;
    private readonly ICodexProcessService _processes;
    private readonly IClaudeSessionService _claude;
    private readonly IAntigravitySessionService _antigravity;
    private readonly IApiConnectionService _apiConnections;
    private readonly INotificationDispatcher _notificationDispatcher;
    private readonly INotificationEventDetector _notificationDetector;
    private readonly ILiveSessionDetector _liveSessionDetector;
    private readonly IStateSyncService _stateSync;
    private readonly Func<bool> _getShowFullEmail;
    private readonly Func<bool> _getLaunchAfterSwitch;
    private readonly Action<string>? _setStatusMessage;
    private readonly Action<bool>? _setBusy;
    private readonly Action? _onCancelAutoFailover;
    private readonly Func<Task>? _onHistoryUpdated;
    private readonly IProfileIdentityService? _identityService;
    private readonly ICodexResetCreditService? _resetCredits;

    public ObservableCollection<AccountRowViewModel> Accounts { get; } = [];

    [ObservableProperty] private AccountProvider selectedProvider = AccountProvider.Codex;
    [ObservableProperty] private DetectedLiveSessionViewModel? liveMismatch;
    [ObservableProperty] private bool hasUnsavedLiveSession;
    [ObservableProperty] private string lastUpdatedText = "Usage has not been refreshed yet";
    [ObservableProperty] private string officialApiUsageText = "";
    [ObservableProperty] private string autoFailoverStatusText = "";
    [ObservableProperty] private string autoFailoverStatusColor = "#9AA4AA";
    [ObservableProperty] private string autoFailoverStatusTooltip = "";
    [ObservableProperty] private RecommendationResult? lastRecommendationResult;

    private readonly HashSet<AccountProvider> _dismissedMismatchProviders = [];
    private readonly HashSet<string> _autoRefreshedResets = [];
    private readonly SemaphoreSlim _manualSwitchLock = new(1, 1);
    private long _liveCheckVersion;
    private bool _checkingAccount;
    private DateTimeOffset _nextLiveProbe;
    private DateTimeOffset _nextIdentitySweepAt;

    public bool ShowLiveMismatchBanner => LiveMismatch is not null && LiveMismatch.HasMismatch && !_dismissedMismatchProviders.Contains(SelectedProvider);
    public bool IsSwitchRunning => _manualSwitchLock.CurrentCount == 0 || Accounts.Any(x => x.IsSwitching);

    public bool IsCodexSelected => SelectedProvider == AccountProvider.Codex;
    public bool IsClaudeSelected => SelectedProvider == AccountProvider.Claude;
    public bool IsAntigravitySelected => SelectedProvider == AccountProvider.Antigravity;
    public bool ShowOfficialApi => SelectedProvider != AccountProvider.Antigravity;

    public string OfficialApiText => SelectedProvider switch
    {
        AccountProvider.Codex => T("Официальный OpenAI API", "Official OpenAI API"),
        AccountProvider.Claude => T("Официальный Anthropic API", "Official Anthropic API"),
        _ => T("Google Gemini API", "Google Gemini API")
    };

    public string PageTitle => SelectedProvider switch
    {
        AccountProvider.Codex => T("Аккаунты Codex", "Codex accounts"),
        AccountProvider.Claude => T("Аккаунты Claude", "Claude accounts"),
        _ => T("Аккаунты Antigravity IDE", "Antigravity IDE accounts")
    };

    public string AddAccountText => HasUnsavedLiveSession
        ? L10n.Get("SaveCurrentSession")
        : T("＋  Добавить аккаунт", "＋  Add account");

    public string NoAccountsTitle => HasUnsavedLiveSession
        ? L10n.Get("UnsavedLiveSessionTitle")
        : L10n.Format("NoAccountsProvider", ProviderDisplay.Name(SelectedProvider));

    public string NoAccountsHelpText
    {
        get
        {
            if (HasUnsavedLiveSession)
                return L10n.Get("UnsavedLiveSessionHelp");

            var providerArg = L10n.IsEnglish
                ? (SelectedProvider == AccountProvider.Antigravity ? "an Antigravity IDE" : $"a {ProviderDisplay.Name(SelectedProvider)}")
                : ProviderDisplay.Name(SelectedProvider);
            return L10n.Format("NoAccountsHelpProvider", providerArg);
        }
    }

    public string RefreshText => T("↻  Обновить лимиты", "↻  Refresh usage");

    public string ProviderStatus => ShowLiveMismatchBanner && LiveMismatch?.Tracking == true
        ? T("Текущий аккаунт на ПК", "Current account on PC")
        : ShowLiveMismatchBanner && LiveMismatch is not null
        ? (SelectedProvider switch
        {
            AccountProvider.Codex => T("Codex: сессия на ПК отличается", "Codex: PC session differs"),
            AccountProvider.Claude => T("Claude: сессия на ПК отличается", "Claude: PC session differs"),
            _ => T("Antigravity IDE: сессия на ПК отличается", "Antigravity IDE: PC session differs")
        })
        : (SelectedProvider switch
        {
            AccountProvider.Codex => T("Codex готов к работе", "Codex ready"),
            AccountProvider.Claude => T("Claude готов к работе", "Claude ready"),
            _ => T("Antigravity IDE готов к работе", "Antigravity IDE ready")
        });

    public IAccountSwitchService Switcher => _switcher;
    public ICodexProcessService Processes => _processes;
    public IClaudeSessionService Claude => _claude;
    public IAntigravitySessionService Antigravity => _antigravity;
    public ILiveSessionDetector LiveDetector => _liveSessionDetector;

    public ProviderAccountsViewModel(
        IProfileRepository repository,
        ICredentialVault vault,
        IAccountSwitchService switcher,
        IUsageRefreshService usageRefresh,
        ICodexProcessService processes,
        IClaudeSessionService claude,
        IAntigravitySessionService antigravity,
        IApiConnectionService apiConnections,
        INotificationDispatcher notificationDispatcher,
        INotificationEventDetector notificationDetector,
        ILiveSessionDetector liveSessionDetector,
        IStateSyncService stateSync,
        Func<bool>? getShowFullEmail = null,
        Func<bool>? getLaunchAfterSwitch = null,
        Action<string>? setStatusMessage = null,
        Action<bool>? setBusy = null,
        Action? onCancelAutoFailover = null,
        Func<Task>? onHistoryUpdated = null,
        IProfileIdentityService? identityService = null,
        ICodexResetCreditService? resetCredits = null)
    {
        _resetCredits = resetCredits;
        _repository = repository;
        _vault = vault;
        _switcher = switcher;
        _usageRefresh = usageRefresh;
        _processes = processes;
        _claude = claude;
        _antigravity = antigravity;
        _apiConnections = apiConnections;
        _notificationDispatcher = notificationDispatcher;
        _notificationDetector = notificationDetector;
        _liveSessionDetector = liveSessionDetector;
        _stateSync = stateSync;
        _getShowFullEmail = getShowFullEmail ?? (() => false);
        _getLaunchAfterSwitch = getLaunchAfterSwitch ?? (() => true);
        _setStatusMessage = setStatusMessage;
        _setBusy = setBusy;
        _onCancelAutoFailover = onCancelAutoFailover;
        _onHistoryUpdated = onHistoryUpdated;
        _identityService = identityService;
    }

    partial void OnHasUnsavedLiveSessionChanged(bool value)
    {
        OnPropertyChanged(nameof(AddAccountText));
        OnPropertyChanged(nameof(NoAccountsTitle));
        OnPropertyChanged(nameof(NoAccountsHelpText));
    }

    public void UpdateEmailMasking()
    {
        var showFull = _getShowFullEmail();
        foreach (var row in Accounts)
        {
            row.ShowFullEmail = showFull;
        }
        if (LiveMismatch is not null)
        {
            LiveMismatch.ShowFullEmail = showFull;
        }
        OnPropertyChanged(nameof(LiveMismatch));
        OnPropertyChanged(nameof(ShowLiveMismatchBanner));
        OnPropertyChanged(nameof(ProviderStatus));
    }

    public async Task SetProviderAsync(AccountProvider provider)
    {
        if (SelectedProvider != provider)
        {
            LiveMismatch = null;
            HasUnsavedLiveSession = false;
            Accounts.Clear();
        }
        SelectedProvider = provider;
        OnPropertyChanged(nameof(IsCodexSelected));
        OnPropertyChanged(nameof(IsClaudeSelected));
        OnPropertyChanged(nameof(IsAntigravitySelected));
        OnPropertyChanged(nameof(ShowOfficialApi));
        OnPropertyChanged(nameof(OfficialApiText));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(RefreshText));
        OnPropertyChanged(nameof(ProviderStatus));
        OnPropertyChanged(nameof(AddAccountText));
        OnPropertyChanged(nameof(NoAccountsTitle));
        OnPropertyChanged(nameof(NoAccountsHelpText));
        OnPropertyChanged(nameof(ShowLiveMismatchBanner));

        await ReloadProfilesAsync();
        await ReloadOfficialApiUsageAsync();
        _setStatusMessage?.Invoke(provider switch
        {
            AccountProvider.Codex => T("Codex: доступен", "Codex: available"),
            AccountProvider.Claude => T("Claude Desktop и Claude Code", "Claude Desktop and Claude Code"),
            _ => T("Antigravity IDE и Antigravity Desktop", "Antigravity IDE and Antigravity Desktop")
        });
    }

    private long _reloadVersion;

    private sealed record ProfilesSnapshot(
        IReadOnlyList<AccountRowViewModel> Rows,
        RecommendationResult Recommendation,
        string FailoverText,
        string FailoverColor,
        string FailoverTooltip);

    public async Task ReloadProfilesAsync(bool refreshCurrent = false)
    {
        var version = Interlocked.Increment(ref _reloadVersion);
        var provider = SelectedProvider;
        var showFullEmail = _getShowFullEmail();
        var english = L10n.IsEnglish;
        var previousLive = refreshCurrent ? null : LiveMismatch;
        var checkVersion = Interlocked.Increment(ref _liveCheckVersion);

        // SQLite reads run synchronously. Only apply the completed rows on the dispatcher.
        var (snapshot, detected, detectionFailed, autoTrack) = await Task.Run(async () =>
        {
            var settings = await _repository.GetSettingsAsync();
            var isTracked = settings.IsTracked(provider);
            DetectedLiveSession? live = null;
            var failed = false;
            if (isTracked)
            {
                // Detection also reconciles the saved active profile with the PC, so it has to
                // run before the profiles are read.
                try { live = await DetectCurrentAsync(provider, settings.AutoTrackNewAccounts, previousLive); }
                catch { failed = true; }
            }
            var built = await BuildProfilesSnapshotAsync(provider, settings, showFullEmail, english);
            return (built, live, failed, settings.AutoTrackNewAccounts);
        });

        if (version != Volatile.Read(ref _reloadVersion) || provider != SelectedProvider) return;

        LastRecommendationResult = snapshot.Recommendation;
        AutoFailoverStatusText = snapshot.FailoverText;
        AutoFailoverStatusColor = snapshot.FailoverColor;
        AutoFailoverStatusTooltip = snapshot.FailoverTooltip;

        Accounts.Clear();
        foreach (var row in snapshot.Rows) Accounts.Add(row);
        _ = Task.Run(() => _stateSync.SyncStateAsync());
        // An untracked provider was not probed: detected stays null, which clears any banner.
        ApplyLiveDetection(checkVersion, provider, detected, detectionFailed, autoTrack);
    }

    private async Task<ProfilesSnapshot> BuildProfilesSnapshotAsync(AccountProvider provider, AppSettings settings, bool showFullEmail, bool english)
    {
        var all = await _repository.GetProfilesAsync();
        var apiProfiles = await _apiConnections.GetAllAsync();
        var apiActive = provider switch
        {
            AccountProvider.Antigravity => apiProfiles.Any(x => x.IsActiveAntigravity),
            AccountProvider.Claude => apiProfiles.Any(x => x.IsActiveClaude),
            _ => apiProfiles.Any(x => x.IsActiveCodex)
        };

        var providerProfiles = all.Where(x => x.Provider == provider).ToList();
        var usages = new Dictionary<Guid, UsageSnapshot?>();
        var vaultIds = new HashSet<Guid>();
        foreach (var p in providerProfiles)
        {
            usages[p.Id] = await _repository.GetLatestUsageAsync(p.Id);
            if (await _vault.ExistsAsync(p.Id))
                vaultIds.Add(p.Id);
        }

        var recResult = AccountRecommendationEngine.Evaluate(provider, providerProfiles, usages, vaultIds);
        var candidateMap = recResult.AllCandidates.ToDictionary(x => x.Profile.Id);
        var recommendedId = recResult.RecommendedCandidate?.Profile.Id;

        var providerEnabled = provider switch
        {
            AccountProvider.Codex => settings.AutoFailoverCodex,
            AccountProvider.Claude => settings.AutoFailoverClaude,
            AccountProvider.Antigravity => settings.AutoFailoverAntigravity,
            _ => true
        };

        string failoverText, failoverColor, failoverTooltip;
        if (!settings.IsTracked(provider))
        {
            failoverText = english ? "Tracking off" : "Отслеживание выключено";
            failoverColor = "#9AA4AA";
            failoverTooltip = english
                ? "Tracking for this provider is disabled in Settings → General."
                : "Отслеживание этого провайдера отключено в Настройки → Общие.";
        }
        else if (!settings.AutoFailoverEnabled || !providerEnabled)
        {
            failoverText = english ? "Auto-Failover off" : "Авто-переключение: выкл";
            failoverColor = "#9AA4AA";
            failoverTooltip = english
                ? "Auto-Failover is disabled for this provider in Automation Settings."
                : "Авто-переключение отключено для этого провайдера в настройках.";
        }
        else if (recResult.HasRecommendation && recResult.RecommendedCandidate is not null)
        {
            var targetName = recResult.RecommendedCandidate.Profile.DisplayName;
            failoverText = english
                ? $"Auto-Failover on · Fallback: {targetName}"
                : $"Авто-переключение: вкл (Резерв: {targetName})";
            failoverColor = "#75D69C";
            failoverTooltip = recResult.GetExplanation(english);
        }
        else
        {
            failoverText = english ? "Auto-Failover on · No fallback" : "Авто-переключение: вкл (Нет резерва)";
            failoverColor = "#F59E0B";
            failoverTooltip = recResult.GetExplanation(english);
        }

        // Forecasting needs older account history for the historical fallback. The
        // calculator still isolates every profile and quota kind internally.
        var forecastAnalyses = await LoadAccountForecastsAsync(provider, providerProfiles, usages, english);

        var rows = new List<AccountRowViewModel>();
        foreach (var profile in providerProfiles)
        {
            var cleanProfile = profile.Email.Equals("antigravity.user@google.com", StringComparison.OrdinalIgnoreCase)
                ? profile with { Email = "" }
                : profile;
            var candidate = candidateMap.GetValueOrDefault(profile.Id);
            var isRecommended = recommendedId.HasValue && profile.Id == recommendedId.Value;

            string burnRemainingText = "";
            string burnTooltip = "";
            var accountForecasts = new List<AccountForecastViewModel>();
            var currentKinds = usages.GetValueOrDefault(profile.Id)?.Windows
                .Select(x => x.Kind)
                .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
            var profileAnalyses = forecastAnalyses
                .Where(x => x.ProfileId == profile.Id && (currentKinds.Count == 0 || currentKinds.Contains(x.Kind)))
                .ToList();
            foreach (var analysis in profileAnalyses)
            {
                accountForecasts.Add(new AccountForecastViewModel(
                    analysis,
                    AnalyticsDataCalculator.GetFriendlyWindow(analysis.Kind, english),
                    english));
            }

            rows.Add(new AccountRowViewModel(
                cleanProfile,
                usages.GetValueOrDefault(profile.Id),
                english,
                apiActive,
                showFullEmail,
                candidate,
                isRecommended,
                burnRemainingText,
                burnTooltip,
                accountForecasts,
                settings.TrayAntigravityShowGemini,
                settings.TrayAntigravityShowClaude));
        }

        var sorted = AccountOrdering.Sort(rows, settings.AccountSort).ToList();
        return new ProfilesSnapshot(sorted, recResult, failoverText, failoverColor, failoverTooltip);
    }

    private readonly ForecastCache _forecasts = new();

    private async Task<IReadOnlyList<WindowActiveBurnAnalysis>> LoadAccountForecastsAsync(
        AccountProvider provider, IEnumerable<AccountProfile> profiles,
        IReadOnlyDictionary<Guid, UsageSnapshot?> usages, bool english)
    {
        var plans = profiles.ToDictionary(p => p.Id, p => AccountPlanMapper.GetPresentation(
            AccountPlanMapper.ExtractPlan(p, usages.GetValueOrDefault(p.Id)), p.Provider).NormalizedKey);
        // The latest saved windows are already included in the repository history.
        return (await _forecasts.LoadAsync(_repository, provider, english, plans: plans)).Forecasts;
    }

    public async Task ReloadOfficialApiUsageAsync()
    {
        var kind = IsCodexSelected ? ApiConnectionKind.OfficialOpenAi : ApiConnectionKind.OfficialAnthropic;
        var profile = (await _apiConnections.GetAllAsync()).FirstOrDefault(x => x.Kind == kind);
        OfficialApiUsageText = profile is null ? "" : new ApiConnectionRowViewModel(profile, L10n.IsEnglish).UsageText;
    }

    public async Task<IReadOnlyList<AccountRowViewModel>> GetAllRowsAsync(string sortMode = AccountSortModes.FiveHour)
    {
        var profiles = await _repository.GetProfilesAsync();
        var apiProfiles = await _apiConnections.GetAllAsync();
        var showFullEmail = _getShowFullEmail();
        var usages = new Dictionary<Guid, UsageSnapshot?>();
        foreach (var profile in profiles)
            usages[profile.Id] = await _repository.GetLatestUsageAsync(profile.Id);

        var candidates = new Dictionary<Guid, RecommendationCandidate>();
        if (sortMode == AccountSortModes.ActiveFirst)
        {
            var vaultIds = new HashSet<Guid>();
            foreach (var profile in profiles)
                if (await _vault.ExistsAsync(profile.Id)) vaultIds.Add(profile.Id);
            foreach (var group in profiles.GroupBy(p => p.Provider))
                foreach (var candidate in AccountRecommendationEngine.Evaluate(group.Key, group.ToList(), usages, vaultIds).AllCandidates)
                    candidates[candidate.Profile.Id] = candidate;
        }

        var analyses = new List<WindowActiveBurnAnalysis>();
        foreach (var group in profiles.GroupBy(p => p.Provider))
            analyses.AddRange(await LoadAccountForecastsAsync(group.Key, group, usages, L10n.IsEnglish));

        var rows = new List<AccountRowViewModel>();
        foreach (var profile in profiles)
        {
            var apiActive = profile.Provider switch
            {
                AccountProvider.Antigravity => apiProfiles.Any(x => x.IsActiveAntigravity),
                AccountProvider.Claude => apiProfiles.Any(x => x.IsActiveClaude),
                _ => apiProfiles.Any(x => x.IsActiveCodex)
            };
            var usage = usages[profile.Id];
            var currentKinds = usage?.Windows.Select(x => x.Kind).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
            var profileAnalyses = analyses
                .Where(x => x.ProfileId == profile.Id && (currentKinds.Count == 0 || currentKinds.Contains(x.Kind)))
                .ToList();
            var forecasts = new List<AccountForecastViewModel>();
            foreach (var analysis in profileAnalyses)
            {
                forecasts.Add(new AccountForecastViewModel(
                    analysis,
                    AnalyticsDataCalculator.GetFriendlyWindow(analysis.Kind, L10n.IsEnglish),
                    L10n.IsEnglish));
            }

            rows.Add(new AccountRowViewModel(
                profile, usage, L10n.IsEnglish, apiActive, showFullEmail, candidates.GetValueOrDefault(profile.Id), forecasts: forecasts));
        }
        return rows;
    }

    public async Task RefreshAllAsync()
    {
        _setBusy?.Invoke(true);
        _setStatusMessage?.Invoke(T("Обновляем лимиты...", "Refreshing usage..."));
        try
        {
            // The refresh does blocking SQLite/vault/session-file work before its first network
            // await; run it on the pool so the window stays responsive.
            var hasApiProfiles = await Task.Run(async () =>
            {
                await _usageRefresh.RefreshAllAsync();
                var apiProfiles = await _apiConnections.GetAllAsync();
                await Task.WhenAll(apiProfiles.Select(async p =>
                {
                    try { await _apiConnections.RefreshUsageAsync(p.Id); } catch { }
                }));
                return apiProfiles.Count > 0;
            });
            if (hasApiProfiles) await ReloadOfficialApiUsageAsync();
            await TouchLiveProfilesAsync();
            LastUpdatedText = T("Данные обновлены: ", "Updated: ") + DateTime.Now.ToString("HH:mm");
            _setStatusMessage?.Invoke(T("Лимиты обновлены", "Usage updated"));
            await ReloadProfilesAsync();
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Не удалось обновить лимиты: ", "Could not refresh usage: ") + ex.Message);
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task RefreshOneAsync(AccountRowViewModel row)
    {
        _setBusy?.Invoke(true);
        _setStatusMessage?.Invoke(T($"Обновляем «{row.Profile.DisplayName}»...", $"Refreshing “{row.Profile.DisplayName}”..."));
        try
        {
            var profileId = row.Profile.Id;
            await Task.Run(() => _usageRefresh.RefreshOneAsync(profileId));
            await TouchLiveProfilesAsync();
            LastUpdatedText = T("Данные обновлены: ", "Updated: ") + DateTime.Now.ToString("HH:mm");
            _setStatusMessage?.Invoke(T($"Лимиты «{row.Profile.DisplayName}» обновлены", $"Usage for “{row.Profile.DisplayName}” updated"));
            await ReloadProfilesAsync();
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Не удалось обновить лимиты: ", "Could not refresh usage: ") + ex.Message);
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task RepairSessionAsync(AccountRowViewModel row)
    {
        if (!row.CanRepair)
        {
            throw new InvalidOperationException(T(
                "Для этого аккаунта восстановление сессии не требуется.",
                "This account does not require session repair."));
        }

        _setBusy?.Invoke(true);
        _setStatusMessage?.Invoke(T(
            $"Открываем вход для «{row.Profile.DisplayName}»...",
            $"Opening sign-in for “{row.Profile.DisplayName}”..."));
        try
        {
            switch (row.Profile.Provider)
            {
                case AccountProvider.Codex:
                    // Signing in rewrites auth.json, which may hold a different (working) account:
                    // save it and close Codex first, exactly like adding an account.
                    var prepared = await _switcher.PrepareNewLoginAsync();
                    if (!prepared.Success)
                        throw new InvalidOperationException(prepared.RequiresCurrentSessionCapture
                            ? T("Текущая сессия Codex на ПК не сохранена. Сохраните её, прежде чем входить в другой аккаунт.", "The current Codex session on this PC is not saved. Save it before signing in to another account.")
                            : prepared.Message);
                    _setStatusMessage?.Invoke(T(
                        "Завершите вход в Codex. После этого обновите лимиты.",
                        "Complete Codex sign-in, then refresh usage."));
                    break;
                case AccountProvider.Claude:
                    await StartClaudeLoginAsync(row);
                    break;
                case AccountProvider.Antigravity:
                    await _antigravity.LaunchLoginAsync();
                    _setStatusMessage?.Invoke(T(
                        "Войдите в текущий аккаунт Antigravity IDE, затем обновите лимиты.",
                        "Sign in to the current Antigravity IDE account, then refresh usage."));
                    break;
            }
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Не удалось открыть вход: ", "Could not open sign-in: ") + ex.Message);
            throw;
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task StartClaudeLoginAsync(AccountRowViewModel row)
    {
        _setStatusMessage?.Invoke(T(
            "Завершите вход в открывшемся окне. Лимиты обновятся автоматически.",
            "Complete sign-in in the opened window. Usage will refresh automatically."));
        _setBusy?.Invoke(true);
        try
        {
            await _claude.LaunchLoginAsync();
            await _claude.CaptureCurrentAsync(row.Profile.DisplayName, row.UserNote);
            await _usageRefresh.RefreshOneAsync(row.Profile.Id);
            await ReloadProfilesAsync();
            LastUpdatedText = T("Данные обновлены: ", "Updated: ") + DateTime.Now.ToString("HH:mm");
            _setStatusMessage?.Invoke(T("Вход Claude обновлён", "Claude sign-in updated"));
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    // Reads every provider's live session files, so keep it off the UI thread.
    public Task TouchLiveProfilesAsync() => Task.Run(TouchLiveProfilesCoreAsync);

    private async Task TouchLiveProfilesCoreAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var settings = await _repository.GetSettingsAsync();
        var liveProfiles = new[]
        {
            settings.TrackCodex ? await _switcher.GetLiveProfileAsync() : null,
            settings.TrackClaude ? await _claude.GetLiveProfileAsync() : null,
            settings.TrackAntigravity ? await _antigravity.GetLiveProfileAsync() : null
        };

        foreach (var live in liveProfiles.Where(x => x is not null).Cast<AccountProfile>())
        {
            if (!live.IsActive)
                await _repository.SetActiveAsync(live.Id, now);
            else
                await _repository.UpsertProfileAsync(live with { LastUsedAt = now, UpdatedAt = now });
        }
    }

    public bool CanRedeemResetCredits => _resetCredits is not null;

    // Redeems one Codex saved reset for the account and refreshes its usage. Uses the vault
    // copy of the session, which the refresh cycle keeps in sync with the live auth.json.
    public async Task<ResetCreditRedeemResult> RedeemResetCreditAsync(AccountRowViewModel row)
    {
        if (_resetCredits is null || !row.IsCodex)
            return new(false, "unsupported", 0, T("Недоступно для этого аккаунта.", "Not available for this account."));
        _setBusy?.Invoke(true);
        _setStatusMessage?.Invoke(T($"Активируем ресет для «{row.Profile.DisplayName}»...", $"Redeeming a reset for “{row.Profile.DisplayName}”..."));
        try
        {
            var profileId = row.Profile.Id;
            var result = await Task.Run(async () =>
            {
                var auth = await _vault.ReadAsync(profileId);
                try { return await _resetCredits.RedeemAsync(auth); }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(auth); }
            });
            await _repository.AddHistoryAsync("free_reset", profileId,
                $"{row.Profile.DisplayName}: saved reset redeem — {result.Code}", result.Success);
            if (result.Success || result.Code == "nothing_to_reset" || result.Code == "no_credit")
                await Task.Run(() => _usageRefresh.RefreshOneAsync(profileId));
            await ReloadProfilesAsync();
            if (_onHistoryUpdated is not null) await _onHistoryUpdated();
            var message = result.Code switch
            {
                "reset" => T($"Ресет активирован: сброшено окон — {result.WindowsReset}.", $"Reset redeemed: {result.WindowsReset} window(s) cleared."),
                "nothing_to_reset" => T("Сбрасывать нечего: лимиты и так полные. Ресет не потрачен.", "Nothing to reset: limits are already full. The reset was not spent."),
                "no_credit" => T("Нет доступных сохранённых ресетов.", "No saved resets available."),
                "already_redeemed" => T("Этот ресет уже использован.", "This reset was already redeemed."),
                "unauthorized" => T("Сессия аккаунта устарела — переключитесь на него и войдите заново.", "The account session expired — switch to it and sign in again."),
                _ => result.Message
            };
            _setStatusMessage?.Invoke(message);
            return result with { Message = message };
        }
        catch (Exception ex)
        {
            var message = T("Не удалось активировать ресет: ", "Could not redeem the reset: ") + ex.Message;
            _setStatusMessage?.Invoke(message);
            return new(false, "error", 0, message);
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public async Task<SwitchResult> SwitchAsync(AccountRowViewModel row)
    {
        _onCancelAutoFailover?.Invoke();
        if (!await _manualSwitchLock.WaitAsync(0))
        {
            return new SwitchResult(false, null, row.Profile.Id, null,
                T("Другое переключение уже выполняется.", "Another switch is already in progress."));
        }

        row.IsSwitching = true;
        _setBusy?.Invoke(true);
        _dismissedMismatchProviders.Remove(row.Profile.Provider);
        _setStatusMessage?.Invoke(T($"Переключаем на «{row.Profile.DisplayName}»...", $"Switching to “{row.Profile.DisplayName}”..."));

        try
        {
            var providerName = row.Profile.Provider switch
            {
                AccountProvider.Antigravity => "Antigravity IDE",
                AccountProvider.Claude => "Claude",
                _ => "Codex"
            };

            var progress = new Progress<SwitchProgress>(p =>
            {
                _setStatusMessage?.Invoke(p.Phase switch
                {
                    SwitchPhase.SavingCurrentSession => T("Сохранение текущей сессии...", "Saving current session..."),
                    SwitchPhase.ClosingProcesses => T($"Закрытие {providerName}...", $"Closing {providerName}..."),
                    SwitchPhase.RestoringTargetSession => T("Восстановление целевой сессии...", "Restoring target session..."),
                    SwitchPhase.VerifyingAccount => T("Проверка аккаунта...", "Verifying account..."),
                    SwitchPhase.LaunchingProcesses => T($"Запуск {providerName}...", $"Launching {providerName}..."),
                    SwitchPhase.Completed => T("Переключение завершено", "Switch completed"),
                    _ => T($"Переключаем на «{row.Profile.DisplayName}»...", $"Switching to “{row.Profile.DisplayName}”...")
                });
            });

            if (row.Profile.Provider == AccountProvider.Antigravity && _antigravity.IsRunning())
                await _antigravity.StopAsync();
            else if (row.Profile.Provider == AccountProvider.Claude && _claude.IsRunning())
                await _claude.StopAsync();

            await _apiConnections.DeactivateAsync(row.Profile.Provider switch
            {
                AccountProvider.Antigravity => ApiTarget.Antigravity,
                AccountProvider.Claude => ApiTarget.Claude,
                _ => ApiTarget.Codex
            });

            var launchAfterSwitch = _getLaunchAfterSwitch();
            var result = row.Profile.Provider switch
            {
                AccountProvider.Antigravity => await _antigravity.SwitchAsync(row.Profile.Id, launchAfterSwitch, progress),
                AccountProvider.Claude => await _claude.SwitchAsync(row.Profile.Id, launchAfterSwitch, progress),
                _ => await _switcher.SwitchAsync(row.Profile.Id, true, progress)
            };

            if (result.Success)
            {
                _setStatusMessage?.Invoke(T($"Переключено на «{row.Profile.DisplayName}»", $"Switched to “{row.Profile.DisplayName}”"));
                var switchedProfile = await _repository.GetProfileAsync(row.Profile.Id);
                if (switchedProfile is not null)
                {
                    var notification = _notificationDetector.DetectAccountSwitch(switchedProfile, DateTimeOffset.UtcNow);
                    if (notification is not null) await _notificationDispatcher.DispatchAsync([notification]);
                }
                if (row.Profile.Provider == AccountProvider.Codex)
                {
                    await Task.Run(() => _usageRefresh.RefreshAllAsync());
                    if (launchAfterSwitch)
                    {
                        ((IProgress<SwitchProgress>)progress).Report(new SwitchProgress(SwitchPhase.LaunchingProcesses, AccountProvider.Codex));
                        await _processes.LaunchAsync();
                    }
                }
                await ReloadProfilesAsync();
                if (_onHistoryUpdated is not null) await _onHistoryUpdated();
            }
            else
            {
                _setStatusMessage?.Invoke(L10n.SwitchMessage(result.Message));
                await ReloadProfilesAsync();
            }
            return result;
        }
        finally
        {
            row.IsSwitching = false;
            _setBusy?.Invoke(false);
            _manualSwitchLock.Release();
        }
    }

    public async Task DeleteAsync(AccountRowViewModel row)
    {
        var id = row.Profile.Id;
        var avatarPath = row.Profile.GetAvatarPath();

        await Task.Run(async () =>
        {
            await _vault.DeleteAsync(id);
            await _repository.DeleteProfileAsync(id);
            try { if (!string.IsNullOrWhiteSpace(avatarPath) && File.Exists(avatarPath)) File.Delete(avatarPath); } catch { }
        });
        _setStatusMessage?.Invoke(T("Аккаунт, сессия и вся его история удалены", "Account, session, and all of its history were deleted"));
        await ReloadProfilesAsync();
        if (_onHistoryUpdated is not null) await _onHistoryUpdated();
    }

    public async Task TogglePauseAsync(AccountRowViewModel row)
    {
        var current = await _repository.GetProfileAsync(row.Profile.Id);
        if (current is null) return;
        var willBePaused = current.IsVisibleInTrayAndTelegram();
        await _repository.UpdateProfileAsync(current.Id, profile => profile.WithPaused(willBePaused).WithHiddenFromTray(false));
        var eventName = willBePaused ? "pause" : "resume";
        var msg = willBePaused
            ? T($"«{row.Profile.DisplayName}» скрыт из трея и Telegram", $"“{row.Profile.DisplayName}” is hidden from the tray and Telegram")
            : T($"«{row.Profile.DisplayName}» снова виден в трее и Telegram", $"“{row.Profile.DisplayName}” is visible in the tray and Telegram again");
        await _repository.AddHistoryAsync(eventName, row.Profile.Id, willBePaused ? $"Paused account {row.Profile.DisplayName}" : $"Resumed account {row.Profile.DisplayName}", true);
        _setStatusMessage?.Invoke(msg);
        await ReloadProfilesAsync();
        if (_onHistoryUpdated is not null) await _onHistoryUpdated();
    }

    public async Task ToggleExcludeFromAutoFailoverAsync(AccountRowViewModel row)
    {
        var newExcluded = !row.IsExcludedFromAutoFailover;
        var updatedProfile = row.Profile.WithExcludeFromAutoFailover(newExcluded);
        await _repository.UpsertProfileAsync(updatedProfile);
        _setStatusMessage?.Invoke(newExcluded
            ? T($"«{row.Profile.DisplayName}» исключён из авто-переключения", $"“{row.Profile.DisplayName}” excluded from Auto-Failover")
            : T($"«{row.Profile.DisplayName}» включён в авто-переключение", $"“{row.Profile.DisplayName}” included in Auto-Failover"));
        await ReloadProfilesAsync();
    }

    public async Task ToggleTrayQuotaVisibilityAsync(TrayQuotaVisibilityOptionViewModel option)
    {
        var hidden = option.IsVisible;
        await _repository.UpdateProfileAsync(option.Profile.Id, profile => profile.WithTrayQuotaGroupHidden(option.GroupKey, hidden));
        _setStatusMessage?.Invoke(hidden
            ? T($"Лимиты {option.Label} скрыты из трея и Telegram", $"{option.Label} usage hidden from the tray and Telegram")
            : T($"Лимиты {option.Label} снова видны в трее и Telegram", $"{option.Label} usage shown in the tray and Telegram"));
        await ReloadProfilesAsync();
    }

    public async Task ToggleAppQuotaVisibilityAsync(AppQuotaVisibilityOptionViewModel option)
    {
        var hidden = option.IsVisible;
        await _repository.UpsertProfileAsync(option.Profile.WithAppQuotaGroupHidden(option.GroupKey, hidden));
        _setStatusMessage?.Invoke(hidden
            ? T($"Лимиты {option.Label} скрыты в приложении", $"{option.Label} usage hidden in the app")
            : T($"Лимиты {option.Label} снова показаны в приложении", $"{option.Label} usage shown in the app"));
        await ReloadProfilesAsync();
    }

    public async Task EditAccountAsync(AccountRowViewModel row, string name, string email, string note, string? subscriptionEnd)
    {
        var renamed = name.Trim() != row.Profile.DisplayName;
        var updated = await _repository.UpdateProfileAsync(row.Profile.Id, current =>
        {
            var edited = current with
            {
                Email = email.Trim() == row.Profile.Email ? current.Email : email.Trim(),
                Note = AccountProfileExtensions.MergeMetadata(current.Note, ("note", note), ("subscription_date", subscriptionEnd)),
                UpdatedAt = DateTimeOffset.UtcNow
            };
            return renamed ? edited.WithManualDisplayName(name) : edited;
        });
        if (renamed && updated is not null && _identityService is not null)
            await _identityService.RefreshAsync(row.Profile.Id, force: true);
        await ReloadProfilesAsync();
    }

    public async Task RefreshDueIdentitiesAsync()
    {
        if (_identityService is null) return;
        _nextIdentitySweepAt = DateTimeOffset.UtcNow.AddHours(1);
        var identityService = _identityService;
        try { await Task.Run(() => identityService.RefreshDueAsync()); }
        catch { return; }
        await ReloadProfilesAsync();
    }

    public Task TryRefreshDueIdentitiesAsync()
    {
        if (_identityService is null || DateTimeOffset.UtcNow < _nextIdentitySweepAt)
            return Task.CompletedTask;
        _nextIdentitySweepAt = DateTimeOffset.UtcNow.AddHours(1);
        return RefreshDueIdentitiesAsync();
    }

    public async Task RefreshIdentityByFingerprintAsync(string fingerprint)
    {
        if (_identityService is null || string.IsNullOrWhiteSpace(fingerprint)) return;
        var profile = await _repository.FindByFingerprintAsync(fingerprint);
        if (profile is null) return;
        await _identityService.RefreshAsync(profile.Id, force: true);
        await ReloadProfilesAsync();
    }

    public async Task SaveManualUsageAsync(AccountRowViewModel row, IReadOnlyList<QuotaWindow> windows)
    {
        if (windows.Count == 0) return;
        var latest = await _repository.GetLatestUsageAsync(row.Profile.Id);
        var existing = latest?.Windows ?? row.AllQuotas.Select(x => x.Window).ToArray();
        var merged = MergeManualUsageWindows(existing, windows);
        var manualSnapshot = new UsageSnapshot(
            row.Profile.Id,
            merged,
            DateTimeOffset.UtcNow, true, T("Изменено вручную", "Edited manually"), row.PlanType, Skydive: latest?.Skydive);
        await _repository.SaveUsageAsync(manualSnapshot);
        var currentProfile = await _repository.GetProfileAsync(row.Profile.Id);
        if (currentProfile is not null)
        {
            var nextStatus = AccountStatusMapper.ResolveQuotaStatus(currentProfile, manualSnapshot);
            if (nextStatus != currentProfile.Status)
            {
                await _repository.UpdateProfileAsync(currentProfile.Id, p => p with
                {
                    Status = nextStatus,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            }
        }
        _setStatusMessage?.Invoke(T($"Лимиты «{row.Profile.DisplayName}» обновлены вручную", $"Usage for “{row.Profile.DisplayName}” updated manually"));
        LastUpdatedText = T("Данные обновлены: ", "Updated: ") + DateTime.Now.ToString("HH:mm");
        await ReloadProfilesAsync();
    }

    public static IReadOnlyList<QuotaWindow> MergeManualUsageWindows(
        IReadOnlyList<QuotaWindow> existing,
        IReadOnlyList<QuotaWindow> edited)
    {
        var replacements = edited.ToDictionary(x => x.Kind, StringComparer.OrdinalIgnoreCase);
        var merged = existing
            .Select(x => replacements.Remove(x.Kind, out var replacement) ? replacement : x)
            .ToList();
        merged.AddRange(replacements.Values);
        return merged;
    }

    public async Task CheckForNewAccountAsync()
    {
        if (_checkingAccount || IsSwitchRunning || DateTimeOffset.UtcNow < _nextLiveProbe) return;
        _checkingAccount = true;
        try
        {
            _nextLiveProbe = DateTimeOffset.UtcNow.AddSeconds(5);
            await CheckLiveMismatchAsync();
        }
        catch (Exception ex) { _setStatusMessage?.Invoke(T("Не удалось обновить аккаунт. ", "Could not refresh account. ") + ex.Message); }
        finally { _checkingAccount = false; }
    }

    private async Task<DetectedLiveSession?> DetectCurrentAsync(AccountProvider provider, bool autoTrack, DetectedLiveSessionViewModel? previous)
    {
        var live = await _liveSessionDetector.DetectAsync(provider, fetchUsage: false);
        if (!autoTrack || live is not { IsSaveable: true, MatchedProfile: null }) return live;
        if (previous is { Tracking: true } && previous.Session.Provider == provider &&
            previous.Session.Fingerprint == live.Fingerprint && previous.RefreshAfter > DateTimeOffset.UtcNow)
            return live with { Usage = previous.Session.Usage, PlanType = previous.Session.PlanType };
        try { return await _liveSessionDetector.DetectAsync(provider, fetchUsage: true) ?? live; }
        catch { return live; }
    }

    public async Task CheckLiveMismatchAsync()
    {
        var version = Interlocked.Increment(ref _liveCheckVersion);
        var targetProvider = SelectedProvider;
        DetectedLiveSession? detected = null;
        var failed = false;
        var previous = LiveMismatch;
        var autoTrack = false;
        try
        {
            detected = await Task.Run(async () =>
            {
                var settings = await _repository.GetSettingsAsync();
                autoTrack = settings.AutoTrackNewAccounts;
                return settings.IsTracked(targetProvider) ? await DetectCurrentAsync(targetProvider, autoTrack, previous) : null;
            });
        }
        catch { failed = true; }
        ApplyLiveDetection(version, targetProvider, detected, failed, autoTrack);
        if (!failed && version == Volatile.Read(ref _liveCheckVersion) && targetProvider == SelectedProvider &&
            detected is not null && Accounts.FirstOrDefault(x => x.Profile.IsActive)?.Profile.Id != detected.MatchedProfile?.Id)
            await ReloadProfilesAsync();
    }

    private void ApplyLiveDetection(long version, AccountProvider targetProvider, DetectedLiveSession? detected, bool failed, bool autoTrack)
    {
        if (version != Volatile.Read(ref _liveCheckVersion) || targetProvider != SelectedProvider)
            return;

        if (failed)
        {
            LiveMismatch = null;
            HasUnsavedLiveSession = false;
        }
        else if (detected is not null && detected.IsSaveable)
        {
            var tracking = autoTrack && detected.MatchedProfile is null;
            if (detected.IsMismatch || tracking)
            {
                if (LiveMismatch?.Session.Fingerprint != detected.Fingerprint)
                    _dismissedMismatchProviders.Remove(targetProvider);
                var previous = LiveMismatch;
                LiveMismatch = new DetectedLiveSessionViewModel(detected, L10n.IsEnglish, _getShowFullEmail(), tracking)
                {
                    RefreshAfter = previous?.Tracking == true && previous.Session.Fingerprint == detected.Fingerprint &&
                        previous.RefreshAfter > DateTimeOffset.UtcNow && ReferenceEquals(previous.Session.Usage, detected.Usage)
                        ? previous.RefreshAfter : DateTimeOffset.UtcNow.AddMinutes(detected.Usage?.Success == true ? 5 : 1)
                };
            }
            else
            {
                LiveMismatch = null;
                _dismissedMismatchProviders.Remove(targetProvider);
            }
            HasUnsavedLiveSession = detected.MatchedProfile is null;
        }
        else
        {
            LiveMismatch = null;
            HasUnsavedLiveSession = false;
            _dismissedMismatchProviders.Remove(targetProvider);
        }

        OnPropertyChanged(nameof(LiveMismatch));
        OnPropertyChanged(nameof(ShowLiveMismatchBanner));
        OnPropertyChanged(nameof(ProviderStatus));
    }

    public void DismissLiveMismatch()
    {
        _dismissedMismatchProviders.Add(SelectedProvider);
        OnPropertyChanged(nameof(ShowLiveMismatchBanner));
        OnPropertyChanged(nameof(ProviderStatus));
    }

    internal async Task<DetectedLiveSession?> RecheckSessionAsync(DetectedLiveSession expected)
    {
        var current = await Task.Run(() => _liveSessionDetector.DetectAsync(expected.Provider, fetchUsage: false));
        if (SelectedProvider != expected.Provider) return null;
        if (current is { IsSaveable: true } && current.Provider == expected.Provider &&
            current.Fingerprint == expected.Fingerprint && current.MatchedProfile?.Id == expected.MatchedProfile?.Id)
            return current with { Usage = expected.Usage, PlanType = expected.PlanType };

        await CheckLiveMismatchAsync();
        _setStatusMessage?.Invoke(L10n.Get("SessionChangedTryAgain"));
        return null;
    }

    public async Task ImportLiveMismatchAsync()
    {
        if (LiveMismatch?.Session is not { IsSaveable: true } expected || expected.Provider != SelectedProvider) return;
        _setBusy?.Invoke(true);
        _setStatusMessage?.Invoke(T("Импортируем сессию с ПК...", "Importing live session from PC..."));
        try
        {
            var current = await RecheckSessionAsync(expected);
            if (current is null) return;
            var imported = await _liveSessionDetector.ImportDetectedSessionAsync(current);
            if (SelectedProvider != current.Provider) return;
            _dismissedMismatchProviders.Remove(SelectedProvider);
            LiveMismatch = null;
            OnPropertyChanged(nameof(ShowLiveMismatchBanner));
            _setStatusMessage?.Invoke(T($"Сессия «{imported.DisplayName}» успешно импортирована", $"Session “{imported.DisplayName}” imported successfully"));
            await ReloadProfilesAsync();
            if (_onHistoryUpdated is not null) await _onHistoryUpdated();
        }
        catch (Exception ex)
        {
            _setStatusMessage?.Invoke(T("Не удалось импортировать сессию: ", "Could not import session: ") + ex.Message);
        }
        finally
        {
            _setBusy?.Invoke(false);
        }
    }

    public void OnUiTick(bool shuttingDown)
    {
        if (shuttingDown) return;
        var now = DateTimeOffset.UtcNow;
        if (_identityService is not null && now >= _nextIdentitySweepAt)
        {
            _ = TryRefreshDueIdentitiesAsync();
        }
        LiveMismatch?.Skydive?.Tick(now);
        foreach (var row in Accounts)
        {
            row.Skydive?.Tick(now);
            row.NotifySubscriptionTick();
            foreach (var quota in row.AllQuotas)
                quota.NotifyTick();
        }

        List<Guid>? toRefresh = null;
        foreach (var row in Accounts)
        {
            if (row.IsPaused) continue;
            var fetched = row.UsageFetchedAt;
            foreach (var quota in row.AllQuotas)
            {
                if (quota.Window.ResetAt is not { } r) continue;
                var reset = r.RoundToNearestMinute();
                if (reset > now) continue;
                if (fetched is not null && fetched >= reset) continue;
                var key = $"{row.Profile.Id}:{quota.Window.Kind}:{reset:O}";
                if (!_autoRefreshedResets.Add(key)) continue;
                (toRefresh ??= []).Add(row.Profile.Id);
                break;
            }
        }
        if (_autoRefreshedResets.Count > 300) _autoRefreshedResets.Clear();
        if (toRefresh is null) return;

        foreach (var id in toRefresh)
        {
            _ = Task.Run(async () => { try { await _usageRefresh.RefreshOneAsync(id); } catch { } });
        }
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(AddAccountText));
        OnPropertyChanged(nameof(NoAccountsTitle));
        OnPropertyChanged(nameof(NoAccountsHelpText));
        OnPropertyChanged(nameof(RefreshText));
        OnPropertyChanged(nameof(ProviderStatus));
        OnPropertyChanged(nameof(OfficialApiText));
        OnPropertyChanged(nameof(ShowOfficialApi));
    }

    private static string T(string ru, string en) => L10n.IsEnglish ? en : ru;
}

public sealed class AccountForecastViewModel
{
    public AccountForecastViewModel(WindowActiveBurnAnalysis analysis, string label, bool english)
    {
        Source = analysis.ForecastSource;
        Kind = analysis.Kind;
        Label = label;
        Value = AnalyticsDataCalculator.FormatActiveWorkRemaining(analysis.ActiveWorkRemaining, english);
        HasRemainingEstimate = analysis.ActiveWorkRemaining > TimeSpan.Zero;
        FullQuotaValue = analysis.EffectiveForecastBurnRatePerHour is > 0.05
            ? AnalyticsDataCalculator.FormatActiveWorkRemaining(
                TimeSpan.FromHours(Math.Min(100.0 / analysis.EffectiveForecastBurnRatePerHour.Value, 2400.0)),
                english)
            : "";
        IsEstimated = Source == ForecastSource.ProviderEstimate;
        Tooltip = analysis.Explanation;
    }

    public ForecastSource Source { get; }
    public string Kind { get; }
    public string Label { get; }
    public string Value { get; }
    public string FullQuotaValue { get; }
    public bool HasRemainingEstimate { get; }
    public string Tooltip { get; }
    public bool IsEstimated { get; }
    public string SourceMarker => Source switch
    {
        ForecastSource.ProviderEstimate => " · est.",
        ForecastSource.HistoricalAccount => " · avg.",
        _ => ""
    };
    public string Foreground => Source switch
    {
        ForecastSource.ProviderEstimate => "#9AA4AA",
        ForecastSource.HistoricalAccount => "#B7C0C5",
        ForecastSource.None => "#9AA4AA",
        _ => "#75D69C"
    };
    public string BorderBrush => Source == ForecastSource.ProviderEstimate ? "#6B7378" : "#1C4D3B";
    public string Background => Source == ForecastSource.ProviderEstimate ? "#171B1D" : "#122A1E";
}

public sealed record TrayQuotaVisibilityOptionViewModel(
    AccountProfile Profile,
    string GroupKey,
    string Label,
    bool IsVisible);

public sealed record AppQuotaVisibilityOptionViewModel(
    AccountProfile Profile,
    string GroupKey,
    string Label,
    bool IsVisible);

public enum SubscriptionTone { Neutral, Green, Amber, Orange, Red }

public sealed partial class AccountRowViewModel(
    AccountProfile profile,
    UsageSnapshot? usage,
    bool english = false,
    bool apiActive = false,
    bool showFullEmail = false,
    RecommendationCandidate? candidateInfo = null,
    bool isRecommended = false,
    string activeWorkRemainingText = "",
    string activeWorkRemainingTooltip = "",
    IReadOnlyList<AccountForecastViewModel>? forecasts = null,
    bool antigravityShowGemini = true,
    bool antigravityShowClaude = false) : ObservableObject
{
    [ObservableProperty] private bool showFullEmail = showFullEmail;
    partial void OnShowFullEmailChanged(bool value)
    {
        OnPropertyChanged(nameof(EmailText));
    }

    [ObservableProperty] private bool _isSwitching;
    public string SwitchButtonText => IsSwitching ? T("Переключение...", "Switching…") : T("Переключить", "Switch");
    partial void OnIsSwitchingChanged(bool value)
    {
        OnPropertyChanged(nameof(SwitchButtonText));
        OnPropertyChanged(nameof(CanSwitch));
    }
    public bool CanSwitch => !IsCurrentlyUsed && !IsSwitching && !CanRepair;

    public RecommendationCandidate? CandidateInfo { get; } = candidateInfo;
    public AccountProfile Profile { get; } = profile;
    public string AvatarColor => AccountVisualColor.For(Profile.Id, Profile.Provider);
    public DateTimeOffset? UsageFetchedAt => usage?.FetchedAt;
    public SkydiveViewModel? Skydive { get; } = SkydiveViewModel.Create(profile.Provider, usage, english);
    public bool IsCurrentlyUsed => Profile.IsActive && !apiActive;
    private readonly IReadOnlyList<QuotaRowViewModel> _allQuotas = OrderQuotas(profile, usage?.Windows, english, usage?.FetchedAt, forecasts);
    public IReadOnlyList<QuotaRowViewModel> AllQuotas => _allQuotas;
    public IReadOnlyList<QuotaRowViewModel> Quotas => _allQuotas
        .Where(x => !Profile.IsAppQuotaGroupHidden(Profile.GetTrayQuotaGroup(x.Kind)))
        .ToArray();
    public string PlanType { get; } = AccountPlanMapper.ExtractPlan(profile, usage);
    public AccountPlanPresentation PlanPresentation => AccountPlanMapper.GetPresentation(PlanType, Profile.Provider);
    public string PlanDisplayName => PlanPresentation.GetDisplayName(english);
    public string PlanBadgeText => PlanPresentation.BadgeText;
    public bool HasPlanType => !string.IsNullOrWhiteSpace(PlanType) && !string.IsNullOrWhiteSpace(PlanBadgeText);
    public bool IsPaidPlan => PlanPresentation.IsPaid;
    public string SubscriptionText => PlanPresentation.GetSubscriptionText(english);
    public string SubscriptionColor => PlanPresentation.BadgeColorHex;
    public string SubscriptionBgColor => PlanPresentation.BadgeBgHex;
    public string SubscriptionBorderColor => PlanPresentation.BadgeBorderHex;
    public string SubscriptionWeight => PlanPresentation.IsPaid ? "SemiBold" : "Normal";

    private readonly DateOnly? _manualEnd = DateOnly.TryParseExact(Metadata(profile.Note, "subscription_date"),
        "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var manual) ? manual : null;
    private readonly DateOnly? _reportedEnd = ReadReportedEnd(profile, usage);
    private DateOnly _subscriptionToday = DateOnly.FromDateTime(DateTime.Today);
    public DateOnly? SubscriptionEnd
    {
        get
        {
            if (_manualEnd is { } manual && (manual >= _subscriptionToday || !IsPaidPlan)) return manual;
            return _reportedEnd >= _subscriptionToday ? _reportedEnd : null;
        }
    }
    private int? DaysLeft => SubscriptionEnd?.DayNumber - _subscriptionToday.DayNumber;
    public bool HasSubscriptionDate => SubscriptionEnd.HasValue;
    public SubscriptionTone DurationTone => DaysLeft switch
    {
        null => SubscriptionTone.Neutral,
        <= 3 => SubscriptionTone.Red,
        <= 7 => SubscriptionTone.Orange,
        <= 14 => SubscriptionTone.Amber,
        _ => SubscriptionTone.Green
    };

    public string SubscriptionLabel => HasSubscriptionDate
        ? T("Подписка", "Subscription")
        : PlanType.Equals("free", StringComparison.OrdinalIgnoreCase)
            ? T("Бесплатный тариф", "Free plan")
            : T("Срок подписки неизвестен", "Subscription date unknown");
    public string DurationText => DaysLeft switch
    {
        null => "",
        < 0 => T("Истекла", "Expired"),
        0 => T("Истекает сегодня", "Ends today"),
        1 => T("1 день", "1 day left"),
        int days => T($"{days} {DayUnit(days)}", $"{days} days left")
    };

    private static string DayUnit(int days) => days % 100 is >= 11 and <= 14 ? "дней" : (days % 10) switch
    {
        1 => "день",
        2 or 3 or 4 => "дня",
        _ => "дней"
    };

    private static DateOnly? ReadReportedEnd(AccountProfile profile, UsageSnapshot? usage)
    {
        if (usage?.PlanType.Equals("free", StringComparison.OrdinalIgnoreCase) == true) return null;
        if (usage?.SubscriptionUntil is { } reported) return DateOnly.FromDateTime(reported.LocalDateTime);
        return DateTimeOffset.TryParse(Metadata(profile.Note, "subscription_until"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var until) ? DateOnly.FromDateTime(until.LocalDateTime) : null;
    }

    public string SubscriptionRemaining => DaysLeft switch
    {
        null => SubscriptionLabel,
        < 0 => T("Срок подписки истёк", "Subscription expired"),
        0 => T("Подписка заканчивается сегодня", "Subscription ends today"),
        _ => $"{SubscriptionLabel} · {DurationText}"
    };

    public string SubscriptionDetails => (SubscriptionEnd is { } end
        ? T($"Дата окончания подписки — {end:dd.MM.yyyy}", $"Subscription ends on {end:yyyy-MM-dd}")
        : T("Укажите дату в меню ⋮ → Изменить аккаунт", "Set the date in ⋮ → Edit account")) + Environment.NewLine + FormattedSessionInfo;

    internal void NotifySubscriptionTick()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (today != _subscriptionToday)
        {
            _subscriptionToday = today;
            OnPropertyChanged(nameof(SubscriptionEnd));
            OnPropertyChanged(nameof(HasSubscriptionDate));
            OnPropertyChanged(nameof(SubscriptionLabel));
            OnPropertyChanged(nameof(SubscriptionRemaining));
            OnPropertyChanged(nameof(DurationText));
            OnPropertyChanged(nameof(DurationTone));
        }
        OnPropertyChanged(nameof(SubscriptionDetails));
    }

    public string LastUsed => Profile.LastUsedAt.HasValue
        ? FreshnessFormatter.FormatTimeAgo(Profile.LastUsedAt.Value, english)
        : (english ? "Never" : "Никогда");

    public string FormattedSessionInfo
    {
        get
        {
            var lu = LastUsed;
            var src = SessionSource;
            if (string.IsNullOrWhiteSpace(src) || src is "Codex" or "Claude" or "Antigravity")
                return english ? $"Last used: {lu}" : $"Исп.: {lu}";
            return english ? $"Last used: {lu}  ·  {src}" : $"Исп.: {lu}  ·  {src}";
        }
    }

    public string Initials => string.Concat(Profile.DisplayName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(x => char.ToUpperInvariant(x[0])));
    public string AvatarPath => Profile.GetAvatarPath();
    public bool HasAvatar => !string.IsNullOrWhiteSpace(AvatarPath) && File.Exists(AvatarPath);
    public AccountStatus EffectiveStatus => AccountStatusMapper.ResolveQuotaStatus(Profile, usage);
    public AccountStatusPresentation StatusPresentation => AccountStatusMapper.GetPresentation(EffectiveStatus, IsCurrentlyUsed, Profile.IsPaused);
    public string StatusText => Profile.IsVisibleInTrayAndTelegram()
        ? StatusPresentation.GetText(english)
        : T("Отключён", "Disabled");
    public string StatusTooltip => Profile.IsVisibleInTrayAndTelegram()
        ? StatusPresentation.GetAccessibleDescription(english)
        : TogglePauseTooltip;
    public string StatusIcon => StatusPresentation.Glyph;
    public string StatusColor => StatusPresentation.ColorHex;
    public bool HasNoQuotas => Quotas.Count == 0;
    public bool RequiresLogin => Profile.Status is AccountStatus.ReauthRequired or AccountStatus.MissingCredentials;
    public bool ShowQuotas => !RequiresLogin && Quotas.Count > 0;
    public bool ShowNoQuotas => !RequiresLogin && Quotas.Count == 0 && !ShowAntigravityOpenIde;

    public bool IsRecommended { get; } = isRecommended && !profile.IsActive;
    public string RecommendedBadgeText => english ? "Rec." : "Рек.";
    public string RecommendationExplanation => CandidateInfo?.FormatExplanation(english) ?? (IsRecommended ? (english ? "Recommended fallback account" : "Рекомендуемый резервный аккаунт") : "");
    public string ActiveWorkRemainingText { get; } = activeWorkRemainingText;
    public string ActiveWorkRemainingTooltip { get; } = activeWorkRemainingTooltip;
    public bool HasActiveWorkRemaining => !string.IsNullOrWhiteSpace(ActiveWorkRemainingText);
    public IReadOnlyList<AccountForecastViewModel> Forecasts { get; } = forecasts ?? [];
    public bool HasForecasts => Forecasts.Count > 0;

    public bool AntigravityNeedsIde => IsAntigravity && (usage is null || !usage.Success);
    public bool ShowAntigravityOpenIde => !RequiresLogin && AntigravityNeedsIde && (IsCurrentlyUsed || Quotas.Count == 0);
    public bool AntigravityLiveElsewhere =>
        usage?.Message?.Contains("другой аккаунт", StringComparison.OrdinalIgnoreCase) == true;
    public bool ShowAntigravityOpenIdeButton => IsCurrentlyUsed && ShowAntigravityOpenIde;
    public string AntigravityOpenIdeTitle => AntigravityLiveElsewhere && !IsCurrentlyUsed
        ? T("В IDE открыт другой аккаунт", "Another account is open in the IDE")
        : T("Antigravity IDE закрыта", "Antigravity IDE is closed");
    private string CachedAsOfSuffix => usage is not null && usage.FetchedAt > DateTimeOffset.UnixEpoch
        ? (english ? $" (as of {usage.FetchedAt.ToLocalTime():HH:mm})" : $" (на {usage.FetchedAt.ToLocalTime():HH:mm})")
        : "";
    public string AntigravityOpenIdeMessage => Quotas.Count > 0
        ? AntigravityLiveElsewhere
            ? (english
                ? $"Showing saved data{CachedAsOfSuffix}. Switch to this account in Antigravity IDE to refresh its limits."
                : $"Показаны сохранённые данные{CachedAsOfSuffix}. Переключитесь на этот аккаунт в Antigravity IDE, чтобы обновить его лимиты.")
            : (english
                ? $"Showing saved data{CachedAsOfSuffix}. Open Antigravity IDE to refresh the limits."
                : $"Показаны сохранённые данные{CachedAsOfSuffix}. Откройте Antigravity IDE, чтобы обновить лимиты.")
        : T("Откройте Antigravity IDE, чтобы увидеть актуальные лимиты.",
            "Open Antigravity IDE to see current limits.");
    public string AntigravityOpenIdeButton => T("Открыть IDE", "Open IDE");
    public string RequiresLoginTitle => T("Требуется вход", "Sign-in required");
    public string RequiresLoginMessage => Profile.Status == AccountStatus.MissingCredentials
        ? T("Войдите в этот аккаунт на данном ПК, затем обновите лимиты.", "Sign in to this account on this PC, then refresh usage.")
        : T("Войдите в аккаунт для получения актуальных лимитов.", "Sign in to retrieve current limits.");
    public int ResetCredits => int.TryParse(Metadata(Profile.Note, "reset_credits"), out var credits) ? credits : 0;
    public bool HasResetCredits => IsCodex && ResetCredits > 0;
    public string ResetCreditsText => T($"↻ Сбросы {ResetCredits}", $"↻ Resets {ResetCredits}");
    public string RedeemResetText => T("Использовать ресет", "Redeem reset");
    public string RedeemResetTooltip => T(
        "Сохранённый ресет сразу обнуляет счётчики 5ч и недельного лимита этого аккаунта (как /usage в Codex). Если лимиты и так полные, ресет не тратится.",
        "A saved reset clears this account's 5h and weekly counters right away (same as /usage in Codex). If the limits are already full, the reset is not spent.");
    public bool IsAntigravity => Profile.Provider == AccountProvider.Antigravity;
    public bool IsClaude => Profile.Provider == AccountProvider.Claude;
    public bool IsCodex => Profile.Provider == AccountProvider.Codex;
    public string OpenSeparateText => T("Открыть Codex отдельно", "Open Codex separately");
    public bool CanRepair => !apiActive && RequiresLogin;
    public string RepairButtonText => Profile.Status == AccountStatus.MissingCredentials
        ? T("Войти", "Sign in")
        : IsCurrentlyUsed
        ? T("Войти заново", "Sign in again")
        : T("Исправить", "Fix");
    public bool HasEmail => !string.IsNullOrWhiteSpace(Profile.Email) && !Profile.Email.Equals("antigravity.user@google.com", StringComparison.OrdinalIgnoreCase);
    public string EmailText => HasEmail ? (ShowFullEmail ? Profile.Email : IdentityMasker.MaskEmail(Profile.Email)) : "";
    public string SessionComponents => Profile.Provider switch
    {
        AccountProvider.Antigravity => $"{(Metadata(Profile.Note, "ide") == "True" ? "Antigravity IDE" : "")}{(Metadata(Profile.Note, "ide") == "True" && Metadata(Profile.Note, "desktop") == "True" ? "  ·  " : "")}{(Metadata(Profile.Note, "desktop") == "True" ? "Antigravity Desktop" : "")}",
        AccountProvider.Claude => $"{(Metadata(Profile.Note, "desktop") == "True" ? "Claude Desktop" : "")}{(Metadata(Profile.Note, "desktop") == "True" && Metadata(Profile.Note, "code") == "True" ? "  ·  " : "")}{(Metadata(Profile.Note, "code") == "True" ? "Claude Code" : "")}",
        _ => "Codex"
    };
    public string SessionSource => Profile.Provider switch
    {
        AccountProvider.Antigravity => (Metadata(Profile.Note, "ide"), Metadata(Profile.Note, "desktop")) switch
        {
            ("True", "True") => "IDE + Desktop",
            ("True", _) => "IDE",
            (_, "True") => "Desktop",
            _ => "Antigravity"
        },
        AccountProvider.Claude => (Metadata(Profile.Note, "desktop"), Metadata(Profile.Note, "code")) switch
        {
            ("True", "True") => "Desktop + Code",
            ("True", _) => "Desktop",
            (_, "True") => "Code",
            _ => "Claude"
        },
        _ => "Codex"
    };
    public string UserNote => Metadata(Profile.Note, "note");
    public bool IsPaused => Profile.IsPaused;
    public string TogglePauseText => Profile.IsVisibleInTrayAndTelegram()
        ? T("Отключить аккаунт", "Disable account")
        : T("Включить аккаунт", "Enable account");
    public string TogglePauseTooltip => english
        ? "Controls visibility in the tray and Telegram. Usage continues to update."
        : "Управляет видимостью в трее и Telegram. Лимиты продолжают обновляться.";
    public bool IsExcludedFromAutoFailover => Profile.IsExcludedFromAutoFailover();
    public string AutoFailoverExclusionText => IsExcludedFromAutoFailover
        ? T("Включить в авто-переключение", "Include in Auto-Failover")
        : T("Исключить из авто-переключения", "Exclude from Auto-Failover");
    public string AutoFailoverExclusionTooltip => english
        ? "Keep this account active normally, but never choose it automatically for Auto-Failover."
        : "Использовать вручную в обычном режиме, но никогда не выбирать автоматически при сбое.";
    public string TrayQuotaVisibilityText => T("Лимиты в трее и Telegram", "Usage shown in tray and Telegram");
    public IReadOnlyList<TrayQuotaVisibilityOptionViewModel> TrayQuotaVisibilityOptions => AllQuotas
        .GroupBy(x => Profile.GetTrayQuotaGroup(x.Kind), StringComparer.OrdinalIgnoreCase)
        .Select(group => new TrayQuotaVisibilityOptionViewModel(
            Profile,
            group.Key,
            Profile.Provider == AccountProvider.Antigravity && group.Key == "gemini"
                ? "Gemini"
                : Profile.Provider == AccountProvider.Antigravity && group.Key == "claude"
                    ? "Claude"
                    : group.First().Label,
            !Profile.IsTrayQuotaGroupHidden(group.Key, antigravityShowGemini, antigravityShowClaude)))
        .ToArray();
    public bool HasTrayQuotaVisibilityOptions => TrayQuotaVisibilityOptions.Count > 0;
    public string AppQuotaVisibilityText => T("Лимиты в приложении", "Usage shown in app");
    public string DeleteCompletelyText => T("Удалить аккаунт полностью…", "Delete account completely…");
    public IReadOnlyList<AppQuotaVisibilityOptionViewModel> AppQuotaVisibilityOptions => AllQuotas
        .GroupBy(x => Profile.GetTrayQuotaGroup(x.Kind), StringComparer.OrdinalIgnoreCase)
        .Select(group => new AppQuotaVisibilityOptionViewModel(
            Profile,
            group.Key,
            Profile.Provider == AccountProvider.Antigravity && group.Key == "gemini"
                ? "Gemini"
                : Profile.Provider == AccountProvider.Antigravity && group.Key == "claude"
                    ? "Claude"
                    : group.First().Label,
            !Profile.IsAppQuotaGroupHidden(group.Key)))
        .ToArray();
    public bool HasAppQuotaVisibilityOptions => AppQuotaVisibilityOptions.Count > 0;
    public string UsageState => usage is null ? T("Лимиты ещё не загружены", "Usage has not been loaded yet") : usage.Windows.Count == 0 ? L10n.UsageMessage(usage.Message) : "";
    public string TrayUsageText => RequiresLogin
        ? T("требуется вход", "sign-in required")
        : Quotas.Count == 0
            ? T("лимиты недоступны", "usage unavailable")
            : string.Join("  |  ", Quotas.Select(x => x.TrayText));
    public double RecommendationScore => CandidateInfo?.ExpiringQuotaOpportunity ?? (usage?.Windows.FirstOrDefault()?.PercentLeft ?? -1);

    private static string Metadata(string note, string key) => note.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split('=', 2)).FirstOrDefault(x => x.Length == 2 && x[0].Equals(key, StringComparison.OrdinalIgnoreCase))?.ElementAtOrDefault(1) ?? "";
    private static IReadOnlyList<QuotaRowViewModel> OrderQuotas(
        AccountProfile profile,
        IReadOnlyList<QuotaWindow>? windows,
        bool english,
        DateTimeOffset? fetchedAt = null,
        IReadOnlyList<AccountForecastViewModel>? forecasts = null)
    {
        if (windows is null || windows.Count == 0) return [];
        var visibleCount = windows.Count(x =>
            !profile.IsAppQuotaGroupHidden(profile.GetTrayQuotaGroup(x.Kind)));
        return windows
            .OrderBy(GetFamilyOrder)
            .ThenBy(x => x.WindowSeconds ?? double.MaxValue)
            .Select(x => new QuotaRowViewModel(
                x,
                english,
                fetchedAt,
                forecasts?.FirstOrDefault(f => string.Equals(f.Kind, x.Kind, StringComparison.OrdinalIgnoreCase)),
                compactRemainingText: visibleCount > 3))
            .ToArray();
    }

    private static int GetFamilyOrder(QuotaWindow window)
    {
        var kind = window.Kind.ToLowerInvariant();
        if (kind.StartsWith("gemini")) return 0;
        if (kind.StartsWith("claude")) return 1;
        if (kind.StartsWith("gpt") || kind.StartsWith("openai")) return 2;
        return 3;
    }

    private string T(string ru, string en) => english ? en : ru;
}

public sealed class SkydiveViewModel(SkydiveTrial trial, bool english) : ObservableObject
{
    public static SkydiveViewModel? Create(AccountProvider provider, UsageSnapshot? usage, bool english) =>
        provider == AccountProvider.Codex && usage is { Success: true, Skydive: { } trial }
            ? new(trial, english) : null;

    public bool IsCurrent { get; private set; } = trial.IsCurrent(DateTimeOffset.UtcNow);
    public double Progress => trial.PercentLeft;
    public string Text
    {
        get
        {
            var minutes = trial.MinutesLeft == 0 && Progress > 0 ? "<1" :
                (Progress is 0 or 100 ? "" : "≈") + trial.MinutesLeft;
            return english ? $"Skydive  ·  {minutes} of 60 min left" : $"Skydive  ·  осталось {minutes} из 60 мин";
        }
    }
    public string Detail => trial.ResetAt is { } reset
        ? (english ? "Resets " : "Сброс ") + reset.ToLocalTime().ToString("g")
        : (english ? "Trial ends " : "Акция до ") + SkydiveTrial.EndsAt.ToLocalTime().ToString("g");

    internal void Tick(DateTimeOffset now)
    {
        if (!IsCurrent || trial.IsCurrent(now)) return;
        IsCurrent = false;
        OnPropertyChanged(nameof(IsCurrent));
    }
}

public sealed class QuotaRowViewModel : ObservableObject
{
    private readonly bool _english;
    private readonly AccountForecastViewModel? _forecast;
    private readonly bool _compactRemainingText;
    public QuotaRowViewModel(
        QuotaWindow window,
        bool english = false,
        DateTimeOffset? fetchedAt = null,
        AccountForecastViewModel? forecast = null,
        bool compactRemainingText = false)
    {
        Window = window;
        _english = english;
        FetchedAt = fetchedAt;
        _forecast = forecast;
        _compactRemainingText = compactRemainingText;
    }
    public QuotaWindow Window { get; }
    public DateTimeOffset? FetchedAt { get; }

    public bool IsCached => Window.Source == QuotaSource.Cached;
    public bool IsManual => Window.Source == QuotaSource.Manual;
    public bool IsAutomatic => Window.Source == QuotaSource.Automatic;

    public string FreshnessBadge => FreshnessFormatter.FormatFreshnessBadge(Window.Source, FetchedAt, _english);
    public string FreshnessTooltip => FreshnessFormatter.FormatFreshnessTooltip(Window.Source, FetchedAt, _english);

    public bool HasFreshnessBadge => IsCached || IsManual;
    public bool HasReset => Window.ResetAt is { } r && r.RoundToNearestMinute() <= DateTimeOffset.UtcNow;
    public bool IsAssumedReset => Window.Source == QuotaSource.Cached && Window.ResetAt is { } reset &&
        reset.RoundToNearestMinute() <= DateTimeOffset.UtcNow &&
        (!FetchedAt.HasValue || FetchedAt.Value < reset.RoundToNearestMinute());

    public void NotifyTick()
    {
        OnPropertyChanged(nameof(ResetText));
        OnPropertyChanged(nameof(TooltipText));
        OnPropertyChanged(nameof(TrayText));
        OnPropertyChanged(nameof(AccessibleText));
        OnPropertyChanged(nameof(HasReset));
        OnPropertyChanged(nameof(IsAssumedReset));
        OnPropertyChanged(nameof(PercentLeft));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(IsCritical));
        OnPropertyChanged(nameof(IsWarning));
        OnPropertyChanged(nameof(QuotaTextColor));
        OnPropertyChanged(nameof(QuotaTextWeight));
        OnPropertyChanged(nameof(ProgressColor));
        OnPropertyChanged(nameof(RemainingText));
        OnPropertyChanged(nameof(HasForecast));
        OnPropertyChanged(nameof(ForecastText));
        OnPropertyChanged(nameof(ForecastForeground));
        OnPropertyChanged(nameof(TrayPercentText));
        OnPropertyChanged(nameof(TrayForecastText));
        OnPropertyChanged(nameof(FreshnessBadge));
        OnPropertyChanged(nameof(FreshnessTooltip));
        OnPropertyChanged(nameof(HasFreshnessBadge));
    }
    public double? PercentLeft => IsAssumedReset ? 100.0 : Window.PercentLeft;
    public double Progress => PercentLeft ?? 0;
    public bool IsCritical => PercentLeft is <= 10;
    public bool IsWarning => PercentLeft is > 10 and <= 25;
    public string QuotaTextColor => IsAssumedReset ? "#C7A7FF" : IsCritical ? "#FF8A8A" : IsWarning ? "#F7C95C" : "#F2F4F5";
    public string QuotaTextWeight => IsAssumedReset || IsCritical ? "SemiBold" : IsWarning ? "Medium" : "Normal";
    public string ProgressColor => IsAssumedReset ? "#A855F7" : "#2F80ED";
    public string Label => Window.Kind.ToLowerInvariant() switch
    {
        "gemini_5h" or "gemini_5_hour" or "gemini (5 ч)" or "gemini (5h)" or "gemini 5h" or "gemini: 5h" => T("Gemini (5ч)", "Gemini (5h)"),
        "gemini_weekly" or "gemini_7d" or "gemini (неделя)" or "gemini (weekly)" or "gemini 7d" or "gemini week" or "gemini: weekly" => T("Gemini (7д)", "Gemini (7d)"),
        "claude_gpt_5h" or "claude_5h" or "claude/gpt (5 ч)" or "claude/gpt (5h)" or "claude 5h" or "claude/gpt 5h" or "claude/gpt: 5h" => T("Claude (5ч)", "Claude (5h)"),
        "claude_gpt_weekly" or "claude_weekly" or "claude/gpt (неделя)" or "claude/gpt (weekly)" or "claude 7d" or "claude/gpt 7d" or "claude/gpt week" or "claude/gpt: weekly" => T("Claude (7д)", "Claude (7d)"),
        _ when Window.Kind.StartsWith("gemini", StringComparison.OrdinalIgnoreCase) =>
            Window.WindowSeconds is <= 86400 and > 0 || Window.Kind.Contains("5h", StringComparison.OrdinalIgnoreCase) ? T("Gemini (5ч)", "Gemini (5h)") : T("Gemini (7д)", "Gemini (7d)"),
        _ when Window.Kind.StartsWith("claude", StringComparison.OrdinalIgnoreCase) =>
            Window.WindowSeconds is <= 86400 and > 0 || Window.Kind.Contains("5h", StringComparison.OrdinalIgnoreCase) ? T("Claude (5ч)", "Claude (5h)") : T("Claude (7д)", "Claude (7d)"),
        _ => Window.WindowSeconds switch
        {
            >= 576000 and <= 691200 => T("7д", "7d"),
            >= 2160000 and <= 2851200 => T("30д", "30d"),
            > 0 and <= 86400 => _english ? $"{Math.Max(1, Math.Round(Window.WindowSeconds.Value / 3600)):0}h" : $"{Math.Max(1, Math.Round(Window.WindowSeconds.Value / 3600)):0}ч",
            _ => Window.Kind.ToLowerInvariant() switch
            {
                "weekly" or "seven_day" or "7d" => T("7д", "7d"),
                "monthly" or "30d" => T("30д", "30d"),
                "five_hour" or "5h" => T("5ч", "5h"),
                _ when !string.IsNullOrWhiteSpace(Window.Kind) && Window.Kind != "limit" => Window.Kind,
                _ => T("Лимит", "Limit")
            }
        }
    };
    public string Kind => Window.Kind;
    public string RemainingText => PercentLeft is null
        ? T("остаток неизвестен", "remaining unknown")
        : _compactRemainingText
            ? FormatPercent(PercentLeft.Value)
            : T($"осталось {FormatPercent(PercentLeft.Value)}", $"{FormatPercent(PercentLeft.Value)} remaining");
    public bool HasForecast => _forecast is not null &&
        _forecast.Source != ForecastSource.None &&
        (IsAssumedReset ? !string.IsNullOrWhiteSpace(_forecast.FullQuotaValue) : _forecast.HasRemainingEstimate);
    private string ForecastValue => IsAssumedReset ? _forecast?.FullQuotaValue ?? "" : _forecast?.Value ?? "";
    public string ForecastText => HasForecast ? $"· {ForecastValue}" : "";
    public string ForecastTooltip => HasForecast ? _forecast!.Tooltip : "";
    public string ForecastForeground => HasForecast ? _forecast!.Foreground : "#9AA4AA";
    public string ResetText => HasReset
        ? T("лимит обновлён", "limit reset")
        : (_english ? "reset " : "сброс ") + FormatTrayReset(Window.ResetAt);
    public string SourceText => Window.Source switch
    {
        QuotaSource.Cached => FetchedAt > DateTimeOffset.UnixEpoch
            ? (_english ? $"cached data ({FetchedAt.Value.ToLocalTime():HH:mm})" : $"сохранённые данные ({FetchedAt.Value.ToLocalTime():HH:mm})")
            : (_english ? "cached data" : "сохранённые данные"),
        QuotaSource.Manual => _english ? "entered manually" : "введено вручную",
        _ => ""
    };
    public string TooltipText => $"{Label}: {RemainingText} · {ResetText} ({FormatAbsoluteReset(Window.ResetAt)}){(HasFreshnessBadge ? $" · {SourceText}" : "")}";
    public string AccessibleText
    {
        get
        {
            var remaining = PercentLeft is null
                ? (_english ? "remaining unknown" : "остаток неизвестен")
                : PercentLeft is > 0 and < 1
                    ? (_english ? "less than 1 percent remaining" : "осталось менее 1 процента")
                    : (_english ? $"{PercentLeft:0} percent remaining" : $"осталось {PercentLeft:0} процентов");

            var resetDesc = HasReset
                ? (_english ? "limit reset" : "лимит обновлён")
                : (_english ? $"resets in {FormatTrayReset(Window.ResetAt)}" : $"сброс через {FormatTrayReset(Window.ResetAt)}");

            var sourceDesc = Window.Source == QuotaSource.Cached && FetchedAt > DateTimeOffset.UnixEpoch
                ? (_english ? $", cached at {FetchedAt.Value.ToLocalTime():HH:mm}" : $", кэш от {FetchedAt.Value.ToLocalTime():HH:mm}")
                : "";

            var forecastDesc = HasForecast
                ? (_english
                    ? $", estimated active work remaining {ForecastValue}"
                    : $", примерное оставшееся активное время {ForecastValue}")
                : "";

            return _english
                ? $"{Label} quota, {remaining}{forecastDesc}, {resetDesc}{sourceDesc}."
                : $"Квота {Label}, {remaining}{forecastDesc}, {resetDesc}{sourceDesc}.";
        }
    }
    public string TrayText
    {
        get
        {
            return $"{TrayPercentText} — {TrayDetailText}";
        }
    }
    public string TrayPercentText => PercentLeft is null ? "—" : FormatPercent(PercentLeft.Value);
    public string TrayForecastText => HasForecast ? ForecastValue : "";
    public string TrayDetailText
    {
        get
        {
            var reset = FormatTrayReset(Window.ResetAt);
            var cachedSuffix = Window.Source == QuotaSource.Cached
                ? (_english ? " · cached" : " · кэш")
                : (Window.Source == QuotaSource.Manual
                    ? (_english ? " · manual" : " · вручную")
                    : "");

            return _english
                ? $"{TrayLabel} · reset {reset}{cachedSuffix}"
                : $"{TrayLabel} · сброс {reset}{cachedSuffix}";
        }
    }
    private string TrayLabel => Window.Kind.ToLowerInvariant() switch
    {
        "gemini_5h" or "gemini_5_hour" or "gemini (5 ч)" or "gemini (5h)" or "gemini 5h" or "gemini: 5h" => _english ? "Gemini 5h" : "Gemini 5ч",
        "gemini_weekly" or "gemini_7d" or "gemini (неделя)" or "gemini (weekly)" or "gemini 7d" or "gemini week" or "gemini: weekly" => _english ? "Gemini 7d" : "Gemini 7д",
        "claude_gpt_5h" or "claude_5h" or "claude/gpt (5 ч)" or "claude/gpt (5h)" or "claude 5h" or "claude/gpt 5h" or "claude/gpt: 5h" => _english ? "Claude 5h" : "Claude 5ч",
        "claude_gpt_weekly" or "claude_weekly" or "claude/gpt (неделя)" or "claude/gpt (weekly)" or "claude 7d" or "claude/gpt 7d" or "claude/gpt week" or "claude/gpt: weekly" => _english ? "Claude 7d" : "Claude 7д",
        _ when Window.Kind.StartsWith("gemini", StringComparison.OrdinalIgnoreCase) =>
            Window.WindowSeconds is <= 86400 and > 0 ? (_english ? "Gemini 5h" : "Gemini 5ч") : (_english ? "Gemini 7d" : "Gemini 7д"),
        _ when Window.Kind.StartsWith("claude", StringComparison.OrdinalIgnoreCase) =>
            Window.WindowSeconds is <= 86400 and > 0 ? (_english ? "Claude 5h" : "Claude 5ч") : (_english ? "Claude 7d" : "Claude 7д"),
        _ when Window.WindowSeconds is > 0 => Window.WindowSeconds.Value <= 86400
            ? (_english ? $"{Math.Max(1, Math.Round(Window.WindowSeconds.Value / 3600)):0}h" : $"{Math.Max(1, Math.Round(Window.WindowSeconds.Value / 3600)):0}ч")
            : (_english ? $"{Math.Max(1, Math.Round(Window.WindowSeconds.Value / 86400)):0}d" : $"{Math.Max(1, Math.Round(Window.WindowSeconds.Value / 86400)):0}д"),
        _ => Label
    };

    private string FormatAbsoluteReset(DateTimeOffset? reset)
    {
        if (reset is null) return "—";
        var local = reset.Value.ToLocalTime().RoundToNearestMinute();
        return _english
            ? local.ToString("dd MMM, HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("dd MMM, HH:mm", new CultureInfo("ru-RU"));
    }
    private string FormatTrayReset(DateTimeOffset? reset)
    {
        if (reset is null) return "—";
        var normalized = reset.Value.RoundToNearestMinute();
        var remaining = normalized - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return T("сейчас", "now");
        if (remaining.TotalDays >= 1)
            return _english
                ? $"{(int)remaining.TotalDays}d {remaining.Hours}h"
                : $"{(int)remaining.TotalDays}д {remaining.Hours}ч";
        if (remaining.TotalHours >= 1)
            return _english
                ? $"{(int)remaining.TotalHours}h {remaining.Minutes}m"
                : $"{(int)remaining.TotalHours}ч {remaining.Minutes}м";
        return _english ? $"{Math.Max(1, remaining.Minutes)}m" : $"{Math.Max(1, remaining.Minutes)}м";
    }
    private string T(string ru, string en) => _english ? en : ru;
    private static string FormatPercent(double value) => value is > 0 and < 1 ? "<1%" : $"{value:0}%";
}

public sealed partial class DetectedLiveSessionViewModel(DetectedLiveSession session, bool english = false, bool showFullEmail = false, bool tracking = false) : ObservableObject
{
    public DetectedLiveSession Session { get; } = session;
    [ObservableProperty] private bool showFullEmail = showFullEmail;
    partial void OnShowFullEmailChanged(bool value)
    {
        OnPropertyChanged(nameof(Email));
        OnPropertyChanged(nameof(MismatchDescription));
    }

    public bool Tracking { get; } = tracking;
    public DateTimeOffset RefreshAfter { get; init; }
    public bool HasMismatch => Session.IsMismatch || Tracking;
    public string Email => HasEmail ? (ShowFullEmail ? Session.Email : IdentityMasker.MaskEmail(Session.Email)) : "";
    public bool HasEmail => !string.IsNullOrWhiteSpace(Session.Email);
    public string DisplayName => Session.DisplayName;
    public string PlanType => Session.PlanType;
    public AccountPlanPresentation PlanPresentation => AccountPlanMapper.GetPresentation(PlanType, Provider);
    public string PlanDisplayName => PlanPresentation.GetDisplayName(english);
    public string PlanBadgeText => PlanPresentation.BadgeText;
    public string PlanColor => PlanPresentation.BadgeColorHex;
    public string PlanBgColor => PlanPresentation.BadgeBgHex;
    public string PlanBorderColor => PlanPresentation.BadgeBorderHex;
    public bool HasPlan => !string.IsNullOrWhiteSpace(PlanType);
    public AccountProvider Provider => Session.Provider;
    public string ProviderName => ProviderDisplay.Name(Session.Provider);
    public IReadOnlyList<QuotaRowViewModel> Quotas { get; } = OrderQuotas(session.Usage?.Windows, english, session.Usage?.FetchedAt);
    public SkydiveViewModel? Skydive { get; } = SkydiveViewModel.Create(session.Provider, session.Usage, english);
    public bool HasQuotas => Quotas.Count > 0;
    public string MismatchTitle => Tracking ? L10n.T("Сейчас на ПК", "Signed in on this PC") : L10n.Get("LiveMismatchTitle");
    public string MismatchDescription => Tracking
        ? L10n.T("Аккаунт отслеживается. Сохраните его, чтобы переключаться на него позже.",
            "Tracking this account. Save it to switch back to it later.")
        : string.IsNullOrWhiteSpace(Session.Email)
        ? L10n.Get("LiveMismatchHelp")
        : (L10n.IsEnglish
            ? $"Agent Switcher has another active profile, but {Provider} is logged into {Email} on this PC."
            : $"В Agent Switcher выбран другой профиль, но в {Provider} авторизован «{Email}».");

    public string ImportButtonText => Tracking ? L10n.T("Сохранить аккаунт", "Save account") : L10n.Get("ImportLiveSession");
    public string DismissButtonText => L10n.Get("Dismiss");

    private static IReadOnlyList<QuotaRowViewModel> OrderQuotas(IReadOnlyList<QuotaWindow>? windows, bool english, DateTimeOffset? fetchedAt = null)
    {
        if (windows is null || windows.Count == 0) return [];
        return windows
            .OrderBy(GetFamilyOrder)
            .ThenBy(x => x.WindowSeconds ?? double.MaxValue)
            .Select(w => new QuotaRowViewModel(
                w,
                english,
                fetchedAt,
                compactRemainingText: windows.Count > 3))
            .ToArray();
    }

    private static int GetFamilyOrder(QuotaWindow window)
    {
        var kind = window.Kind.ToLowerInvariant();
        if (kind.StartsWith("gemini")) return 0;
        if (kind.StartsWith("claude")) return 1;
        if (kind.StartsWith("gpt") || kind.StartsWith("openai")) return 2;
        return 3;
    }
}
