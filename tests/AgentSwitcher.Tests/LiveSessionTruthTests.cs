using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class LiveSessionTruthTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "as-livetruth-tests-" + Guid.NewGuid().ToString("N"));

    private AppPaths Paths() => new(
        _root,
        Path.Combine(_root, "app.db"),
        Path.Combine(_root, "vault"),
        Path.Combine(_root, "backups"),
        Path.Combine(_root, ".codex"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private static byte[] CodexAuthJson(string accountId, string email, string token = "test-token")
    {
        var json = JsonSerializer.Serialize(new
        {
            account_id = accountId,
            tokens = new
            {
                access_token = token,
                id_token = "eyJhbGciOiJIUzI1NiJ9." + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{{\"email\":\"{email}\"}}")) + ".sig"
            }
        });
        return Encoding.UTF8.GetBytes(json);
    }

    private static void CreateAntigravityStateDb(string path, string? oauthToken, string? userStatus, string? profileUrl = null)
    {
        SqliteConnection.ClearAllPools();
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }

        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS ItemTable (key TEXT PRIMARY KEY, value TEXT); DELETE FROM ItemTable;";
            cmd.ExecuteNonQuery();

            if (oauthToken is not null)
            {
                using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT INTO ItemTable (key, value) VALUES ('antigravityUnifiedStateSync.oauthToken', $val);";
                ins.Parameters.AddWithValue("$val", oauthToken);
                ins.ExecuteNonQuery();
            }

            if (userStatus is not null)
            {
                using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT INTO ItemTable (key, value) VALUES ('antigravityUnifiedStateSync.userStatus', $val);";
                ins.Parameters.AddWithValue("$val", userStatus);
                ins.ExecuteNonQuery();
            }

            if (profileUrl is not null)
            {
                using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT INTO ItemTable (key, value) VALUES ('antigravity.profileUrl', $val);";
                ins.Parameters.AddWithValue("$val", profileUrl);
                ins.ExecuteNonQuery();
            }
        }
        SqliteConnection.ClearAllPools();
    }

    // ==========================================
    // ANTIGRAVITY LOGOUT & RECONCILIATION TESTS
    // ==========================================

    [Fact]
    public async Task Antigravity_WhenLoggedOut_WithEmptyOrMissingOauthToken_InspectCurrentReturnsNull()
    {
        var paths = AntigravityPaths.FromRoot(_root);
        Directory.CreateDirectory(paths.IdeGlobalStorage);

        // Residue left after sign-out: oauthToken is empty, userStatus has no signed-in user
        CreateAntigravityStateDb(paths.IdeStateDb, oauthToken: "", userStatus: "{\"email\":\"\",\"userTier\":\"g1-pro-tier\"}");

        var appPaths = Paths(); appPaths.EnsureDirectories();
        var repo = new SqliteProfileRepository(appPaths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(appPaths);
        var service = new AntigravitySessionService(repo, vault, liveClient: null, paths: paths, processController: new FakeAntigravityProcesses());

        var inspected = await service.InspectCurrentAsync();

        // Must NOT recognize residue as a live session
        Assert.Null(inspected);
    }

    [Fact]
    public async Task Antigravity_NewIdeSchema_UsesProfileMarkerOnlyWhileIdeRuns()
    {
        var paths = AntigravityPaths.FromRoot(_root);
        Directory.CreateDirectory(paths.IdeGlobalStorage);
        CreateAntigravityStateDb(
            paths.IdeStateDb,
            oauthToken: null,
            userStatus: null,
            profileUrl: "https://lh3.googleusercontent.com/a/test-account-marker");

        var appPaths = Paths(); appPaths.EnsureDirectories();
        var repo = new SqliteProfileRepository(appPaths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(appPaths);

        var runningService = new AntigravitySessionService(
            repo, vault, liveClient: null, paths: paths,
            processController: new FakeAntigravityProcesses(running: true));
        var running = await runningService.InspectCurrentAsync();

        Assert.NotNull(running);
        Assert.True(running!.HasProfileIdentityMarker);
        Assert.Empty(running.SuggestedEmail);

        var stoppedService = new AntigravitySessionService(
            repo, vault, liveClient: null, paths: paths,
            processController: new FakeAntigravityProcesses());
        Assert.Null(await stoppedService.InspectCurrentAsync());
    }

    [Fact]
    public async Task Antigravity_UnknownLiveProfileMarker_ClearsStaleSavedActiveProfile()
    {
        var appPaths = Paths(); appPaths.EnsureDirectories();
        var repo = new SqliteProfileRepository(appPaths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(appPaths);
        var now = DateTimeOffset.UtcNow;
        var stale = new AccountProfile(
            Guid.NewGuid(), "Old account", "old@example.com", "", "#4285F4", "old-fingerprint",
            AccountStatus.Active, true, now, now, now, AccountProvider.Antigravity);
        await repo.UpsertProfileAsync(stale);
        await repo.SetActiveAsync(stale.Id, now);

        var live = new AntigravitySessionDescriptor(
            "new-profile-marker", true, false, "Pro", [1], "", "Antigravity",
            HasProfileIdentityMarker: true);
        var detector = new LiveSessionDetector(
            repo, vault, new LiveAuthFileStore(appPaths), new JsonAuthSessionInspector(),
            new FakeUsageProvider(null), new FakeClaudeSessionService(null), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(live, running: true),
            new FakeAntigravityUsageProvider(), new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Antigravity, fetchUsage: false);

        Assert.NotNull(detected);
        Assert.Null(detected!.MatchedProfile);
        Assert.True(detected.IsMismatch);
        Assert.False((await repo.GetProfileAsync(stale.Id))!.IsActive);
    }

    [Fact]
    public async Task Antigravity_WhenLoggedOut_DetectAsyncReconcilesStaleActiveProfileInDatabase()
    {
        var appPaths = Paths(); appPaths.EnsureDirectories();
        var repo = new SqliteProfileRepository(appPaths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(appPaths);

        var now = DateTimeOffset.UtcNow;
        var profileA = new AccountProfile(Guid.NewGuid(), "Antigravity Profile A", "user_a@example.com", "", "#4285F4", "fp_ag_a", AccountStatus.Active, true, now, now, now, AccountProvider.Antigravity);
        await repo.UpsertProfileAsync(profileA);
        await repo.SetActiveAsync(profileA.Id, now);

        // Host machine is logged out: FakeAntigravitySessionService returns null
        var fakeAntigravityService = new FakeAntigravitySessionService(null);
        var detector = new LiveSessionDetector(
            repo, vault, new LiveAuthFileStore(appPaths), new JsonAuthSessionInspector(),
            new FakeUsageProvider(null), new FakeClaudeSessionService(null), new FakeClaudeUsageProvider(),
            fakeAntigravityService, new FakeAntigravityUsageProvider(), new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Antigravity, fetchUsage: false);

        Assert.Null(detected);

        // Verify SQLite is reconciled: profileA is NO LONGER active
        var profiles = await repo.GetProfilesAsync();
        var updatedProfileA = profiles.First(x => x.Id == profileA.Id);
        Assert.False(updatedProfileA.IsActive);
        Assert.Equal(AccountStatus.Available, updatedProfileA.Status);
    }

    [Fact]
    public async Task Antigravity_TransientUnreadableStateWhileIdeRuns_DoesNotClearActiveProfile()
    {
        var appPaths = Paths(); appPaths.EnsureDirectories();
        var repo = new SqliteProfileRepository(appPaths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(appPaths);
        var now = DateTimeOffset.UtcNow;
        var profile = new AccountProfile(
            Guid.NewGuid(), "Antigravity Profile", "user@example.com", "", "#4285F4", "fp_ag",
            AccountStatus.Active, true, now, now, now, AccountProvider.Antigravity);
        await repo.UpsertProfileAsync(profile);
        await repo.SetActiveAsync(profile.Id, now);

        var detector = new LiveSessionDetector(
            repo, vault, new LiveAuthFileStore(appPaths), new JsonAuthSessionInspector(),
            new FakeUsageProvider(null), new FakeClaudeSessionService(null), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(null, running: true),
            new FakeAntigravityUsageProvider(), new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Antigravity, fetchUsage: false);

        Assert.Null(detected);
        var unchanged = await repo.GetProfileAsync(profile.Id);
        Assert.NotNull(unchanged);
        Assert.True(unchanged!.IsActive);
        Assert.Equal(AccountStatus.Active, unchanged.Status);
    }

    [Fact]
    public async Task Antigravity_WhenLoggedOut_AllowsSwitchingToSavedTargetProfileWithoutBlock()
    {
        var appPaths = Paths(); appPaths.EnsureDirectories();
        var repo = new SqliteProfileRepository(appPaths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(appPaths);

        var targetPaths = AntigravityPaths.FromRoot(_root);
        Directory.CreateDirectory(targetPaths.IdeGlobalStorage);

        // Target profile B bundle data
        CreateAntigravityStateDb(targetPaths.IdeStateDb, oauthToken: "valid-secret-token-b", userStatus: "{\"email\":\"target_b@example.com\"}");

        var serviceForBundle = new AntigravitySessionService(repo, vault, liveClient: null, paths: targetPaths, processController: new FakeAntigravityProcesses());
        var bundleDescriptor = await serviceForBundle.InspectCurrentAsync();
        Assert.NotNull(bundleDescriptor);

        var now = DateTimeOffset.UtcNow;
        var profileB = new AccountProfile(Guid.NewGuid(), "Account B", "target_b@example.com", "", "#4285F4", bundleDescriptor!.Fingerprint, AccountStatus.Available, false, now, now, now, AccountProvider.Antigravity);
        await repo.UpsertProfileAsync(profileB);
        await vault.SaveAsync(profileB.Id, bundleDescriptor.BundleBytes);

        // Now user logs out: erase token in state.vscdb
        CreateAntigravityStateDb(targetPaths.IdeStateDb, oauthToken: null, userStatus: null);

        var service = new AntigravitySessionService(repo, vault, liveClient: null, paths: targetPaths, processController: new FakeAntigravityProcesses());

        // Switching to Profile B must succeed directly and NOT return "Current Antigravity session is not saved yet."
        var switchResult = await service.SwitchAsync(profileB.Id, relaunch: false);

        Assert.True(switchResult.Success, switchResult.Message);
        Assert.Equal(profileB.Id, switchResult.TargetProfileId);

        var updatedProfiles = await repo.GetProfilesAsync();
        var updatedB = updatedProfiles.First(x => x.Id == profileB.Id);
        Assert.True(updatedB.IsActive);
        Assert.Equal(AccountStatus.Active, updatedB.Status);
    }

    // ==========================================
    // CODEX LOGOUT & RECONCILIATION TESTS
    // ==========================================

    [Fact]
    public async Task Codex_WhenLoggedOutOrMissingAuthJson_GetLiveSessionReturnsNullAndReconcilesActive()
    {
        var appPaths = Paths(); appPaths.EnsureDirectories();
        var repo = new SqliteProfileRepository(appPaths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(appPaths);
        var liveStore = new LiveAuthFileStore(appPaths);
        var inspector = new JsonAuthSessionInspector();
        var switcher = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeCodexProcesses(), new EncryptedBackupService(appPaths));

        var now = DateTimeOffset.UtcNow;
        var profileA = new AccountProfile(Guid.NewGuid(), "Codex A", "user_a@example.com", "", "#2F80ED", "fp_codex_a", AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(profileA);
        await repo.SetActiveAsync(profileA.Id, now);

        // auth.json is missing
        await liveStore.RemoveAsync();

        var liveSession = await switcher.GetLiveSessionAsync();
        Assert.Null(liveSession);

        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, new FakeUsageProvider(null),
            new FakeClaudeSessionService(null), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(null), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Codex, fetchUsage: false);
        Assert.Null(detected);

        // Verify active state is cleared
        var profiles = await repo.GetProfilesAsync();
        var updatedA = profiles.First(x => x.Id == profileA.Id);
        Assert.False(updatedA.IsActive);
        Assert.Equal(AccountStatus.Available, updatedA.Status);
    }

    [Fact]
    public async Task Codex_WhenEmptyOrCorruptAuthJson_GetLiveSessionReturnsNullSafely()
    {
        var appPaths = Paths(); appPaths.EnsureDirectories();
        var liveStore = new LiveAuthFileStore(appPaths);
        var repo = new SqliteProfileRepository(appPaths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(appPaths);
        var switcher = new AccountSwitchService(repo, vault, new JsonAuthSessionInspector(), liveStore, new FakeCodexProcesses(), new EncryptedBackupService(appPaths));

        // Write 0-byte file
        await liveStore.ReplaceAtomicAsync(Array.Empty<byte>());
        Assert.Null(await switcher.GetLiveSessionAsync());

        // Write corrupt JSON
        await liveStore.ReplaceAtomicAsync(Encoding.UTF8.GetBytes("{ not valid json }"));
        Assert.Null(await switcher.GetLiveSessionAsync());

        // Write JSON missing required tokens
        await liveStore.ReplaceAtomicAsync(Encoding.UTF8.GetBytes("{\"something_else\":\"123\"}"));
        Assert.Null(await switcher.GetLiveSessionAsync());
    }

    [Fact]
    public async Task Codex_WhenLoggedOut_AllowsSwitchingToSavedTargetProfile()
    {
        var appPaths = Paths(); appPaths.EnsureDirectories();
        var repo = new SqliteProfileRepository(appPaths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(appPaths);
        var liveStore = new LiveAuthFileStore(appPaths);
        var inspector = new JsonAuthSessionInspector();
        var switcher = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeCodexProcesses(), new EncryptedBackupService(appPaths));

        var now = DateTimeOffset.UtcNow;
        var targetAuthBytes = CodexAuthJson("acc_target", "target@example.com");
        var desc = inspector.Inspect(targetAuthBytes);

        var targetProfile = new AccountProfile(Guid.NewGuid(), "Target Profile", "target@example.com", "", "#2F80ED", desc.Fingerprint, AccountStatus.Available, false, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(targetProfile);
        await vault.SaveAsync(targetProfile.Id, targetAuthBytes);

        // Host is logged out (auth.json missing)
        await liveStore.RemoveAsync();

        // Switch to target profile
        var result = await switcher.SwitchAsync(targetProfile.Id, stopRunningCodex: true);

        Assert.True(result.Success, result.Message);
        Assert.Equal(targetProfile.Id, result.TargetProfileId);

        // auth.json on disk now contains target's session
        var live = await switcher.GetLiveSessionAsync();
        Assert.NotNull(live);
        Assert.Equal("target@example.com", live!.SuggestedEmail);

        var profiles = await repo.GetProfilesAsync();
        Assert.True(profiles.First(x => x.Id == targetProfile.Id).IsActive);
    }

    [Fact]
    public async Task Codex_WhenSaveEmptySessionAttempted_ThrowsInvalidOperationException()
    {
        var appPaths = Paths(); appPaths.EnsureDirectories();
        var repo = new SqliteProfileRepository(appPaths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(appPaths);
        var detector = new LiveSessionDetector(
            repo, vault, new LiveAuthFileStore(appPaths), new JsonAuthSessionInspector(),
            new FakeUsageProvider(null), new FakeClaudeSessionService(null), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(null), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var emptyDetected = new DetectedLiveSession(
            AccountProvider.Codex, "", "Empty", "", "", null, true, null,
            SessionBytes: Array.Empty<byte>(), HasValidAuth: false);

        Assert.False(emptyDetected.IsSaveable);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            detector.ImportDetectedSessionAsync(emptyDetected));
    }

    // ==========================================
    // CLAUDE LOGOUT & RECONCILIATION TESTS
    // ==========================================

    [Fact]
    public async Task Claude_WhenLoggedOut_DetectAsyncReconcilesStaleActiveStateAndAllowsSwitch()
    {
        var appPaths = Paths(); appPaths.EnsureDirectories();
        var repo = new SqliteProfileRepository(appPaths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(appPaths);

        var now = DateTimeOffset.UtcNow;
        var profileA = new AccountProfile(Guid.NewGuid(), "Claude Profile A", "user_a@example.com", "", "#D97757", "fp_claude_a", AccountStatus.Active, true, now, now, now, AccountProvider.Claude);
        await repo.UpsertProfileAsync(profileA);
        await repo.SetActiveAsync(profileA.Id, now);

        var fakeClaudeService = new FakeClaudeSessionService(null);
        var detector = new LiveSessionDetector(
            repo, vault, new LiveAuthFileStore(appPaths), new JsonAuthSessionInspector(),
            new FakeUsageProvider(null), fakeClaudeService, new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(null), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Claude, fetchUsage: false);
        Assert.Null(detected);

        // Verify active state is cleared
        var profiles = await repo.GetProfilesAsync();
        var updatedA = profiles.First(x => x.Id == profileA.Id);
        Assert.False(updatedA.IsActive);
        Assert.Equal(AccountStatus.Available, updatedA.Status);
    }

    // ==========================================
    // CROSS-PROVIDER ACTIVE RECONCILIATION MATRIX
    // ==========================================

    [Fact]
    public async Task Reconciliation_CaseB_WhenLiveMatchesDifferentSavedProfile_SwitchesActiveProfile()
    {
        var appPaths = Paths(); appPaths.EnsureDirectories();
        var repo = new SqliteProfileRepository(appPaths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(appPaths);
        var liveStore = new LiveAuthFileStore(appPaths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var profileA = new AccountProfile(Guid.NewGuid(), "Codex A", "user_a@example.com", "", "#2F80ED", "fp_a", AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        var profileB = new AccountProfile(Guid.NewGuid(), "Codex B", "user_b@example.com", "", "#2F80ED", "fp_b", AccountStatus.Available, false, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(profileA);
        await repo.UpsertProfileAsync(profileB);
        await repo.SetActiveAsync(profileA.Id, now);

        // Put profile B's session in liveStore
        var liveBytes = CodexAuthJson("acc_b", "user_b@example.com");
        var descB = inspector.Inspect(liveBytes);
        await repo.UpsertProfileAsync(profileB with { Fingerprint = descB.Fingerprint });
        await liveStore.ReplaceAtomicAsync(liveBytes);

        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, new FakeUsageProvider(null),
            new FakeClaudeSessionService(null), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(null), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Codex, fetchUsage: false);

        Assert.NotNull(detected);
        Assert.NotNull(detected.MatchedProfile);
        Assert.Equal(profileB.Id, detected.MatchedProfile!.Id);

        // Verify DB reconciled: B is active, A is inactive
        var profiles = await repo.GetProfilesAsync();
        Assert.False(profiles.First(x => x.Id == profileA.Id).IsActive);
        Assert.True(profiles.First(x => x.Id == profileB.Id).IsActive);
    }

    [Fact]
    public void AccountRowViewModel_WhenProfileNotActive_ShowsSwitchAction_AndNotOpenIde()
    {
        var now = DateTimeOffset.UtcNow;
        var profile = new AccountProfile(Guid.NewGuid(), "Antigravity User", "user@example.com", "plan=Pro", "#4285F4", "fp_ag", AccountStatus.Available, false, now, null, now, AccountProvider.Antigravity);

        var row = new AccountRowViewModel(
            profile,
            usage: null,
            english: true,
            apiActive: false,
            showFullEmail: true);

        Assert.False(row.IsCurrentlyUsed);
        Assert.False(row.ShowAntigravityOpenIdeButton);
        Assert.Equal("Switch", row.SwitchButtonText);
        Assert.True(row.CanSwitch);
    }

    // ==========================================
    // FAKE SERVICE HELPERS
    // ==========================================

    private sealed class FakeAntigravityProcesses(bool running = false) : IAntigravityProcessController
    {
        public bool IsRunning() => running;
        public bool IsOpen() => running;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeCodexProcesses : ICodexProcessService
    {
        public bool IsRunning() => false;
        public bool IsOpen() => false;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeUsageProvider(UsageSnapshot? snapshot) : IUsageProvider
    {
        public Task<UsageSnapshot> FetchAsync(Guid profileId, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshot ?? new UsageSnapshot(profileId, [], DateTimeOffset.UtcNow, true, "OK", "Plus"));
    }

    private sealed class FakeClaudeSessionService(ClaudeSessionDescriptor? live) : IClaudeSessionService
    {
        public bool IsOpen() => false;
        public bool IsRunning() => false;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ClaudeSessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult(live);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string note = "", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> RefreshTokenIfExpiredAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class FakeClaudeUsageProvider : IClaudeUsageProvider
    {
        public Task<UsageSnapshot> FetchAsync(AccountProfile profile, ReadOnlyMemory<byte> sessionBundle, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UsageSnapshot(profile.Id, [], DateTimeOffset.UtcNow, true, "OK", "Pro"));
    }

    private sealed class FakeAntigravitySessionService(AntigravitySessionDescriptor? live, bool running = false) : IAntigravitySessionService
    {
        public bool IsOpen() => false;
        public bool IsRunning() => running;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AntigravitySessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult(live);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string email = "", string note = "", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FakeAntigravityUsageProvider : IAntigravityUsageProvider
    {
        public Task<UsageSnapshot> FetchAsync(AccountProfile profile, ReadOnlyMemory<byte> sessionBundle, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UsageSnapshot(profile.Id, [], DateTimeOffset.UtcNow, true, "OK", "Google AI Pro"));
    }

    private sealed class FakeAntigravityLiveClient : IAntigravityLiveClient
    {
        public Task<AntigravityLiveData?> FetchAsync(CancellationToken cancellationToken = default) => Task.FromResult<AntigravityLiveData?>(null);
    }
}
