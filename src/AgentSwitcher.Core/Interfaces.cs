namespace AgentSwitcher.Core;

public interface IProfileRepository
{
    // Null when the repository cannot signal changes to forecast inputs.
    long? UsageHistoryVersion => null;
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AccountProfile>> GetProfilesAsync(CancellationToken cancellationToken = default);
    Task<AccountProfile?> GetProfileAsync(Guid id, CancellationToken cancellationToken = default);
    Task<AccountProfile?> FindByFingerprintAsync(string fingerprint, CancellationToken cancellationToken = default);
    Task UpsertProfileAsync(AccountProfile profile, CancellationToken cancellationToken = default);
    async Task<AccountProfile?> UpdateProfileAsync(Guid id, Func<AccountProfile, AccountProfile> update, CancellationToken cancellationToken = default)
    {
        if (await GetProfileAsync(id, cancellationToken) is not { } profile) return null;
        var updated = update(profile);
        await UpsertProfileAsync(updated, cancellationToken);
        return updated;
    }
    Task DeleteProfileAsync(Guid id, CancellationToken cancellationToken = default);
    Task SetActiveAsync(Guid id, DateTimeOffset when, CancellationToken cancellationToken = default);
    Task ClearActiveAsync(AccountProvider provider, CancellationToken cancellationToken = default);
    Task SaveUsageAsync(UsageSnapshot snapshot, CancellationToken cancellationToken = default);
    Task<UsageSnapshot?> GetLatestUsageAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<UsageSnapshot?> GetLatestUsageNotMatchingAsync(Guid profileId, IReadOnlyList<QuotaWindow> excludedWindows, CancellationToken cancellationToken = default) =>
        Task.FromResult<UsageSnapshot?>(null);
    Task<IReadOnlyList<QuotaHistoryPoint>> GetUsageHistoryAsync(Guid? profileId = null, AccountProvider? provider = null, DateTimeOffset? from = null, DateTimeOffset? to = null, CancellationToken cancellationToken = default);
    Task AddHistoryAsync(string eventType, Guid? profileId, string message, bool success, CancellationToken cancellationToken = default);
    Task AddHistoryAsync(string eventType, Guid? profileId, string message, bool success, DateTimeOffset? occurredAt, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<HistoryEntry>> GetHistoryAsync(int limit = 50, CancellationToken cancellationToken = default);
    Task ClearHistoryAsync(CancellationToken cancellationToken = default);
    Task ClearUsageHistoryAsync(CancellationToken cancellationToken = default);
    Task VacuumDatabaseAsync(CancellationToken cancellationToken = default);
    Task<string> CheckIntegrityAsync(CancellationToken cancellationToken = default);
    Task<AppSettings> GetSettingsAsync(CancellationToken cancellationToken = default);
    Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default);
}

public interface ICredentialVault
{
    Task SaveAsync(Guid profileId, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default);
    Task<byte[]> ReadAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task DeleteAsync(Guid profileId, CancellationToken cancellationToken = default);
    Task SaveNamedAsync(Guid profileId, string name, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default);
    Task<byte[]> ReadNamedAsync(Guid profileId, string name, CancellationToken cancellationToken = default);
    Task<bool> ExistsNamedAsync(Guid profileId, string name, CancellationToken cancellationToken = default);
    Task DeleteNamedAsync(Guid profileId, string name, CancellationToken cancellationToken = default);
}

public interface IAuthSessionInspector
{
    SessionDescriptor Inspect(ReadOnlySpan<byte> authBytes);
}

public interface ILiveAuthStore
{
    string CodexHome { get; }
    string AuthPath { get; }
    Task<byte[]?> ReadAsync(CancellationToken cancellationToken = default);
    Task ReplaceAtomicAsync(ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default);
    Task RemoveAsync(CancellationToken cancellationToken = default);
}

public interface ICodexProcessService
{
    bool IsRunning();
    bool IsOpen();
    Task StopAsync(CancellationToken cancellationToken = default);
    Task LaunchAsync(CancellationToken cancellationToken = default);
    Task LaunchLoginAsync(CancellationToken cancellationToken = default);
}

public interface IBackupService
{
    Task<string?> CreateAsync(ReadOnlyMemory<byte>? authBytes, CancellationToken cancellationToken = default);
    Task<byte[]?> ReadLatestAsync(CancellationToken cancellationToken = default);
    Task PruneAsync(CancellationToken cancellationToken = default);
}

public interface IUsageProvider
{
    Task<UsageSnapshot> FetchAsync(Guid profileId, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default);
}

