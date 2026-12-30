using System.Globalization;

namespace AgentSwitcher.Core;

public enum AccountStatus
{
    Available,
    Active,
    RateLimited,
    ReauthRequired,
    Paused,
    MissingCredentials,
    Stale
}

public enum AccountProvider
{
    Codex,
    Claude,
    Antigravity
}

// User-facing provider names. Internal identifiers (enum names, settings keys, notification
// provider tags) stay unchanged so stored data and matching logic keep working.
public static class ProviderDisplay
{
    public static string Name(AccountProvider provider) => provider switch
    {
        AccountProvider.Codex => "Codex",
        AccountProvider.Claude => "Claude",
        AccountProvider.Antigravity => "Antigravity IDE",
        _ => provider.ToString()
    };

    public static string Name(string provider) =>
        Enum.TryParse<AccountProvider>(provider, true, out var parsed) ? Name(parsed) : provider;
}

[Flags]
public enum ApiTarget
{
    None = 0,
    Codex = 1,
    Claude = 2,
    Antigravity = 4
}

public enum ApiConnectionKind
{
    OfficialOpenAi,
    OfficialAnthropic,
    Gateway
}

public enum ApiAuthScheme
{
    Bearer,
    ApiKey
}

public enum ApiConnectionStatus
{
    NotTested,
    Connected,
    InvalidCredentials,
    Unreachable,
    ValidationFailed
}

public enum ApiUsageStatus
{
    Unknown,
    Available,
    Unavailable,
    Unsupported,
    Failed
}

public enum ApiApplicationStatus
{
    NotApplied,
    AppliedToCodex,
    AppliedToClaude,
    AppliedToMultiple
}

public sealed record ApiConnectionProfile(
    Guid Id,
    string DisplayName,
    string BaseUrl,
    ApiConnectionKind Kind,
    ApiAuthScheme AuthScheme,
    ApiTarget Targets,
    bool IsActiveCodex,
    bool IsActiveClaude,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    long? MonthlyTokenLimit = 10_000_000,
    long? MonthlyTokensUsed = null,
    decimal? MonthlyCostUsd = null,
    decimal? BalanceUsd = null,
    DateTimeOffset? UsageUpdatedAt = null,
    string UsageMessage = "",
    bool IsActiveAntigravity = false,
    string? CustomBalanceUrl = null,
    ApiConnectionStatus ConnectionStatus = ApiConnectionStatus.NotTested,
    ApiUsageStatus UsageStatus = ApiUsageStatus.Unknown,
    string StatusDetail = "");

public sealed record ApiConnectionTestResult(
    bool Success,
    string Message,
    ApiConnectionStatus ConnectionStatus = ApiConnectionStatus.NotTested,
    ApiUsageStatus UsageStatus = ApiUsageStatus.Unknown,
    string TechnicalDetail = "");

public sealed record ApiTargetApplyResult(
    ApiTarget Target,
    bool Success,
    string Message);

public sealed record ApiApplyResult(
    bool OverallSuccess,
    bool PartialSuccess,
    IReadOnlyList<ApiTargetApplyResult> TargetResults,
    string SummaryMessage);

public sealed record ApiUsageSnapshot(
    Guid ProfileId,
    bool Success,
    long? MonthlyTokensUsed,
    decimal? MonthlyCostUsd,
    decimal? BalanceUsd,
    DateTimeOffset FetchedAt,
    string Message);

public enum QuotaSource
{
    Automatic,
    Manual,
    Cached
}

public sealed record AccountProfile(
    Guid Id,
    string DisplayName,
    string Email,
    string Note,
    string Color,
    string Fingerprint,
    AccountStatus Status,
    bool IsActive,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset UpdatedAt,
    AccountProvider Provider = AccountProvider.Codex,
    bool IsPaused = false);

public static class AccountProfileExtensions
{
    private const string TrayHiddenKey = "tray_hidden";
    private const string TrayHiddenQuotaGroupsKey = "tray_hidden_quota_groups";
    private const string TrayShownQuotaGroupsKey = "tray_shown_quota_groups";
    private const string AppHiddenQuotaGroupsKey = "app_hidden_quota_groups";
    private const string IdentityCheckedKey = "identity_checked_at";
    private const string OfficialNameKey = "official_name";
    private const string AvatarPathKey = "avatar_path";
    private const string ManualNameKey = "manual_name";

