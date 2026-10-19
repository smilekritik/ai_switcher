using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using AgentSwitcher.Core;

namespace AgentSwitcher.App;

public sealed class ProviderUsageSummaryViewModel(ProviderUsageSummary summary)
{
    public AccountProvider Provider => summary.Provider;
    public string ProviderName => summary.ProviderName;
    public string FormattedActiveWorkTime => summary.FormattedActiveWorkTime;
    public double SharePercentage => summary.SharePercentage;
    public string SharePercentageText => $"{summary.SharePercentage:0.#}%";
    public int AccountsUsedCount => summary.AccountsUsedCount;

    public Brush ProviderBrush
    {
        get
        {
            try
            {
                var hex = string.IsNullOrWhiteSpace(summary.ProviderColorHex) ? "#10A37F" : summary.ProviderColorHex;
                var b = (Brush)new BrushConverter().ConvertFromString(hex)!;
                if (!b.IsFrozen) b.Freeze();
                return b;
            }
            catch
            {
                return System.Windows.Media.Brushes.DodgerBlue;
            }
        }
    }
}

public sealed class AccountStatisticsRowViewModel(AccountStatisticsRow row)
{
    public Guid ProfileId => row.ProfileId;
    public string AccountName => row.AccountName;
    public AccountProvider Provider => row.Provider;
    public string FormattedActiveWorkTime => row.FormattedActiveWorkTime;
    public double SharePercentage => row.SharePercentage;
    public string SharePercentageText => $"{row.SharePercentage:0.#}%";
    public int SwitchCount => row.SwitchCount;
    public int AutoFailoverCount => row.AutoFailoverCount;
    public bool HasAutoFailovers => row.AutoFailoverCount > 0;
    public string QuotaConsumed5h => row.QuotaConsumed5h;
    public string QuotaConsumedFull => row.QuotaConsumedFull;
    public string EfficiencyText => row.EfficiencyText;
    public string FormattedLastUsed => row.FormattedLastUsed;

    public Brush ColorBrush
    {
        get
        {
            try
            {
                var hex = string.IsNullOrWhiteSpace(row.ProviderColorHex) ? "#10A37F" : row.ProviderColorHex;
                var b = (Brush)new BrushConverter().ConvertFromString(hex)!;
                if (!b.IsFrozen) b.Freeze();
                return b;
            }
            catch
            {
                return System.Windows.Media.Brushes.DodgerBlue;
            }
        }
    }
}

public sealed partial class StatisticsViewModel : ObservableObject
{
    private readonly IProfileRepository _repository;
    private readonly Func<bool> _isEnglish;
    private readonly Func<string, string, string> _t;

    // Filters
    [ObservableProperty] private string selectedRange = "7d";
    [ObservableProperty] private string selectedProvider = "all";

    // State & Status
    [ObservableProperty] private bool isLoading;
    [ObservableProperty] private bool hasData;
    [ObservableProperty] private string errorMessage = "";

    // Overall KPI Summary
    [ObservableProperty] private string totalActiveWorkTime = "—";
    [ObservableProperty] private int totalAccountsUsed;
    [ObservableProperty] private int totalManualSwitches;
    [ObservableProperty] private int totalAutoFailoverSwitches;
    [ObservableProperty] private string totalFullLimitConsumed = "—";
    [ObservableProperty] private string mostUsedAccount = "—";

    // Collections
    public ObservableCollection<ProviderUsageSummaryViewModel> ProviderSummaries { get; } = [];
    public ObservableCollection<AccountStatisticsRowViewModel> AccountRows { get; } = [];

    // Filter Helpers
    public bool IsRange24h => SelectedRange == "24h";
    public bool IsRange7d => SelectedRange == "7d";
    public bool IsRange30d => SelectedRange == "30d";
    public bool IsRangeAll => SelectedRange == "all";

    public bool IsProviderAll => SelectedProvider == "all";
    public bool IsProviderCodex => SelectedProvider == "Codex";
    public bool IsProviderClaude => SelectedProvider == "Claude";
    public bool IsProviderAntigravity => SelectedProvider == "Antigravity";

