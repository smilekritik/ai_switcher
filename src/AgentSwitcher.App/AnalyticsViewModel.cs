using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using AgentSwitcher.Core;
using Point = System.Windows.Point;

namespace AgentSwitcher.App;

public sealed partial class AnalyticsViewModel : ObservableObject
{
    private readonly IProfileRepository _repository;
    private readonly Func<bool> _isEnglish;
    private readonly Func<string, string, string> _t;

    // Filters
    [ObservableProperty] private string selectedRange = "24h";
    [ObservableProperty] private string selectedProvider = "all";
    [ObservableProperty] private string selectedAccount = "All";
    [ObservableProperty] private string selectedChartMode = "full"; // "full" (default), "5h", "all"

    public ObservableCollection<string> Accounts { get; } = [];
    public ObservableCollection<AnalyticsWindowFilterItemViewModel> WindowFilters { get; } = [];

    // State & Status
    [ObservableProperty] private bool isLoading;
    [ObservableProperty] private bool hasError;
    [ObservableProperty] private string errorMessage = "";
    [ObservableProperty] private bool hasChartData;
    [ObservableProperty] private bool isSingleAccountSelected;
    [ObservableProperty] private string selectedAccountExplanation = "";

    // Primary KPI Cards (Analytics v3)
    [ObservableProperty] private string kpiFullLimitUsage = "—";
    [ObservableProperty] private string kpiQuota5hUsage = "—";
    [ObservableProperty] private string kpiFullLimitActiveWorkRemaining = "—";
    [ObservableProperty] private string kpiQuota5hActiveWorkRemaining = "—";
    [ObservableProperty] private string kpiFullLimitUsedActiveWork = "—";
    [ObservableProperty] private string kpiQuota5hUsedActiveWork = "—";
    [ObservableProperty] private string kpiFullLimitFullQuotaWork = "—";
    [ObservableProperty] private string kpiQuota5hFullQuotaWork = "—";

    // Forecast & Additional Metrics
    [ObservableProperty] private string kpiLowestQuotaNow = "—";
    [ObservableProperty] private string kpiNextReset = "—";
    [ObservableProperty] private string kpiActiveBurnRate = "—";
    [ObservableProperty] private string kpiActiveWorkRemaining = "—";
    [ObservableProperty] private string kpiConsumptionInPeriod = "—";

    // Account Detailed Metrics
    [ObservableProperty] private string kpiTypicalBurnRate = "—";
    [ObservableProperty] private string kpiRecentBurnRate = "—";
    [ObservableProperty] private string kpiConfidenceText = "—";
    [ObservableProperty] private ForecastConfidence kpiConfidence = ForecastConfidence.None;

    // Backward-compatible properties
    [ObservableProperty] private string kpiAvgRemaining = "—";
    [ObservableProperty] private string kpiMinRemaining = "—";
    [ObservableProperty] private string kpiRatePerHour = "—";
    [ObservableProperty] private string kpiTotalSnapshots = "0";

    // Chart Series & Axes & Event Markers
    public ObservableCollection<ChartSeriesViewModel> ChartSeries { get; } = [];
    public ObservableCollection<ChartEventMarkerViewModel> EventMarkers { get; } = [];
    public ObservableCollection<ChartAxisLabelViewModel> ChartTimeLabels { get; } = [];
    public ObservableCollection<ChartHoverItemViewModel> HoverItems { get; } = [];

    // Hover State
    [ObservableProperty] private bool isHoverActive;
    [ObservableProperty] private double hoverCursorX;
    [ObservableProperty] private string hoverTimestamp = "";
    [ObservableProperty] private bool hasHoverEvent;
    [ObservableProperty] private string hoverEventTitle = "";
    [ObservableProperty] private string hoverEventDescription = "";
    [ObservableProperty] private string hoverEventGlyph = "";
    [ObservableProperty] private System.Windows.Media.Brush? hoverEventBrush;

    // Time Labels
    [ObservableProperty] private string timeLabel0 = "";
    [ObservableProperty] private string timeLabel1 = "";
    [ObservableProperty] private string timeLabel2 = "";
    [ObservableProperty] private string timeLabel3 = "";
    [ObservableProperty] private string timeLabel4 = "";

