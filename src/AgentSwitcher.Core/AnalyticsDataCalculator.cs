namespace AgentSwitcher.Core;

public enum ForecastConfidence
{
    None,
    Low,
    Medium,
    High
}

public enum ForecastSource
{
    None,
    RecentAccount,
    HistoricalAccount,
    ProviderEstimate
}

public sealed record ActiveConsumptionSegment(
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    double StartPercent,
    double EndPercent,
    double ConsumedPercent,
    double DurationSeconds,
    double ActiveDurationSeconds,
    double BurnRatePerHour);

public sealed record WindowActiveBurnAnalysis(
    Guid ProfileId,
    string AccountName,
    AccountProvider Provider,
    string Kind,
    string FriendlyKind,
    double CurrentPercentLeft,
    DateTimeOffset? NextResetAt,
    IReadOnlyList<ActiveConsumptionSegment> Segments,
    double TotalConsumedPercent,
    double TotalActiveDurationSeconds,
    double? TypicalBurnRatePerHour,
    double? RecentBurnRatePerHour,
    TimeSpan? ActiveWorkRemaining,
    ForecastConfidence Confidence,
    string Explanation,
    double? EffectiveForecastBurnRatePerHour = null,
    ForecastSource ForecastSource = ForecastSource.None,
    int ForecastIntervalCount = 0,
    double ForecastActiveDurationSeconds = 0);

public sealed record AnalyticsPointData(
    double X,
    double Y,
    double PercentLeft,
    DateTimeOffset Timestamp,
    string FormattedTime,
    string AccountName,
    string Kind,
    string ColorHex);

public sealed record AnalyticsSeriesData(
    string SeriesKey,
    string Title,
    string ColorHex,
    IReadOnlyList<AnalyticsPointData> Points);

public sealed record AnalyticsKpisData(
    string Quota5hUsage,
    string FullLimitUsage,
    string Quota5hActiveWorkRemaining,
    string FullLimitActiveWorkRemaining,
    string NextReset,
    string LowestQuotaNow,
    string ActiveBurnRate,
    string ActiveWorkRemaining,
    string TypicalBurnRate,
    string RecentBurnRate,
    string ConfidenceText,
    ForecastConfidence Confidence,
    string AvgRemaining,
    string MinRemaining,
    string TotalSnapshots,
    string ConsumptionInPeriod = "—",
    string FullLimitUsedActiveWork = "—",
    string Quota5hUsedActiveWork = "—",
    string FullLimitFullQuotaWork = "—",
    string Quota5hFullQuotaWork = "—");

public sealed record AnalyticsTimeLabelsData(
    string Label0,
    string Label1,
    string Label2,
    string Label3,
    string Label4);

public sealed record AnalyticsCalculationResult(
    bool HasData,
    AnalyticsKpisData Kpis,
    IReadOnlyList<AnalyticsSeriesData> Series,
    AnalyticsTimeLabelsData TimeLabels,
    IReadOnlyList<string> AvailableAccounts,
    IReadOnlyList<string> AvailableWindows,
    IReadOnlyList<WindowActiveBurnAnalysis> WindowAnalyses);

public static class AnalyticsDataCalculator
{
    public const double DefaultMaxSegmentDurationMinutes = 60.0;
    public const double DefaultForecastSessionGapMinutes = 60.0;

    public static string GetFriendlyWindow(string kind, bool english = true) => kind.ToLowerInvariant() switch
    {
        "gemini_5h" or "gemini_5_hour" or "gemini (5 ч)" or "gemini (5h)" or "gemini 5h" or "gemini: 5h" => english ? "Gemini (5h)" : "Gemini (5ч)",
        "gemini_weekly" or "gemini_7d" or "gemini (неделя)" or "gemini (weekly)" or "gemini 7d" or "gemini week" or "gemini: weekly" => english ? "Gemini (7d)" : "Gemini (7д)",
        "claude_gpt_5h" or "claude_5h" or "claude/gpt (5 ч)" or "claude/gpt (5h)" or "claude 5h" or "claude/gpt 5h" or "claude/gpt: 5h" => english ? "Claude (5h)" : "Claude (5ч)",
        "claude_gpt_weekly" or "claude_weekly" or "claude/gpt (неделя)" or "claude/gpt (weekly)" or "claude 7d" or "claude/gpt 7d" or "claude/gpt week" or "claude/gpt: weekly" => english ? "Claude (7d)" : "Claude (7д)",
        "7d" or "seven_day" or "weekly" => english ? "7d" : "7д",
        "30d" or "monthly" => english ? "30d" : "30д",
        "5h" or "five_hour" => english ? "5h" : "5ч",
        var other => other
    };

    public static int GetWindowTier(string kind)
    {
        var lower = kind.ToLowerInvariant();
        if (lower.Contains("30d") || lower.Contains("30д") || lower.Contains("month")) return 4;
        if (lower.Contains("7d") || lower.Contains("7д") || lower.Contains("week") || lower.Contains("недел")) return 3;
        if (lower.Contains("24h") || lower.Contains("24ч") || lower.Contains("day") || lower.Contains("сут")) return 2;
        if (lower == "hourly" || lower.Contains("5h") || lower.Contains("5ч") || lower.Contains("5_hour")) return 1;
        return 0;
    }

    public static int GetFamilyTier(string kind, AccountProvider? provider = null)
    {
        var lower = kind.ToLowerInvariant();
        if (provider == AccountProvider.Antigravity)
        {
            if (lower.StartsWith("gemini") || lower.Contains("gemini")) return 3;
            if (lower.StartsWith("claude") || lower.Contains("claude") || lower.Contains("gpt")) return 1;
            return 2;
        }
        if (provider == AccountProvider.Claude)
        {
            if (lower.StartsWith("claude") || lower.Contains("claude")) return 3;
            if (lower.StartsWith("gemini") || lower.Contains("gemini")) return 1;
            return 2;
        }
        if (provider == AccountProvider.Codex)
        {
            if (lower.StartsWith("gemini") || lower.StartsWith("claude")) return 1;
            return 3;
        }

        // Provider is null / generic:
        // Prefer Gemini over claude_gpt for Antigravity multi-quota accounts
        if (lower.StartsWith("gemini") || lower.Contains("gemini")) return 3;
        if (lower.Contains("claude_gpt")) return 1;
        return 2;
    }

    public static bool IsShortQuotaWindow(string kind)
    {
        var lower = kind.ToLowerInvariant();
        return lower is "hourly" or "5h" or "five_hour" or "gemini_5h" or "claude_5h" or "claude_gpt_5h"
            || lower.Contains("5h")
            || lower.Contains("5ч")
            || lower.Contains("5_hour");
    }

    public static bool IsPrimaryWindow(string kind) => IsShortQuotaWindow(kind);

    public static bool CanForecastWindow(AccountProvider provider, string kind) =>
        !string.IsNullOrWhiteSpace(kind);

