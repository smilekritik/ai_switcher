using AgentSwitcher.Core;

namespace AgentSwitcher.App;

public static class AccountOrdering
{
    public static IOrderedEnumerable<AccountRowViewModel> Sort(IEnumerable<AccountRowViewModel> rows, string mode)
    {
        var names = StringComparer.CurrentCultureIgnoreCase;
        if (mode == AccountSortModes.Name)
            return rows.OrderBy(x => x.Profile.DisplayName, names).ThenBy(x => x.Profile.Id);

        var ordered = mode switch
        {
            AccountSortModes.Recent => rows.OrderByDescending(x => x.Profile.LastUsedAt),
            AccountSortModes.ActiveFirst => rows.OrderByDescending(x => x.IsCurrentlyUsed)
                .ThenByDescending(x => x.CandidateInfo?.IsEligible == true)
                .ThenByDescending(x => x.RecommendationScore),
            AccountSortModes.Weekly => rows.OrderByDescending(x => QuotaKey(x, weeklyFirst: true)),
            _ => rows.OrderByDescending(x => QuotaKey(x, weeklyFirst: false))
        };
        return ordered.ThenBy(x => x.Profile.DisplayName, names).ThenBy(x => x.Profile.Id);
    }

    private static (int Available, double? Primary, double? Secondary) QuotaKey(AccountRowViewModel row, bool weeklyFirst)
    {
        // Pair limits within one model family, even when the tray hides some meters.
        var quotas = row.AllQuotas;
        var shortLimit = quotas.FirstOrDefault(q => AnalyticsDataCalculator.IsShortQuotaWindow(q.Kind)
            || q.Window.WindowSeconds == 18_000);
        var weekly = quotas.FirstOrDefault(q => (q.Window.WindowSeconds == 604_800
            || AnalyticsDataCalculator.GetWindowTier(q.Kind) == 3 || q.Kind.Equals("seven_day", StringComparison.OrdinalIgnoreCase))
            && (row.Profile.Provider != AccountProvider.Antigravity || shortLimit is null
                || row.Profile.GetTrayQuotaGroup(q.Kind) == row.Profile.GetTrayQuotaGroup(shortLimit.Kind)));
        var hours = shortLimit?.PercentLeft;
        var week = weekly?.PercentLeft;
        if (weeklyFirst) return (week > 0 ? 1 : 0, week, hours);
        var available = (hours, week) switch
        {
            (> 0, > 0) => 4,
            (> 0, null) or (null, > 0) => 3,
            (0, > 0) => 2,
            (0, _) or (_, 0) => 1,
            _ => 0
        };
        return (available, hours, week);
    }
}
