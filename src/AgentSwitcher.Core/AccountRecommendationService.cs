namespace AgentSwitcher.Core;

public enum RecommendationRejectionReason
{
    None,
    DifferentProvider,
    CurrentlyActive,
    ReauthRequired,
    MissingCredentials,
    RateLimited,
    Paused,
    ExcludedBySetting,
    MissingVaultCredentials,
    ShortWindowDepleted,
    NoQuotaData,
    FreeTier
}

public sealed record RecommendationCandidate(
    AccountProfile Profile,
    UsageSnapshot? Usage,
    bool IsEligible,
    RecommendationRejectionReason RejectionReason,
    double ShortWindowPercent,
    double LongWindowPercent,
    double? HoursUntilReset,
    double ExpiringQuotaOpportunity,
    string WindowName,
    DateTimeOffset? ResetAt)
{
    public string FormatExplanation(bool english = false)
    {
        if (!IsEligible)
        {
            return RejectionReason switch
            {
                RecommendationRejectionReason.FreeTier =>
                    english ? "Free accounts are not used for automatic recommendations." : "Бесплатные аккаунты не используются для автоматических рекомендаций.",
                RecommendationRejectionReason.ExcludedBySetting =>
                    english ? "Excluded from Auto-Failover" : "Исключён из авто-переключения",
                RecommendationRejectionReason.Paused =>
                    english ? "Account is paused" : "Аккаунт приостановлен",
                RecommendationRejectionReason.ShortWindowDepleted =>
                    english ? "Short-term (5h) quota is exhausted" : "Исчерпан краткосрочный лимит (5ч)",
                RecommendationRejectionReason.RateLimited =>
                    english ? "Rate limit reached" : "Лимит исчерпан",
                RecommendationRejectionReason.ReauthRequired =>
                    english ? "Sign-in required" : "Требуется вход",
                RecommendationRejectionReason.MissingCredentials =>
                    english ? "Missing credentials" : "Отсутствуют учётные данные",
                RecommendationRejectionReason.MissingVaultCredentials =>
                    english ? "Credentials not found in vault" : "Учётные данные не найдены в хранилище",
                RecommendationRejectionReason.CurrentlyActive =>
                    english ? "Currently active account" : "Текущий активный аккаунт",
                _ => english ? "Ineligible" : "Недоступен"
            };
        }

        var winLabel = string.IsNullOrWhiteSpace(WindowName) ? (english ? "quota" : "лимит") : WindowName;
        if (HoursUntilReset.HasValue && HoursUntilReset.Value > 0 && ResetAt.HasValue)
        {
            var hours = Math.Max(1, (int)Math.Round(HoursUntilReset.Value));
            return english
                ? $"{LongWindowPercent:0}% {winLabel} quota remains and resets in {hours}h"
                : $"Осталось {LongWindowPercent:0}% ({winLabel}), сброс через {hours}ч";
        }

        return english
            ? $"{LongWindowPercent:0}% {winLabel} quota available"
            : $"Доступно {LongWindowPercent:0}% ({winLabel})";
    }
}

public sealed record RecommendationResult(
    AccountProvider Provider,
    RecommendationCandidate? RecommendedCandidate,
    IReadOnlyList<RecommendationCandidate> AllCandidates,
    string ExplanationEn,
    string ExplanationRu)
{
    public string GetExplanation(bool english = false) => english ? ExplanationEn : ExplanationRu;
    public bool HasRecommendation => RecommendedCandidate is not null;
}

public interface IAccountRecommendationEngine
{
    RecommendationResult Evaluate(
        AccountProvider provider,
        IReadOnlyList<AccountProfile> profiles,
        IReadOnlyDictionary<Guid, UsageSnapshot?> usages,
        IReadOnlySet<Guid>? vaultProfileIds = null,
        DateTimeOffset? now = null);
}

public static class AccountRecommendationEngine
{
    public static bool IsShortBlockingWindow(QuotaWindow window)
    {
        if (window.WindowSeconds is > 0 and <= 86400) return true;
        var k = window.Kind.ToLowerInvariant();
        return k.Contains("5h") || k.Contains("five_hour") || k.Contains("5_hour") || k.Contains("5 ч") || k.Contains("5ч");
    }

    public static bool IsLongReplenishmentWindow(QuotaWindow window)
    {
        if (window.WindowSeconds is > 86400) return true;
        var k = window.Kind.ToLowerInvariant();
        return k.Contains("weekly") || k.Contains("7d") || k.Contains("30d") || k.Contains("seven_day") || k.Contains("monthly") || k.Contains("неделя");
    }

