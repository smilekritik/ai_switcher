using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentSwitcher.Core;
using Microsoft.Data.Sqlite;

namespace AgentSwitcher.Infrastructure;

public sealed class AntigravitySessionService(
    IProfileRepository repository,
    ICredentialVault vault,
    IAntigravityLiveClient? liveClient = null,
    AntigravityPaths? paths = null,
    IAntigravityProcessController? processController = null) : IAntigravitySessionService
{
    private readonly AntigravityPaths _paths = paths ?? AntigravityPaths.Default;
    private readonly IAntigravityProcessController _processController = processController ?? new AntigravityProcessController(paths);

    // The account email is normally read from state.vscdb, but that identity blob is not always
    // parseable. When the IDE is running, the language server's GetUserStatus is authoritative,
    // so we fall back to it to auto-detect the email (short-cached so a failing regex can't turn
    // every detector tick into a network probe).
    private string _liveEmailCache = "";
    private DateTimeOffset _liveEmailCacheAt;

    // SemaphoreSlim (not a thread-affine Mutex): the switch holds the gate across awaits,
    // and WaitAsync never blocks the UI thread the way Mutex.WaitOne(8s) did.
    private static readonly SemaphoreSlim SwitchGate = new(1, 1);

    public bool IsRunning() => _processController.IsRunning();

    public bool IsOpen() => _processController.IsOpen();

    public Task<AntigravitySessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default) =>
        InspectCurrentCoreAsync(allowStoppedProfileMarker: false, cancellationToken);

    private async Task<AntigravitySessionDescriptor?> InspectCurrentCoreAsync(
        bool allowStoppedProfileMarker,
        CancellationToken cancellationToken)
    {
        var hasIde = File.Exists(_paths.IdeStateDb) || File.Exists(_paths.IdeStorageJson);
        var hasDesktop = Directory.Exists(_paths.DesktopRoot) && (File.Exists(_paths.DesktopAppStorage) || File.Exists(_paths.DesktopPreferences));
        var hasGemini = Directory.Exists(_paths.GeminiRoot) && (File.Exists(_paths.GeminiSettings) || File.Exists(_paths.GeminiConfig));

        if (!hasIde && !hasDesktop && !hasGemini) return null;

        var hasValidAuth = false;
        var fingerprintMaterial = Array.Empty<byte>();
        byte[]? vscdbHash = null;
        byte[]? currentIdentityHash = null;
        var profileIdentityMarker = "";
        var email = "";
        var name = "";
        // Best-effort default; overridden below by the language server's authoritative userTier
        // whenever the IDE is running. The state.vscdb substring check is only a fallback and is
        // deliberately loose, so it must NOT win over the server (the blob can mention "Ultra" in
        // a list of available tiers even for a Pro account — that caused a false Ultra label).
        var plan = "Pro";

        if (File.Exists(_paths.IdeStateDb))
        {
            try
            {
                var currentIdentity = await ReadCurrentIdentityAsync(_paths.IdeStateDb, cancellationToken);
                email = currentIdentity.Email;
                if (currentIdentity.HasAuthToken || (!string.IsNullOrWhiteSpace(email) && !email.Equals("antigravity.user@google.com", StringComparison.OrdinalIgnoreCase)))
                    hasValidAuth = true;
                if (!string.IsNullOrWhiteSpace(currentIdentity.Payload))
                    currentIdentityHash = SHA256.HashData(Encoding.UTF8.GetBytes(currentIdentity.Payload));
                // Parse the authoritative tier token (e.g. "g1-pro-tier") — NOT a loose "contains
                // Ultra" check: the decoded blob also carries upsell copy like "upgrade to a Google
                // AI Ultra plan", which used to mislabel a Pro account as Ultra.
                var tier = ParseTierFromPayload(currentIdentity.Payload);
                if (tier is not null) plan = tier;
            }
            catch { }

            try
            {
                profileIdentityMarker = await ReadProfileIdentityMarkerAsync(_paths.IdeStateDb, cancellationToken);
                // Some Antigravity IDE 1.107 sessions omit oauthToken/userStatus from ItemTable,
                // but still write a per-account Google profile URL. While the IDE is running
                // this is the only durable local signal that a signed-in account is present.
                if (!string.IsNullOrWhiteSpace(profileIdentityMarker) &&
                    (allowStoppedProfileMarker || IsRunning()))
                {
                    hasValidAuth = true;
                }
            }
            catch { }

            try
            {
                var bytes = await File.ReadAllBytesAsync(_paths.IdeStateDb, cancellationToken);
                try
                {
                    // state.vscdb is rewritten by the IDE on nearly every run, so its hash is
                    // NOT a stable account identity — keep it only as a last-resort fallback.
                    vscdbHash = SHA256.HashData(bytes);
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            catch { }
        }

        // Gemini CLI can remain signed in to a different Google account. Only use its
        // identity when there is no Antigravity IDE state at all; otherwise it can make
        // a newly signed-in IDE session look like the previous account.
        if (string.IsNullOrWhiteSpace(email) && !hasIde && File.Exists(_paths.GeminiConfig))
        {
            try
            {
                var jsonBytes = await File.ReadAllBytesAsync(_paths.GeminiConfig, cancellationToken);
                try
                {
                    using var doc = JsonDocument.Parse(jsonBytes);
                    if (doc.RootElement.TryGetProperty("userSettings", out var userSettings))
                    {
                        if (userSettings.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                        {
                            email = e.GetString() ?? "";
                            hasValidAuth = true;
                        }
                        if (userSettings.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                            name = n.GetString() ?? "";
                    }
                }
                finally { CryptographicOperations.ZeroMemory(jsonBytes); }
            }
            catch { }
        }

        // The language server's GetUserStatus is authoritative for BOTH the email (so capture can
        // auto-detect it instead of asking) AND the subscription tier (so a Pro account is not
        // mislabelled Ultra by the loose state.vscdb check above). Consulted whenever the IDE is
        // running; short-cached so it can't turn every detector tick into a network probe.
        if (hasIde && liveClient is not null)
        {
            var live = await TryLiveServerStatusAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(live.Email) && !live.Email.Equals("antigravity.user@google.com", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(email)) email = live.Email;
                hasValidAuth = true;
            }
            if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(live.Name)) name = live.Name;
            if (!string.IsNullOrWhiteSpace(live.Plan)) plan = NormalizePlan(live.Plan);
        }

        // If there is no genuine authentication material (user logged out or empty database), there is no valid live session!
        if (!hasValidAuth)
            return null;

        if (string.IsNullOrWhiteSpace(name))
        {
            name = !string.IsNullOrWhiteSpace(email) ? email.Split('@')[0] : "Antigravity";
        }

        // Stable identity: derive the fingerprint from the account email when we have it,
        // so token rotation / IDE state rewrites don't make the same account look new.
        // Fall back to the (volatile but unique) state.vscdb hash only when no email is
        // available, and to plan as an absolute last resort.
        if (!string.IsNullOrWhiteSpace(email))
            fingerprintMaterial = Encoding.UTF8.GetBytes("antigravity:" + email.Trim().ToLowerInvariant());
        else if (!string.IsNullOrWhiteSpace(profileIdentityMarker))
            fingerprintMaterial = Encoding.UTF8.GetBytes("antigravity-profile:" + profileIdentityMarker.Trim());
        else if (currentIdentityHash is not null)
            fingerprintMaterial = currentIdentityHash;
        else if (vscdbHash is not null)
            fingerprintMaterial = vscdbHash;
        else
            fingerprintMaterial = Encoding.UTF8.GetBytes("antigravity:" + plan);

        var fingerprint = Convert.ToHexString(SHA256.HashData(fingerprintMaterial));
        CryptographicOperations.ZeroMemory(fingerprintMaterial);

        var bundle = await CreateBundleAsync(cancellationToken);
        return new AntigravitySessionDescriptor(
            fingerprint, hasIde, hasDesktop, plan, bundle, email, name,
            HasProfileIdentityMarker: !string.IsNullOrWhiteSpace(profileIdentityMarker));
    }

    private string _liveNameCache = "";
    private string _livePlanCache = "";
    private async Task<(string Email, string Name, string Plan)> TryLiveServerStatusAsync(CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow - _liveEmailCacheAt < TimeSpan.FromSeconds(30))
            return (_liveEmailCache, _liveNameCache, _livePlanCache);
        try
        {
            var data = await liveClient!.FetchAsync(cancellationToken);
            _liveEmailCache = data?.Email ?? "";
            _liveNameCache = data?.Name ?? "";
            _livePlanCache = data?.Plan ?? "";
        }
        catch { /* server may be mid-start; keep the previous cache */ }
        _liveEmailCacheAt = DateTimeOffset.UtcNow; // throttle probes even on failure
        return (_liveEmailCache, _liveNameCache, _livePlanCache);
    }

    // Extract the subscription tier from the decoded state.vscdb identity by its authoritative
    // token ("g1-pro-tier" → "Pro"). Returns null when no tier token is present. Deliberately does
    // NOT scan free text — the blob also contains upsell copy naming other tiers.
    internal static string? ParseTierFromPayload(string payload)
    {
        var m = Regex.Match(payload, @"g1-([a-z]+)-tier", RegexOptions.IgnoreCase);
        return m.Success ? NormalizePlan(m.Groups[1].Value) : null;
    }

    // Collapse the raw Google tier name (e.g. "Google AI Pro", "PRO", "google-ai-ultra") to a
    // short, display-friendly tier so the UI shows "Pro"/"Ultra"/"Advanced"/"Free".
    private static string NormalizePlan(string raw)
    {
        var v = raw.Trim();
        if (v.Contains("ultra", StringComparison.OrdinalIgnoreCase)) return "Ultra";
        if (v.Contains("advanced", StringComparison.OrdinalIgnoreCase)) return "Advanced";
        if (v.Contains("pro", StringComparison.OrdinalIgnoreCase)) return "Pro";
        if (v.Contains("free", StringComparison.OrdinalIgnoreCase)) return "Free";
        return v;
    }

    public async Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default)
    {
        var session = await InspectCurrentAsync(cancellationToken);
        if (session is null) return null;
        var profile = await repository.FindByFingerprintAsync(session.Fingerprint, cancellationToken);
        // Never identify a signed-in account with a known email solely by a volatile
        // state.vscdb hash when the current email could not be confirmed. Old historical
        // IDE state can otherwise make a newly signed-in account look like that profile.
        if (profile is not null && string.IsNullOrWhiteSpace(session.SuggestedEmail) && !string.IsNullOrWhiteSpace(profile.Email))
            return null;
        return profile?.Provider == AccountProvider.Antigravity ? profile : null;
    }

    public async Task<AccountProfile> CaptureCurrentAsync(string displayName, string email = "", string note = "", CancellationToken cancellationToken = default)
    {
        var wasRunning = IsRunning();
        // Inspect before stopping: current Antigravity releases no oauthToken/userStatus keys
        // and its replacement profile marker is authoritative only while the IDE is running.
        var session = await InspectCurrentAsync(cancellationToken)
            ?? throw new InvalidOperationException("Active Antigravity session not found.");
        if (wasRunning) await StopAsync(cancellationToken);
        try
        {
            // Rebuild the archive after shutdown so SQLite/WAL files cannot be skipped
            // because Antigravity still has them locked.
            session = session with { BundleBytes = await CreateBundleAsync(cancellationToken) };
            var existing = await repository.FindByFingerprintAsync(session.Fingerprint, cancellationToken);
            if (existing is null && !string.IsNullOrWhiteSpace(session.SuggestedEmail))
            {
                existing = (await repository.GetProfilesAsync(cancellationToken)).FirstOrDefault(x =>
                    x.Provider == AccountProvider.Antigravity &&
                    !string.IsNullOrWhiteSpace(x.Email) &&
                    string.Equals(x.Email, session.SuggestedEmail, StringComparison.OrdinalIgnoreCase));
            }
            var now = DateTimeOffset.UtcNow;
            var resolvedName = (displayName.Contains("current session", StringComparison.OrdinalIgnoreCase) || displayName.Contains("текущая сессия", StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrWhiteSpace(session.SuggestedName)
                ? session.SuggestedName
                : (string.IsNullOrWhiteSpace(displayName) ? (session.SuggestedName ?? "Antigravity") : displayName.Trim());
            var resolvedEmail = !string.IsNullOrWhiteSpace(email)
                ? email.Trim()
                : (!string.IsNullOrWhiteSpace(session.SuggestedEmail)
                    ? session.SuggestedEmail
                    : (existing?.Email ?? ""));
            var metadata = AccountProfileExtensions.MergeMetadata(
                existing?.Note ?? "",
                ("plan", session.PlanType),
                ("ide", session.HasIde.ToString()),
                ("desktop", session.HasDesktop.ToString()),
                ("note", string.IsNullOrWhiteSpace(note) ? null : note.Trim()));

            var profile = existing is { Provider: AccountProvider.Antigravity }
                ? existing with
                {
                    DisplayName = resolvedName,
                    Email = resolvedEmail,
                    Note = metadata,
                    Fingerprint = session.Fingerprint,
                    Status = AccountStatus.Active,
                    IsActive = true,
                    LastUsedAt = now,
                    UpdatedAt = now
                }
                : new AccountProfile(Guid.NewGuid(), resolvedName, resolvedEmail, metadata, "#4285F4", session.Fingerprint,
                    AccountStatus.Active, true, now, now, now, AccountProvider.Antigravity);

            await vault.SaveAsync(profile.Id, session.BundleBytes, cancellationToken);
            await repository.UpsertProfileAsync(profile, cancellationToken);
            await repository.SetActiveAsync(profile.Id, now, cancellationToken);
            await repository.AddHistoryAsync("antigravity-capture", profile.Id, $"Antigravity: Saved session \"{profile.DisplayName}\"", true, cancellationToken);
            return profile with { IsActive = true, Status = AccountStatus.Active };
        }
        finally
        {
            if (wasRunning) await LaunchAsync(cancellationToken);
        }
    }

    public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default) =>
        SwitchAsync(targetProfileId, relaunch, null, cancellationToken);

    public async Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default)
    {
        var locked = false;
        byte[]? rollback = null;
        var currentPhase = SwitchPhase.SavingCurrentSession;
        AccountProfile? current = null;
        try
        {
            locked = await SwitchGate.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
            if (!locked) return new(false, null, targetProfileId, null, "Another Antigravity switch is already in progress.");

            var target = await repository.GetProfileAsync(targetProfileId, cancellationToken);
            if (target is null || target.Provider != AccountProvider.Antigravity)
                return new(false, null, targetProfileId, null, "Antigravity profile not found.");

            currentPhase = SwitchPhase.SavingCurrentSession;
            progress?.Report(new SwitchProgress(SwitchPhase.SavingCurrentSession, AccountProvider.Antigravity));

            var currentSession = await InspectCurrentAsync(cancellationToken);
            current = currentSession is null
                ? null
                : await repository.FindByFingerprintAsync(currentSession.Fingerprint, cancellationToken);
            if (current is not null && current.Provider != AccountProvider.Antigravity)
                current = null;
            if (currentSession is not null && current is null)
                return new(false, null, targetProfileId, null, "Current Antigravity session is not saved yet.", true, SwitchPhase.SavingCurrentSession);

            currentPhase = SwitchPhase.ClosingProcesses;
            progress?.Report(new SwitchProgress(SwitchPhase.ClosingProcesses, AccountProvider.Antigravity));

            await StopAsync(cancellationToken);
            rollback = currentSession is null ? null : await CreateBundleAsync(cancellationToken);

            if (current is not null && rollback is not null)
                await vault.SaveAsync(current.Id, rollback, cancellationToken);

            currentPhase = SwitchPhase.RestoringTargetSession;
            progress?.Report(new SwitchProgress(SwitchPhase.RestoringTargetSession, AccountProvider.Antigravity));

            var targetBundle = await vault.ReadAsync(targetProfileId, cancellationToken);
            await RestoreBundleAsync(targetBundle, cancellationToken);

            currentPhase = SwitchPhase.VerifyingAccount;
            progress?.Report(new SwitchProgress(SwitchPhase.VerifyingAccount, AccountProvider.Antigravity));

            AntigravitySessionDescriptor? verified = null;
            for (var attempt = 0; attempt < 3 && verified is null; attempt++)
            {
                verified = await InspectCurrentCoreAsync(allowStoppedProfileMarker: true, cancellationToken);
                if (verified is null && attempt < 2)
                    await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
            }

            var fingerprintOwner = verified is null
                ? null
                : await repository.FindByFingerprintAsync(verified.Fingerprint, cancellationToken);
            var emailMatches = verified is not null &&
                !string.IsNullOrWhiteSpace(verified.SuggestedEmail) &&
                !string.IsNullOrWhiteSpace(target.Email) &&
                string.Equals(verified.SuggestedEmail, target.Email, StringComparison.OrdinalIgnoreCase);
            var profileMarkerMatchesTargetBundle = verified?.HasProfileIdentityMarker == true &&
                (fingerprintOwner is null || fingerprintOwner.Id == target.Id);
            var identityOk = verified is not null &&
                (verified.Fingerprint == target.Fingerprint || emailMatches || profileMarkerMatchesTargetBundle);

            if (!identityOk)
            {
                var detail = verified is null
                    ? "restored session contains no readable account identity"
                    : fingerprintOwner is not null && fingerprintOwner.Id != target.Id
                        ? "restored session belongs to another saved account"
                        : "restored account does not match the target";
                throw new CryptographicException($"Antigravity session verification failed after switch ({detail}).");
            }

            // Migrate profiles captured before IDE 1.107 to the new per-account marker.
            // Vault entries are keyed by profile ID, so changing the fingerprint is safe.
            if (verified!.HasProfileIdentityMarker && verified.Fingerprint != target.Fingerprint && fingerprintOwner is null)
            {
                target = target with { Fingerprint = verified.Fingerprint, UpdatedAt = DateTimeOffset.UtcNow };
                await repository.UpsertProfileAsync(target, cancellationToken);
            }

            await repository.SetActiveAsync(target.Id, DateTimeOffset.UtcNow, cancellationToken);
            var sourceName = current?.DisplayName;
            var transition = sourceName is not null ? $"{sourceName} → {target.DisplayName}" : target.DisplayName;
            await repository.AddHistoryAsync("antigravity-switch", target.Id, $"Antigravity: {transition}", true, cancellationToken);

            if (relaunch)
            {
                currentPhase = SwitchPhase.LaunchingProcesses;
                progress?.Report(new SwitchProgress(SwitchPhase.LaunchingProcesses, AccountProvider.Antigravity));
                await LaunchAsync(cancellationToken);
            }

            currentPhase = SwitchPhase.Completed;
            progress?.Report(new SwitchProgress(SwitchPhase.Completed, AccountProvider.Antigravity));

            return new(true, current?.Id, target.Id, null, "Antigravity session switched.");
        }
        catch (Exception ex)
        {
            var rollbackRestored = rollback is null;
            if (rollback is not null)
                try
                {
                    await RestoreBundleAsync(rollback, CancellationToken.None);
                    rollbackRestored = true;
                }
                catch { }
            var sourceName = current?.DisplayName;
            var targetProfile = await repository.GetProfileAsync(targetProfileId, cancellationToken);
            if (currentPhase == SwitchPhase.VerifyingAccount && targetProfile is not null)
            {
                await repository.UpsertProfileAsync(targetProfile with
                {
                    Status = AccountStatus.ReauthRequired,
                    IsActive = false,
                    UpdatedAt = DateTimeOffset.UtcNow
                }, CancellationToken.None);
            }
            var targetName = targetProfile?.DisplayName ?? targetProfileId.ToString();
            var transition = sourceName is not null ? $"{sourceName} → {targetName}" : targetName;
            await repository.AddHistoryAsync("antigravity-switch", targetProfileId, $"Antigravity: {transition} — {ex.Message}", false, cancellationToken);
            if (relaunch) await LaunchAsync(cancellationToken);
            var prefix = rollbackRestored
                ? "Failed to switch Antigravity. Original session restored: "
                : "Failed to switch Antigravity, and the original session could not be restored: ";
            return new(false, null, targetProfileId, null, prefix + ex.Message, false, currentPhase);
        }
        finally
        {
            if (rollback is not null) CryptographicOperations.ZeroMemory(rollback);
            if (locked) SwitchGate.Release();
        }
    }

    public Task LaunchAsync(CancellationToken cancellationToken = default) =>
        _processController.LaunchAsync(cancellationToken);

    public async Task LaunchLoginAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var session = await InspectCurrentAsync(cancellationToken);
        var current = session is null ? null : await GetLiveProfileAsync(cancellationToken);
        if (session is not null && current is null)
            throw new InvalidOperationException("Current Antigravity session must be saved before signing in to another account.");

        await StopAsync(cancellationToken);
        if (session is not null && current is not null)
            await vault.SaveAsync(current.Id, session.BundleBytes, cancellationToken);

        try
        {
            await ClearAuthenticationStateAsync(_paths.IdeStateDb, cancellationToken);
            await ClearAuthenticationStateAsync(_paths.IdeStateDbBackup, cancellationToken);
            await LaunchAsync(cancellationToken);
        }
        catch
        {
            if (session is not null)
                await RestoreBundleAsync(session.BundleBytes, CancellationToken.None);
            throw;
        }
    }

    public Task StopAsync(CancellationToken ct = default) => _processController.StopAsync(ct);

    private async Task<byte[]> CreateBundleAsync(CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
        {
            await TryAddFileAsync(archive, _paths.IdeStateDb, "ide/state.vscdb", cancellationToken);
            await TryAddFileAsync(archive, _paths.IdeStateDbBackup, "ide/state.vscdb.backup", cancellationToken);
            await TryAddFileAsync(archive, _paths.IdeStorageJson, "ide/storage.json", cancellationToken);
            await TryAddFileAsync(archive, Path.Combine(_paths.IdeGlobalStorage, "usage.json"), "ide/usage.json", cancellationToken);
            await TryAddFileAsync(archive, _paths.DesktopAppStorage, "desktop/app_storage.json", cancellationToken);
            await TryAddFileAsync(archive, _paths.DesktopPreferences, "desktop/Preferences", cancellationToken);
            await TryAddFileAsync(archive, _paths.DesktopLocalState, "desktop/Local State", cancellationToken);
            await TryAddFileAsync(archive, _paths.GeminiSettings, "gemini/settings.json", cancellationToken);
            await TryAddFileAsync(archive, _paths.GeminiConfig, "gemini/config/config.json", cancellationToken);
            await TryAddFileAsync(archive, Path.Combine(_paths.GeminiRoot, "usage.json"), "gemini/usage.json", cancellationToken);
            await TryAddFileAsync(archive, _paths.GeminiState, "gemini/antigravity/antigravity_state.pbtxt", cancellationToken);
        }
        return memory.ToArray();
    }

    private async Task RestoreBundleAsync(byte[] bundleBytes, CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream(bundleBytes, false);
        using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            var destination = entry.FullName switch
            {
                "ide/state.vscdb" => _paths.IdeStateDb,
                "ide/state.vscdb.backup" => _paths.IdeStateDbBackup,
                "ide/storage.json" => _paths.IdeStorageJson,
                "ide/usage.json" => Path.Combine(_paths.IdeGlobalStorage, "usage.json"),
                "desktop/app_storage.json" => _paths.DesktopAppStorage,
                "desktop/Preferences" => _paths.DesktopPreferences,
                "desktop/Local State" => _paths.DesktopLocalState,
                "gemini/settings.json" => _paths.GeminiSettings,
                "gemini/config/config.json" => _paths.GeminiConfig,
                "gemini/usage.json" => Path.Combine(_paths.GeminiRoot, "usage.json"),
                "gemini/antigravity/antigravity_state.pbtxt" => _paths.GeminiState,
                _ => null
            };

            if (destination is null) continue;
            var directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            await using var source = entry.Open();
            await using var target = await OpenDestinationForRestoreAsync(
                destination, TimeSpan.FromSeconds(15), cancellationToken);
            await source.CopyToAsync(target, cancellationToken);
        }
    }

    internal static async Task<FileStream> OpenDestinationForRestoreAsync(
        string destination,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        IOException? lastError = null;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // FileShare.Read so a background scanner reading the file cannot block the
                // restore write (matches WaitForExclusiveAccessAsync's tolerance).
                return new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.Read);
            }
            catch (IOException ex)
            {
                lastError = ex;
                if (DateTimeOffset.UtcNow >= deadline) break;
                await Task.Delay(200, cancellationToken);
            }
        }
        while (true);

        throw new IOException($"Timed out waiting for exclusive access to '{destination}'.", lastError);
    }



    private static async Task TryAddFileAsync(ZipArchive archive, string sourcePath, string entryName, CancellationToken ct)
    {
        if (!File.Exists(sourcePath)) return;
        var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
        await using var target = entry.Open();
        await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        await source.CopyToAsync(target, ct);
    }

    internal static async Task ClearAuthenticationStateAsync(string databasePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(databasePath)) return;

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            DELETE FROM ItemTable
            WHERE key IN (
                'antigravityUnifiedStateSync.oauthToken',
                'antigravityUnifiedStateSync.userStatus',
                'antigravityUnifiedStateSync.modelCredits',
                'antigravity.profileUrl'
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal static async Task<(bool HasAuthToken, string Email, string Payload)> ReadCurrentIdentityAsync(
        string databasePath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(databasePath)) return (false, "", "");

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT key, value FROM ItemTable
            WHERE key IN (
                'antigravityUnifiedStateSync.oauthToken',
                'antigravityUnifiedStateSync.userStatus'
            );
            """;

        var payload = new StringBuilder();
        var hasAuthToken = false;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = reader.GetString(0);
            var value = reader.GetValue(1);
            var text = value switch
            {
                byte[] bytes => Encoding.UTF8.GetString(bytes),
                _ => Convert.ToString(value) ?? ""
            };
            if (key == "antigravityUnifiedStateSync.oauthToken")
            {
                var trimmed = text.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed) && trimmed != "{}" && trimmed != "null" && trimmed != "\"\"" && trimmed != "[]" && trimmed.Length > 4)
                {
                    hasAuthToken = true;
                }
            }
            payload.AppendLine(text);
            AppendDecodedBase64(payload, text, depth: 0);
        }

        var expanded = payload.ToString();
        var emailMatch = Regex.Match(expanded, @"[\w.\-]+@[\w\-]+(?:\.[\w\-]+)+", RegexOptions.IgnoreCase);
        return (hasAuthToken, emailMatch.Success ? emailMatch.Value : "", expanded);
    }

    internal static async Task<string> ReadProfileIdentityMarkerAsync(
        string databasePath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(databasePath)) return "";
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM ItemTable WHERE key = 'antigravity.profileUrl' LIMIT 1";
        var value = await command.ExecuteScalarAsync(cancellationToken);
        var marker = value switch
        {
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            _ => Convert.ToString(value) ?? ""
        };
        return Uri.TryCreate(marker.Trim(), UriKind.Absolute, out var uri) &&
               uri.Scheme is "https" or "http" &&
               uri.Host.EndsWith("googleusercontent.com", StringComparison.OrdinalIgnoreCase)
            ? uri.GetLeftPart(UriPartial.Path)
            : "";
    }

    private static void AppendDecodedBase64(StringBuilder destination, string text, int depth)
    {
        if (depth >= 3 || string.IsNullOrWhiteSpace(text)) return;
        foreach (Match match in Regex.Matches(text, @"(?<![A-Za-z0-9+/])[A-Za-z0-9+/]{16,}={0,2}(?![A-Za-z0-9+/])"))
        {
            try
            {
                var encoded = match.Value;
                var padding = encoded.Length % 4;
                if (padding != 0) encoded = encoded.PadRight(encoded.Length + 4 - padding, '=');
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                destination.AppendLine(decoded);
                AppendDecodedBase64(destination, decoded, depth + 1);
            }
            catch (FormatException) { }
        }
    }

    private static bool HasVisibleWindow(Process process)
    {
        try { return process.MainWindowHandle != IntPtr.Zero && !string.IsNullOrWhiteSpace(process.MainWindowTitle); }
        catch { return false; }
    }
}