    // Radio Button State Helpers
    public bool IsRange24h => SelectedRange == "24h";
    public bool IsRange7d => SelectedRange == "7d";
    public bool IsRange30d => SelectedRange == "30d";
    public bool IsRangeAll => SelectedRange == "all";

    public bool IsProviderAll => SelectedProvider == "all";
    public bool IsProviderCodex => SelectedProvider == "Codex";
    public bool IsProviderClaude => SelectedProvider == "Claude";
    public bool IsProviderAntigravity => SelectedProvider == "Antigravity";

    public bool IsChartModeFull => SelectedChartMode == "full";
    public bool IsChartMode5h => SelectedChartMode == "5h";
    public bool IsChartModeAll => SelectedChartMode == "all";

    // Localized Text Bindings
    public string AnalyticsText => _t("Аналитика", "Analytics");
    public string RefreshText => _t("Обновить", "Refresh");
    public string AnalyticsTitle => _t("Аналитика использования лимитов", "Quota usage analytics");
    public string AnalyticsSubtitle => _t("Динамика изменения лимитов по времени на основе фонового мониторинга", "Time-series quota dynamics from background monitoring");
    public string Range24hText => _t("24 часа", "24 hours");
    public string Range7dText => _t("7 дней", "7 days");
    public string Range30dText => _t("30 дней", "30 days");
    public string RangeAllText => _t("Вся история", "All time");
    public string ProviderAllText => _t("Все", "All");
    public string FilterProviderText => _t("Провайдер:", "Provider:");
    public string FilterAccountText => _t("Аккаунт:", "Account:");
    public string FilterWindowText => _t("Окна квот:", "Quota windows:");
    public string ChartModeTitle => _t("Режим графика:", "Chart mode:");
    public string ChartModeFullText => _t("Полный лимит", "Full limit");
    public string ChartMode5hText => _t("5ч лимит", "5h limit");
    public string ChartModeAllText => _t("Все окна", "All windows");

    // KPI Card Headers (Analytics v3)
    public string KpiFullLimitUsageText => _t("Расход полного лимита", "Full limit used");
    public string KpiQuota5hUsageText => _t("Расход 5ч лимита", "5h used");
    public string KpiFullLimitActiveWorkText => _t("Осталось работы (полный)", "Full-limit active work");
    public string KpiQuota5hActiveWorkText => _t("Осталось работы (5ч)", "5h active work");
    public string UsedActiveWorkLabelText => _t("активной работы", "active work");
    public string FullQuotaForecastLabelText => _t("при полном лимите", "at full quota");

    // Additional & forecast headers
    public string KpiLowestQuotaNowText => _t("Мин. остаток сейчас", "Lowest quota now");
    public string KpiNextResetText => _t("След. сброс", "Next reset");
    public string KpiActiveBurnText => _t("Расход при работе", "Active burn rate");
    public string KpiActiveWorkRemainingText => _t("Осталось работы", "Active work remaining");

    // Detail breakdown labels
    public string RecentPaceText => _t("Текущий темп", "Recent pace");
    public string TypicalBurnText => _t("Типичный расход", "Typical burn");
    public string ConfidenceLabelText => _t("Достоверность", "Confidence");
    public string ResetCountdownText => _t("Сброс квоты", "Reset countdown");

    public string KpiAvgRemainingText => _t("Средний остаток", "Avg Remaining");
    public string KpiMinRemainingText => _t("Мин. остаток", "Min Remaining");
    public string KpiConsumptionText => _t("Расход за период", "Consumption in period");
    public string KpiConsumptionRateText => _t("Расход", "Consumption");
    public string KpiSnapshotsText => _t("Всего замеров", "Total Snapshots");
    public string NoChartDataText => _t("Нет данных за выбранный период", "No data for selected period");
    public string NoUsageHistoryTitle => _t("История использования пока пуста", "No usage history yet");
    public string NoUsageHistorySubtitle => _t("Обновите лимиты аккаунтов, чтобы начать сбор аналитики.", "Refresh account usage to start building history.");
    public string LoadingAnalyticsText => _t("Загрузка аналитики…", "Loading analytics…");

