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