    public static RecommendationResult Evaluate(
        AccountProvider provider,
        IReadOnlyList<AccountProfile> profiles,
        IReadOnlyDictionary<Guid, UsageSnapshot?> usages,
        IReadOnlySet<Guid>? vaultProfileIds = null,
        DateTimeOffset? now = null)
    {
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var candidateEvaluations = new List<RecommendationCandidate>();

        foreach (var profile in profiles.Where(x => x.Provider == provider))
        {
            var usage = usages.GetValueOrDefault(profile.Id);
            var inVault = vaultProfileIds is null || vaultProfileIds.Contains(profile.Id);

            if (profile.IsActive)
            {
                candidateEvaluations.Add(new RecommendationCandidate(
                    profile, usage, false, RecommendationRejectionReason.CurrentlyActive, 0, 0, null, 0, "", null));
                continue;
            }

            if (profile.IsExcludedFromAutoFailover())
            {
                candidateEvaluations.Add(new RecommendationCandidate(
                    profile, usage, false, RecommendationRejectionReason.ExcludedBySetting, 0, 0, null, 0, "", null));
                continue;
            }

            if (profile.IsPaused || profile.Status == AccountStatus.Paused)
            {
                candidateEvaluations.Add(new RecommendationCandidate(
                    profile, usage, false, RecommendationRejectionReason.Paused, 0, 0, null, 0, "", null));
                continue;
            }

            if (profile.Status == AccountStatus.ReauthRequired)
            {
                candidateEvaluations.Add(new RecommendationCandidate(
                    profile, usage, false, RecommendationRejectionReason.ReauthRequired, 0, 0, null, 0, "", null));
                continue;
            }

            if (profile.Status == AccountStatus.MissingCredentials)
            {
                candidateEvaluations.Add(new RecommendationCandidate(
                    profile, usage, false, RecommendationRejectionReason.MissingCredentials, 0, 0, null, 0, "", null));
                continue;
            }

            if (profile.Status == AccountStatus.RateLimited)
            {
                candidateEvaluations.Add(new RecommendationCandidate(
                    profile, usage, false, RecommendationRejectionReason.RateLimited, 0, 0, null, 0, "", null));
                continue;
            }

            if (!inVault)
            {
                candidateEvaluations.Add(new RecommendationCandidate(
                    profile, usage, false, RecommendationRejectionReason.MissingVaultCredentials, 0, 0, null, 0, "", null));
                continue;
            }

            var windows = usage?.Windows ?? Array.Empty<QuotaWindow>();

            var shortWindows = windows.Where(IsShortBlockingWindow).ToList();
            var shortPercent = shortWindows.Count > 0
                ? shortWindows.Where(x => x.PercentLeft.HasValue).Select(x => x.PercentLeft!.Value).DefaultIfEmpty(100.0).Min()
                : (windows.Count > 0 ? (windows.FirstOrDefault()?.PercentLeft ?? 100.0) : 100.0);

            // Find long window (e.g. weekly or monthly)
            var longWindow = windows.FirstOrDefault(IsLongReplenishmentWindow) ?? windows.FirstOrDefault();

            var longPercent = longWindow?.PercentLeft ?? shortPercent;
            var windowName = longWindow?.Kind ?? "weekly";
            var resetAt = longWindow?.ResetAt;

            // Canonical Plan Tier check: Free tier accounts are ineligible for automatic recommendation
            var rawPlan = AccountPlanMapper.ExtractPlan(profile, usage);
            var planPresentation = AccountPlanMapper.GetPresentation(rawPlan, provider);

            if (planPresentation.IsFreeTier)
            {
                candidateEvaluations.Add(new RecommendationCandidate(
                    profile,
                    usage,
                    false,
                    RecommendationRejectionReason.FreeTier,
                    shortPercent,
                    longPercent,
                    null,
                    0,
                    windowName,
                    resetAt));
                continue;
            }

            if (shortPercent <= 0.0)
            {
                candidateEvaluations.Add(new RecommendationCandidate(
                    profile, usage, false, RecommendationRejectionReason.ShortWindowDepleted, shortPercent, 0, null, 0, "", null));
                continue;
            }

            if (AccountStatusMapper.IsQuotaExhausted(profile.Provider, usage, currentTime))
            {
                candidateEvaluations.Add(new RecommendationCandidate(
                    profile, usage, false, RecommendationRejectionReason.RateLimited, shortPercent, longPercent, null, 0, "", null));
                continue;
            }

            double hoursUntilReset;
            if (resetAt.HasValue)
            {
                var rawHours = (resetAt.Value - currentTime).TotalHours;
                hoursUntilReset = rawHours <= 0 ? 0.5 : Math.Max(0.5, rawHours);
            }
            else
            {
                var durationSeconds = longWindow?.WindowSeconds ?? (604800.0);
                hoursUntilReset = Math.Max(1.0, durationSeconds / 3600.0);
            }

            var expiringQuotaOpportunity = longPercent / hoursUntilReset;

            candidateEvaluations.Add(new RecommendationCandidate(
                profile,
                usage,
                true,
                RecommendationRejectionReason.None,
                shortPercent,
                longPercent,
                hoursUntilReset,
                expiringQuotaOpportunity,
                windowName,
                resetAt));
        }

        var eligible = candidateEvaluations
            .Where(x => x.IsEligible)
            .OrderByDescending(x => x.ExpiringQuotaOpportunity)
            .ThenByDescending(x => x.LongWindowPercent)
            .ThenByDescending(x => x.ShortWindowPercent)
            .ThenBy(x => x.Profile.LastUsedAt ?? DateTimeOffset.MinValue)
            .ToList();

        var recommended = eligible.FirstOrDefault();

        string explanationEn;
        string explanationRu;

        if (recommended is not null)
        {
            var winLabel = string.IsNullOrWhiteSpace(recommended.WindowName) ? "weekly" : recommended.WindowName;
            if (recommended.HoursUntilReset.HasValue && recommended.ResetAt.HasValue)
            {
                var hours = Math.Max(1, (int)Math.Round(recommended.HoursUntilReset.Value));
                explanationEn = $"Recommended {recommended.Profile.DisplayName}: {recommended.LongWindowPercent:0}% {winLabel} quota remains and resets in {hours}h.";
                explanationRu = $"Рекомендован {recommended.Profile.DisplayName}: осталось {recommended.LongWindowPercent:0}% ({winLabel}), сброс через {hours}ч.";
            }
            else
            {
                explanationEn = $"Recommended {recommended.Profile.DisplayName}: {recommended.LongWindowPercent:0}% {winLabel} quota available.";
                explanationRu = $"Рекомендован {recommended.Profile.DisplayName}: доступно {recommended.LongWindowPercent:0}% ({winLabel}).";
            }
        }
        else
        {
            var otherCandidates = candidateEvaluations.Where(c => c.RejectionReason != RecommendationRejectionReason.CurrentlyActive).ToList();
            if (otherCandidates.Count > 0 && otherCandidates.All(c => c.RejectionReason == RecommendationRejectionReason.Paused))
            {
                explanationEn = $"No eligible fallback account: all other {provider} accounts are paused.";
                explanationRu = $"Нет подходящего резерва: все остальные аккаунты {provider} приостановлены.";
            }
            else if (otherCandidates.Count > 0 && otherCandidates.All(c => c.RejectionReason == RecommendationRejectionReason.ExcludedBySetting))
            {
                explanationEn = $"No eligible fallback account: all other {provider} accounts are excluded from Auto-Failover.";
                explanationRu = $"Нет подходящего резерва: все остальные аккаунты {provider} исключены из авто-переключения.";
            }
            else if (otherCandidates.Count > 0 && otherCandidates.All(c => c.RejectionReason == RecommendationRejectionReason.FreeTier))
            {
                explanationEn = $"No eligible fallback account: free {provider} accounts are not used for automatic recommendations.";
                explanationRu = $"Нет подходящего резерва: бесплатные аккаунты {provider} не используются для автоматических рекомендаций.";
            }
            else if (otherCandidates.Count > 0 && otherCandidates.All(c => c.RejectionReason is RecommendationRejectionReason.ShortWindowDepleted or RecommendationRejectionReason.RateLimited))
            {
                explanationEn = $"No eligible fallback account: all {provider} accounts have exhausted their quota.";
                explanationRu = $"Нет подходящего резерва: у всех аккаунтов {provider} исчерпан лимит.";
            }
            else if (otherCandidates.Count > 0 && otherCandidates.All(c => c.RejectionReason is RecommendationRejectionReason.ReauthRequired or RecommendationRejectionReason.MissingCredentials or RecommendationRejectionReason.MissingVaultCredentials))
            {
                explanationEn = $"No eligible fallback account: sign-in required for other {provider} accounts.";
                explanationRu = $"Нет подходящего резерва: для остальных аккаунтов {provider} требуется вход.";
            }
            else
            {
                explanationEn = $"No eligible {provider} accounts available for recommendation.";
                explanationRu = $"Нет доступных аккаунтов {provider} для рекомендации.";
            }
        }

        return new RecommendationResult(
            provider,
            recommended,
            candidateEvaluations,
            explanationEn,
            explanationRu);
    }
}