    public static string GetCanonicalFullLimitWindow(IEnumerable<string> availableKinds, AccountProvider? provider = null)
    {
        var list = availableKinds.ToList();
        if (list.Count == 0) return "";
        return list
            .OrderByDescending(GetWindowTier)
            .ThenByDescending(x => GetFamilyTier(x, provider))
            .ThenByDescending(x => x.Length)
            .First();
    }

    public static string GetCanonicalShortLimitWindow(IEnumerable<string> availableKinds, AccountProvider? provider = null)
    {
        var list = availableKinds.Where(IsShortQuotaWindow).ToList();
        if (list.Count == 0) return "";
        return list
            .OrderByDescending(x => GetFamilyTier(x, provider))
            .ThenByDescending(x => x.Length)
            .First();
    }

    public static IReadOnlyList<ActiveConsumptionSegment> ExtractActiveSegments(
        IReadOnlyList<QuotaHistoryPoint> points,
        TimeSpan? maxSegmentDuration = null)
    {
        if (points.Count < 2) return [];

        var maxDurationSec = (maxSegmentDuration ?? TimeSpan.FromMinutes(DefaultMaxSegmentDurationMinutes)).TotalSeconds;
        var segments = new List<ActiveConsumptionSegment>();

        // Strictly group by ProfileId AND Kind so points from different quota windows are NEVER cross-compared
        var grouped = points.GroupBy(p => (p.ProfileId, p.Kind));

        foreach (var group in grouped)
        {
            var ordered = group.OrderBy(x => x.FetchedAt).ToList();
            for (int i = 1; i < ordered.Count; i++)
            {
                var pPrev = ordered[i - 1];
                var pCurr = ordered[i];

                var deltaSec = (pCurr.FetchedAt - pPrev.FetchedAt).TotalSeconds;
                if (deltaSec <= 0) continue;

                var deltaPct = pPrev.PercentLeft - pCurr.PercentLeft;
                if (deltaPct <= 0.001) continue; // Excludes unchanged, increases, and floating-point noise

                // Reset boundary check 1: previous ResetAt crossed before or at current snapshot
                if (pPrev.ResetAt.HasValue && pCurr.FetchedAt >= pPrev.ResetAt.Value)
                    continue;

                // Reset boundary check 2: ResetAt jumped forward significantly
                if (pPrev.ResetAt.HasValue && pCurr.ResetAt.HasValue && pCurr.ResetAt.Value > pPrev.ResetAt.Value.AddMinutes(5))
                    continue;

                // Cached fallbacks are display-only observations. Neither endpoint may
                // manufacture a consuming interval.
                if (pPrev.Source == QuotaSource.Cached || pCurr.Source == QuotaSource.Cached)
                    continue;

                // Sparse gap handling: cap active duration at maxSegmentDuration
                var activeDurationSec = Math.Min(deltaSec, maxDurationSec);
                if (activeDurationSec <= 0) continue;

                var ratePerHour = deltaPct / (activeDurationSec / 3600.0);
                segments.Add(new ActiveConsumptionSegment(
                    pPrev.FetchedAt,
                    pCurr.FetchedAt,
                    pPrev.PercentLeft,
                    pCurr.PercentLeft,
                    deltaPct,
                    deltaSec,
                    activeDurationSec,
                    ratePerHour));
            }
        }

        return segments.OrderBy(s => s.StartTime).ToList();
    }

    public static IReadOnlyList<ActiveConsumptionSegment> GetRecentActiveSession(
        IReadOnlyList<ActiveConsumptionSegment> segments,
        TimeSpan? sessionGapThreshold = null)
    {
        if (segments.Count == 0) return [];
        var maxGapSec = (sessionGapThreshold ?? TimeSpan.FromMinutes(60)).TotalSeconds;

        var recent = new List<ActiveConsumptionSegment> { segments[^1] };
        for (int i = segments.Count - 1; i >= 1; i--)
        {
            var curr = segments[i];
            var prev = segments[i - 1];
            var gapSec = (curr.StartTime - prev.EndTime).TotalSeconds;
            if (gapSec <= maxGapSec)
            {
                recent.Insert(0, prev);
                if (recent.Count >= 3) break;
            }
            else
            {
                break; // Session boundary reached
            }
        }

        return recent;
    }