    // Localized Headers & Titles
    public string StatisticsTitle => _t("Статистика использования", "Account & usage statistics");
    public string StatisticsSubtitle => _t("Сводка активности, время работы, переключения и эффективность расхода квот", "Activity summary, active work time, switches, and quota efficiency");
    public string StatisticsText => _t("Статистика", "Statistics");
    public string RefreshText => _t("Обновить", "Refresh");

    public string Range24hText => _t("24 часа", "24 hours");
    public string Range7dText => _t("7 дней", "7 days");
    public string Range30dText => _t("30 дней", "30 days");
    public string RangeAllText => _t("Вся история", "All time");
    public string ProviderAllText => _t("Все", "All");
    public string FilterProviderText => _t("Провайдер:", "Provider:");

    // KPI Cards
    public string TotalActiveWorkText => _t("Активное время работы", "Total active work");
    public string ActiveWorkTooltip => _t("Оценивается по интервалам, где зафиксирован фактический расход квот.", "Estimated from intervals where quota consumption indicates active use.");
    public string AccountsUsedText => _t("Использовано аккаунтов", "Accounts used");
    public string ManualSwitchesText => _t("Ручные смены", "Manual switches");
    public string AutoFailoverSwitchesText => _t("Смены Auto-Failover", "Auto-Failover switches");
    public string FullLimitConsumedText => _t("Расход полного лимита", "Full limit consumed");
    public string MostUsedAccountText => _t("Наиболее используемый", "Most-used account");

    // Table Headers
    public string AccountHeader => _t("Аккаунт", "Account");
    public string ProviderHeader => _t("Провайдер", "Provider");
    public string ActiveWorkHeader => _t("Активная работа", "Active work");
    public string ShareHeader => _t("Доля", "Share");
    public string SwitchesHeader => _t("Смены", "Switches");
    public string Quota5hConsumedHeader => _t("Расход 5ч", "5h used");
    public string QuotaFullConsumedHeader => _t("Расход полного", "Full limit used");
    public string EfficiencyHeader => _t("Эффективность", "Efficiency");
    public string LastUsedHeader => _t("Последнее исп.", "Last used");

    // Empty state
    public string NoStatisticsTitle => _t("Статистика пока пуста", "No statistics available yet");
    public string NoStatisticsSubtitle => _t("Используйте аккаунты для накопления статистики активной работы и переключений.", "Use your accounts to accumulate active working time and switch statistics.");
    public string LoadingText => _t("Загрузка статистики…", "Loading statistics…");

    private CancellationTokenSource? _loadCts;
    private int _requestVersion;

    public StatisticsViewModel(
        IProfileRepository repository,
        Func<bool>? isEnglish = null,
        Func<string, string, string>? t = null)
    {
        _repository = repository;
        _isEnglish = isEnglish ?? (() => L10n.IsEnglish);
        _t = t ?? ((ru, en) => L10n.IsEnglish ? en : ru);
    }

    partial void OnSelectedRangeChanged(string value)
    {
        OnPropertyChanged(nameof(IsRange24h));
        OnPropertyChanged(nameof(IsRange7d));
        OnPropertyChanged(nameof(IsRange30d));
        OnPropertyChanged(nameof(IsRangeAll));
        _ = LoadAsync();
    }

