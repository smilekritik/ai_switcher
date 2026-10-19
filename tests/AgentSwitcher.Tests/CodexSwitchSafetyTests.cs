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
}
