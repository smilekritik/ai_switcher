using System.Collections.Generic;

namespace AgentSwitcher.Core;

public enum StatusSeverity
{
    Normal,
    Warning,
    Error,
    Critical
}

public sealed record AccountStatusPresentation(
    AccountStatus? Status,
    string TextEn,
    string TextRu,
    string Glyph,
    string ColorHex,
    StatusSeverity Severity,
    string AccessibleDescriptionEn,
    string AccessibleDescriptionRu,
    string StatusResourceKey = "SuccessBrush")
{
    public string GetText(bool english = false) => english ? TextEn : TextRu;
    public string GetAccessibleDescription(bool english = false) => english ? AccessibleDescriptionEn : AccessibleDescriptionRu;
    public bool IsErrorOrCritical => Severity is StatusSeverity.Error or StatusSeverity.Critical;
    public bool IsWarning => Severity is StatusSeverity.Warning;
    public bool IsNormal => Severity is StatusSeverity.Normal;
}

public static class AccountStatusMapper
{
    private static readonly Dictionary<AccountStatus, AccountStatusPresentation> Map = new()
    {
        [AccountStatus.Active] = new AccountStatusPresentation(
            AccountStatus.Active,
            "Active",
            "Активен",
            "●",
            "#75D69C",
            StatusSeverity.Normal,
            "Active account currently in use",
            "Активный используемый аккаунт",
            "SuccessBrush"),

        [AccountStatus.Available] = new AccountStatusPresentation(
            AccountStatus.Available,
            "Available",
            "Доступен",
            "●",
            "#75D69C",
            StatusSeverity.Normal,
            "Available account ready for use",
            "Доступный аккаунт, готов к переключению",
            "SuccessBrush"),

        [AccountStatus.RateLimited] = new AccountStatusPresentation(
            AccountStatus.RateLimited,
            "Limit reached",
            "Лимит исчерпан",
            "!",
            "#FF8A8A",
            StatusSeverity.Critical,
            "Quota limit reached for this account",
            "Лимит использования для этого аккаунта исчерпан",
            "DangerBrush"),

        [AccountStatus.ReauthRequired] = new AccountStatusPresentation(
            AccountStatus.ReauthRequired,
            "Sign-in required",
            "Требуется вход",
            "×",
            "#FF8A8A",
            StatusSeverity.Error,
            "Session expired or revoked, sign-in required",
            "Срок сессии истек, требуется повторная авторизация",
            "DangerBrush"),

        [AccountStatus.Paused] = new AccountStatusPresentation(
            AccountStatus.Paused,
            "Paused",
            "Приостановлен",
            "⏸",
            "#F7C95C",
            StatusSeverity.Warning,
            "Account is paused and excluded from auto-failover and refresh",
            "Аккаунт на паузе и исключен из авто-переключения и обновления",
            "WarningBrush"),

        [AccountStatus.MissingCredentials] = new AccountStatusPresentation(
            AccountStatus.MissingCredentials,
            "Credentials missing",
            "Учетные данные отсутствуют",
            "—",
            "#FF8A8A",
            StatusSeverity.Error,
            "Credentials or token missing in secure vault",
            "Учетные данные или токен отсутствуют в защищенном хранилище",
            "DangerBrush"),

        [AccountStatus.Stale] = new AccountStatusPresentation(
            AccountStatus.Stale,
            "Data is stale",
            "Данные устарели",
            "◷",
            "#F7C95C",
            StatusSeverity.Warning,
            "Account status and quota data is stale",
            "Данные о статусе и лимитах аккаунта устарели",
            "WarningBrush"),
    };

    public static IReadOnlyDictionary<AccountStatus, AccountStatusPresentation> All => Map;

    public static AccountStatusPresentation GetPresentation(AccountStatus status, bool isCurrentlyUsed = false, bool isPaused = false)
    {
        if (!isCurrentlyUsed && isPaused)
            return Map[AccountStatus.Paused];

        if (!isCurrentlyUsed && status == AccountStatus.Active)
            return Map[AccountStatus.Available];

        return Map.TryGetValue(status, out var p) ? p : Map[AccountStatus.Stale];
    }

    public static bool IsQuotaExhausted(AccountProvider provider, UsageSnapshot? usage, DateTimeOffset? now = null)
    {
        if (usage is null || usage.Windows.Count == 0)
            return false;

        var utcNow = now ?? DateTimeOffset.UtcNow;

        bool IsWindowExhausted(QuotaWindow window)
        {
            if (window.PercentLeft is not double pct)
                return false;
            if (window.Source == QuotaSource.Cached &&
                window.ResetAt is { } reset &&
                reset <= utcNow &&
                usage.FetchedAt < reset)
                return false;
            return pct <= 0.0;
        }

        if (provider == AccountProvider.Antigravity)
        {
            var gemini = usage.Windows.Where(w => w.Kind.Contains("gemini", StringComparison.OrdinalIgnoreCase)).ToList();
            var claude = usage.Windows.Where(w => w.Kind.Contains("claude", StringComparison.OrdinalIgnoreCase)).ToList();
            if (gemini.Count > 0 || claude.Count > 0)
            {
                var geminiExhausted = gemini.Count == 0 || gemini.Any(IsWindowExhausted);
                var claudeExhausted = claude.Count == 0 || claude.Any(IsWindowExhausted);
                return geminiExhausted && claudeExhausted;
            }
        }

        return usage.Windows.Any(IsWindowExhausted);
    }

    public static AccountStatus ResolveQuotaStatus(AccountProfile profile, UsageSnapshot? usage, DateTimeOffset? now = null)
    {
        if (profile.Status is AccountStatus.ReauthRequired or AccountStatus.MissingCredentials or AccountStatus.Paused)
            return profile.Status;
        if (usage is null || usage.Windows.Count == 0)
            return profile.Status;
        return IsQuotaExhausted(profile.Provider, usage, now)
            ? AccountStatus.RateLimited
            : (profile.IsActive ? AccountStatus.Active : AccountStatus.Available);
    }

    public static AccountStatusPresentation GenericError(string? messageEn = null, string? messageRu = null) =>
        new(
            null,
            messageEn ?? "Error",
            messageRu ?? "Ошибка",
            "!",
            "#FF8A8A",
            StatusSeverity.Error,
            messageEn ?? "An error occurred",
            messageRu ?? "Произошла ошибка",
            "DangerBrush");
}