// Codex "saved resets": rate-limit resets the account was granted and can redeem on demand
// (the same credits Codex's /usage command offers).
public interface ICodexResetCreditService
{
    Task<IReadOnlyList<ResetCredit>> ListAsync(ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default);
    Task<ResetCreditRedeemResult> RedeemAsync(ReadOnlyMemory<byte> authBytes, string? creditId = null, CancellationToken cancellationToken = default);
}

public interface IClaudeUsageProvider
{
    Task<UsageSnapshot> FetchAsync(AccountProfile profile, ReadOnlyMemory<byte> sessionBundle, CancellationToken cancellationToken = default);
}

public interface IAntigravityUsageProvider
{
    Task<UsageSnapshot> FetchAsync(AccountProfile profile, ReadOnlyMemory<byte> sessionBundle, CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads live data from the running Antigravity IDE language server.
/// Returns null when the IDE is closed or the endpoint cannot be reached.
/// </summary>
public interface IAntigravityLiveClient
{
    Task<AntigravityLiveData?> FetchAsync(CancellationToken cancellationToken = default);
}

public interface IUsageRefreshService
{
    event Action? Refreshed;
    Task<IReadOnlyList<UsageRefreshResult>> RefreshAllAsync(bool includePaused = true, CancellationToken cancellationToken = default);
    Task<UsageRefreshResult?> RefreshOneAsync(Guid profileId, CancellationToken cancellationToken = default);
}

public interface IProfileIdentityService
{
    Task RefreshDueAsync(CancellationToken cancellationToken = default);
    Task RefreshAsync(Guid profileId, bool force = false, CancellationToken cancellationToken = default);
}

public interface INotificationSettingsRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<NotificationChannelSettings> GetAsync(NotificationChannelKind channel, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<NotificationChannelSettings>> GetAllAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(NotificationChannelSettings settings, CancellationToken cancellationToken = default);
    Task<bool> WasDeliveredAsync(NotificationChannelKind channel, string dedupeKey, CancellationToken cancellationToken = default);
    Task EnqueueAsync(NotificationChannelKind channel, NotificationEvent notification, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<NotificationOutboxItem>> GetPendingAsync(CancellationToken cancellationToken = default);
    Task CompleteOutboxAsync(NotificationChannelKind channel, string dedupeKey, bool retryable, CancellationToken cancellationToken = default);
    Task SaveDeliveryAsync(NotificationChannelKind channel, string dedupeKey, NotificationDeliveryResult result, CancellationToken cancellationToken = default);
}

public interface INotificationSecretStore
{
    Task SaveAsync(NotificationChannelKind channel, string secret, CancellationToken cancellationToken = default);
    Task<string?> ReadAsync(NotificationChannelKind channel, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(NotificationChannelKind channel, CancellationToken cancellationToken = default);
    Task DeleteAsync(NotificationChannelKind channel, CancellationToken cancellationToken = default);
}

public interface INotificationEventDetector
{
    IReadOnlyList<NotificationEvent> Detect(UsageRefreshResult refresh);
    IReadOnlyList<NotificationEvent> DetectApiBudget(ApiConnectionProfile previous, ApiUsageSnapshot current);
    NotificationEvent? DetectAccountSwitch(AccountProfile profile, DateTimeOffset occurredAt);
}

public interface INotificationSender
{
    NotificationChannelKind Channel { get; }
    Task<NotificationDeliveryResult> TestAsync(NotificationChannelSettings settings, string secret, CancellationToken cancellationToken = default);
    Task<NotificationDeliveryResult> SendAsync(NotificationChannelSettings settings, string secret, NotificationEvent notification, bool english, CancellationToken cancellationToken = default);
}

public interface INotificationDispatcher
{
    Task DispatchAsync(IEnumerable<NotificationEvent> notifications, CancellationToken cancellationToken = default);
    Task RetryPendingAsync(CancellationToken cancellationToken = default);
    Task<NotificationDeliveryResult> TestAsync(NotificationChannelKind channel, NotificationChannelSettings settings, string? newSecret, CancellationToken cancellationToken = default);
    Task SendPeriodicStatusIfNeededAsync(CancellationToken cancellationToken = default);
}

public interface INotificationMonitor
{
    void Start();
    Task StopAsync();
}

public interface IMigrationService
{
    IReadOnlyList<MigrationCandidate> Discover();
    Task<IReadOnlyList<AccountProfile>> ImportAsync(IEnumerable<MigrationCandidate> candidates, CancellationToken cancellationToken = default);
}

public interface ICredentialStoreConfigurator
{
    string GetState();
    Task<string> EnableFileStorageAsync(CancellationToken cancellationToken = default);
}

public interface IAccountSwitchService
{
    Task<SessionDescriptor?> GetLiveSessionAsync(CancellationToken cancellationToken = default);
    Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default);
    Task<AccountProfile> CaptureCurrentAsync(string displayName, string email, string note, CancellationToken cancellationToken = default);
    Task<SwitchResult> PrepareNewLoginAsync(CancellationToken cancellationToken = default);
    Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool stopRunningCodex, CancellationToken cancellationToken = default);
    Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool stopRunningCodex, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default);
    Task<SwitchResult> RestoreLatestAsync(CancellationToken cancellationToken = default);
    // Re-derives each saved Codex profile's identity from its own vault copy (fixes fingerprints
    // written by older versions, records who each session belongs to). Never deletes anything.
    Task RepairProfileIdentitiesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public interface IClaudeSessionService
{
    bool IsRunning();
    bool IsOpen();
    Task StopAsync(CancellationToken cancellationToken = default);
    Task<ClaudeSessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default);
    Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default);
    Task<AccountProfile> CaptureCurrentAsync(string displayName, string note = "", CancellationToken cancellationToken = default);
    Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default);
    Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default);
    /// <summary>
    /// Refreshes the Claude Code OAuth access token in-place using the stored refresh
    /// token when the current access token is expired (or about to expire), writing the
    /// rotated tokens back to ~/.claude/.credentials.json. Returns true if a refresh was
    /// performed. Keeps usage/limits working without a daily manual re-login.
    /// </summary>
    Task<bool> RefreshTokenIfExpiredAsync(CancellationToken cancellationToken = default);
    Task LaunchAsync(CancellationToken cancellationToken = default);
    Task LaunchLoginAsync(CancellationToken cancellationToken = default);
}

