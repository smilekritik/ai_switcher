using System.Globalization;

namespace AgentSwitcher.Core;

public sealed record ProviderUsageSummary(
    AccountProvider Provider,
    string ProviderName,
    string ProviderColorHex,
    double ActiveWorkDurationSeconds,
    string FormattedActiveWorkTime,
    double SharePercentage,
    int AccountsUsedCount);

public sealed record AccountStatisticsRow(
    Guid ProfileId,
    string AccountName,
    AccountProvider Provider,
    string ProviderColorHex,
    double ActiveWorkDurationSeconds,
    string FormattedActiveWorkTime,
    double SharePercentage,
    int SwitchCount,
    int AutoFailoverCount,
    string QuotaConsumed5h,
    string QuotaConsumedFull,
    string EfficiencyText,
    DateTimeOffset? LastUsedAt,
    string FormattedLastUsed,
    WindowActiveBurnAnalysis? ShortForecast = null,
    WindowActiveBurnAnalysis? FullForecast = null);

public sealed record OverallStatistics(
    string TotalActiveWorkTime,
    int TotalAccountsUsed,
    int TotalManualSwitches,
    int TotalAutoFailoverSwitches,
    string TotalFullLimitConsumed,
    string MostUsedAccountName,
    string MostUsedAccountShare);

public sealed record StatisticsCalculationResult(
    bool HasData,
    OverallStatistics Overall,
    IReadOnlyList<ProviderUsageSummary> ProviderSummaries,
    IReadOnlyList<AccountStatisticsRow> AccountRows);

public static class StatisticsDataCalculator
{
    public static string FormatDuration(double totalSeconds, bool english = true)
    {
        if (totalSeconds <= 0) return english ? "0m" : "0м";

        var ts = TimeSpan.FromSeconds(totalSeconds);
        if (ts.TotalDays >= 1)
        {
            return english
                ? $"{(int)ts.TotalDays}d {ts.Hours}h {ts.Minutes}m"
                : $"{(int)ts.TotalDays}д {ts.Hours}ч {ts.Minutes}м";
        }

        if (ts.TotalHours >= 1)
        {
            return english
                ? $"{(int)ts.TotalHours}h {ts.Minutes}m"
                : $"{(int)ts.TotalHours}ч {ts.Minutes}м";
        }

        return english ? $"{Math.Max(1, ts.Minutes)}m" : $"{Math.Max(1, ts.Minutes)}м";
    }

    public static double CalculateMergedActiveDuration(IEnumerable<ActiveConsumptionSegment> segments)
    {
        var list = segments.OrderBy(s => s.StartTime).ToList();
        if (list.Count == 0) return 0.0;

        var merged = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        foreach (var s in list)
        {
            var start = s.StartTime;
            var end = s.StartTime + TimeSpan.FromSeconds(s.ActiveDurationSeconds);
            if (merged.Count == 0)
            {
                merged.Add((start, end));
            }
            else
            {
                var (lastStart, lastEnd) = merged[^1];
                if (start <= lastEnd)
                {
                    if (end > lastEnd)
                        merged[^1] = (lastStart, end);
                }
                else
                {
                    merged.Add((start, end));
                }
            }
        }

        return merged.Sum(m => (m.End - m.Start).TotalSeconds);
    }