    public static IReadOnlyList<ActiveConsumptionSegment> ExtractForecastSegments(
        IReadOnlyList<QuotaHistoryPoint> points,
        TimeSpan? sessionGapThreshold = null)
    {
        if (points.Count < 2) return [];

        var maxGapSeconds = (sessionGapThreshold ?? TimeSpan.FromMinutes(DefaultForecastSessionGapMinutes)).TotalSeconds;
        var segments = new List<ActiveConsumptionSegment>();

        foreach (var group in points.GroupBy(p => (p.ProfileId, Kind: p.Kind.ToLowerInvariant())))
        {
            // Forecasting only accepts real provider observations. Cached and manual
            // points can display current remaining quota, but cannot establish pace.
            var ordered = group
                .Where(x => x.Source == QuotaSource.Automatic)
                .GroupBy(x => x.FetchedAt)
                .Select(g => g.Last())
                .OrderBy(x => x.FetchedAt)
                .ToList();

            QuotaHistoryPoint? previousObservation = null;
            QuotaHistoryPoint? previousConsumptionEvent = null;
            var unchangedObservationsSinceBoundary = 0;

            foreach (var current in ordered)
            {
                if (previousObservation is null)
                {
                    previousObservation = current;
                    continue;
                }

                var resetCrossed = previousObservation.ResetAt.HasValue &&
                                   current.FetchedAt >= previousObservation.ResetAt.Value;
                var resetMoved = previousObservation.ResetAt.HasValue && current.ResetAt.HasValue &&
                                 current.ResetAt.Value > previousObservation.ResetAt.Value.AddMinutes(5);
                var quotaIncreased = current.PercentLeft > previousObservation.PercentLeft + 0.001;
                if (resetCrossed || resetMoved || quotaIncreased)
                {
                    previousConsumptionEvent = null;
                    previousObservation = current;
                    unchangedObservationsSinceBoundary = 0;
                    continue;
                }

                var consumed = previousObservation.PercentLeft - current.PercentLeft;
                if (consumed <= 0.001)
                {
                    unchangedObservationsSinceBoundary++;
                    previousObservation = current;
                    continue;
                }

                if (previousConsumptionEvent is not null)
                {
                    var durationSeconds = (current.FetchedAt - previousConsumptionEvent.FetchedAt).TotalSeconds;
                    if (durationSeconds > 0 && durationSeconds <= maxGapSeconds)
                    {
                        var eventConsumed = previousConsumptionEvent.PercentLeft - current.PercentLeft;
                        if (eventConsumed > 0.001)
                        {
                            segments.Add(new ActiveConsumptionSegment(
                                previousConsumptionEvent.FetchedAt,
                                current.FetchedAt,
                                previousConsumptionEvent.PercentLeft,
                                current.PercentLeft,
                                eventConsumed,
                                durationSeconds,
                                durationSeconds,
                                eventConsumed / (durationSeconds / 3600.0)));
                        }
                    }
                    else
                    {
                        var restartDuration = (current.FetchedAt - previousObservation.FetchedAt).TotalSeconds;
                        if (restartDuration >= 30.0 && restartDuration <= maxGapSeconds)
                        {
                            segments.Add(new ActiveConsumptionSegment(
                                previousObservation.FetchedAt,
                                current.FetchedAt,
                                previousObservation.PercentLeft,
                                current.PercentLeft,
                                consumed,
                                restartDuration,
                                restartDuration,
                                consumed / (restartDuration / 3600.0)));
                        }
                    }
                }
                else
                {
                    var bootstrapDuration = (current.FetchedAt - previousObservation.FetchedAt).TotalSeconds;
                    if (unchangedObservationsSinceBoundary == 0 && bootstrapDuration >= 30.0 &&
                        bootstrapDuration <= maxGapSeconds)
                    {
                        segments.Add(new ActiveConsumptionSegment(
                            previousObservation.FetchedAt,
                            current.FetchedAt,
                            previousObservation.PercentLeft,
                            current.PercentLeft,
                            consumed,
                            bootstrapDuration,
                            bootstrapDuration,
                            consumed / (bootstrapDuration / 3600.0)));
                    }
                    else if (current.PercentLeft <= 0.5 && consumed >= 1.0 && bootstrapDuration >= 30.0)
                    {
                        // A complete depletion can happen between two polls after a flat/idle
                        // stretch. Dropping it entirely leaves a fully consumed account with no
                        // learning at all. Record a deliberately capped, low-confidence terminal
                        // sample: never treat the whole idle gap as work time.
                        var inferredActiveSeconds = Math.Min(
                            bootstrapDuration,
                            TimeSpan.FromMinutes(DefaultMaxSegmentDurationMinutes).TotalSeconds);
                        segments.Add(new ActiveConsumptionSegment(
                            current.FetchedAt.AddSeconds(-inferredActiveSeconds),
                            current.FetchedAt,
                            previousObservation.PercentLeft,
                            current.PercentLeft,
                            consumed,
                            bootstrapDuration,
                            inferredActiveSeconds,
                            consumed / (inferredActiveSeconds / 3600.0)));
                    }
                }

                // A first change after idle establishes the start of an active session;
                // it is not assigned the API polling latency as active work.
                previousConsumptionEvent = current;
                previousObservation = current;
                unchangedObservationsSinceBoundary = 0;
            }
        }

        return segments.OrderBy(x => x.StartTime).ToList();
    }

    public static WindowActiveBurnAnalysis AnalyzeWindow(
        Guid profileId,
        string accountName,
        AccountProvider provider,
        string kind,
        IReadOnlyList<QuotaHistoryPoint> windowPoints,
        TimeSpan? maxSegmentDuration = null,
        bool english = true)
    {
        var friendlyKind = GetFriendlyWindow(kind, english);
        // Isolate points strictly for this kind
        var kindPoints = windowPoints.Where(x => string.Equals(x.Kind, kind, StringComparison.OrdinalIgnoreCase)).ToList();
        var ordered = kindPoints.OrderBy(x => x.FetchedAt).ToList();
        var currentPoint = ordered.LastOrDefault();
        var currentPercent = currentPoint?.PercentLeft ?? 0.0;
        var nextResetAt = currentPoint?.ResetAt;

        var segments = ExtractForecastSegments(kindPoints);

        if (segments.Count == 0)
        {
            return new WindowActiveBurnAnalysis(
                profileId,
                accountName,
                provider,
                kind,
                friendlyKind,
                currentPercent,
                nextResetAt,
                [],
                0.0,
                0.0,
                null,
                null,
                null,
                ForecastConfidence.None,
                english ? "Not enough activity data" : "Недостаточно данных об активности");
        }

        var totalConsumed = segments.Sum(s => s.ConsumedPercent);
        var totalActiveSec = segments.Sum(s => s.ActiveDurationSeconds);

        double? typicalRate = null;
        if (totalConsumed >= 0.5 && totalActiveSec >= 30.0)
        {
            typicalRate = totalConsumed / (totalActiveSec / 3600.0);
        }

        // Recent pace belongs to the current quota cycle only. Older cycles remain
        // useful for the account's historical typical rate, but never leak into Recent.
        var currentCycleStart = 0;
        for (var i = 1; i < ordered.Count; i++)
        {
            var previous = ordered[i - 1];
            var current = ordered[i];
            var resetCrossed = previous.ResetAt.HasValue && current.FetchedAt >= previous.ResetAt.Value;
            var resetMoved = previous.ResetAt.HasValue && current.ResetAt.HasValue &&
                             current.ResetAt.Value > previous.ResetAt.Value.AddMinutes(5);
            var quotaIncreased = current.PercentLeft > previous.PercentLeft + 0.001;
            if (resetCrossed || resetMoved || quotaIncreased)
                currentCycleStart = i;
        }

        var currentCycleSegments = ExtractForecastSegments(ordered.Skip(currentCycleStart).ToList());
        var recentSegments = GetRecentActiveSession(currentCycleSegments);
        var recentConsumed = recentSegments.Sum(s => s.ConsumedPercent);
        var recentActiveSec = recentSegments.Sum(s => s.ActiveDurationSeconds);

        double? recentRate = null;
        if (recentConsumed >= 0.5 && recentActiveSec >= 30.0)
        {
            recentRate = recentConsumed / (recentActiveSec / 3600.0);
        }

        var recentIsFresh = currentPoint is not null && recentSegments.Count > 0 &&
                            currentPoint.FetchedAt - recentSegments[^1].EndTime <= TimeSpan.FromHours(24);

        double? forecastRate = null;
        var forecastSource = ForecastSource.None;
        var forecastIntervals = 0;
        var forecastActiveSec = 0.0;
        if (recentIsFresh && recentRate.HasValue && (recentSegments.Count >= 2 || recentConsumed >= 3.0))
        {
            forecastRate = recentRate.Value;
            forecastSource = ForecastSource.RecentAccount;
            forecastIntervals = recentSegments.Count;
            forecastActiveSec = recentActiveSec;
        }
        else if (typicalRate.HasValue)
        {
            forecastRate = typicalRate.Value;
            forecastSource = ForecastSource.HistoricalAccount;
            forecastIntervals = segments.Count;
            forecastActiveSec = totalActiveSec;
        }

        TimeSpan? activeWorkRemaining = null;
        if (forecastRate.HasValue && forecastRate.Value > 0.05 && currentPercent > 0)
        {
            var hoursRemaining = currentPercent / forecastRate.Value;
            activeWorkRemaining = TimeSpan.FromHours(Math.Min(hoursRemaining, 2400.0));
        }

        var confidence = ForecastConfidence.None;
        var segCount = segments.Count;
        var activeHours = totalActiveSec / 3600.0;

        if (segCount >= 4 && activeHours >= 1.0 && totalConsumed >= 10.0)
        {
            if (recentRate.HasValue && typicalRate.HasValue)
            {
                var ratio = recentRate.Value / typicalRate.Value;
                confidence = (ratio >= 0.4 && ratio <= 2.5) ? ForecastConfidence.High : ForecastConfidence.Medium;
            }
            else
            {
                confidence = ForecastConfidence.High;
            }
        }
        else if (segCount >= 2 && activeHours >= 0.3 && totalConsumed >= 3.0)
        {
            confidence = ForecastConfidence.Medium;
        }
        else if (segCount >= 1 && totalConsumed >= 1.0)
        {
            confidence = ForecastConfidence.Low;
        }

        var explanation = FormatForecastExplanation(
            forecastSource,
            provider,
            friendlyKind,
            forecastIntervals,
            forecastActiveSec,
            forecastRate,
            english);

        return new WindowActiveBurnAnalysis(
            profileId,
            accountName,
            provider,
            kind,
            friendlyKind,
            currentPercent,
            nextResetAt,
            segments,
            totalConsumed,
            totalActiveSec,
            typicalRate,
            recentRate,
            activeWorkRemaining,
            confidence,
            explanation,
            forecastRate,
            forecastSource,
            forecastIntervals,
            forecastActiveSec);
    }

