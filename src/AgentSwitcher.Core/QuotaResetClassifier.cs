namespace AgentSwitcher.Core;

public enum QuotaResetKind
{
    None,
    // The window refilled at (or after) the reset time the provider announced.
    Scheduled,
    // The window refilled while its announced reset was still well in the future: a free reset
    // granted by the provider (a global reset, or a saved reset that was redeemed).
    Unscheduled
}

public sealed record ResetCredit(string Id, string Title, string Description, DateTimeOffset? GrantedAt, DateTimeOffset? ExpiresAt);

// Code mirrors the backend: reset, nothing_to_reset, no_credit, already_redeemed.
public sealed record ResetCreditRedeemResult(bool Success, string Code, int WindowsReset, string Message);

public static class QuotaResetClassifier
{
    // Refresh timing and provider rounding make the reported reset time slightly fuzzy.
    private static readonly TimeSpan ScheduleTolerance = TimeSpan.FromMinutes(3);
    // Minimum refill (percentage points) that counts as a reset rather than normal jitter.
    private const double MinimumGain = 10;
    // After a reset the window is (nearly) full again.
    private const double RefilledPercent = 90;

    // 5-hour style windows versus weekly/monthly ones; the length decides, the name is a fallback.
    public static bool IsShortWindow(QuotaWindow window)
    {
        if (window.WindowSeconds is > 0 and var seconds) return seconds <= 86400;
        var kind = window.Kind.ToLowerInvariant();
        return kind == "hourly" || kind.Contains("5h") || kind.Contains("five") || kind.Contains("5_hour");
    }

    public static QuotaResetKind Classify(QuotaWindow previous, QuotaWindow current, DateTimeOffset now)
    {
        if (previous.PercentLeft is not double before || current.PercentLeft is not double after) return QuotaResetKind.None;
        if (after < RefilledPercent || after - before < MinimumGain) return QuotaResetKind.None;

        // Without an announced reset time we cannot tell a free reset from a regular one, so do
        // not claim a free one.
        if (previous.ResetAt is not { } announced) return QuotaResetKind.Scheduled;
        return now + ScheduleTolerance >= announced ? QuotaResetKind.Scheduled : QuotaResetKind.Unscheduled;
    }
}