    // Aliases used by the XAML bindings
    public ObservableCollection<string> AnalyticsAccounts => Accounts;
    public ObservableCollection<AnalyticsWindowFilterItemViewModel> AnalyticsWindowFilters => WindowFilters;
    public string SelectedAnalyticsAccount { get => SelectedAccount; set => SelectedAccount = value; }
    public bool IsUpdatingDropdowns => _isUpdatingDropdowns;

    private CancellationTokenSource? _loadCts;
    private int _requestVersion;
    private readonly HashSet<string> _userUncheckedWindows = new(StringComparer.OrdinalIgnoreCase);
    private bool _isUpdatingDropdowns;

    public AnalyticsViewModel(
        IProfileRepository repository,
        Func<bool>? isEnglish = null,
        Func<string, string, string>? t = null)
    {
        _repository = repository;
        _isEnglish = isEnglish ?? (() => L10n.IsEnglish);
        _t = t ?? ((ru, en) => L10n.IsEnglish ? en : ru);
        selectedAccount = _t("Все", "All");
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(AnalyticsText));
        OnPropertyChanged(nameof(AnalyticsTitle));
        OnPropertyChanged(nameof(AnalyticsSubtitle));
        OnPropertyChanged(nameof(Range24hText));
        OnPropertyChanged(nameof(Range7dText));
        OnPropertyChanged(nameof(Range30dText));
        OnPropertyChanged(nameof(RangeAllText));
        OnPropertyChanged(nameof(ProviderAllText));
        OnPropertyChanged(nameof(FilterProviderText));
        OnPropertyChanged(nameof(FilterAccountText));
        OnPropertyChanged(nameof(FilterWindowText));
        OnPropertyChanged(nameof(ChartModeTitle));
        OnPropertyChanged(nameof(ChartModeFullText));
        OnPropertyChanged(nameof(ChartMode5hText));
        OnPropertyChanged(nameof(ChartModeAllText));
        OnPropertyChanged(nameof(KpiFullLimitUsageText));
        OnPropertyChanged(nameof(KpiQuota5hUsageText));
        OnPropertyChanged(nameof(KpiFullLimitActiveWorkText));
        OnPropertyChanged(nameof(KpiQuota5hActiveWorkText));
        OnPropertyChanged(nameof(UsedActiveWorkLabelText));
        OnPropertyChanged(nameof(FullQuotaForecastLabelText));
        OnPropertyChanged(nameof(KpiLowestQuotaNowText));
        OnPropertyChanged(nameof(KpiNextResetText));
        OnPropertyChanged(nameof(KpiActiveBurnText));
        OnPropertyChanged(nameof(KpiActiveWorkRemainingText));
        OnPropertyChanged(nameof(KpiConsumptionText));
        OnPropertyChanged(nameof(NoUsageHistoryTitle));
        OnPropertyChanged(nameof(NoUsageHistorySubtitle));
        OnPropertyChanged(nameof(LoadingAnalyticsText));
        OnPropertyChanged(nameof(RecentPaceText));
        OnPropertyChanged(nameof(TypicalBurnText));
        OnPropertyChanged(nameof(ConfidenceLabelText));
        OnPropertyChanged(nameof(ResetCountdownText));
        OnPropertyChanged(nameof(KpiAvgRemainingText));
        OnPropertyChanged(nameof(KpiMinRemainingText));
        OnPropertyChanged(nameof(KpiConsumptionRateText));
        OnPropertyChanged(nameof(KpiSnapshotsText));
        OnPropertyChanged(nameof(NoChartDataText));
    }

    public async Task InitializeFiltersAsync(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.AnalyticsRange))
            SelectedRange = settings.AnalyticsRange;
        if (!string.IsNullOrWhiteSpace(settings.AnalyticsProvider))
            SelectedProvider = settings.AnalyticsProvider;
        if (!string.IsNullOrWhiteSpace(settings.AnalyticsAccount))
            SelectedAccount = settings.AnalyticsAccount;

        if (!string.IsNullOrWhiteSpace(settings.AnalyticsWindows))
        {
            _userUncheckedWindows.Clear();
            foreach (var w in settings.AnalyticsWindows.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                _userUncheckedWindows.Add(w);
        }

        NotifyFilterSelectionChanged();
        await LoadAsync();
    }

    public async Task SetRangeAsync(string range)
    {
        SelectedRange = range;
        NotifyFilterSelectionChanged();
        await LoadAsync();
    }

    public async Task SetProviderAsync(string provider)
    {
        SelectedProvider = provider;
        NotifyFilterSelectionChanged();
        await LoadAsync();
    }

    public async Task SetAccountAsync(string account)
    {
        SelectedAccount = account;
        await LoadAsync();
    }

    public async Task SetChartModeAsync(string chartMode)
    {
        if (chartMode is not ("full" or "5h" or "all"))
            return;

        SelectedChartMode = chartMode;
        OnPropertyChanged(nameof(IsChartModeFull));
        OnPropertyChanged(nameof(IsChartMode5h));
        OnPropertyChanged(nameof(IsChartModeAll));
        await LoadAsync();
    }

    private void NotifyFilterSelectionChanged()
    {
        OnPropertyChanged(nameof(IsRange24h));
        OnPropertyChanged(nameof(IsRange7d));
        OnPropertyChanged(nameof(IsRange30d));
        OnPropertyChanged(nameof(IsRangeAll));

        OnPropertyChanged(nameof(IsProviderAll));
        OnPropertyChanged(nameof(IsProviderCodex));
        OnPropertyChanged(nameof(IsProviderClaude));
        OnPropertyChanged(nameof(IsProviderAntigravity));
    }

    public async Task LoadAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var version = Interlocked.Increment(ref _requestVersion);

        IsLoading = true;
        HasError = false;
        ErrorMessage = "";

        var range = SelectedRange;
        var provider = SelectedProvider;
        var account = SelectedAccount;
        var chartMode = SelectedChartMode;
        var uncheckedWindows = new HashSet<string>(_userUncheckedWindows, StringComparer.OrdinalIgnoreCase);
        var isEn = _isEnglish();

        try
        {
            var result = await Task.Run(async () =>
            {
                cts.Token.ThrowIfCancellationRequested();
                var now = DateTimeOffset.UtcNow;
                var from = range switch
                {
                    "7d" => now.AddDays(-7),
                    "30d" => now.AddDays(-30),
                    "all" => now.AddYears(-5),
                    _ => now.AddHours(-24)
                };

                AccountProvider? provFilter = provider switch
                {
                    "Codex" => AccountProvider.Codex,
                    "Claude" => AccountProvider.Claude,
                    "Antigravity" => AccountProvider.Antigravity,
                    _ => null
                };

                var forecastPoints = await _repository.GetUsageHistoryAsync(null, provFilter, null, now, cts.Token);
                var rawPoints = forecastPoints.Where(x => x.FetchedAt >= from).ToList();
                cts.Token.ThrowIfCancellationRequested();

                var historyEntries = await _repository.GetHistoryAsync(200, cts.Token);
                cts.Token.ThrowIfCancellationRequested();

                var calc = AnalyticsDataCalculator.Calculate(rawPoints, range, provFilter, account, uncheckedWindows, from, now, isEn, null, chartMode, forecastPoints);
                cts.Token.ThrowIfCancellationRequested();

                // Compute geometries in background and freeze them for thread-safe cross-thread UI consumption
                const double chartTop = 4;
                const double chartBottom = 181;
                var seriesVms = new List<ChartSeriesViewModel>();

                foreach (var s in calc.Series)
                {
                    var pts = s.Points.Select(p => new Point(p.X, p.Y)).ToList();
                    var (lineGeo, areaGeo) = SplineCalculator.BuildSplines(pts, chartBottom, chartTop);
                    lineGeo.Freeze();
                    areaGeo.Freeze();

                    var vmPoints = s.Points.Select(p =>
                        new ChartDataPointViewModel(p.X, p.Y, p.PercentLeft, p.Timestamp, p.FormattedTime, p.AccountName, p.Kind, p.ColorHex)
                    ).ToList();

                    var vm = new ChartSeriesViewModel(s.SeriesKey, s.Title, s.ColorHex, lineGeo, areaGeo, vmPoints);
                    seriesVms.Add(vm);
                }

                // Compute Event Markers
                var eventMarkerVms = new List<ChartEventMarkerViewModel>();
                if (calc.HasData)
                {
                    var minTime = rawPoints.Count > 0 ? rawPoints.Min(x => x.FetchedAt) : from;
                    var effectiveFrom = range == "all" ? minTime.AddMinutes(-10) : from;
                    var totalDuration = Math.Max(60, (now - effectiveFrom).TotalSeconds);

                    var isSingleAcc = !string.IsNullOrWhiteSpace(account)
                        && !account.Equals("All", StringComparison.OrdinalIgnoreCase)
                        && !account.Equals("Все", StringComparison.OrdinalIgnoreCase);
                    var selectedProfileIds = isSingleAcc
                        ? rawPoints.Where(x => x.AccountName.Equals(account, StringComparison.OrdinalIgnoreCase))
                            .Select(x => x.ProfileId).ToHashSet()
                        : [];

                    foreach (var h in historyEntries)
                    {
                        if (h.OccurredAt < effectiveFrom || h.OccurredAt > now)
                            continue;

                        var evType = h.EventType?.ToLowerInvariant() ?? "";
                        if (evType is "package-export" or "delete" or "notification" or "auto-refresh" or "live-import")
                            continue;

                        var isAccountSwitch = evType.Contains("switch") ||
                            evType.Contains("failover") || evType.Contains("auto_failover");
                        if (!isSingleAcc && !isAccountSwitch)
                            continue;

                        if (provFilter.HasValue)
                        {
                            var provName = provFilter.Value.ToString();
                            if (evType.Contains("claude") && provFilter.Value != AccountProvider.Claude) continue;
                            if (evType.Contains("antigravity") && provFilter.Value != AccountProvider.Antigravity) continue;
                            if (!h.Message.Contains(provName, StringComparison.OrdinalIgnoreCase)
                                && (evType is "switch" or "capture") && provFilter.Value != AccountProvider.Codex) continue;
                        }

                        if (isSingleAcc &&
                            !(h.ProfileId.HasValue && selectedProfileIds.Contains(h.ProfileId.Value)) &&
                            !h.Message.Contains(account, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var normX = Math.Clamp((h.OccurredAt - effectiveFrom).TotalSeconds / totalDuration, 0.0, 1.0) * 800.0;
                        var timeStr = h.OccurredAt.ToLocalTime().ToString("HH:mm");

                        string title;
                        string desc = h.Message;
                        string glyph;
                        string colorHex;

                        if (evType.Contains("auto_failover") || evType.Contains("failover"))
                        {
                            title = isEn ? "Auto-Failover" : "Авто-переключение";
                            glyph = "⚡";
                            colorHex = "#F59E0B";
                        }
                        else if (evType.Contains("plan"))
                        {
                            title = isEn ? "Plan changed" : "Смена плана";
                            glyph = "★";
                            colorHex = "#A855F7";
                        }
                        else if (!h.Success || evType.Contains("exhaust") || h.Message.Contains("exhaust", StringComparison.OrdinalIgnoreCase) || h.Message.Contains("исчерпан", StringComparison.OrdinalIgnoreCase))
                        {
                            title = isEn ? "Quota exhausted / Switch failed" : "Лимит исчерпан / Ошибка";
                            glyph = "⚠";
                            colorHex = "#FF8A8A";
                        }
                        else if (evType.Contains("switch"))
                        {
                            title = isEn ? "Manual switch" : "Ручное переключение";
                            glyph = "⇄";
                            colorHex = "#66A9FF";
                        }
                        else
                        {
                            continue;
                        }

                        eventMarkerVms.Add(new ChartEventMarkerViewModel(normX, h.OccurredAt, timeStr, title, desc, glyph, colorHex));
                    }
                }

                return (calc, seriesVms, eventMarkerVms);
            }, cts.Token);

            if (version != _requestVersion || cts.Token.IsCancellationRequested)
                return;

            ApplyCalculationResult(result.calc, result.seriesVms, result.eventMarkerVms);
            _ = PersistFiltersAsync();
        }
        catch (OperationCanceledException)
        {
            // Cancelled by a newer request or page leave
        }
        catch (Exception ex)
        {
            if (version == _requestVersion)
            {
                HasError = true;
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

    private void ApplyCalculationResult(AnalyticsCalculationResult calc, IReadOnlyList<ChartSeriesViewModel> seriesVms, IReadOnlyList<ChartEventMarkerViewModel> eventMarkerVms)
    {
        UpdateDropdowns(calc.AvailableAccounts, calc.AvailableWindows);

        ChartSeries.Clear();
        EventMarkers.Clear();
        ChartTimeLabels.Clear();
        ClearHover();

        HasChartData = calc.HasData;

        // Primary KPI Cards (Analytics v3)
        KpiFullLimitUsage = calc.Kpis.FullLimitUsage;
        KpiQuota5hUsage = calc.Kpis.Quota5hUsage;
        KpiFullLimitActiveWorkRemaining = calc.Kpis.FullLimitActiveWorkRemaining;
        KpiQuota5hActiveWorkRemaining = calc.Kpis.Quota5hActiveWorkRemaining;
        KpiFullLimitUsedActiveWork = calc.Kpis.FullLimitUsedActiveWork;
        KpiQuota5hUsedActiveWork = calc.Kpis.Quota5hUsedActiveWork;
        KpiFullLimitFullQuotaWork = calc.Kpis.FullLimitFullQuotaWork;
        KpiQuota5hFullQuotaWork = calc.Kpis.Quota5hFullQuotaWork;

        // Additional / Forecast metrics
        KpiLowestQuotaNow = calc.Kpis.LowestQuotaNow;
        KpiNextReset = calc.Kpis.NextReset;
        KpiActiveBurnRate = calc.Kpis.ActiveBurnRate;
        KpiActiveWorkRemaining = calc.Kpis.ActiveWorkRemaining;
        KpiConsumptionInPeriod = calc.Kpis.ConsumptionInPeriod;

        // Detailed Metrics
        KpiTypicalBurnRate = calc.Kpis.TypicalBurnRate;
        KpiRecentBurnRate = calc.Kpis.RecentBurnRate;
        KpiConfidenceText = calc.Kpis.ConfidenceText;
        KpiConfidence = calc.Kpis.Confidence;

        var allText = _t("Все", "All");
        IsSingleAccountSelected = !string.IsNullOrWhiteSpace(SelectedAccount)
            && !SelectedAccount.Equals(allText, StringComparison.OrdinalIgnoreCase)
            && !SelectedAccount.Equals("All", StringComparison.OrdinalIgnoreCase)
            && !SelectedAccount.Equals("Все", StringComparison.OrdinalIgnoreCase);

        var focus = calc.WindowAnalyses.FirstOrDefault();
        SelectedAccountExplanation = focus?.Explanation ?? "";

        // Backward compatibility
        KpiAvgRemaining = calc.Kpis.AvgRemaining;
        KpiMinRemaining = calc.Kpis.MinRemaining;
        KpiRatePerHour = calc.Kpis.ActiveBurnRate;
        KpiTotalSnapshots = calc.Kpis.TotalSnapshots;

        TimeLabel0 = calc.TimeLabels.Label0;
        TimeLabel1 = calc.TimeLabels.Label1;
        TimeLabel2 = calc.TimeLabels.Label2;
        TimeLabel3 = calc.TimeLabels.Label3;
        TimeLabel4 = calc.TimeLabels.Label4;

        foreach (var s in seriesVms)
        {
            ChartSeries.Add(s);
        }

        foreach (var em in eventMarkerVms)
        {
            EventMarkers.Add(em);
        }
    }

    private void UpdateDropdowns(IReadOnlyList<string> expectedAccounts, IReadOnlyList<string> distinctWindows)
    {
        _isUpdatingDropdowns = true;
        try
        {
            var allText = _t("Все", "All");
            if (!Accounts.SequenceEqual(expectedAccounts))
            {
                var prev = SelectedAccount;
                Accounts.Clear();
                foreach (var a in expectedAccounts) Accounts.Add(a);

                if (Accounts.Contains(prev))
                {
                    SelectedAccount = prev;
                }
                else
                {
                    SelectedAccount = (Accounts.Count > 1 && !string.IsNullOrWhiteSpace(prev) && !prev.Equals(allText, StringComparison.OrdinalIgnoreCase) && !prev.Equals("All", StringComparison.OrdinalIgnoreCase) && !prev.Equals("Все", StringComparison.OrdinalIgnoreCase))
                        ? Accounts[1]
                        : (Accounts.Count > 1 && string.IsNullOrWhiteSpace(prev) ? Accounts[1] : allText);
                }
            }

            var existingNames = WindowFilters.Select(x => x.Name).ToList();
            if (!existingNames.SequenceEqual(distinctWindows))
            {
                WindowFilters.Clear();
                foreach (var w in distinctWindows)
                {
                    var isChecked = !_userUncheckedWindows.Contains(w);
                    WindowFilters.Add(new AnalyticsWindowFilterItemViewModel(w, isChecked, item =>
                    {
                        if (item.IsChecked)
                            _userUncheckedWindows.Remove(item.Name);
                        else
                            _userUncheckedWindows.Add(item.Name);

                        if (!_isUpdatingDropdowns) _ = LoadAsync();
                    }));
                }
            }
        }
        finally
        {
            _isUpdatingDropdowns = false;
        }
    }

    private async Task PersistFiltersAsync()
    {
        try
        {
            var settings = await _repository.GetSettingsAsync();
            var uncheckedJoined = string.Join(",", _userUncheckedWindows);
            var updated = settings with
            {
                AnalyticsRange = SelectedRange,
                AnalyticsProvider = SelectedProvider,
                AnalyticsAccount = SelectedAccount,
                AnalyticsWindows = uncheckedJoined
            };
            await _repository.SaveSettingsAsync(updated);
        }
        catch { /* Non-critical background save */ }
    }

    public void UpdateHover(double mouseX, double actualWidth)
    {
        if (ChartSeries.Count == 0 || !HasChartData || actualWidth <= 0)
        {
            IsHoverActive = false;
            return;
        }

        var normalizedX = Math.Clamp(mouseX / actualWidth, 0.0, 1.0) * 800.0;
        HoverCursorX = normalizedX;
        HoverItems.Clear();

        DateTimeOffset? nearestTime = null;
        double minDistance = double.MaxValue;

        foreach (var s in ChartSeries)
        {
            foreach (var pt in s.Points)
            {
                var d = Math.Abs(pt.X - normalizedX);
                if (d < minDistance)
                {
                    minDistance = d;
                    nearestTime = pt.Timestamp;
                }
            }
        }

        if (nearestTime is null)
        {
            IsHoverActive = false;
            return;
        }

        HoverTimestamp = nearestTime.Value.ToLocalTime().ToString("dd MMM, HH:mm");

        foreach (var s in ChartSeries)
        {
            var closest = s.Points.OrderBy(p => Math.Abs(p.X - normalizedX)).FirstOrDefault();
            if (closest is not null)
            {
                HoverItems.Add(new ChartHoverItemViewModel(s.Title, $"{closest.PercentLeft:0.#}%", s.ColorHex));
            }
        }

        var nearestEvent = EventMarkers.OrderBy(e => Math.Abs(e.X - normalizedX)).FirstOrDefault(e => Math.Abs(e.X - normalizedX) <= 16.0);
        if (nearestEvent is not null)
        {
            HasHoverEvent = true;
            HoverEventTitle = nearestEvent.Title;
            HoverEventDescription = $"{nearestEvent.Description} · {nearestEvent.FormattedTime}";
            HoverEventGlyph = nearestEvent.Glyph;
            HoverEventBrush = nearestEvent.MarkerBrush;
        }
        else
        {
            HasHoverEvent = false;
            HoverEventTitle = "";
            HoverEventDescription = "";
            HoverEventGlyph = "";
            HoverEventBrush = null;
        }

        IsHoverActive = HoverItems.Count > 0 || HasHoverEvent;
    }

    public void ClearHover()
    {
        IsHoverActive = false;
        HoverItems.Clear();
        HasHoverEvent = false;
        HoverEventTitle = "";
        HoverEventDescription = "";
        HoverEventGlyph = "";
        HoverEventBrush = null;
    }
}

public sealed class ChartEventMarkerViewModel
{
    public double X { get; }
    public DateTimeOffset Timestamp { get; }
    public string FormattedTime { get; }
    public string Title { get; }
    public string Description { get; }
    public string Glyph { get; }
    public string ColorHex { get; }
    public System.Windows.Media.Brush MarkerBrush { get; }
    public Thickness Margin => new(X, 0, 0, 0);
    public string TooltipText => $"{Title}\n{Description}\n{FormattedTime}";

    public ChartEventMarkerViewModel(
        double x,
        DateTimeOffset timestamp,
        string formattedTime,
        string title,
        string description,
        string glyph,
        string colorHex)
    {
        X = x;
        Timestamp = timestamp;
        FormattedTime = formattedTime;
        Title = title;
        Description = description;
        Glyph = glyph;
        ColorHex = colorHex;
        var brush = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(colorHex)!;
        brush.Freeze();
        MarkerBrush = brush;
    }
}

public sealed class ChartDataPointViewModel
{
    public double X { get; }
    public double Y { get; }
    public double PercentLeft { get; }
    public DateTimeOffset Timestamp { get; }
    public string FormattedTime { get; }
    public string AccountName { get; }
    public string KindLabel { get; }
    public string ColorHex { get; }
    public System.Windows.Media.Brush PointBrush { get; }
    public string TooltipText => $"{AccountName} · {KindLabel}: {PercentLeft:0.#}% ({FormattedTime})";

    public ChartDataPointViewModel(double x, double y, double percentLeft, DateTimeOffset timestamp, string formattedTime, string accountName, string kindLabel, string colorHex)
    {
        X = x; Y = y; PercentLeft = percentLeft; Timestamp = timestamp; FormattedTime = formattedTime; AccountName = accountName; KindLabel = kindLabel; ColorHex = colorHex;
        var brush = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(colorHex)!;
        brush.Freeze();
        PointBrush = brush;
    }
}

public sealed class ChartSeriesViewModel
{
    public string SeriesKey { get; }
    public string Title { get; }
    public string ColorHex { get; }
    public System.Windows.Media.Brush StrokeBrush { get; }
    public System.Windows.Media.Brush FillBrush { get; }
    public System.Windows.Media.PathGeometry LineGeometry { get; }
    public System.Windows.Media.PathGeometry AreaGeometry { get; }
    public IReadOnlyList<ChartDataPointViewModel> Points { get; }

    public ChartSeriesViewModel(string seriesKey, string title, string colorHex, System.Windows.Media.PathGeometry lineGeo, System.Windows.Media.PathGeometry areaGeo, IReadOnlyList<ChartDataPointViewModel> points)
    {
        SeriesKey = seriesKey;
        Title = title;
        ColorHex = colorHex;
        var strokeBrush = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(colorHex)!;
        strokeBrush.Freeze();
        StrokeBrush = strokeBrush;

        var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(colorHex);
        var fillBrush = new System.Windows.Media.LinearGradientBrush(
            System.Windows.Media.Color.FromArgb(90, color.R, color.G, color.B),
            System.Windows.Media.Color.FromArgb(5, color.R, color.G, color.B),
            new System.Windows.Point(0.5, 0),
            new System.Windows.Point(0.5, 1));
        fillBrush.Freeze();
        FillBrush = fillBrush;

        if (!lineGeo.IsFrozen) lineGeo.Freeze();
        if (!areaGeo.IsFrozen) areaGeo.Freeze();
        LineGeometry = lineGeo;
        AreaGeometry = areaGeo;
        Points = points;
    }
}

public sealed class ChartAxisLabelViewModel(double x, string text)
{
    public double X { get; } = x;
    public string Text { get; } = text;
}

public sealed class ChartHoverItemViewModel
{
    public string SeriesTitle { get; }
    public string ValueText { get; }
    public string ColorHex { get; }
    public System.Windows.Media.Brush ColorBrush { get; }

    public ChartHoverItemViewModel(string seriesTitle, string valueText, string colorHex)
    {
        SeriesTitle = seriesTitle;
        ValueText = valueText;
        ColorHex = colorHex;
        var brush = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(colorHex)!;
        brush.Freeze();
        ColorBrush = brush;
    }
}

public sealed partial class AnalyticsWindowFilterItemViewModel : ObservableObject
{
    private readonly Action<AnalyticsWindowFilterItemViewModel> _onChanged;

    public AnalyticsWindowFilterItemViewModel(string name, bool isChecked, Action<AnalyticsWindowFilterItemViewModel> onChanged)
    {
        Name = name;
        this.isChecked = isChecked;
        _onChanged = onChanged;
    }

    public string Name { get; }

    [ObservableProperty]
    private bool isChecked;

    partial void OnIsCheckedChanged(bool value) => _onChanged?.Invoke(this);
}