public interface IAntigravityProcessController
{
    bool IsRunning();
    bool IsOpen();
    Task StopAsync(CancellationToken cancellationToken = default);
    Task LaunchAsync(CancellationToken cancellationToken = default);
}

public interface IAntigravitySessionService
{
    bool IsRunning();
    bool IsOpen();
    Task StopAsync(CancellationToken cancellationToken = default);
    Task<AntigravitySessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default);
    Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default);
    Task<AccountProfile> CaptureCurrentAsync(string displayName, string email = "", string note = "", CancellationToken cancellationToken = default);
    Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default);
    Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default);
    Task LaunchAsync(CancellationToken cancellationToken = default);
    Task LaunchLoginAsync(CancellationToken cancellationToken = default);
}

public interface IApiConnectionService
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ApiConnectionProfile>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<ApiConnectionProfile?> GetAsync(Guid id, CancellationToken cancellationToken = default);
    Task<ApiConnectionProfile> SaveAsync(ApiConnectionProfile profile, string? apiKey, string? usageApiKey = null, CancellationToken cancellationToken = default);
    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
    Task<ApiConnectionTestResult> TestAsync(ApiConnectionProfile profile, string? apiKey, string? usageApiKey = null, CancellationToken cancellationToken = default);
    Task<ApiUsageSnapshot> RefreshUsageAsync(Guid id, CancellationToken cancellationToken = default);
    Task<ApiApplyResult> ApplyAsync(Guid id, ApiTarget targets, CancellationToken cancellationToken = default);
    Task DeactivateAsync(ApiTarget targets, CancellationToken cancellationToken = default);
    Task<ApiConnectionProfile> UpdateStatusAsync(Guid id, ApiConnectionStatus connectionStatus, ApiUsageStatus usageStatus, string statusDetail, CancellationToken cancellationToken = default);
}

public sealed record AutoFailoverResult(
    bool Triggered,
    AccountProvider Provider,
    AccountProfile? PreviousProfile,
    AccountProfile? NewProfile,
    double? NewProfilePercentLeft,
    string Message);

public sealed class AutoFailoverPendingContext
{
    private readonly TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public AutoFailoverPendingContext(
        AccountProvider provider,
        AccountProfile sourceProfile,
        RecommendationCandidate targetCandidate,
        int totalSeconds = 10)
    {
        Provider = provider;
        SourceProfile = sourceProfile;
        TargetCandidate = targetCandidate;
        TotalSeconds = totalSeconds;
        SecondsRemaining = totalSeconds;
    }

    public AccountProvider Provider { get; }
    public AccountProfile SourceProfile { get; }
    public RecommendationCandidate TargetCandidate { get; }
    public int TotalSeconds { get; }
    public int SecondsRemaining { get; set; }

    public string FormatMessage(bool english = false) => english
        ? $"{Provider} quota is exhausted. Switching to {TargetCandidate.Profile.DisplayName} in {SecondsRemaining} seconds."
        : $"Лимит {Provider} исчерпан. Переключение на «{TargetCandidate.Profile.DisplayName}» через {SecondsRemaining} сек.";