    partial void OnSelectedProviderChanged(string value)
    {
        OnPropertyChanged(nameof(IsProviderAll));
        OnPropertyChanged(nameof(IsProviderCodex));
        OnPropertyChanged(nameof(IsProviderClaude));
        OnPropertyChanged(nameof(IsProviderAntigravity));
        _ = LoadAsync();
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(StatisticsTitle));
        OnPropertyChanged(nameof(StatisticsSubtitle));
        OnPropertyChanged(nameof(StatisticsText));
        OnPropertyChanged(nameof(RefreshText));
        OnPropertyChanged(nameof(Range24hText));
        OnPropertyChanged(nameof(Range7dText));
        OnPropertyChanged(nameof(Range30dText));
        OnPropertyChanged(nameof(RangeAllText));
        OnPropertyChanged(nameof(ProviderAllText));
        OnPropertyChanged(nameof(FilterProviderText));
        OnPropertyChanged(nameof(TotalActiveWorkText));
        OnPropertyChanged(nameof(ActiveWorkTooltip));
        OnPropertyChanged(nameof(AccountsUsedText));
        OnPropertyChanged(nameof(ManualSwitchesText));
        OnPropertyChanged(nameof(AutoFailoverSwitchesText));
        OnPropertyChanged(nameof(FullLimitConsumedText));
        OnPropertyChanged(nameof(MostUsedAccountText));
        OnPropertyChanged(nameof(AccountHeader));
        OnPropertyChanged(nameof(ProviderHeader));
        OnPropertyChanged(nameof(ActiveWorkHeader));
        OnPropertyChanged(nameof(ShareHeader));
        OnPropertyChanged(nameof(SwitchesHeader));
        OnPropertyChanged(nameof(Quota5hConsumedHeader));
        OnPropertyChanged(nameof(QuotaFullConsumedHeader));
        OnPropertyChanged(nameof(EfficiencyHeader));
        OnPropertyChanged(nameof(LastUsedHeader));
        OnPropertyChanged(nameof(NoStatisticsTitle));
        OnPropertyChanged(nameof(NoStatisticsSubtitle));
        OnPropertyChanged(nameof(LoadingText));

        _ = LoadAsync();
    }

    public async Task LoadAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var version = Interlocked.Increment(ref _requestVersion);

        IsLoading = true;
        ErrorMessage = "";

        var range = SelectedRange;
        var provider = SelectedProvider;
        var isEn = _isEnglish();

        try
        {
            var result = await Task.Run(async () =>
            {
                cts.Token.ThrowIfCancellationRequested();
                var now = DateTimeOffset.UtcNow;
                var from = range switch
                {
                    "24h" => now.AddHours(-24),
                    "30d" => now.AddDays(-30),
                    "all" => now.AddYears(-5),
                    _ => now.AddDays(-7)
                };

                AccountProvider? provFilter = provider switch
                {
                    "Codex" => AccountProvider.Codex,
                    "Claude" => AccountProvider.Claude,
                    "Antigravity" => AccountProvider.Antigravity,
                    _ => null
                };

                var profiles = await _repository.GetProfilesAsync(cts.Token);
                cts.Token.ThrowIfCancellationRequested();

                var forecastPoints = await _repository.GetUsageHistoryAsync(null, provFilter, null, now, cts.Token);
                var rawPoints = forecastPoints.Where(x => x.FetchedAt >= from).ToList();
                cts.Token.ThrowIfCancellationRequested();

                var historyEntries = await _repository.GetHistoryAsync(500, cts.Token);
                cts.Token.ThrowIfCancellationRequested();

                return StatisticsDataCalculator.Calculate(profiles, rawPoints, historyEntries, range, provFilter, from, now, isEn, forecastPoints);
            }, cts.Token);

            if (version != _requestVersion || cts.Token.IsCancellationRequested)
                return;

            ApplyResult(result);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (version == _requestVersion)
            {
                ErrorMessage = ex.Message;
            }
        }
        finally
        {
            if (version == _requestVersion)
            {
                IsLoading = false;
            }
        }
    }

    private void ApplyResult(StatisticsCalculationResult result)
    {
        HasData = result.HasData;

        TotalActiveWorkTime = result.Overall.TotalActiveWorkTime;
        TotalAccountsUsed = result.Overall.TotalAccountsUsed;
        TotalManualSwitches = result.Overall.TotalManualSwitches;
        TotalAutoFailoverSwitches = result.Overall.TotalAutoFailoverSwitches;
        TotalFullLimitConsumed = result.Overall.TotalFullLimitConsumed;
        MostUsedAccount = result.Overall.MostUsedAccountName != "—"
            ? $"{result.Overall.MostUsedAccountName} ({result.Overall.MostUsedAccountShare})"
            : "—";

        ProviderSummaries.Clear();
        foreach (var s in result.ProviderSummaries)
            ProviderSummaries.Add(new ProviderUsageSummaryViewModel(s));

        AccountRows.Clear();
        foreach (var r in result.AccountRows)
            AccountRows.Add(new AccountStatisticsRowViewModel(r));
    }
}