    public static StatisticsCalculationResult Calculate(
        IReadOnlyList<AccountProfile> profiles,
        IReadOnlyList<QuotaHistoryPoint> rawPoints,
        IReadOnlyList<HistoryEntry> historyEntries,
        string range,
        AccountProvider? providerFilter,
        DateTimeOffset from,
        DateTimeOffset now,
        bool english = true,
        IReadOnlyList<QuotaHistoryPoint>? forecastPoints = null)
    {
        // 1. Filter raw points and history by provider and date range
        var filteredPoints = rawPoints.Where(p => p.FetchedAt >= from && p.FetchedAt <= now);
        if (providerFilter.HasValue)
        {
            filteredPoints = filteredPoints.Where(p => p.Provider == providerFilter.Value);
        }
        var pointsList = filteredPoints.ToList();

        var filteredHistory = historyEntries.Where(h => h.OccurredAt >= from && h.OccurredAt <= now).ToList();

        // 2. Identify target profiles
        var targetProfiles = profiles.AsEnumerable();
        if (providerFilter.HasValue)
        {
            targetProfiles = targetProfiles.Where(p => p.Provider == providerFilter.Value);
        }
        var profilesList = targetProfiles.ToList();

        // Map colors and providers
        var palette = new[] { "#10A37F", "#4285F4", "#D97757", "#A855F7", "#00D2B4", "#F59E0B", "#EC4899", "#3B82F6" };
        var profileColors = new Dictionary<Guid, string>();
        int cIdx = 0;
        foreach (var p in profilesList)
        {
            var col = !string.IsNullOrWhiteSpace(p.Color) && p.Color.StartsWith("#")
                ? p.Color
                : palette[cIdx % palette.Length];
            profileColors[p.Id] = col;
            cIdx++;
        }

        // 3. Compute per-account metrics
        var rows = new List<AccountStatisticsRow>();
        var pointsByProfile = pointsList.GroupBy(p => p.ProfileId).ToDictionary(g => g.Key, g => g.ToList());
        var canonicalForecasts = AnalyticsDataCalculator.AnalyzeForecasts(forecastPoints ?? pointsList, english: english);

        foreach (var p in profilesList)
        {
            pointsByProfile.TryGetValue(p.Id, out var accPoints);
            accPoints ??= [];

            // Segments & active duration
            var segments = AnalyticsDataCalculator.ExtractActiveSegments(accPoints);
            var activeSec = CalculateMergedActiveDuration(segments);

            // Switches
            var accHistory = filteredHistory.Where(h =>
                h.ProfileId == p.Id ||
                (!string.IsNullOrWhiteSpace(h.Message) && h.Message.Contains(p.DisplayName, StringComparison.OrdinalIgnoreCase))
            ).ToList();

            var manualSwitches = accHistory.Count(h =>
                h.EventType is "switch" or "claude-switch" or "antigravity-switch" &&
                !h.EventType.Contains("auto_failover", StringComparison.OrdinalIgnoreCase));

            var autoFailovers = accHistory.Count(h =>
                h.EventType is "auto_failover" or "auto-failover" ||
                h.Message.Contains("Auto-Failover", StringComparison.OrdinalIgnoreCase) ||
                h.Message.Contains("Автосмена", StringComparison.OrdinalIgnoreCase));

            // Quota consumed calculations
            var windowGroups = accPoints.GroupBy(x => x.Kind).ToList();
            var shortGroup = windowGroups.FirstOrDefault(g => AnalyticsDataCalculator.IsShortQuotaWindow(g.Key));
            string quota5hConsumed = "—";
            if (shortGroup is not null)
            {
                var shortSegs = AnalyticsDataCalculator.ExtractActiveSegments(shortGroup.ToList());
                var total5hConsumed = shortSegs.Sum(s => s.ConsumedPercent);
                quota5hConsumed = $"{total5hConsumed:0.#}%";
            }

            var kinds = windowGroups.Select(g => g.Key).ToList();
            var fullKind = AnalyticsDataCalculator.GetCanonicalFullLimitWindow(kinds, p.Provider);
            var fullGroup = windowGroups.FirstOrDefault(g => g.Key == fullKind);
            string quotaFullConsumed = "—";
            double fullConsumedVal = 0.0;
            if (fullGroup is not null)
            {
                var fullSegs = AnalyticsDataCalculator.ExtractActiveSegments(fullGroup.ToList());
                fullConsumedVal = fullSegs.Sum(s => s.ConsumedPercent);
                quotaFullConsumed = $"{fullConsumedVal:0.#}%";
            }

            // Quota-to-work efficiency (Active work per 10% full-limit consumption)
            string efficiencyText;
            if (fullConsumedVal >= 0.5 && activeSec >= 60.0)
            {
                var minutesPer10Pct = (activeSec / 60.0) / (fullConsumedVal / 10.0);
                efficiencyText = english
                    ? $"{minutesPer10Pct:0.#} min / 10% limit"
                    : $"{minutesPer10Pct:0.#} мин / 10% лимита";
            }
            else
            {
                efficiencyText = english ? "Not enough data" : "Недостаточно данных";
            }

            // Last used
            DateTimeOffset? lastUsed = null;
            if (accPoints.Count > 0)
                lastUsed = accPoints.Max(x => x.FetchedAt);
            if (accHistory.Count > 0)
            {
                var maxHist = accHistory.Max(x => x.OccurredAt);
                if (lastUsed is null || maxHist > lastUsed)
                    lastUsed = maxHist;
            }
            if (lastUsed is null && p.UpdatedAt > DateTimeOffset.MinValue)
                lastUsed = p.UpdatedAt;

            var formattedLastUsed = lastUsed.HasValue
                ? lastUsed.Value.ToLocalTime().ToString((now - lastUsed.Value).TotalDays > 2 ? "dd MMM, HH:mm" : "HH:mm")
                : "—";

            var colHex = profileColors.TryGetValue(p.Id, out var c) ? c : "#4285F4";
            var accountForecasts = canonicalForecasts.Where(x => x.ProfileId == p.Id).ToList();
            var shortForecast = accountForecasts
                .Where(x => AnalyticsDataCalculator.IsShortQuotaWindow(x.Kind) &&
                            AnalyticsDataCalculator.CanForecastWindow(p.Provider, x.Kind))
                .OrderByDescending(x => AnalyticsDataCalculator.GetFamilyTier(x.Kind, p.Provider))
                .FirstOrDefault();
            var fullForecastKind = AnalyticsDataCalculator.GetCanonicalFullLimitWindow(
                accountForecasts.Select(x => x.Kind).Where(x => !AnalyticsDataCalculator.IsShortQuotaWindow(x)),
                p.Provider);
            var fullForecast = accountForecasts.FirstOrDefault(x => x.Kind == fullForecastKind);

            rows.Add(new AccountStatisticsRow(
                p.Id,
                p.DisplayName,
                p.Provider,
                colHex,
                activeSec,
                FormatDuration(activeSec, english),
                0.0, // share updated below
                manualSwitches,
                autoFailovers,
                quota5hConsumed,
                quotaFullConsumed,
                efficiencyText,
                lastUsed,
                formattedLastUsed,
                shortForecast,
                fullForecast));
        }

        // 4. Usage share computation
        var totalActiveSec = rows.Sum(r => r.ActiveWorkDurationSeconds);
        var updatedRows = new List<AccountStatisticsRow>();
        foreach (var r in rows)
        {
            var share = totalActiveSec > 0 ? Math.Round((r.ActiveWorkDurationSeconds / totalActiveSec) * 100.0, 1) : 0.0;
            updatedRows.Add(r with { SharePercentage = share });
        }
        rows = updatedRows.OrderByDescending(r => r.ActiveWorkDurationSeconds).ThenByDescending(r => r.SwitchCount).ToList();

        // 5. Provider Summaries
        var providerSummaries = new List<ProviderUsageSummary>();
        var providersToSummarize = providerFilter.HasValue
            ? [providerFilter.Value]
            : new[] { AccountProvider.Codex, AccountProvider.Claude, AccountProvider.Antigravity };

        foreach (var prov in providersToSummarize)
        {
            var provRows = rows.Where(r => r.Provider == prov).ToList();
            var provSec = provRows.Sum(r => r.ActiveWorkDurationSeconds);
            var provShare = totalActiveSec > 0 ? Math.Round((provSec / totalActiveSec) * 100.0, 1) : 0.0;
            var provAccountsUsed = provRows.Count(r => r.ActiveWorkDurationSeconds > 0 || r.SwitchCount > 0 || r.AutoFailoverCount > 0);
            var provColor = prov switch
            {
                AccountProvider.Codex => "#10A37F",
                AccountProvider.Claude => "#D97757",
                AccountProvider.Antigravity => "#4285F4",
                _ => "#A855F7"
            };

            providerSummaries.Add(new ProviderUsageSummary(
                prov,
                prov.ToString(),
                provColor,
                provSec,
                FormatDuration(provSec, english),
                provShare,
                provAccountsUsed));
        }

        // 6. Overall Summary
        var totalAccountsUsed = rows.Count(r => r.ActiveWorkDurationSeconds > 0 || r.SwitchCount > 0 || r.AutoFailoverCount > 0);
        var totalManual = rows.Sum(r => r.SwitchCount);
        var totalAuto = rows.Sum(r => r.AutoFailoverCount);

        var totalFullConsumed = 0.0;
        foreach (var r in rows)
        {
            if (double.TryParse(r.QuotaConsumedFull.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                totalFullConsumed += v;
        }

        var mostUsed = rows.FirstOrDefault(r => r.ActiveWorkDurationSeconds > 0);
        var mostUsedName = mostUsed?.AccountName ?? "—";
        var mostUsedShare = mostUsed is not null ? $"{mostUsed.SharePercentage:0.#}%" : "—";

        var overall = new OverallStatistics(
            FormatDuration(totalActiveSec, english),
            totalAccountsUsed,
            totalManual,
            totalAuto,
            totalFullConsumed > 0 ? $"{totalFullConsumed:0.#}%" : "—",
            mostUsedName,
            mostUsedShare);

        var hasData = totalActiveSec > 0 || totalManual > 0 || totalAuto > 0 || pointsList.Count > 0;

        return new StatisticsCalculationResult(
            hasData,
            overall,
            providerSummaries,
            rows);
    }
}