    public Task<bool> Task => _tcs.Task;

    public void SwitchNow() => _tcs.TrySetResult(true);
    public void Cancel() => _tcs.TrySetResult(false);
}

public interface IAutoFailoverService
{
    Func<AutoFailoverPendingContext, CancellationToken, Task<bool>>? GracePeriodHandler { get; set; }
    Func<bool>? IsManualSwitchRunning { get; set; }
    int GracePeriodSeconds { get; set; }
    void Suppress(Guid profileId, TimeSpan duration);
    void ClearSuppression(Guid profileId);
    Task<AutoFailoverResult?> EvaluateAndFailoverAsync(AccountProvider provider, CancellationToken cancellationToken = default);
}

public enum ProfileImportConflictStatus
{
    NewAccount,
    SameRealAccount,
    Conflict
}

public sealed record PackageProfilePreviewItem(
    AccountProfile Profile,
    bool HasCredentials,
    ProfileImportConflictStatus ConflictStatus,
    Guid? ExistingProfileId = null,
    string? ExistingProfileName = null,
    string? ConflictReason = null,
    bool CanRestoreSession = false);

public sealed record PackageApiConnectionPreviewItem(
    ApiConnectionProfile ApiConnection,
    bool HasApiKey,
    bool HasUsageKey,
    bool AlreadyExists,
    Guid? ExistingApiId = null);

public sealed record PackageImportPreview(
    string FormatVersion,
    int VersionNumber,
    DateTimeOffset ExportedAt,
    string AppVersion,
    IReadOnlyList<PackageProfilePreviewItem> Profiles,
    IReadOnlyList<PackageApiConnectionPreviewItem> ApiConnections,
    bool IncludesApiConnections,
    bool IncludesSettings);

public sealed record PackageExportOptions(
    IReadOnlyList<Guid>? ProfileIds = null,
    bool IncludeApiConnections = false,
    int Iterations = 600_000,
    bool ProfilesOnly = false);

public sealed record PackageExportSummary(int ProfileCount, int SessionCount, int ApiConnectionCount);

public sealed record PackageImportOptions(
    IReadOnlyList<Guid>? SelectedProfileIds = null,
    IReadOnlyList<Guid>? SelectedApiConnectionIds = null,
    bool UpdateExistingProfiles = true,
    IReadOnlyList<Guid>? RestoreMissingSessionIds = null);

public sealed record PackageImportItemResult(
    Guid Id,
    string Name,
    bool Success,
    string ActionTaken,
    string? ErrorMessage = null);

public sealed record PackageImportResult(
    int TotalProcessed,
    int SucceededCount,
    int FailedCount,
    IReadOnlyList<PackageImportItemResult> ProfileResults,
    IReadOnlyList<PackageImportItemResult> ApiResults,
    ProfilePackageManifest Manifest);

public sealed record ProfilePackageManifest(
    int Version,
    DateTimeOffset ExportedAt,
    string AppVersion,
    int ProfileCount,
    int ApiConnectionCount,
    string FormatVersion = "AGPACK02",
    string Kdf = "PBKDF2-HMAC-SHA256",
    int Iterations = 600_000);

public interface IProfilePackageService
{
    Task<byte[]> ExportPackageBytesAsync(string password, PackageExportOptions? options = null, CancellationToken cancellationToken = default);
    Task<PackageExportSummary> ExportPackageFileAsync(string filePath, string password, PackageExportOptions? options = null, CancellationToken cancellationToken = default);
    Task<ProfilePackageManifest> InspectPackageFileAsync(string filePath, string password, CancellationToken cancellationToken = default);
    Task<PackageImportPreview> GetImportPreviewAsync(string filePath, string password, CancellationToken cancellationToken = default);
    Task<ProfilePackageManifest> ImportPackageFileAsync(string filePath, string password, CancellationToken cancellationToken = default);
    Task<PackageImportResult> ImportPackageFileWithOptionsAsync(string filePath, string password, PackageImportOptions? options = null, CancellationToken cancellationToken = default);
}

public interface IStateSyncService
{
    string StateFilePath { get; }
    Task SyncStateAsync(CancellationToken cancellationToken = default);
}

public interface ILiveSessionDetector
{
    Task<DetectedLiveSession?> DetectAsync(AccountProvider provider, bool fetchUsage = true, CancellationToken cancellationToken = default);
    Task<AccountProfile> ImportDetectedSessionAsync(DetectedLiveSession detected, string? customName = null, CancellationToken cancellationToken = default);
}