    public static DateTimeOffset? GetIdentityCheckedAt(this AccountProfile profile) =>
        DateTimeOffset.TryParse(Metadata(profile.Note, IdentityCheckedKey), out var value) ? value : null;

    public static string GetOfficialName(this AccountProfile profile) => Metadata(profile.Note, OfficialNameKey);
    public static string GetAvatarPath(this AccountProfile profile) => Metadata(profile.Note, AvatarPathKey);
    public static bool HasManualDisplayName(this AccountProfile profile) =>
        Metadata(profile.Note, ManualNameKey).Equals("true", StringComparison.OrdinalIgnoreCase);

    public static AccountProfile WithManualDisplayName(this AccountProfile profile, string displayName)
    {
        var metadata = ParseMetadata(profile.Note);
        metadata[ManualNameKey] = "true";
        return profile with
        {
            DisplayName = displayName.Trim(),
            Note = SerializeMetadata(metadata),
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    public static AccountProfile WithOfficialIdentity(
        this AccountProfile profile,
        string officialName,
        string avatarPath,
        DateTimeOffset checkedAt)
    {
        var metadata = ParseMetadata(profile.Note);
        metadata[IdentityCheckedKey] = checkedAt.ToUniversalTime().ToString("O");
        if (string.IsNullOrWhiteSpace(officialName)) metadata.Remove(OfficialNameKey);
        else metadata[OfficialNameKey] = officialName.Trim();
        if (string.IsNullOrWhiteSpace(avatarPath)) metadata.Remove(AvatarPathKey);
        else metadata[AvatarPathKey] = avatarPath;

        var canUseOfficialName = !profile.HasManualDisplayName() &&
            (string.IsNullOrWhiteSpace(profile.DisplayName) ||
             profile.DisplayName.Contains("current session", StringComparison.OrdinalIgnoreCase) ||
             profile.DisplayName.Contains("текущая сессия", StringComparison.OrdinalIgnoreCase) ||
             profile.DisplayName.Equals(profile.Email.Split('@')[0], StringComparison.OrdinalIgnoreCase));
        return profile with
        {
            DisplayName = canUseOfficialName && !string.IsNullOrWhiteSpace(officialName)
                ? officialName.Trim()
                : profile.DisplayName,
            Note = SerializeMetadata(metadata),
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    public static bool IsExcludedFromAutoFailover(this AccountProfile profile)
    {
        return Metadata(profile.Note, "exclude_failover").Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    public static AccountProfile WithExcludeFromAutoFailover(this AccountProfile profile, bool exclude)
    {
        var dict = ParseMetadata(profile.Note);
        if (exclude)
            dict["exclude_failover"] = "true";
        else
            dict.Remove("exclude_failover");

        var newNote = SerializeMetadata(dict);
        return profile with { Note = newNote, UpdatedAt = DateTimeOffset.UtcNow };
    }

    public static bool IsHiddenFromTray(this AccountProfile profile) =>
        Metadata(profile.Note, TrayHiddenKey).Equals("true", StringComparison.OrdinalIgnoreCase);

    public static AccountProfile WithHiddenFromTray(this AccountProfile profile, bool hidden)
    {
        var dict = ParseMetadata(profile.Note);
        if (hidden)
            dict[TrayHiddenKey] = "true";
        else
            dict.Remove(TrayHiddenKey);

        return profile with { Note = SerializeMetadata(dict), UpdatedAt = DateTimeOffset.UtcNow };
    }

    public static string GetTrayQuotaGroup(this AccountProfile profile, string kind)
    {
        if (profile.Provider == AccountProvider.Antigravity)
        {
            if (kind.Contains("gemini", StringComparison.OrdinalIgnoreCase)) return "gemini";
            if (kind.Contains("claude", StringComparison.OrdinalIgnoreCase) ||
                kind.Contains("gpt", StringComparison.OrdinalIgnoreCase)) return "claude";
        }

        return kind.Trim().ToLowerInvariant();
    }

    public static bool IsVisibleInTrayAndTelegram(this AccountProfile profile) =>
        !profile.IsPaused && profile.Status != AccountStatus.Paused && !profile.IsHiddenFromTray();

    public static bool IsTrayQuotaGroupHidden(this AccountProfile profile, string groupKey,
        bool antigravityShowGemini = true, bool antigravityShowClaude = false)
    {
        if (ParseQuotaGroups(profile.Note, TrayHiddenQuotaGroupsKey).Contains(groupKey)) return true;
        if (ParseQuotaGroups(profile.Note, TrayShownQuotaGroupsKey).Contains(groupKey)) return false;
        if (profile.Provider != AccountProvider.Antigravity) return false;
        return groupKey switch
        {
            "gemini" => !antigravityShowGemini,
            "claude" => !antigravityShowClaude,
            _ => false
        };
    }

    public static AccountProfile WithTrayQuotaGroupHidden(this AccountProfile profile, string groupKey, bool hidden)
    {
        var dict = ParseMetadata(profile.Note);
        var hiddenGroups = ParseQuotaGroups(profile.Note, TrayHiddenQuotaGroupsKey);
        var shownGroups = ParseQuotaGroups(profile.Note, TrayShownQuotaGroupsKey);
        if (hidden)
        {
            hiddenGroups.Add(groupKey);
            shownGroups.Remove(groupKey);
        }
        else
        {
            hiddenGroups.Remove(groupKey);
            shownGroups.Add(groupKey);
        }

        SetQuotaGroups(dict, TrayHiddenQuotaGroupsKey, hiddenGroups);
        SetQuotaGroups(dict, TrayShownQuotaGroupsKey, shownGroups);

        return profile with { Note = SerializeMetadata(dict), UpdatedAt = DateTimeOffset.UtcNow };
    }

    public static bool IsAppQuotaGroupHidden(this AccountProfile profile, string groupKey) =>
        ParseQuotaGroups(profile.Note, AppHiddenQuotaGroupsKey).Contains(groupKey);

    public static AccountProfile WithAppQuotaGroupHidden(this AccountProfile profile, string groupKey, bool hidden)
    {
        var dict = ParseMetadata(profile.Note);
        var groups = ParseQuotaGroups(profile.Note, AppHiddenQuotaGroupsKey);
        if (hidden)
            groups.Add(groupKey);
        else
            groups.Remove(groupKey);
        SetQuotaGroups(dict, AppHiddenQuotaGroupsKey, groups);
        return profile with { Note = SerializeMetadata(dict), UpdatedAt = DateTimeOffset.UtcNow };
    }

    private static HashSet<string> ParseQuotaGroups(string note, string metadataKey) =>
        Metadata(note, metadataKey)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static void SetQuotaGroups(Dictionary<string, string> metadata, string key, HashSet<string> groups)
    {
        if (groups.Count == 0)
            metadata.Remove(key);
        else
            metadata[key] = string.Join(",", groups.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
    }

    public static bool IsPausedByUser(this AccountProfile profile) => profile.IsPaused;

    public static AccountProfile WithPaused(this AccountProfile profile, bool paused)
    {
        return profile with { IsPaused = paused, UpdatedAt = DateTimeOffset.UtcNow };
    }

    private static string Metadata(string note, string key) =>
        note.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Split('=', 2))
            .FirstOrDefault(x => x.Length == 2 && x[0].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))?
            .ElementAtOrDefault(1)?.Trim() ?? "";

    public static string CleanInternalAutomationMetadata(string note)
    {
        if (string.IsNullOrWhiteSpace(note)) return "";
        var segments = note.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var kept = new List<string>();
        foreach (var seg in segments)
        {
            var eqIdx = seg.IndexOf('=');
            if (eqIdx > 0)
            {
                var key = seg.Substring(0, eqIdx).Trim();
                if (key.Equals("paused", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("exclude_failover", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            kept.Add(seg);
        }
        return string.Join("; ", kept);
    }

    public static Dictionary<string, string> ParseMetadata(string note)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in note.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2)
            {
                dict[kv[0].Trim()] = kv[1].Trim();
            }
            else if (kv.Length == 1 && !string.IsNullOrWhiteSpace(kv[0]))
            {
                dict["note"] = kv[0].Trim();
            }
        }
        return dict;
    }

    public static string SerializeMetadata(Dictionary<string, string> dict)
    {
        return string.Join(";", dict.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    public static string MergeMetadata(string note, params (string Key, string? Value)[] updates)
    {
        var metadata = ParseMetadata(note);
        foreach (var (key, value) in updates)
        {
            if (string.IsNullOrWhiteSpace(value)) metadata.Remove(key);
            else metadata[key] = value.Trim();
        }
        return SerializeMetadata(metadata);
    }
}

public static class DateTimeExtensions
{
    public static DateTimeOffset RoundToNearestMinute(this DateTimeOffset dt)
    {
        var totalSeconds = dt.Second + (dt.Millisecond / 1000.0) + (dt.Microsecond / 1_000_000.0);
        var baseTime = new DateTimeOffset(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, 0, dt.Offset);
        return totalSeconds >= 30.0 ? baseTime.AddMinutes(1) : baseTime;
    }

    public static DateTimeOffset? RoundToNearestMinute(this DateTimeOffset? dt) =>
        dt.HasValue ? dt.Value.RoundToNearestMinute() : null;
}

public sealed record QuotaWindow(
    string Kind,
    double? WindowSeconds,
    double? PercentLeft,
    DateTimeOffset? ResetAt,
    QuotaSource Source)
{
    private readonly DateTimeOffset? _resetAt = ResetAt.RoundToNearestMinute();
    public DateTimeOffset? ResetAt
    {
        get => _resetAt;
        init => _resetAt = value.RoundToNearestMinute();
    }
}

public sealed record QuotaHistoryPoint(
    Guid ProfileId,
    string AccountName,
    AccountProvider Provider,
    string AccountColor,
    string Kind,
    double? WindowSeconds,
    double PercentLeft,
    DateTimeOffset? ResetAt,
    DateTimeOffset FetchedAt,
    QuotaSource Source = QuotaSource.Automatic)
{
    private readonly DateTimeOffset? _resetAt = ResetAt.RoundToNearestMinute();
    public DateTimeOffset? ResetAt
    {
        get => _resetAt;
        init => _resetAt = value.RoundToNearestMinute();
    }
}

// The holiday trial is independent of Codex quotas and never participates in failover.
public sealed record SkydiveTrial(double PercentLeft, DateTimeOffset? ResetAt)
{
    public static readonly DateTimeOffset EndsAt = new(2027, 1, 2, 18, 0, 0, TimeSpan.Zero);
    public bool IsCurrent(DateTimeOffset now) => now < EndsAt && (ResetAt is null || now < ResetAt);
    public int MinutesLeft => (int)Math.Round(60 * PercentLeft / 100, MidpointRounding.AwayFromZero);
}

public sealed record UsageSnapshot(
    Guid ProfileId,
    IReadOnlyList<QuotaWindow> Windows,
    DateTimeOffset FetchedAt,
    bool Success,
    string Message,
    string PlanType = "",
    // Saved ("banked") rate-limit resets the provider reports as ready to redeem. Only Codex
    // exposes this today; null means the provider did not report it.
    int? ResetCreditsAvailable = null,
    DateTimeOffset? SubscriptionUntil = null,
    SkydiveTrial? Skydive = null);

public sealed record SessionDescriptor(
    string Fingerprint,
    string AccountId,
    string? SuggestedEmail,
    byte[] AuthBytes,
    // Codex only: hash of account_id + user id (tells apart members of one workspace) and a
    // short hash of the user id alone. Null when the tokens carry no user id.
    string? UserFingerprint = null,
    string? UserKey = null,
    DateTimeOffset? SubscriptionUntil = null);

public enum SwitchPhase
{
    SavingCurrentSession,
    ClosingProcesses,
    RestoringTargetSession,
    LaunchingProcesses,
    VerifyingAccount,
    Completed
}

public sealed record SwitchProgress(
    SwitchPhase Phase,
    AccountProvider Provider,
    string? CustomMessage = null);

public sealed record SwitchResult(
    bool Success,
    Guid? PreviousProfileId,
    Guid? TargetProfileId,
    string? BackupId,
    string Message,
    bool RequiresCurrentSessionCapture = false,
    SwitchPhase? FailedPhase = null);

public sealed record HistoryEntry(
    long Id,
    DateTimeOffset OccurredAt,
    string EventType,
    Guid? ProfileId,
    string Message,
    bool Success);

public static class AccountSortModes
{
    public const string FiveHour = "Remaining";
    public const string Weekly = "Weekly";
    public const string ActiveFirst = "ActiveFirst";
    public const string Name = "Name";
    public const string Recent = "Recent";

    // Older builds saved "Recommended" automatically, without a sort selector.
    public static string Normalize(string? value) => value is Weekly or ActiveFirst or Name or Recent ? value : FiveHour;
}

public enum WindowCloseAction { Ask, MinimizeToTray, Quit }

public sealed record AppSettings(
    string CodexHome = "",
    string Theme = "System",
    bool LaunchCodexAfterSwitch = true,
    string AccountView = "Auto",
    string AccountSort = AccountSortModes.FiveHour,
    string Language = "en-US",
    bool TrayShowCodex = true,
    bool TrayShowClaude = true,
    bool TrayShowAntigravity = true,
    bool TrayAntigravityShowGemini = true,
    bool TrayAntigravityShowClaude = false,
    bool AutoFailoverEnabled = false,
    string AutoFailoverPolicy = "SmartHighestQuota",
    int AutoFailoverThreshold = 5,
    bool AutoFailoverCodex = true,
    bool AutoFailoverClaude = true,
    bool AutoFailoverAntigravity = true,
    bool AutoRefreshEnabled = true,
    int AutoRefreshIntervalMinutes = 5,
    bool StartWithWindows = false,
    bool StartMinimizedToTray = false,
    WindowCloseAction CloseAction = WindowCloseAction.Ask,
    bool ShowFullEmailAddresses = false,
    string AnalyticsRange = "24h",
    string AnalyticsProvider = "all",
    string AnalyticsAccount = "All",
    string AnalyticsWindows = "",
    bool QuietHoursEnabled = false,
    string QuietHoursStart = "23:00",
    string QuietHoursEnd = "08:00",
    bool QuietHoursAllowCritical = false,
    bool ContinueConversationAfterFailover = false,
    bool ContinueConversationCodex = true,
    bool ContinueConversationClaude = true,
    bool ContinueConversationAntigravity = false,
    string ContinueConversationPrompt = "Continue from where we left off.",
    double WindowWidth = 1120,
    double WindowHeight = 760,
    bool TrackCodex = true,
    bool TrackClaude = true,
    bool TrackAntigravity = true,
    bool DesktopNotifyScheduledReset = false,
    bool DesktopNotifyUnscheduledReset = true,
    bool DesktopNotifyResetCredit = true,
    bool DesktopNotifyScheduledResetWeekly = false,
    bool DesktopNotifyUnscheduledResetWeekly = true,
    bool AutoTrackNewAccounts = true,
    bool ShowSkydiveLimits = false)
{
    // A provider with tracking off is ignored everywhere: no usage refresh, no live-session
    // detection, no auto-failover, no notifications, and it is hidden from navigation and the tray.
    public bool IsTracked(AccountProvider provider) => provider switch
    {
        AccountProvider.Codex => TrackCodex,
        AccountProvider.Claude => TrackClaude,
        AccountProvider.Antigravity => TrackAntigravity,
        _ => true
    };

    public bool IsVisibleInTrayAndTelegram(AccountProvider provider) => IsTracked(provider) && (provider switch
    {
        AccountProvider.Codex => TrayShowCodex,
        AccountProvider.Claude => TrayShowClaude,
        AccountProvider.Antigravity => TrayShowAntigravity,
        _ => true
    });

    public bool IsQuotaVisibleInTrayAndTelegram(AccountProfile profile, string kind) =>
        !profile.IsTrayQuotaGroupHidden(profile.GetTrayQuotaGroup(kind), TrayAntigravityShowGemini, TrayAntigravityShowClaude);
}

public static class AccountVisualColor
{
    public static string For(Guid profileId, AccountProvider provider)
    {
        var hash = 17u;
        foreach (var value in profileId.ToByteArray()) hash = unchecked(hash * 31u + value);

        var baseHue = provider switch
        {
            AccountProvider.Codex => 160.0,
            AccountProvider.Claude => 18.0,
            AccountProvider.Antigravity => 216.0,
            _ => 275.0
        };
        var hueStep = provider == AccountProvider.Antigravity ? 8.0 : 6.0;
        var hue = (baseHue + ((int)(hash % 9) - 4) * hueStep + 360) % 360;
        var saturation = 0.68 + ((hash >> 10) % 9) / 100.0;
        var lightness = 0.56 + ((hash >> 15) % 7) / 100.0;
        return ToHex(hue, saturation, lightness);
    }

    private static string ToHex(double hue, double saturation, double lightness)
    {
        var chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        var x = chroma * (1 - Math.Abs((hue / 60.0) % 2 - 1));
        var m = lightness - chroma / 2;
        var (r, g, b) = hue switch
        {
            < 60 => (chroma, x, 0.0),
            < 120 => (x, chroma, 0.0),
            < 180 => (0.0, chroma, x),
            < 240 => (0.0, x, chroma),
            < 300 => (x, 0.0, chroma),
            _ => (chroma, 0.0, x)
        };
        return $"#{(int)Math.Round((r + m) * 255):X2}{(int)Math.Round((g + m) * 255):X2}{(int)Math.Round((b + m) * 255):X2}";
    }
}

public static class QuietHoursHelper
{
    public static bool IsInQuietHours(TimeSpan currentTime, TimeSpan startTime, TimeSpan endTime)
    {
        if (startTime == endTime) return false;
        if (startTime < endTime)
        {
            // Same-day interval, e.g. 13:00 to 15:00
            return currentTime >= startTime && currentTime < endTime;
        }
        else
        {
            // Cross-midnight interval, e.g. 23:00 to 08:00
            return currentTime >= startTime || currentTime < endTime;
        }
    }

    public static bool IsInQuietHours(DateTimeOffset localTime, bool enabled, string startStr, string endStr)
    {
        if (!enabled) return false;
        if (!TryParseTime(startStr, out var start) || !TryParseTime(endStr, out var end)) return false;
        return IsInQuietHours(localTime.TimeOfDay, start, end);
    }

    public static bool IsInQuietHours(DateTimeOffset localTime, AppSettings settings) =>
        IsInQuietHours(localTime, settings.QuietHoursEnabled, settings.QuietHoursStart, settings.QuietHoursEnd);

    public static bool TryParseTime(string raw, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (TimeSpan.TryParseExact(trimmed, @"h\:mm", CultureInfo.InvariantCulture, out time)) return true;
        if (TimeSpan.TryParseExact(trimmed, @"hh\:mm", CultureInfo.InvariantCulture, out time)) return true;
        if (TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out time)) return true;
        return false;
    }

    public static bool IsCriticalEvent(NotificationEventType type) =>
        type is NotificationEventType.ReauthenticationRequired
             or NotificationEventType.QuotaExhausted
             or NotificationEventType.ApiBudgetExhausted;

    public static bool IsPersistentCondition(NotificationEventType type) =>
        type is NotificationEventType.ReauthenticationRequired
             or NotificationEventType.QuotaExhausted
             or NotificationEventType.ApiBudgetExhausted;
}

public sealed record ClaudeSessionDescriptor(
    string Fingerprint,
    bool HasDesktop,
    bool HasCode,
    string PlanType,
    byte[] BundleBytes,
    string SuggestedEmail = "",
    string SuggestedName = "");

public sealed record AntigravitySessionDescriptor(
    string Fingerprint,
    bool HasIde,
    bool HasDesktop,
    string PlanType,
    byte[] BundleBytes,
    string SuggestedEmail = "",
    string SuggestedName = "",
    bool HasProfileIdentityMarker = false);

public sealed record AntigravityLiveData(
    IReadOnlyList<QuotaWindow> Windows,
    string Email,
    string Name,
    string Plan);

public sealed record DetectedLiveSession(
    AccountProvider Provider,
    string Email,
    string DisplayName,
    string Fingerprint,
    string PlanType,
    UsageSnapshot? Usage,
    bool IsMismatch,
    AccountProfile? MatchedProfile,
    byte[]? SessionBytes = null,
    bool HasValidAuth = true)
{
    public bool IsSaveable => HasValidAuth && SessionBytes is { Length: > 0 } && !string.IsNullOrWhiteSpace(Fingerprint);
    public bool HasUsableSession => HasValidAuth && !string.IsNullOrWhiteSpace(Fingerprint);
}

public sealed record MigrationCandidate(string Name, string AuthPath);

public enum NotificationChannelKind
{
    Telegram,
    Discord
}

public enum DiscordDeliveryMode
{
    Webhook,
    BotToken
}

[Flags]
public enum NotificationEventType
{
    None = 0,
    QuotaLow = 1 << 0,
    QuotaExhausted = 1 << 1,
    QuotaRecovered = 1 << 2,
    ReauthenticationRequired = 1 << 3,
    AuthenticationRecovered = 1 << 4,
    ApiBudgetExhausted = 1 << 5,
    ApiBudgetRecovered = 1 << 6,
    AccountSwitched = 1 << 7,
    RefreshFailures = 1 << 8,
    AutoFailover = 1 << 9,
    // The short (5-hour) window refilled at its regular reset time.
    ScheduledReset = 1 << 10,
    // The short (5-hour) window refilled well before its announced reset time (a free reset).
    UnscheduledReset = 1 << 11,
    // The provider granted a saved reset that can be redeemed on demand.
    ResetCreditAvailable = 1 << 12,
    // Same as the two above for the long windows (weekly, monthly, model-specific weekly).
    ScheduledResetWeekly = 1 << 13,
    UnscheduledResetWeekly = 1 << 14
}

public static class NotificationEventTypeExtensions
{
    public static bool IsUnscheduledReset(this NotificationEventType type) =>
        type is NotificationEventType.UnscheduledReset or NotificationEventType.UnscheduledResetWeekly;

    public static bool IsScheduledReset(this NotificationEventType type) =>
        type is NotificationEventType.ScheduledReset or NotificationEventType.ScheduledResetWeekly;
}

public sealed record NotificationChannelSettings(
    NotificationChannelKind Channel,
    bool Enabled,
    string Destination,
    NotificationEventType EnabledEvents,
    DiscordDeliveryMode DiscordMode = DiscordDeliveryMode.Webhook,
    DateTimeOffset? LastSuccessfulDeliveryAt = null,
    string LastError = "",
    bool IsVerified = false,
    bool HasSecret = false,
    int StatusIntervalHours = 0,
    DateTimeOffset? LastStatusAt = null)
{
    public static NotificationEventType DefaultEvents =>
        NotificationEventType.QuotaLow |
        NotificationEventType.QuotaExhausted |
        NotificationEventType.QuotaRecovered |
        NotificationEventType.ReauthenticationRequired |
        NotificationEventType.ApiBudgetExhausted |
        NotificationEventType.ApiBudgetRecovered |
        NotificationEventType.AutoFailover |
        NotificationEventType.UnscheduledReset |
        NotificationEventType.UnscheduledResetWeekly |
        NotificationEventType.ResetCreditAvailable;

    public static NotificationChannelSettings Default(NotificationChannelKind channel) =>
        new(channel, false, "", DefaultEvents);
}

public sealed record NotificationEvent(
    NotificationEventType Type,
    string DedupeKey,
    Guid? ProfileId,
    string Provider,
    string ProfileName,
    string WindowKind,
    double? PreviousPercent,
    double? CurrentPercent,
    DateTimeOffset? ResetAt,
    DateTimeOffset OccurredAt,
    string Detail = "",
    string? TelegramRecipient = null,
    Guid? RelatedProfileId = null)
{
    private readonly DateTimeOffset? _resetAt = ResetAt.RoundToNearestMinute();
    public DateTimeOffset? ResetAt
    {
        get => _resetAt;
        init => _resetAt = value.RoundToNearestMinute();
    }
}

public sealed record NotificationDeliveryResult(
    bool Success,
    string Message,
    int? StatusCode = null,
    DateTimeOffset? RetryAfter = null);

public sealed record NotificationOutboxItem(NotificationChannelKind Channel, NotificationEvent Event);

public sealed record UsageRefreshResult(
    AccountProfile Profile,
    UsageSnapshot? Previous,
    UsageSnapshot? Current,
    AccountStatus PreviousStatus,
    AccountStatus CurrentStatus,
    int? PreviousResetCredits = null);