    public static IReadOnlyList<WindowActiveBurnAnalysis> AnalyzeForecasts(
        IReadOnlyList<QuotaHistoryPoint> points,
        IReadOnlyDictionary<Guid, string>? normalizedPlans = null,
        TimeSpan? maxSegmentDuration = null,
        bool english = true,
        int minimumProviderCohortAccounts = 2)
    {
        var analyses = points
            .GroupBy(x => (x.ProfileId, x.Provider, Kind: x.Kind.ToLowerInvariant()))
            .Select(g =>
            {
                var latest = g.OrderBy(x => x.FetchedAt).Last();
                return AnalyzeWindow(g.Key.ProfileId, latest.AccountName, g.Key.Provider, latest.Kind, g.ToList(), maxSegmentDuration, english);
            })
            .ToList();

        for (var i = 0; i < analyses.Count; i++)
        {
            if (CanForecastWindow(analyses[i].Provider, analyses[i].Kind)) continue;
            analyses[i] = analyses[i] with
            {
                ActiveWorkRemaining = null,
                EffectiveForecastBurnRatePerHour = null,
                ForecastSource = ForecastSource.None,
                Confidence = ForecastConfidence.None,
                Explanation = english
                    ? "A separate short-window work-time forecast is not available for Codex."
                    : "Отдельный прогноз времени работы по короткому окну Codex недоступен."
            };
        }

        var ownForecasts = analyses
            .Where(x => x.ForecastSource is ForecastSource.RecentAccount or ForecastSource.HistoricalAccount &&
                        x.EffectiveForecastBurnRatePerHour is > 0.05)
            .ToList();

        for (var i = 0; i < analyses.Count; i++)
        {
            var target = analyses[i];
            if (target.ForecastSource != ForecastSource.None || target.CurrentPercentLeft <= 0 ||
                !CanForecastWindow(target.Provider, target.Kind))
                continue;

            var cohort = ownForecasts.Where(x =>
                x.ProfileId != target.ProfileId &&
                x.Provider == target.Provider &&
                GetForecastCohortKey(x.Kind) == GetForecastCohortKey(target.Kind)).ToList();

            var targetPlan = normalizedPlans?.GetValueOrDefault(target.ProfileId) ?? "";
            if (!string.IsNullOrWhiteSpace(targetPlan))
            {
                var samePlan = cohort.Where(x =>
                    string.Equals(normalizedPlans?.GetValueOrDefault(x.ProfileId), targetPlan, StringComparison.OrdinalIgnoreCase)).ToList();
                if (samePlan.Select(x => x.ProfileId).Distinct().Count() >= minimumProviderCohortAccounts)
                    cohort = samePlan;
            }

            if (cohort.Select(x => x.ProfileId).Distinct().Count() < minimumProviderCohortAccounts)
                continue;

            var rates = cohort.Select(x => x.EffectiveForecastBurnRatePerHour!.Value).OrderBy(x => x).ToList();
            var middle = rates.Count / 2;
            var providerRate = rates.Count % 2 == 0 ? (rates[middle - 1] + rates[middle]) / 2.0 : rates[middle];
            var remaining = TimeSpan.FromHours(Math.Min(target.CurrentPercentLeft / providerRate, 2400.0));
            var explanation = FormatForecastExplanation(
                ForecastSource.ProviderEstimate,
                target.Provider,
                target.FriendlyKind,
                cohort.Sum(x => x.ForecastIntervalCount),
                cohort.Sum(x => x.ForecastActiveDurationSeconds),
                providerRate,
                english);

            analyses[i] = target with
            {
                ActiveWorkRemaining = remaining,
                Confidence = ForecastConfidence.Low,
                Explanation = explanation,
                EffectiveForecastBurnRatePerHour = providerRate,
                ForecastSource = ForecastSource.ProviderEstimate,
                ForecastIntervalCount = cohort.Sum(x => x.ForecastIntervalCount),
                ForecastActiveDurationSeconds = cohort.Sum(x => x.ForecastActiveDurationSeconds)
            };
        }

        return analyses;
    }

    public static string GetForecastCohortKey(string kind)
    {
        var lower = kind.ToLowerInvariant();
        var family = lower.Contains("gemini") ? "gemini" :
            lower.Contains("claude") ? "claude" :
            lower.Contains("gpt") || lower.Contains("openai") ? "openai" : "generic";
        return $"{family}:{GetWindowTier(kind)}";
    }

    public static string FormatForecastExplanation(
        ForecastSource source,
        AccountProvider provider,
        string friendlyKind,
        int intervalCount,
        double activeDurationSeconds,
        double? burnRatePerHour,
        bool english = true)
    {
        var minutes = (int)Math.Max(1, Math.Round(activeDurationSeconds / 60.0));
        var rate = burnRatePerHour.HasValue ? $" {burnRatePerHour.Value:0.#}% / active hour." : "";
        return source switch
        {
            ForecastSource.RecentAccount => english
                ? $"Based on this account's recent {friendlyKind} usage: {intervalCount} consuming {(intervalCount == 1 ? "interval" : "intervals")} covering {minutes} minutes of active work.{rate}"
                : $"На основе недавней истории {friendlyKind} этого аккаунта: {intervalCount} интервалов потребления, {minutes} минут активной работы. Типичный расход: {burnRatePerHour:0.#}% / активный час.",
            ForecastSource.HistoricalAccount => english
                ? $"Based on this account's typical historical {friendlyKind} usage.{rate}"
                : $"На основе средней исторической скорости расхода {friendlyKind} этого аккаунта. Типичный расход: {burnRatePerHour:0.#}% / активный час.",
            ForecastSource.ProviderEstimate => english
                ? $"Estimated from typical {GetProviderForecastName(provider)} usage. This account does not have enough history yet.{rate}"
                : $"Оценка по типичному использованию {GetProviderForecastName(provider)}. Для этого аккаунта пока недостаточно собственной истории. Типичный расход: {burnRatePerHour:0.#}% / активный час.",
            _ => english ? "Not enough activity data" : "Недостаточно данных об активности"
        };
    }

