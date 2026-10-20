using System.Text;
using System.Text.Json;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.Tests;

// Regression coverage for Codex account switching: the previous session must
// never be lost or overwritten by a foreign one, even when the switch fails.
public sealed class CodexSwitchSafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cas-codex-switch-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Switch_RoundTrip_PreservesBothSessions()
    {
        var (service, repo, live, vault, inspector) = await CreateServiceAsync();
        var now = DateTimeOffset.UtcNow;
        var bytesA = AuthWithEmail("account-a", "token-a", "a@example.com");
        var bytesB = AuthWithEmail("account-b", "token-b", "b@example.com");
        var profileA = await AddProfileAsync(repo, vault, "Acc A", "a@example.com", bytesA, now);
        var profileB = await AddProfileAsync(repo, vault, "Acc B", "b@example.com", bytesB, now);
        await live.ReplaceAtomicAsync(bytesA, CancellationToken.None);
        _ = inspector;

        var toB = await service.SwitchAsync(profileB.Id, true);
        Assert.True(toB.Success);
        Assert.Equal(bytesB, await live.ReadAsync());

        var toA = await service.SwitchAsync(profileA.Id, true);
        Assert.True(toA.Success);
        Assert.Equal(bytesA, await live.ReadAsync());
        // The session that was live before the first switch survived the round trip.
        Assert.Equal(bytesA, await vault.ReadAsync(profileA.Id));
        Assert.True((await repo.GetProfileAsync(profileA.Id))!.IsActive);
    }

    [Fact]
    public async Task Switch_TargetWithoutSavedSession_FailsAndKeepsLiveSession()
    {
        var (service, repo, live, vault, _) = await CreateServiceAsync();
        var now = DateTimeOffset.UtcNow;
        var bytesA = AuthWithEmail("account-a", "token-a", "a@example.com");
        var profileA = await AddProfileAsync(repo, vault, "Acc A", "a@example.com", bytesA, now);
        var profileB = await AddProfileAsync(repo, "Acc B", "b@example.com", "fingerprint-b", now);

        await live.ReplaceAtomicAsync(bytesA, CancellationToken.None);

        var result = await service.SwitchAsync(profileB.Id, true);
        Assert.False(result.Success);
        Assert.False(result.RequiresCurrentSessionCapture);
        // Pre-switch live bytes are restored from memory, not from a stale backup file.
        Assert.Equal(bytesA, await live.ReadAsync());
        Assert.False((await repo.GetProfileAsync(profileB.Id))!.IsActive);
        _ = profileA;
    }

    [Fact]
    public async Task Switch_StaleBackupFile_NeverOverwritesLiveSessionOnFailure()
    {
        var (service, repo, live, vault, backups) = await CreateServiceAsync();
        var now = DateTimeOffset.UtcNow;
        var bytesA = AuthWithEmail("account-a", "token-a", "a@example.com");
        await AddProfileAsync(repo, vault, "Acc A", "a@example.com", bytesA, now);
        var profileB = await AddProfileAsync(repo, "Acc B", "b@example.com", "fingerprint-b", now);
        await live.ReplaceAtomicAsync(bytesA, CancellationToken.None);

        // Simulate an old backup from days ago: a failed switch must NOT restore this.
        backups.ConfiguredLatest = AuthWithEmail("account-stale", "token-stale", "stale@example.com");

        var result = await service.SwitchAsync(profileB.Id, true);
        Assert.False(result.Success);
        Assert.Equal(bytesA, await live.ReadAsync());
    }

    [Fact]
    public async Task Switch_MismatchedVaultBytes_DoesNotActivateForeignAccount()
    {
        var (service, repo, live, vault, _) = await CreateServiceAsync();
        var now = DateTimeOffset.UtcNow;
        var bytesA = AuthWithEmail("account-a", "token-a", "a@example.com");
        var profileA = await AddProfileAsync(repo, vault, "Acc A", "a@example.com", bytesA, now);
        // Row B claims to be b@example.com, but its vault holds a FOREIGN session (account C).
        var profileB = await AddProfileAsync(repo, "Acc B", "b@example.com", "fingerprint-b", now);
        await vault.SaveAsync(profileB.Id, AuthWithEmail("account-c", "token-c", "c@example.com"));
        await live.ReplaceAtomicAsync(bytesA, CancellationToken.None);

        var result = await service.SwitchAsync(profileB.Id, true);
        Assert.False(result.Success);
        Assert.Equal(bytesA, await live.ReadAsync());
        Assert.False((await repo.GetProfileAsync(profileB.Id))!.IsActive);
        _ = profileA;
    }

    [Fact]
    public async Task Switch_UnknownLiveSession_BlocksAndLeavesLiveFileUntouched()
    {
        var (service, repo, live, vault, _) = await CreateServiceAsync();
        var now = DateTimeOffset.UtcNow;
        var unknownBytes = AuthWithEmail("account-unknown", "token-unknown", "unknown@example.com");
        var targetBytes = AuthWithEmail("account-b", "token-b", "b@example.com");
        var profileB = await AddProfileAsync(repo, vault, "Acc B", "b@example.com", targetBytes, now);
        await live.ReplaceAtomicAsync(unknownBytes, CancellationToken.None);

        var result = await service.SwitchAsync(profileB.Id, true);
        Assert.False(result.Success);
        Assert.True(result.RequiresCurrentSessionCapture);
        Assert.Equal(unknownBytes, await live.ReadAsync());
    }

    [Fact]
    public async Task CaptureCurrent_UpdatesStaleFingerprint_SoNextSwitchRecognizesSession()
    {
        var (service, repo, live, vault, _) = await CreateServiceAsync();
        var now = DateTimeOffset.UtcNow;
        var liveBytes = AuthWithEmail("account-a", "token-a", "a@example.com");
        var liveFingerprint = new JsonAuthSessionInspector().Inspect(liveBytes).Fingerprint;
        // Row exists for the same e-mail but with an outdated fingerprint (legacy state).
        var stale = new AccountProfile(Guid.NewGuid(), "Acc A", "a@example.com", "", "#2F80ED",
            "stale-fingerprint", AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(stale);
        await live.ReplaceAtomicAsync(liveBytes, CancellationToken.None);

        var captured = await service.CaptureCurrentAsync("Acc A", "a@example.com", "");
        Assert.Equal(liveFingerprint, captured.Fingerprint);
        Assert.Equal(liveFingerprint, (await repo.GetProfileAsync(stale.Id))!.Fingerprint);
        Assert.Equal(liveBytes, await vault.ReadAsync(stale.Id));
    }

    [Fact]
    public async Task PrepareNewLogin_UnknownSession_DoesNotDeleteLiveFile()
    {
        var (service, _, live, _, _) = await CreateServiceAsync();
        var unknownBytes = AuthWithEmail("account-unknown", "token-unknown", "unknown@example.com");
        await live.ReplaceAtomicAsync(unknownBytes, CancellationToken.None);

        var result = await service.PrepareNewLoginAsync();
        Assert.False(result.Success);
        Assert.Equal(unknownBytes, await live.ReadAsync());
    }

    private async Task<(AccountSwitchService Service, SqliteProfileRepository Repo, LiveAuthFileStore Live, FakeVault Vault, FakeBackup Backups)> CreateServiceAsync()
    {
        var paths = Paths();
        paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new FakeVault();
        var inspector = new JsonAuthSessionInspector();
        var live = new LiveAuthFileStore(paths);
        var backups = new FakeBackup();
        var service = new AccountSwitchService(repo, vault, inspector, live, new FakeProcesses(), backups);
        return (service, repo, live, vault, backups);
    }

    private static async Task<AccountProfile> AddProfileAsync(
        SqliteProfileRepository repo,
        FakeVault vault,
        string name,
        string email,
        byte[] sessionBytes,
        DateTimeOffset now)
    {
        var fingerprint = new JsonAuthSessionInspector().Inspect(sessionBytes).Fingerprint;
        var profile = await AddProfileAsync(repo, name, email, fingerprint, now);
        await vault.SaveAsync(profile.Id, sessionBytes);
        return profile;
    }

    private static async Task<AccountProfile> AddProfileAsync(
        SqliteProfileRepository repo,
        string name,
        string email,
        string fingerprint,
        DateTimeOffset now)
    {
        var profile = new AccountProfile(Guid.NewGuid(), name, email, "", "#2F80ED",
            fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(profile);
        return profile;
    }

    private static byte[] AuthWithEmail(string accountId, string token, string email)
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { email })))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var jwt = $"eyJhbGciOiJub25lIn0.{payload}.c2ln";
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            tokens = new { access_token = token, account_id = accountId, id_token = jwt }
        });
    }

    private AppPaths Paths() => new(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private sealed class FakeVault : ICredentialVault
    {
        private readonly Dictionary<Guid, byte[]> _auth = new();
        private readonly Dictionary<(Guid, string), byte[]> _named = new();

        public Task SaveAsync(Guid profileId, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default)
        {
            _auth[profileId] = authBytes.ToArray();
            return Task.CompletedTask;
        }

        public Task<byte[]> ReadAsync(Guid profileId, CancellationToken cancellationToken = default)
        {
            if (!_auth.TryGetValue(profileId, out var bytes))
                throw new FileNotFoundException("Profile has no saved session.");
            return Task.FromResult(bytes.ToArray());
        }

        public Task<bool> ExistsAsync(Guid profileId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_auth.ContainsKey(profileId));

        public Task DeleteAsync(Guid profileId, CancellationToken cancellationToken = default)
        {
            _auth.Remove(profileId);
            return Task.CompletedTask;
        }

        public Task SaveNamedAsync(Guid profileId, string name, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default)
        {
            _named[(profileId, name)] = authBytes.ToArray();
            return Task.CompletedTask;
        }

        public Task<byte[]> ReadNamedAsync(Guid profileId, string name, CancellationToken cancellationToken = default)
        {
            if (!_named.TryGetValue((profileId, name), out var bytes))
                throw new FileNotFoundException("Profile has no saved session.");
            return Task.FromResult(bytes.ToArray());
        }

        public Task<bool> ExistsNamedAsync(Guid profileId, string name, CancellationToken cancellationToken = default) =>
            Task.FromResult(_named.ContainsKey((profileId, name)));

        public Task DeleteNamedAsync(Guid profileId, string name, CancellationToken cancellationToken = default)
        {
            _named.Remove((profileId, name));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeBackup : IBackupService
    {
        public byte[]? ConfiguredLatest { get; set; }
        public byte[]? LastCreated { get; private set; }

        public Task<string?> CreateAsync(ReadOnlyMemory<byte>? authBytes, CancellationToken cancellationToken = default)
        {
            LastCreated = authBytes?.ToArray();
            return Task.FromResult<string?>("backup-test");
        }

        public Task<byte[]?> ReadLatestAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ConfiguredLatest?.ToArray());

        public Task PruneAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeProcesses : ICodexProcessService
    {
        public bool IsRunning() => false;
        public bool IsOpen() => false;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    // A running Codex that writes its refreshed (rotated) tokens to auth.json while closing.
    private sealed class RotatingOnExitProcesses(LiveAuthFileStore live, byte[] rotated) : ICodexProcessService
    {
        private bool _running = true;
        public bool IsRunning() => _running;
        public bool IsOpen() => _running;
        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            await live.ReplaceAtomicAsync(rotated, cancellationToken);
            _running = false;
        }
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static byte[] AuthFor(string accountId, string userId, string token, string email)
    {
        static string Part(object value) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var claims = new Dictionary<string, object>
        {
            ["email"] = email,
            ["https://api.openai.com/auth"] = new Dictionary<string, string> { ["chatgpt_account_id"] = accountId, ["chatgpt_user_id"] = userId }
        };
        var jwt = $"eyJhbGciOiJub25lIn0.{Part(claims)}.c2ln";
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            tokens = new { access_token = token, account_id = accountId, id_token = jwt, refresh_token = "refresh-" + token }
        });
    }

    [Fact]
    public async Task Capture_SameEmailInAnotherWorkspace_CreatesNewProfile_AndKeepsTheSavedOne()
    {
        // Personal plan and a company seat under one e-mail: different workspaces.
        var (service, repo, live, vault, _) = await CreateServiceAsync();
        var personal = AuthFor("ws-personal", "user-1", "token-personal", "me@example.com");
        var team = AuthFor("ws-team", "user-1", "token-team", "me@example.com");
        await live.ReplaceAtomicAsync(personal, CancellationToken.None);
        var personalProfile = await service.CaptureCurrentAsync("Personal", "", "");

        await live.ReplaceAtomicAsync(team, CancellationToken.None); // `codex login` into the company seat
        Assert.Null(await service.GetLiveProfileAsync());
        var teamProfile = await service.CaptureCurrentAsync("Team", "", "");

        Assert.NotEqual(personalProfile.Id, teamProfile.Id);
        Assert.Equal(personal, await vault.ReadAsync(personalProfile.Id));
        Assert.Equal(team, await vault.ReadAsync(teamProfile.Id));
        Assert.Equal(2, (await repo.GetProfilesAsync()).Count);
    }

    [Fact]
    public async Task Capture_TwoMembersOfOneWorkspace_GetSeparateProfiles_AndSwitchBothWays()
    {
        var (service, repo, live, vault, _) = await CreateServiceAsync();
        var alice = AuthFor("ws-shared", "user-alice", "token-alice", "alice@example.com");
        var bob = AuthFor("ws-shared", "user-bob", "token-bob", "bob@example.com");
        await live.ReplaceAtomicAsync(alice, CancellationToken.None);
        var aliceProfile = await service.CaptureCurrentAsync("Alice", "", "");
        await live.ReplaceAtomicAsync(bob, CancellationToken.None);
        var bobProfile = await service.CaptureCurrentAsync("Bob", "", "");

        Assert.NotEqual(aliceProfile.Id, bobProfile.Id);
        Assert.NotEqual(aliceProfile.Fingerprint, bobProfile.Fingerprint);
        Assert.Equal(alice, await vault.ReadAsync(aliceProfile.Id));

        Assert.True((await service.SwitchAsync(aliceProfile.Id, true)).Success);
        Assert.Equal(alice, await live.ReadAsync());
        Assert.True((await service.SwitchAsync(bobProfile.Id, true)).Success);
        Assert.Equal(bob, await live.ReadAsync());
        Assert.Equal(alice, await vault.ReadAsync(aliceProfile.Id));
        Assert.Equal(bob, await vault.ReadAsync(bobProfile.Id));
        _ = repo;
    }

    [Fact]
    public async Task Switch_SavesTokensCodexRotatedWhileClosing()
    {
        var paths = Paths();
        paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new FakeVault();
        var live = new LiveAuthFileStore(paths);
        var original = AuthFor("ws-a", "user-a", "token-a1", "a@example.com");
        var rotated = AuthFor("ws-a", "user-a", "token-a2", "a@example.com");
        var other = AuthFor("ws-b", "user-b", "token-b", "b@example.com");
        var service = new AccountSwitchService(repo, vault, new JsonAuthSessionInspector(), live, new RotatingOnExitProcesses(live, rotated), new FakeBackup());
        var now = DateTimeOffset.UtcNow;
        var profileA = await AddProfileAsync(repo, vault, "A", "a@example.com", original, now);
        var profileB = await AddProfileAsync(repo, vault, "B", "b@example.com", other, now);
        await live.ReplaceAtomicAsync(original, CancellationToken.None);

        Assert.True((await service.SwitchAsync(profileB.Id, true)).Success);

        // The vault must hold the rotated tokens, not the copy read before Codex was closed.
        Assert.Equal(rotated, await vault.ReadAsync(profileA.Id));
    }

    [Fact]
    public async Task Switch_FromBackgroundThreads_DoesNotLeaveTheSwitchLockHeld()
    {
        var (service, repo, live, vault, _) = await CreateServiceAsync();
        var now = DateTimeOffset.UtcNow;
        var bytesA = AuthFor("ws-a", "user-a", "token-a", "a@example.com");
        var bytesB = AuthFor("ws-b", "user-b", "token-b", "b@example.com");
        var profileA = await AddProfileAsync(repo, vault, "A", "a@example.com", bytesA, now);
        var profileB = await AddProfileAsync(repo, vault, "B", "b@example.com", bytesB, now);
        await live.ReplaceAtomicAsync(bytesA, CancellationToken.None);

        // Auto-Failover switches from the thread pool; each switch resumes on other threads.
        for (var i = 0; i < 3; i++)
        {
            Assert.True((await Task.Run(() => service.SwitchAsync(profileB.Id, true))).Success);
            Assert.True((await Task.Run(() => service.SwitchAsync(profileA.Id, true))).Success);
        }
        Assert.Equal(bytesA, await live.ReadAsync());
    }

    [Fact]
    public async Task RepairIdentities_FixesOldFingerprintFromOwnSavedSession_AndLeavesOthersAlone()
    {
        var (service, repo, _, vault, _) = await CreateServiceAsync();
        var now = DateTimeOffset.UtcNow;
        var bytes = AuthFor("ws-a", "user-a", "token-a", "a@example.com");
        var legacy = await AddProfileAsync(repo, "Old", "a@example.com", "fingerprint-from-old-version", now);
        await vault.SaveAsync(legacy.Id, bytes);
        var foreign = await AddProfileAsync(repo, "Mismatch", "x@example.com", "another-old-fingerprint", now);
        await vault.SaveAsync(foreign.Id, AuthFor("ws-z", "user-z", "token-z", "z@example.com"));

        await service.RepairProfileIdentitiesAsync();

        var repaired = (await repo.GetProfileAsync(legacy.Id))!;
        Assert.Equal(new JsonAuthSessionInspector().Inspect(bytes).Fingerprint, repaired.Fingerprint);
        Assert.Equal("another-old-fingerprint", (await repo.GetProfileAsync(foreign.Id))!.Fingerprint);
        Assert.Equal(bytes, await vault.ReadAsync(legacy.Id));
    }

    [Fact]
    public void Matcher_StampedProfile_IgnoresEditedEmail_ButRejectsAnotherUser()
    {
        var inspector = new JsonAuthSessionInspector();
        var mine = inspector.Inspect(AuthFor("ws-shared", "user-1", "t1", "me@example.com"));
        var colleague = inspector.Inspect(AuthFor("ws-shared", "user-2", "t2", "colleague@example.com"));
        var now = DateTimeOffset.UtcNow;
        var profile = CodexSessionMatcher.Stamp(new AccountProfile(Guid.NewGuid(), "Me", "renamed-by-user@example.com", "", "#000",
            mine.Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex), mine);

        Assert.True(CodexSessionMatcher.Matches(profile, mine));
        Assert.False(CodexSessionMatcher.Matches(profile, colleague));
    }
}
