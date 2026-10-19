using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class AccountPausedSemanticsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "as-paused-tests-" + Guid.NewGuid().ToString("N"));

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

    private static byte[] AuthJson(string accountId, string email, string token = "test-token")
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

    [Fact]
    public async Task PauseAndResume_PersistsDurableIsPaused_AndPresentsCorrectly()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var profile = new AccountProfile(Guid.NewGuid(), "TestAcc", "test@example.com", "plan=pro", "#176BCE", "fp-test", AccountStatus.Available, false, now, null, now, AccountProvider.Codex, IsPaused: false);
        await repo.UpsertProfileAsync(profile);

        // 1. Initial State: Available
        var pInitial = AccountStatusMapper.GetPresentation(profile.Status, profile.IsActive, profile.IsPaused);
        Assert.Equal("Available", pInitial.TextEn);
        Assert.Equal(StatusSeverity.Normal, pInitial.Severity);

        // 2. Pause: IsPaused = true
        var paused = profile.WithPaused(true);
        Assert.True(paused.IsPaused);
        Assert.DoesNotContain("paused=true", paused.Note);
        await repo.UpsertProfileAsync(paused);

        var loadedPaused = await repo.GetProfileAsync(profile.Id);
        Assert.NotNull(loadedPaused);
        Assert.True(loadedPaused.IsPaused);
        // Presentation when inactive and paused: Paused
        var pPaused = AccountStatusMapper.GetPresentation(loadedPaused.Status, loadedPaused.IsActive, loadedPaused.IsPaused);
        Assert.Equal("Paused", pPaused.TextEn);
        Assert.Equal("Приостановлен", pPaused.TextRu);
        Assert.Equal("⏸", pPaused.Glyph);
        Assert.Equal(StatusSeverity.Warning, pPaused.Severity);

        // 3. Restart Simulation: Reopen repository with fresh instance
        var repo2 = new SqliteProfileRepository(paths);
        await repo2.InitializeAsync();
        var loadedAfterRestart = await repo2.GetProfileAsync(profile.Id);
        Assert.NotNull(loadedAfterRestart);
        Assert.True(loadedAfterRestart.IsPaused);

        // 4. Resume: IsPaused = false
        var resumed = loadedAfterRestart.WithPaused(false);
        Assert.False(resumed.IsPaused);
        await repo2.UpsertProfileAsync(resumed);

        var loadedResumed = await repo2.GetProfileAsync(profile.Id);
        Assert.NotNull(loadedResumed);
        Assert.False(loadedResumed.IsPaused);
        var pResumed = AccountStatusMapper.GetPresentation(loadedResumed.Status, loadedResumed.IsActive, loadedResumed.IsPaused);
        Assert.Equal("Available", pResumed.TextEn);
    }

    [Fact]
    public async Task LegacyMigration_NormalizesStatusAndCleansNoteMetadata_AndResumeWorksCompletely()
    {
        var paths = Paths(); paths.EnsureDirectories();
        // Create raw database before repository initialization
        var dbPath = paths.Database;
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            var initCmd = conn.CreateCommand();
            initCmd.CommandText = """
                CREATE TABLE profiles (
                  id TEXT PRIMARY KEY, display_name TEXT NOT NULL, email TEXT NOT NULL DEFAULT '', note TEXT NOT NULL DEFAULT '',
                  color TEXT NOT NULL, fingerprint TEXT NOT NULL UNIQUE, status INTEGER NOT NULL, is_active INTEGER NOT NULL DEFAULT 0,
                  created_at TEXT NOT NULL, last_used_at TEXT NULL, updated_at TEXT NOT NULL);
                """;
            await initCmd.ExecuteNonQueryAsync();

            var now = DateTimeOffset.UtcNow.ToString("O");
            // Inactive profile with legacy status 4 (Paused) and note "plan=pro;paused=true;team=engineering"
            var insert1 = conn.CreateCommand();
            insert1.CommandText = """
                INSERT INTO profiles(id, display_name, email, note, color, fingerprint, status, is_active, created_at, last_used_at, updated_at)
                VALUES('11111111-1111-1111-1111-111111111111', 'Legacy Inactive Paused', 'legacy1@test.com', 'plan=pro;paused=true;team=engineering', '#176BCE', 'fp-leg1', 4, 0, $now, NULL, $now);
                """;
            insert1.Parameters.AddWithValue("$now", now);
            await insert1.ExecuteNonQueryAsync();

            // Active profile with legacy status 4 (Paused) and note "paused=true"
            var insert2 = conn.CreateCommand();
            insert2.CommandText = """
                INSERT INTO profiles(id, display_name, email, note, color, fingerprint, status, is_active, created_at, last_used_at, updated_at)
                VALUES('22222222-2222-2222-2222-222222222222', 'Legacy Active Paused', 'legacy2@test.com', 'paused=true', '#176BCE', 'fp-leg2', 4, 1, $now, NULL, $now);
                """;
            insert2.Parameters.AddWithValue("$now", now);
            await insert2.ExecuteNonQueryAsync();
        }

        // Initialize repository: executes migration & normalization
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();

        var id1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var id2 = Guid.Parse("22222222-2222-2222-2222-222222222222");

        var p1 = await repo.GetProfileAsync(id1);
        Assert.NotNull(p1);
        Assert.True(p1.IsPaused);
        // Runtime status normalized to Available
        Assert.Equal(AccountStatus.Available, p1.Status);
        // paused=true stripped from note while retaining other metadata
        Assert.DoesNotContain("paused=true", p1.Note);
        Assert.Contains("plan=pro", p1.Note);
        Assert.Contains("team=engineering", p1.Note);

        var p2 = await repo.GetProfileAsync(id2);
        Assert.NotNull(p2);
        Assert.True(p2.IsPaused);
        // Active runtime status preserved as Active
        Assert.Equal(AccountStatus.Active, p2.Status);
        Assert.DoesNotContain("paused=true", p2.Note);

        // Explicit Resume on migrated profile p1
        var resumedP1 = p1.WithPaused(false);
        Assert.False(resumedP1.IsPaused);
        Assert.Equal(AccountStatus.Available, resumedP1.Status);
        await repo.UpsertProfileAsync(resumedP1);

        var loadedP1 = await repo.GetProfileAsync(id1);
        Assert.NotNull(loadedP1);
        Assert.False(loadedP1.IsPaused);
        Assert.Equal(AccountStatus.Available, loadedP1.Status);
        var presP1 = AccountStatusMapper.GetPresentation(loadedP1.Status, loadedP1.IsActive, loadedP1.IsPaused);
        Assert.Equal("Available", presP1.TextEn);

        // Recommendation considers resumed account
        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [id1] = new UsageSnapshot(id1, [new QuotaWindow("5h", 18000, 90, DateTimeOffset.UtcNow.AddHours(2), QuotaSource.Automatic)], DateTimeOffset.UtcNow, true, "OK")
        };
        var recResult = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, [loadedP1], usages, new HashSet<Guid> { id1 });
        Assert.True(recResult.HasRecommendation);
        Assert.Equal(id1, recResult.RecommendedCandidate!.Profile.Id);

        // Idempotence: re-running initialize causes no regression
        var repoRestart = new SqliteProfileRepository(paths);
        await repoRestart.InitializeAsync();
        var p1AfterRestart = await repoRestart.GetProfileAsync(id1);
        Assert.NotNull(p1AfterRestart);
        Assert.False(p1AfterRestart.IsPaused);
        Assert.Equal(AccountStatus.Available, p1AfterRestart.Status);
    }

    [Fact]
    public async Task PausingActiveAccount_KeepsActiveTruthful_AndBecomesPausedWhenSwitchedAway()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();
        var backups = new EncryptedBackupService(paths);

        var now = DateTimeOffset.UtcNow;
        var b1 = AuthJson("acc1", "a@test.com");
        var b2 = AuthJson("acc2", "b@test.com");

        var p1 = new AccountProfile(Guid.NewGuid(), "ActiveAcc", "a@test.com", "plan=plus", "#176BCE", inspector.Inspect(b1).Fingerprint, AccountStatus.Active, true, now, null, now, AccountProvider.Codex, IsPaused: false);
        var p2 = new AccountProfile(Guid.NewGuid(), "OtherAcc", "b@test.com", "plan=plus", "#176BCE", inspector.Inspect(b2).Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex, IsPaused: false);
        await repo.UpsertProfileAsync(p1);
        await repo.UpsertProfileAsync(p2);
        await vault.SaveAsync(p1.Id, b1);
        await vault.SaveAsync(p2.Id, b2);
        await liveStore.ReplaceAtomicAsync(b1);

        var switchService = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeProcesses(), backups);

        // 1. Pause active account p1
        var p1Paused = p1.WithPaused(true);
        Assert.True(p1Paused.IsActive);
        Assert.True(p1Paused.IsPaused);
        await repo.UpsertProfileAsync(p1Paused);

        // While active, presentation must be truthful: Active
        var presActive = AccountStatusMapper.GetPresentation(p1Paused.Status, p1Paused.IsActive, p1Paused.IsPaused);
        Assert.Equal("Active", presActive.TextEn);
        Assert.Equal(StatusSeverity.Normal, presActive.Severity);

        // 2. Switch from p1 to p2
        var switchRes = await switchService.SwitchAsync(p2.Id, true, null);
        Assert.True(switchRes.Success);

        // p1 is now deactivated, and naturally presents as Paused
        var p1AfterDeactivation = await repo.GetProfileAsync(p1.Id);
        Assert.NotNull(p1AfterDeactivation);
        Assert.False(p1AfterDeactivation.IsActive);
        Assert.True(p1AfterDeactivation.IsPaused);

        var presDeactivated = AccountStatusMapper.GetPresentation(p1AfterDeactivation.Status, p1AfterDeactivation.IsActive, p1AfterDeactivation.IsPaused);
        Assert.Equal("Paused", presDeactivated.TextEn);
        Assert.Equal(StatusSeverity.Warning, presDeactivated.Severity);
    }

    [Fact]
    public async Task ManualSwitch_ToPausedAccount_PreservesDurablePause_AndRestoresPausedWhenSwitchedAway()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();
        var backups = new EncryptedBackupService(paths);

        var now = DateTimeOffset.UtcNow;
        var b1 = AuthJson("acc1", "a@test.com");
        var b2 = AuthJson("acc2", "p@test.com");

        var p1 = new AccountProfile(Guid.NewGuid(), "ActiveAcc", "a@test.com", "plan=plus", "#176BCE", inspector.Inspect(b1).Fingerprint, AccountStatus.Active, true, now, null, now, AccountProvider.Codex, IsPaused: false);
        var p2 = new AccountProfile(Guid.NewGuid(), "PausedAcc", "p@test.com", "plan=plus", "#176BCE", inspector.Inspect(b2).Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex, IsPaused: true);
        await repo.UpsertProfileAsync(p1);
        await repo.UpsertProfileAsync(p2);
        await vault.SaveAsync(p1.Id, b1);
        await vault.SaveAsync(p2.Id, b2);
        await liveStore.ReplaceAtomicAsync(b1);

        var switchService = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeProcesses(), backups);

        // Switch manually from p1 to paused p2
        var switchRes = await switchService.SwitchAsync(p2.Id, true, null);
        Assert.True(switchRes.Success);

        var p2Active = await repo.GetProfileAsync(p2.Id);
        Assert.NotNull(p2Active);
        Assert.True(p2Active.IsActive);
        // Durable pause flag is preserved
        Assert.True(p2Active.IsPaused);
        // While active, presentation is Active
        var presP2Active = AccountStatusMapper.GetPresentation(p2Active.Status, p2Active.IsActive, p2Active.IsPaused);
        Assert.Equal("Active", presP2Active.TextEn);

        // Switch away from p2 back to p1
        var switchBack = await switchService.SwitchAsync(p1.Id, true, null);
        Assert.True(switchBack.Success);

        var p2Deactivated = await repo.GetProfileAsync(p2.Id);
        Assert.NotNull(p2Deactivated);
        Assert.False(p2Deactivated.IsActive);
        Assert.True(p2Deactivated.IsPaused);
        // When deactivated, presentation naturally returns to Paused
        var presP2Deactivated = AccountStatusMapper.GetPresentation(p2Deactivated.Status, p2Deactivated.IsActive, p2Deactivated.IsPaused);
        Assert.Equal("Paused", presP2Deactivated.TextEn);
        Assert.Equal(StatusSeverity.Warning, presP2Deactivated.Severity);
    }

    [Fact]
    public async Task UsageRefresh_BackgroundRefresh_SkipsPaused_ManualRefresh_IncludesPaused()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var b1 = AuthJson("acc1", "a@test.com");
        var b2 = AuthJson("acc2", "p@test.com");

        var p1 = new AccountProfile(Guid.NewGuid(), "ActiveAcc", "a@test.com", "plan=pro", "#176BCE", inspector.Inspect(b1).Fingerprint, AccountStatus.Active, true, now, null, now, AccountProvider.Codex, IsPaused: false);
        var p2 = new AccountProfile(Guid.NewGuid(), "PausedAcc", "p@test.com", "plan=pro", "#176BCE", inspector.Inspect(b2).Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex, IsPaused: true);
        await repo.UpsertProfileAsync(p1);
        await repo.UpsertProfileAsync(p2);
        await vault.SaveAsync(p1.Id, b1);
        await vault.SaveAsync(p2.Id, b2);
        await liveStore.ReplaceAtomicAsync(b1);

        var usageProvider = new FakeUsageProvider();
        var refreshService = new UsageRefreshService(
            repo,
            vault,
            liveStore,
            inspector,
            usageProvider,
            new FakeClaudeUsageProvider(),
            new FakeClaudeSessionService(),
            new FakeAntigravityUsageProvider(),
            new FakeAntigravitySessionService(),
            new FakeNotificationDetector(),
            new FakeNotificationDispatcher());

        // Background refresh: includePaused = false
        var bgResults = await refreshService.RefreshAllAsync(includePaused: false);
        Assert.Single(bgResults);
        Assert.Equal(p1.Id, bgResults[0].Profile.Id);

        // Explicit manual refresh: includePaused = true
        var manualResults = await refreshService.RefreshAllAsync(includePaused: true);
        Assert.Equal(2, manualResults.Count);
        Assert.Contains(manualResults, r => r.Profile.Id == p1.Id);
        Assert.Contains(manualResults, r => r.Profile.Id == p2.Id);

        // Explicit single refresh: RefreshOneAsync
        var singleResult = await refreshService.RefreshOneAsync(p2.Id);
        Assert.NotNull(singleResult);
        Assert.Equal(p2.Id, singleResult.Profile.Id);

        // Ensure durable pause intent was not erased by usage refresh
        var p2After = await repo.GetProfileAsync(p2.Id);
        Assert.NotNull(p2After);
        Assert.True(p2After.IsPaused);
    }

    [Fact]
    public void Recommendation_ExcludesPausedAccounts_BeforeScoring()
    {
        var now = DateTimeOffset.UtcNow;
        var pActive = new AccountProfile(Guid.NewGuid(), "ActiveAcc", "a@test.com", "plan=plus", "#176BCE", "fp-a", AccountStatus.Active, true, now, null, now, AccountProvider.Codex, IsPaused: false);
        var pPaused = new AccountProfile(Guid.NewGuid(), "PausedAcc", "p@test.com", "plan=plus", "#176BCE", "fp-p", AccountStatus.Available, false, now, null, now, AccountProvider.Codex, IsPaused: true);
        var pAvailable = new AccountProfile(Guid.NewGuid(), "AvailableAcc", "av@test.com", "plan=plus", "#176BCE", "fp-av", AccountStatus.Available, false, now, null, now, AccountProvider.Codex, IsPaused: false);

        var usages = new Dictionary<Guid, UsageSnapshot?>
        {
            [pActive.Id] = new UsageSnapshot(pActive.Id, [new QuotaWindow("5 hour", 18000, 0, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"),
            [pPaused.Id] = new UsageSnapshot(pPaused.Id, [new QuotaWindow("5 hour", 18000, 95, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"),
            [pAvailable.Id] = new UsageSnapshot(pAvailable.Id, [new QuotaWindow("5 hour", 18000, 50, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"),
        };
        var vaultIds = new HashSet<Guid> { pActive.Id, pPaused.Id, pAvailable.Id };

        var result = AccountRecommendationEngine.Evaluate(AccountProvider.Codex, [pActive, pPaused, pAvailable], usages, vaultIds);

        Assert.True(result.HasRecommendation);
        Assert.Equal(pAvailable.Id, result.RecommendedCandidate!.Profile.Id);

        var pPausedEval = result.AllCandidates.First(x => x.Profile.Id == pPaused.Id);
        Assert.False(pPausedEval.IsEligible);
        Assert.Equal(RecommendationRejectionReason.Paused, pPausedEval.RejectionReason);
    }

    [Fact]
    public async Task AutoFailover_ExcludesPausedAccounts()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();
        var backups = new EncryptedBackupService(paths);

        var now = DateTimeOffset.UtcNow;
        var b1 = AuthJson("acc1", "p1@test.com");
        var b2 = AuthJson("acc2", "p2@test.com");
        var b3 = AuthJson("acc3", "p3@test.com");

        var p1 = new AccountProfile(Guid.NewGuid(), "p1", "p1@test.com", "plan=plus", "#176BCE", inspector.Inspect(b1).Fingerprint, AccountStatus.Active, true, now, null, now, AccountProvider.Codex, IsPaused: false);
        var p2 = new AccountProfile(Guid.NewGuid(), "p2", "p2@test.com", "plan=plus", "#176BCE", inspector.Inspect(b2).Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex, IsPaused: true);
        var p3 = new AccountProfile(Guid.NewGuid(), "p3", "p3@test.com", "plan=plus", "#176BCE", inspector.Inspect(b3).Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex, IsPaused: false);
        await repo.UpsertProfileAsync(p1);
        await repo.UpsertProfileAsync(p2);
        await repo.UpsertProfileAsync(p3);
        await vault.SaveAsync(p1.Id, b1);
        await vault.SaveAsync(p2.Id, b2);
        await vault.SaveAsync(p3.Id, b3);
        await liveStore.ReplaceAtomicAsync(b1);

        // Active account is 0% (exhausted)
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("5 hour", 18000, 0, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"));
        // Paused account has 90%
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [new QuotaWindow("5 hour", 18000, 90, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"));
        // Available account has 50%
        await repo.SaveUsageAsync(new UsageSnapshot(p3.Id, [new QuotaWindow("5 hour", 18000, 50, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"));

        await repo.SaveSettingsAsync(new AppSettings(paths.CodexHome, "Dark", true, AutoFailoverEnabled: true, AutoFailoverCodex: true));

        var switchService = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeProcesses(), backups);
        var failover = new AutoFailoverService(repo, vault, switchService, new FakeClaudeSessionService(), new FakeAntigravitySessionService(), new FakeNotificationDispatcher());
        failover.GracePeriodSeconds = 0;

        var result = await failover.EvaluateAndFailoverAsync(AccountProvider.Codex);
        Assert.NotNull(result);
        Assert.True(result.Triggered);
        Assert.Equal(p3.Id, result.NewProfile!.Id);
    }

    [Fact]
    public void ExcludeFromAutoFailover_RemainsDistinctFromIsPaused()
    {
        var now = DateTimeOffset.UtcNow;
        var pNormal = new AccountProfile(Guid.NewGuid(), "Normal", "n@test.com", "", "#176BCE", "fp-n", AccountStatus.Available, false, now, null, now, AccountProvider.Codex, IsPaused: false);

        var pPaused = pNormal.WithPaused(true);
        Assert.True(pPaused.IsPaused);
        Assert.False(pPaused.IsExcludedFromAutoFailover());

        var pExcluded = pNormal.WithExcludeFromAutoFailover(true);
        Assert.False(pExcluded.IsPaused);
        Assert.True(pExcluded.IsExcludedFromAutoFailover());

        var pBoth = pNormal.WithPaused(true).WithExcludeFromAutoFailover(true);
        Assert.True(pBoth.IsPaused);
        Assert.True(pBoth.IsExcludedFromAutoFailover());
    }

    private sealed class FakeUsageProvider : IUsageProvider
    {
        public Task<UsageSnapshot> FetchAsync(Guid profileId, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new UsageSnapshot(profileId, [new QuotaWindow("5 hour", 18000, 80, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"));
        }
    }

    private sealed class FakeClaudeUsageProvider : IClaudeUsageProvider
    {
        public Task<UsageSnapshot> FetchAsync(AccountProfile profile, ReadOnlyMemory<byte> sessionBundle, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UsageSnapshot(profile.Id, [], DateTimeOffset.UtcNow, true, "OK"));
    }

    private sealed class FakeClaudeSessionService : IClaudeSessionService
    {
        public bool IsOpen() => false;
        public bool IsRunning() => false;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ClaudeSessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult<ClaudeSessionDescriptor?>(null);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string note = "", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> RefreshTokenIfExpiredAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class FakeAntigravityUsageProvider : IAntigravityUsageProvider
    {
        public Task<UsageSnapshot> FetchAsync(AccountProfile profile, ReadOnlyMemory<byte> sessionBundle, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UsageSnapshot(profile.Id, [], DateTimeOffset.UtcNow, true, "OK"));
    }

    private sealed class FakeAntigravitySessionService : IAntigravitySessionService
    {
        public bool IsOpen() => false;
        public bool IsRunning() => false;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AntigravitySessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult<AntigravitySessionDescriptor?>(null);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string email = "", string note = "", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FakeNotificationDetector : INotificationEventDetector
    {
        public IReadOnlyList<NotificationEvent> Detect(UsageRefreshResult refresh) => [];
        public NotificationEvent? DetectAccountSwitch(AccountProfile switchedProfile, DateTimeOffset switchedAt) => null;
        public IReadOnlyList<NotificationEvent> DetectApiBudget(ApiConnectionProfile profile, ApiUsageSnapshot snapshot) => [];
    }

    private sealed class FakeNotificationDispatcher : INotificationDispatcher
    {
        public Task DispatchAsync(IEnumerable<NotificationEvent> notifications, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RetryPendingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<NotificationDeliveryResult> TestAsync(NotificationChannelKind channel, NotificationChannelSettings settings, string? newSecret, CancellationToken cancellationToken = default) => Task.FromResult(new NotificationDeliveryResult(true, "OK"));
        public Task SendPeriodicStatusIfNeededAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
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