    private static string GetProviderForecastName(AccountProvider provider) => provider switch
    {
        AccountProvider.Antigravity => "Google AI",
        AccountProvider.Claude => "Claude",
        AccountProvider.Codex => "Codex",
        _ => provider.ToString()
    };

    public static string FormatActiveWorkRemaining(TimeSpan? span, bool english = true)
    {
        if (span is null) return english ? "Not enough data" : "Недостаточно данных";
        var totalSeconds = span.Value.TotalSeconds;
        if (totalSeconds <= 0) return english ? "Not enough data" : "Недостаточно данных";
        if (totalSeconds < 60.0) return english ? "< 1m" : "< 1м";

        var totalMinutes = (int)Math.Max(1, Math.Round(totalSeconds / 60.0));
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;

        if (hours >= 48)
        {
            var days = hours / 24;
            var remHours = hours % 24;
            return english ? $"~{days}d {remHours}h" : $"~{days}д {remHours}ч";
        }

        if (hours > 0)
        {
            return english ? $"~{hours}h {minutes:00}m" : $"~{hours}ч {minutes:00}м";
        }

        return english ? $"~{minutes}m" : $"~{minutes}м";
    }

    public static string FormatCardActiveWorkRemaining(TimeSpan? span, bool english = true)
    {
        if (span is null) return english ? "Full: Not enough data" : "Полный лимит: недостаточно данных";
        var totalSeconds = span.Value.TotalSeconds;
        if (totalSeconds <= 0) return english ? "Full: Not enough data" : "Полный лимит: недостаточно данных";
        if (totalSeconds < 60.0) return english ? "<1m full-limit work" : "<1 мин работы (полный лимит)";

        var totalMinutes = (int)Math.Max(1, Math.Round(totalSeconds / 60.0));
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;

        if (hours >= 48)
        {
            var days = hours / 24;
            var remHours = hours % 24;
            return english
                ? (remHours > 0 ? $"~{days}d {remHours}h full-limit work" : $"~{days}d full-limit work")
                : (remHours > 0 ? $"~{days}д {remHours}ч работы (полный лимит)" : $"~{days}д работы (полный лимит)");
        }

        if (hours > 0)
        {
            return english
                ? (minutes > 0 ? $"~{hours}h {minutes}m full-limit work" : $"~{hours}h full-limit work")
                : (minutes > 0 ? $"~{hours}ч {minutes}мин работы (полный лимит)" : $"~{hours}ч работы (полный лимит)");
        }

        return english
            ? $"~{minutes}m full-limit work"
            : $"~{minutes} мин работы (полный лимит)";
    }

    public static string FormatActiveWorkTooltip(
        TimeSpan? span,
        ForecastConfidence confidence,
        string? explanation = null,
        bool english = true,
        string? shortWindowInfo = null)
    {
        if (span is null || confidence is ForecastConfidence.None or ForecastConfidence.Low || span.Value.TotalSeconds <= 0)
        {
            return english
                ? "Not enough consuming intervals or activity data to estimate active work remaining."
                : "Недостаточно интервалов расхода или данных об активности для оценки оставшегося времени работы.";
        }

        string primaryExplanation;
        if (!string.IsNullOrWhiteSpace(explanation) &&
            !explanation.StartsWith("Not enough", StringComparison.OrdinalIgnoreCase) &&
            !explanation.StartsWith("Недостаточно", StringComparison.OrdinalIgnoreCase))
        {
            primaryExplanation = explanation;
        }
        else
        {
            var totalMin = (int)Math.Max(1, Math.Round(span.Value.TotalMinutes));
            primaryExplanation = english
                ? $"Estimated ~{totalMin} minutes of active work remaining based on recent usage."
                : $"Оценка: осталось ~{totalMin} мин активной работы на основе недавнего расхода.";
        }

        if (!string.IsNullOrWhiteSpace(shortWindowInfo))
        {
            return $"{primaryExplanation}\n{shortWindowInfo}";
        }

        return primaryExplanation;
    }

    public static string FormatNextReset(DateTimeOffset? resetAt, DateTimeOffset now, bool english = true)
    {
        if (resetAt is null || resetAt.Value <= now) return "—";
        var diff = resetAt.Value - now;
        var totalMinutes = (int)Math.Round(diff.TotalMinutes);
        if (totalMinutes <= 0) return english ? "< 1m" : "< 1м";

        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;

        if (hours >= 24)
        {
            var days = hours / 24;
            var remHours = hours % 24;
            return english ? $"in {days}d {remHours}h" : $"через {days}д {remHours}ч";
        }

        if (hours > 0)
        {
            return english ? $"in {hours}h {minutes:00}m" : $"через {hours}ч {minutes:00}м";
        }

        return english ? $"in {minutes}m" : $"через {minutes}м";
    }

    public static string FormatConfidence(ForecastConfidence confidence, bool english = true) => confidence switch
    {
        ForecastConfidence.High => english ? "High" : "Высокая",
        ForecastConfidence.Medium => english ? "Medium" : "Средняя",
        ForecastConfidence.Low => english ? "Low" : "Низкая",
        _ => "—"
    };

    public static string FormatBurnRate(double? ratePerHour, bool english = true)
    {
        if (ratePerHour is null || ratePerHour.Value <= 0.01) return "—";
        return english ? $"{ratePerHour.Value:0.#}%/h" : $"{ratePerHour.Value:0.#}%/ч";
    }

    public static AnalyticsCalculationResult Calculate(
        IReadOnlyList<QuotaHistoryPoint> rawPoints,
        string range,
        AccountProvider? providerFilter,
        string selectedAccount,
        IReadOnlySet<string>? uncheckedWindows,
        DateTimeOffset from,
        DateTimeOffset now,
        bool english = true,
        TimeSpan? maxSegmentDuration = null,
        string chartMode = "full",
        IReadOnlyList<QuotaHistoryPoint>? forecastPoints = null)
    {
        var allText = english ? "All" : "Все";
        var distinctAccounts = rawPoints.Select(x => x.AccountName).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().OrderBy(x => x).ToList();
        var availableAccounts = new List<string> { allText };
        availableAccounts.AddRange(distinctAccounts);

        var distinctWindows = rawPoints.Select(x => GetFriendlyWindow(x.Kind, english)).Distinct().OrderBy(x => x).ToList();

        // 1. Filter raw points
        var filtered = rawPoints.AsEnumerable();

        if (providerFilter.HasValue)
        {
            filtered = filtered.Where(x => x.Provider == providerFilter.Value);
        }

        var isSingleAccount = !string.IsNullOrWhiteSpace(selectedAccount)
            && !selectedAccount.Equals(allText, StringComparison.OrdinalIgnoreCase)
            && !selectedAccount.Equals("All", StringComparison.OrdinalIgnoreCase)
            && !selectedAccount.Equals("Все", StringComparison.OrdinalIgnoreCase);

        if (isSingleAccount)
        {
            filtered = filtered.Where(x => x.AccountName.Equals(selectedAccount, StringComparison.OrdinalIgnoreCase));
        }

        if (uncheckedWindows is not null && uncheckedWindows.Count > 0 && chartMode == "all")
        {
            filtered = filtered.Where(x => !uncheckedWindows.Contains(GetFriendlyWindow(x.Kind, english)));
        }

        var pointsList = filtered.OrderBy(x => x.FetchedAt).ToList();

        if (pointsList.Count == 0)
        {
            var notAvail = english ? "Not available" : "Недоступно";
            var emptyKpis = new AnalyticsKpisData(
                notAvail,
                notAvail,
                english ? "Not enough activity data" : "Недостаточно данных",
                english ? "Not enough activity data" : "Недостаточно данных",
                "—",
                "—",
                "—",
                english ? "Not enough data" : "Недостаточно данных",
                "—",
                "—",
                "—",
                ForecastConfidence.None,
                "—",
                "—",
                "0",
                "—");
            return new AnalyticsCalculationResult(
                false,
                emptyKpis,
                [],
                new AnalyticsTimeLabelsData("", "", "", "", ""),
                availableAccounts,
                distinctWindows,
                []);
        }

        // 2. Canonical per-account/per-window forecasts. Build the provider cohort
        // before applying the account UI filter so a new account can receive an
        // explicitly marked provider estimate without contaminating own history.
        var forecastUniverse = (forecastPoints ?? rawPoints).AsEnumerable();
        if (providerFilter.HasValue)
            forecastUniverse = forecastUniverse.Where(x => x.Provider == providerFilter.Value);

        var forecastAnalyses = AnalyzeForecasts(forecastUniverse.OrderBy(x => x.FetchedAt).ToList(), null, maxSegmentDuration, english);
        var forecastByWindow = forecastAnalyses.ToDictionary(x => (x.ProfileId, x.Kind.ToLowerInvariant()));
        var periodAnalyses = pointsList
            .GroupBy(x => (x.ProfileId, x.Provider, Kind: x.Kind.ToLowerInvariant()))
            .Select(g =>
            {
                var latest = g.OrderBy(x => x.FetchedAt).Last();
                var period = AnalyzeWindow(g.Key.ProfileId, latest.AccountName, g.Key.Provider, latest.Kind, g.ToList(), maxSegmentDuration, english);
                if (!forecastByWindow.TryGetValue((period.ProfileId, period.Kind.ToLowerInvariant()), out var forecast))
                    return period;
                return period with
                {
                    TypicalBurnRatePerHour = forecast.TypicalBurnRatePerHour,
                    RecentBurnRatePerHour = forecast.RecentBurnRatePerHour,
                    ActiveWorkRemaining = forecast.ActiveWorkRemaining,
                    Confidence = forecast.Confidence,
                    Explanation = forecast.Explanation,
                    EffectiveForecastBurnRatePerHour = forecast.EffectiveForecastBurnRatePerHour,
                    ForecastSource = forecast.ForecastSource,
                    ForecastIntervalCount = forecast.ForecastIntervalCount,
                    ForecastActiveDurationSeconds = forecast.ForecastActiveDurationSeconds
                };
            });
        var analyses = periodAnalyses
            .Where(a => !isSingleAccount || a.AccountName.Equals(selectedAccount, StringComparison.OrdinalIgnoreCase))
            .Where(a => uncheckedWindows is null || uncheckedWindows.Count == 0 || chartMode != "all" ||
                        !uncheckedWindows.Contains(GetFriendlyWindow(a.Kind, english)))
            .ToList();

        // 3. Dual KPI Computation (5h vs Full Limit)
        var notAvailableText = english ? "Not available" : "Недоступно";

        // Group analyses by profile
        var profileAnalyses = analyses.GroupBy(a => a.ProfileId).ToList();

        // 3a. Short / 5h Analyses
        var shortAnalyses = new List<WindowActiveBurnAnalysis>();
        foreach (var pa in profileAnalyses)
        {
            var provider = pa.FirstOrDefault()?.Provider;
            var canonicalShortKind = GetCanonicalShortLimitWindow(pa.Select(x => x.Kind), provider);
            var match = pa.FirstOrDefault(x => string.Equals(x.Kind, canonicalShortKind, StringComparison.OrdinalIgnoreCase));
            if (match is not null) shortAnalyses.Add(match);
        }
        double ObservedConsumption(WindowActiveBurnAnalysis analysis) => ExtractActiveSegments(
                pointsList.Where(x => x.ProfileId == analysis.ProfileId &&
                                      string.Equals(x.Kind, analysis.Kind, StringComparison.OrdinalIgnoreCase)).ToList(),
                maxSegmentDuration)
            .Sum(x => x.ConsumedPercent);
        string quota5hUsage;
        if (shortAnalyses.Count == 0)
        {
            quota5hUsage = notAvailableText;
        }
        else if (isSingleAccount)
        {
            quota5hUsage = $"{ObservedConsumption(shortAnalyses[0]):0.#}%";
        }
        else
        {
            var sum5h = shortAnalyses.Sum(ObservedConsumption);
            quota5hUsage = $"{sum5h:0.#}%";
        }

        // 3b. Full Limit Analyses
        var fullAnalyses = new List<WindowActiveBurnAnalysis>();
        foreach (var pa in profileAnalyses)
        {
            var kinds = pa.Select(x => x.Kind).Where(x => !IsShortQuotaWindow(x)).Distinct();
            var prov = pa.FirstOrDefault()?.Provider;
            var canonicalFullKind = GetCanonicalFullLimitWindow(kinds, prov);
            var match = pa.FirstOrDefault(x => x.Kind == canonicalFullKind);
            if (match is not null) fullAnalyses.Add(match);
        }

        string fullLimitUsage;
        if (fullAnalyses.Count == 0)
        {
            fullLimitUsage = notAvailableText;
        }
        else if (isSingleAccount)
        {
            fullLimitUsage = $"{ObservedConsumption(fullAnalyses[0]):0.#}%";
        }
        else
        {
            var sumFull = fullAnalyses.Sum(ObservedConsumption);
            fullLimitUsage = $"{sumFull:0.#}%";
        }

        // 3c. Active Work Remaining Forecasts
        var shortFocusAnalysis = isSingleAccount
            ? shortAnalyses.FirstOrDefault()
            : shortAnalyses.OrderBy(a => a.CurrentPercentLeft).FirstOrDefault();

        var fullFocusAnalysis = isSingleAccount
            ? fullAnalyses.FirstOrDefault()
            : fullAnalyses.OrderBy(a => a.CurrentPercentLeft).FirstOrDefault();

        string quota5hActiveWorkRemaining;
        if (shortAnalyses.Count == 0)
        {
            quota5hActiveWorkRemaining = notAvailableText;
        }
        else if (shortFocusAnalysis?.ActiveWorkRemaining is not null)
        {
            quota5hActiveWorkRemaining = FormatActiveWorkRemaining(shortFocusAnalysis.ActiveWorkRemaining, english);
        }
        else
        {
            quota5hActiveWorkRemaining = english ? "Not enough activity data" : "Недостаточно данных";
        }

        string fullLimitActiveWorkRemaining;
        if (fullAnalyses.Count == 0)
        {
            fullLimitActiveWorkRemaining = notAvailableText;
        }
        else if (fullFocusAnalysis?.ActiveWorkRemaining is not null)
        {
            fullLimitActiveWorkRemaining = FormatActiveWorkRemaining(fullFocusAnalysis.ActiveWorkRemaining, english);
        }
        else
        {
            fullLimitActiveWorkRemaining = english ? "Not enough activity data" : "Недостаточно данных";
        }

        TimeSpan? UsedActiveWork(IEnumerable<WindowActiveBurnAnalysis> source)
        {
            var totalHours = 0.0;
            var hasEstimate = false;
            foreach (var analysis in source)
            {
                if (analysis.EffectiveForecastBurnRatePerHour is not > 0.05) continue;
                totalHours += ObservedConsumption(analysis) / analysis.EffectiveForecastBurnRatePerHour.Value;
                hasEstimate = true;
            }
            return hasEstimate && totalHours > 0 ? TimeSpan.FromHours(totalHours) : null;
        }

        static TimeSpan? FullQuotaWork(WindowActiveBurnAnalysis? analysis) =>
            analysis?.EffectiveForecastBurnRatePerHour is > 0.05
                ? TimeSpan.FromHours(Math.Min(100.0 / analysis.EffectiveForecastBurnRatePerHour.Value, 2400.0))
                : null;

        string CompactWork(TimeSpan? value, bool includeFullQuota = false)
        {
            if (value is null) return "—";
            var formatted = FormatActiveWorkRemaining(value, english).Replace("~", "≈");
            return includeFullQuota ? $"100% {formatted}" : formatted;
        }

        var quota5hUsedActiveWork = CompactWork(UsedActiveWork(shortAnalyses));
        var fullLimitUsedActiveWork = CompactWork(UsedActiveWork(fullAnalyses));
        var quota5hFullQuotaWork = CompactWork(FullQuotaWork(shortFocusAnalysis), includeFullQuota: true);
        var fullLimitFullQuotaWork = CompactWork(FullQuotaWork(fullFocusAnalysis), includeFullQuota: true);

        // 3d. Additional forecast details for selected account panel
        var focusAnalysis = fullFocusAnalysis ?? shortFocusAnalysis ?? analyses.FirstOrDefault();

        var latestPoints = pointsList.GroupBy(x => (x.ProfileId, x.Kind)).Select(g => g.OrderBy(x => x.FetchedAt).Last()).ToList();
        var lowestQuotaVal = latestPoints.Count > 0 ? latestPoints.Min(x => x.PercentLeft) : 0.0;
        var lowestQuotaNow = $"{lowestQuotaVal:0.#}%";

        var upcomingResets = latestPoints.Where(x => x.ResetAt.HasValue && x.ResetAt.Value > now).Select(x => x.ResetAt!.Value).OrderBy(x => x).ToList();
        var nextResetText = upcomingResets.Count > 0 ? FormatNextReset(upcomingResets[0], now, english) : "—";

        var activeBurnRateText = focusAnalysis?.TypicalBurnRatePerHour is not null
            ? FormatBurnRate(focusAnalysis.TypicalBurnRatePerHour, english)
            : "—";

        var activeWorkRemainingText = FormatActiveWorkRemaining(focusAnalysis?.ActiveWorkRemaining, english);
        var typicalBurnRateText = FormatBurnRate(focusAnalysis?.TypicalBurnRatePerHour, english);
        var recentBurnRateText = FormatBurnRate(focusAnalysis?.RecentBurnRatePerHour, english);
        var confidenceText = FormatConfidence(focusAnalysis?.Confidence ?? ForecastConfidence.None, english);
        var confidenceLevel = focusAnalysis?.Confidence ?? ForecastConfidence.None;

        var avgRemaining = $"{pointsList.Average(x => x.PercentLeft):0.#}%";
        var minRemaining = $"{pointsList.Min(x => x.PercentLeft):0.#}%";
        var totalSnapshots = pointsList.Select(x => x.FetchedAt).Distinct().Count().ToString();
        var totalConsumedInPeriod = focusAnalysis is null ? 0.0 : ObservedConsumption(focusAnalysis);
        var consumptionInPeriod = totalConsumedInPeriod > 0
            ? (english ? $"{totalConsumedInPeriod:0.#}% used in period" : $"{totalConsumedInPeriod:0.#}% за период")
            : (english ? "0% in period" : "0% за период");

        var kpis = new AnalyticsKpisData(
            quota5hUsage,
            fullLimitUsage,
            quota5hActiveWorkRemaining,
            fullLimitActiveWorkRemaining,
            nextResetText,
            lowestQuotaNow,
            activeBurnRateText,
            activeWorkRemainingText,
            typicalBurnRateText,
            recentBurnRateText,
            confidenceText,
            confidenceLevel,
            avgRemaining,
            minRemaining,
            totalSnapshots,
            consumptionInPeriod,
            fullLimitUsedActiveWork,
            quota5hUsedActiveWork,
            fullLimitFullQuotaWork,
            quota5hFullQuotaWork);

        // 4. Chart Resampling and Coordinate Geometry mapping
        // Apply chart mode filter
        var chartPoints = pointsList.AsEnumerable();
        if (chartMode == "5h")
        {
            var profileShortWindows = pointsList.GroupBy(p => (p.ProfileId, p.Provider))
                .ToDictionary(
                    g => g.Key.ProfileId,
                    g => GetCanonicalShortLimitWindow(g.Select(x => x.Kind), g.Key.Provider));
            chartPoints = chartPoints.Where(p =>
                profileShortWindows.TryGetValue(p.ProfileId, out var sw) &&
                string.Equals(p.Kind, sw, StringComparison.OrdinalIgnoreCase));
        }
        else if (chartMode == "full")
        {
            var profileFullWindows = pointsList.GroupBy(p => (p.ProfileId, p.Provider))
                .ToDictionary(g => g.Key.ProfileId, g => GetCanonicalFullLimitWindow(g.Select(x => x.Kind).Distinct(), g.Key.Provider));
            chartPoints = chartPoints.Where(p => profileFullWindows.TryGetValue(p.ProfileId, out var fw) && p.Kind == fw);
        }

        var chartPointsList = chartPoints.OrderBy(x => x.FetchedAt).ToList();
        var minTime = chartPointsList.Count > 0 ? chartPointsList.Min(x => x.FetchedAt) : pointsList.Min(x => x.FetchedAt);
        var maxTime = chartPointsList.Count > 0 ? chartPointsList.Max(x => x.FetchedAt) : pointsList.Max(x => x.FetchedAt);
        var timeSpanHours = (maxTime - minTime).TotalHours;

        const double chartLeft = 0;
        const double chartRight = 800;
        const double chartTop = 4;
        const double chartBottom = 181;

        var effectiveFrom = range == "all" ? minTime.AddMinutes(-10) : from;
        var totalDuration = Math.Max(60, (now - effectiveFrom).TotalSeconds);

        var bucketSeconds = range switch
        {
            "all" => 21600.0,
            "30d" => 7200.0,
            "7d" => 1800.0,
            _ => 600.0
        };

        var colorPalette = new[] { "#10A37F", "#4285F4", "#D97757", "#A855F7", "#00D2B4", "#F59E0B", "#EC4899", "#3B82F6" };
        int colorIdx = 0;
        var seriesList = new List<AnalyticsSeriesData>();

        List<QuotaHistoryPoint> Resample(IEnumerable<QuotaHistoryPoint> source)
        {
            var resampled = new List<QuotaHistoryPoint>();
            DateTimeOffset? lastBucketTime = null;

            foreach (var point in source.OrderBy(x => x.FetchedAt))
            {
                if (lastBucketTime is null || (point.FetchedAt - lastBucketTime.Value).TotalSeconds >= bucketSeconds)
                {
                    resampled.Add(point);
                    lastBucketTime = point.FetchedAt;
                }
                else
                {
                    resampled[^1] = point;
                }
            }

            return resampled;
        }

        // The unfiltered overview is intentionally compact. One line per provider
        // tracks its lowest remaining quota, which is both more actionable and far
        // easier to scan than a line for every account/window combination.
        var ungroupedSeriesCount = chartPointsList
            .Select(x => (x.ProfileId, Kind: GetFriendlyWindow(x.Kind, english)))
            .Distinct()
            .Count();
        if (providerFilter is null && !isSingleAccount && ungroupedSeriesCount > 3)
        {
            foreach (var providerGroup in chartPointsList.GroupBy(x => x.Provider).OrderBy(x => x.Key))
            {
                var overviewPoints = providerGroup
                    .GroupBy(x => Math.Floor((x.FetchedAt - effectiveFrom).TotalSeconds / bucketSeconds))
                    .Select(bucket => bucket.OrderBy(x => x.PercentLeft).ThenByDescending(x => x.FetchedAt).First())
                    .OrderBy(x => x.FetchedAt)
                    .ToList();
                var seriesColor = providerGroup.Key switch
                {
                    AccountProvider.Codex => "#4285F4",
                    AccountProvider.Claude => "#D97757",
                    AccountProvider.Antigravity => "#A855F7",
                    _ => colorPalette[colorIdx++ % colorPalette.Length]
                };
                var kind = english ? "lowest quota" : "минимальная квота";
                var vmPoints = Resample(overviewPoints).Select(p =>
                {
                    var progress = Math.Clamp((p.FetchedAt - effectiveFrom).TotalSeconds / totalDuration, 0.0, 1.0);
                    var x = chartLeft + progress * (chartRight - chartLeft);
                    var y = chartTop + ((100.0 - Math.Clamp(p.PercentLeft, 0.0, 100.0)) / 100.0) * (chartBottom - chartTop);
                    var formattedTime = p.FetchedAt.ToLocalTime().ToString(timeSpanHours > 48 ? "dd MMM, HH:mm" : "HH:mm");
                    return new AnalyticsPointData(x, y, p.PercentLeft, p.FetchedAt, formattedTime, providerGroup.Key.ToString(), kind, seriesColor);
                }).ToList();

                var title = $"{providerGroup.Key} ({kind})";
                seriesList.Add(new AnalyticsSeriesData(title, title, seriesColor, vmPoints));
            }
        }
        else
        {
            var grouped = chartPointsList.GroupBy(x => (x.ProfileId, x.AccountName, x.Provider, Kind: GetFriendlyWindow(x.Kind, english), x.AccountColor));

            foreach (var g in grouped)
            {
                var seriesColor = AccountVisualColor.For(g.Key.ProfileId, g.Key.Provider);
                colorIdx++;

                var resampled = Resample(g);

                var vmPoints = new List<AnalyticsPointData>();
                foreach (var p in resampled)
                {
                    var progress = Math.Clamp((p.FetchedAt - effectiveFrom).TotalSeconds / totalDuration, 0.0, 1.0);
                    var x = chartLeft + progress * (chartRight - chartLeft);
                    var y = chartTop + ((100.0 - Math.Clamp(p.PercentLeft, 0.0, 100.0)) / 100.0) * (chartBottom - chartTop);
                    var formattedTime = p.FetchedAt.ToLocalTime().ToString(timeSpanHours > 48 ? "dd MMM, HH:mm" : "HH:mm");
                    vmPoints.Add(new AnalyticsPointData(x, y, p.PercentLeft, p.FetchedAt, formattedTime, g.Key.AccountName, g.Key.Kind, seriesColor));
                }

                var seriesTitle = $"{g.Key.AccountName} ({g.Key.Kind})";
                seriesList.Add(new AnalyticsSeriesData(seriesTitle, seriesTitle, seriesColor, vmPoints));
            }
        }

        var format = timeSpanHours > 48 ? "dd MMM" : "HH:mm";
        var timeLabels = new AnalyticsTimeLabelsData(
            effectiveFrom.ToLocalTime().ToString(format),
            (effectiveFrom + TimeSpan.FromSeconds((now - effectiveFrom).TotalSeconds * 0.25)).ToLocalTime().ToString(format),
            (effectiveFrom + TimeSpan.FromSeconds((now - effectiveFrom).TotalSeconds * 0.50)).ToLocalTime().ToString(format),
            (effectiveFrom + TimeSpan.FromSeconds((now - effectiveFrom).TotalSeconds * 0.75)).ToLocalTime().ToString(format),
            now.ToLocalTime().ToString(format));

        return new AnalyticsCalculationResult(
            chartPointsList.Count > 0,
            kpis,
            seriesList,
            timeLabels,
            availableAccounts,
            distinctWindows,
            analyses);
    }
}
