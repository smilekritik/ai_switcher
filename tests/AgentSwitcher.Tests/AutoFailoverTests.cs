using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class AutoFailoverTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autofailover-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task AutoFailover_When5hIs1Percent_DoesNotTrigger()
    {
        var (autoFailover, repo, vault, p1, p2) = await CreateTestHarnessAsync();

        var now = DateTimeOffset.UtcNow;
        // p1 active with 1% on 5h window
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [
            new QuotaWindow("5h", 18000, 1, now.AddHours(2), QuotaSource.Automatic),
            new QuotaWindow("weekly", 604800, 50, now.AddDays(3), QuotaSource.Automatic)
        ], now, true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [
            new QuotaWindow("5h", 18000, 95, now.AddHours(4), QuotaSource.Automatic),
            new QuotaWindow("weekly", 604800, 95, now.AddDays(7), QuotaSource.Automatic)
        ], now, true, "ok"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.Null(result);
    }

    [Fact]
    public async Task AutoFailover_When5hIs0Percent_TriggersFailover()
    {
        var (autoFailover, repo, vault, p1, p2) = await CreateTestHarnessAsync();

        var now = DateTimeOffset.UtcNow;
        // p1 active with 0% on 5h window
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [
            new QuotaWindow("5h", 18000, 0, now.AddHours(2), QuotaSource.Automatic),
            new QuotaWindow("weekly", 604800, 50, now.AddDays(3), QuotaSource.Automatic)
        ], now, true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [
            new QuotaWindow("5h", 18000, 95, now.AddHours(4), QuotaSource.Automatic),
            new QuotaWindow("weekly", 604800, 95, now.AddDays(7), QuotaSource.Automatic)
        ], now, true, "ok"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.NotNull(result);
        Assert.True(result.Triggered);
        Assert.Equal(p2.Id, result.NewProfile?.Id);
        Assert.Equal(95, result.NewProfilePercentLeft);

        var p2Updated = await repo.GetProfileAsync(p2.Id);
        Assert.True(p2Updated!.IsActive);
    }

    [Fact]
    public async Task AutoFailover_WhenWeeklyIs0Percent_But5hIsAvailable_DoesNotTrigger()
    {
        var (autoFailover, repo, vault, p1, p2) = await CreateTestHarnessAsync();

        var now = DateTimeOffset.UtcNow;
        // p1 has 0% on weekly, but 50% available on 5h blocking window
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [
            new QuotaWindow("five_hour", 18000, 50, now.AddHours(3), QuotaSource.Automatic),
            new QuotaWindow("weekly", 604800, 0, now.AddDays(1), QuotaSource.Automatic)
        ], now, true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [
            new QuotaWindow("five_hour", 18000, 90, now.AddHours(4), QuotaSource.Automatic),
            new QuotaWindow("weekly", 604800, 90, now.AddDays(7), QuotaSource.Automatic)
        ], now, true, "ok"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.Null(result);
    }

    [Fact]
    public async Task AutoFailover_WhenPaused_CandidateIsExcluded()
    {
        var (autoFailover, repo, vault, p1, p2) = await CreateTestHarnessAsync();

        // Pause p2
        await repo.UpsertProfileAsync(p2 with { Status = AccountStatus.Paused });

        var now = DateTimeOffset.UtcNow;
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("5h", 18000, 0, now.AddHours(1), QuotaSource.Automatic)], now, true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [new QuotaWindow("5h", 18000, 95, now.AddHours(4), QuotaSource.Automatic)], now, true, "ok"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.NotNull(result);
        Assert.False(result.Triggered);
        Assert.Contains("ineligible", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AutoFailover_GraceCountdown_SwitchNow_SwitchesImmediately()
    {
        var (autoFailover, repo, vault, p1, p2) = await CreateTestHarnessAsync();

        autoFailover.GracePeriodSeconds = 10;
        autoFailover.GracePeriodHandler = (context, ct) =>
        {
            Assert.Equal(p1.Id, context.SourceProfile.Id);
            Assert.Equal(p2.Id, context.TargetCandidate.Profile.Id);
            context.SwitchNow();
            return context.Task;
        };

        var now = DateTimeOffset.UtcNow;
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("5h", 18000, 0, now.AddHours(1), QuotaSource.Automatic)], now, true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [new QuotaWindow("5h", 18000, 95, now.AddHours(4), QuotaSource.Automatic)], now, true, "ok"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.NotNull(result);
        Assert.True(result.Triggered);
        Assert.Equal(p2.Id, result.NewProfile?.Id);
    }

    [Fact]
    public async Task AutoFailover_GraceCountdown_Cancel_SuppressesFailover()
    {
        var (autoFailover, repo, vault, p1, p2) = await CreateTestHarnessAsync();

        autoFailover.GracePeriodSeconds = 10;
        autoFailover.GracePeriodHandler = (context, ct) =>
        {
            context.Cancel();
            return context.Task;
        };

        var now = DateTimeOffset.UtcNow;
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("5h", 18000, 0, now.AddHours(1), QuotaSource.Automatic)], now, true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [new QuotaWindow("5h", 18000, 95, now.AddHours(4), QuotaSource.Automatic)], now, true, "ok"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.NotNull(result);
        Assert.False(result.Triggered);
        Assert.Contains("canceled", result.Message, StringComparison.OrdinalIgnoreCase);

        // Next evaluation within suppression window returns null
        var secondResult = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);
        Assert.Null(secondResult);
    }

    [Fact]
    public async Task AutoFailover_WhenManualSwitchRunning_PreventsAutoFailover()
    {
        var (autoFailover, repo, vault, p1, p2) = await CreateTestHarnessAsync();

        autoFailover.IsManualSwitchRunning = () => true;

        var now = DateTimeOffset.UtcNow;
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("5h", 18000, 0, now.AddHours(1), QuotaSource.Automatic)], now, true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [new QuotaWindow("5h", 18000, 95, now.AddHours(4), QuotaSource.Automatic)], now, true, "ok"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.Null(result);
    }

    [Fact]
    public async Task AutoFailover_LogsRecommendationReasonInHistory()
    {
        var (autoFailover, repo, vault, p1, p2) = await CreateTestHarnessAsync();

        var now = DateTimeOffset.UtcNow;
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("5h", 18000, 0, now.AddHours(1), QuotaSource.Automatic)], now, true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [
            new QuotaWindow("5h", 18000, 90, now.AddHours(3), QuotaSource.Automatic),
            new QuotaWindow("weekly", 604800, 80, now.AddHours(22), QuotaSource.Automatic)
        ], now, true, "ok"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.NotNull(result);
        Assert.True(result.Triggered);

        var history = await repo.GetHistoryAsync();
        var failoverEvent = Assert.Single(history.Where(h => h.EventType == "auto_failover"));
        Assert.Contains("Selected because", failoverEvent.Message);
        Assert.Contains("80% weekly quota remains", failoverEvent.Message);
    }

    [Fact]
    public async Task AutoFailover_WhenProviderDisabled_SkipsFailover()
    {
        var paths = new AppPaths(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
        paths.EnsureDirectories();

        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();

        var vault = new DpapiCredentialVault(paths);
        var live = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();
        var backups = new EncryptedBackupService(paths);
        var switchService = new AccountSwitchService(repo, vault, inspector, live, new FakeProcesses(), backups);
        var claudeService = new FakeClaudeService();
        var antigravityService = new FakeAntigravityService();
        var dispatcher = new FakeDispatcher();

        var autoFailover = new AutoFailoverService(repo, vault, switchService, claudeService, antigravityService, dispatcher);

        // AutoFailover enabled globally, but Codex is disabled
        await repo.SaveSettingsAsync(new AppSettings(paths.CodexHome, "Dark", false, AutoFailoverEnabled: true, AutoFailoverPolicy: "SmartHighestQuota", AutoFailoverThreshold: 5, AutoFailoverCodex: false));

        var now = DateTimeOffset.UtcNow;
        var auth1 = AuthAndVaultTests.Auth("p1", "token-1");
        var auth2 = AuthAndVaultTests.Auth("p2", "token-2");
        var p1 = new AccountProfile(Guid.NewGuid(), "ActiveExhausted", "p1@example.com", "", "#176BCE", inspector.Inspect(auth1).Fingerprint, AccountStatus.RateLimited, true, now, null, now, AccountProvider.Codex);
        var p2 = new AccountProfile(Guid.NewGuid(), "CandidateFull", "p2@example.com", "", "#28A745", inspector.Inspect(auth2).Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex);

        await repo.UpsertProfileAsync(p1);
        await repo.UpsertProfileAsync(p2);
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("5h", 18000, 0, now.AddDays(2), QuotaSource.Automatic)], now, true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [new QuotaWindow("5h", 18000, 95, now.AddDays(7), QuotaSource.Automatic)], now, true, "ok"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.Null(result);
    }

    [Fact]
    public async Task AutoFailover_WhenUserCancelsGracePeriod_SuppressesImmediateRetrigger()
    {
        var (autoFailover, repo, vault, p1, p2) = await CreateTestHarnessAsync();
        autoFailover.GracePeriodSeconds = 10;

        bool countdownInvoked = false;
        autoFailover.GracePeriodHandler = async (context, ct) =>
        {
            countdownInvoked = true;
            context.Cancel(); // Simulate user pressing Cancel
            return await context.Task;
        };

        var now = DateTimeOffset.UtcNow;
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("5h", 18000, 0, now.AddHours(2), QuotaSource.Automatic)], now, true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [new QuotaWindow("5h", 18000, 95, now.AddHours(4), QuotaSource.Automatic)], now, true, "ok"));

        var result1 = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);
        Assert.True(countdownInvoked);
        Assert.NotNull(result1);
        Assert.False(result1.Triggered); // Cancelled

        // Immediate subsequent evaluation within 15-min suppression window must not trigger or invoke countdown
        countdownInvoked = false;
        var result2 = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);
        Assert.False(countdownInvoked);
        Assert.Null(result2);
    }

    [Fact]
    public async Task AutoFailover_WhenGracePeriodSwitchNowClicked_ExecutesImmediately()
    {
        var (autoFailover, repo, vault, p1, p2) = await CreateTestHarnessAsync();
        autoFailover.GracePeriodSeconds = 10;

        autoFailover.GracePeriodHandler = async (context, ct) =>
        {
            context.SwitchNow(); // Simulate user clicking "Switch now"
            return await context.Task;
        };

        var now = DateTimeOffset.UtcNow;
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("5h", 18000, 0, now.AddHours(2), QuotaSource.Automatic)], now, true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [new QuotaWindow("5h", 18000, 95, now.AddHours(4), QuotaSource.Automatic)], now, true, "ok"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.NotNull(result);
        Assert.True(result.Triggered);
        Assert.Equal(p2.Id, result.NewProfile?.Id);
    }

    [Fact]
    public async Task AutoFailover_WhenSwitchVerificationFails_LogsFailureAndReturnsNotTriggered()
    {
        var paths = new AppPaths(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
        paths.EnsureDirectories();

        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();

        var vault = new DpapiCredentialVault(paths);
        var live = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();
        var backups = new EncryptedBackupService(paths);

        // Switch service that fails verification
        var failingSwitch = new FailingSwitchService();
        var claudeService = new FakeClaudeService();
        var antigravityService = new FakeAntigravityService();
        var dispatcher = new FakeDispatcher();

        var autoFailover = new AutoFailoverService(repo, vault, failingSwitch, claudeService, antigravityService, dispatcher);
        autoFailover.GracePeriodSeconds = 0;

        await repo.SaveSettingsAsync(new AppSettings(paths.CodexHome, "Dark", false, AutoFailoverEnabled: true, AutoFailoverPolicy: "SmartHighestQuota", AutoFailoverThreshold: 5));

        var now = DateTimeOffset.UtcNow;
        var auth1 = AuthAndVaultTests.Auth("p1", "token-1");
        var auth2 = AuthAndVaultTests.Auth("p2", "token-2");
        var p1 = new AccountProfile(Guid.NewGuid(), "ActiveExhausted", "p1@example.com", "", "#176BCE", inspector.Inspect(auth1).Fingerprint, AccountStatus.Active, true, now, null, now, AccountProvider.Codex);
        var p2 = new AccountProfile(Guid.NewGuid(), "CandidateFull", "p2@example.com", "", "#28A745", inspector.Inspect(auth2).Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex);

        await repo.UpsertProfileAsync(p1);
        await repo.UpsertProfileAsync(p2);
        await vault.SaveAsync(p1.Id, auth1);
        await vault.SaveAsync(p2.Id, auth2);

        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("5h", 18000, 0, now.AddHours(2), QuotaSource.Automatic)], now, true, "ok"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [new QuotaWindow("5h", 18000, 95, now.AddHours(4), QuotaSource.Automatic)], now, true, "ok"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.NotNull(result);
        Assert.False(result.Triggered);
        Assert.Contains("verification failed", result.Message, StringComparison.OrdinalIgnoreCase);

        var history = await repo.GetHistoryAsync();
        var failHistory = Assert.Single(history.Where(h => h.EventType == "auto_failover"));
        Assert.False(failHistory.Success);
        Assert.Contains("Switch verification failed", failHistory.Message);
    }

    [Fact]
    public async Task AutomationSettingsViewModel_GracePeriodHandler_ExecutesDeterministicallyWithoutDispatcherDeadlock()
    {
        var (autoFailover, repo, vault, p1, p2) = await CreateTestHarnessAsync();
        var vm = new AutomationSettingsViewModel(repo, () => () => new AppSettings(@"C:\codex", "Dark", true, AutoFailoverEnabled: true));
        vm.Initialize(new AppSettings(@"C:\codex", "Dark", true, AutoFailoverEnabled: true), autoFailover);

        // Verify handler was attached
        Assert.NotNull(autoFailover.GracePeriodHandler);

        var candidate = new RecommendationCandidate(p2, null, true, RecommendationRejectionReason.None, 95.0, 95.0, 4.0, 23.75, "5h", DateTimeOffset.UtcNow.AddHours(4));
        var context = new AutoFailoverPendingContext(AccountProvider.Codex, p1, candidate, 1); // 1 second countdown

        // Fast SwitchNow
        var handleTask = vm.HandleAutoFailoverGracePeriodAsync(context, CancellationToken.None);
        vm.SwitchNowAutoFailover();
        var proceed = await handleTask;

        Assert.True(proceed);
        Assert.False(vm.IsAutoFailoverCountdownActive);
    }

    [Fact]
    public async Task AutomationSettingsViewModel_GracePeriodHandler_CancelAbortsGracePeriodImmediately()
    {
        var (autoFailover, repo, vault, p1, p2) = await CreateTestHarnessAsync();
        var vm = new AutomationSettingsViewModel(repo, () => () => new AppSettings(@"C:\codex", "Dark", true, AutoFailoverEnabled: true));
        vm.Initialize(new AppSettings(@"C:\codex", "Dark", true, AutoFailoverEnabled: true), autoFailover);

        var candidate = new RecommendationCandidate(p2, null, true, RecommendationRejectionReason.None, 95.0, 95.0, 4.0, 23.75, "5h", DateTimeOffset.UtcNow.AddHours(4));
        var context = new AutoFailoverPendingContext(AccountProvider.Codex, p1, candidate, 1);

        var handleTask = vm.HandleAutoFailoverGracePeriodAsync(context, CancellationToken.None);
        vm.CancelAutoFailover();
        var proceed = await handleTask;

        Assert.False(proceed);
        Assert.False(vm.IsAutoFailoverCountdownActive);
    }

    [Fact]
    public async Task AutoFailover_NeverChoosesFreeTarget_WhenPaidCandidateExists()
    {
        var (autoFailover, repo, vault, pActive, pPaid) = await CreateTestHarnessAsync();

        // Update pPaid note to paid plan
        await repo.UpsertProfileAsync(pPaid with { Note = "plan=pro" });

        // Add a Free account with 100% quota
        var now = DateTimeOffset.UtcNow;
        var authFree = AuthAndVaultTests.Auth("pFree", "token-free");
        var pFree = new AccountProfile(Guid.NewGuid(), "Free100Percent", "pfree@example.com", "plan=free", "#8B949E", "fp_free", AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(pFree);
        await vault.SaveAsync(pFree.Id, authFree);

        // Active exhausted (0% 5h), Free has 100%, Paid has 20%
        await repo.SaveUsageAsync(new UsageSnapshot(pActive.Id, [new QuotaWindow("5h", 18000, 0, now.AddHours(1), QuotaSource.Automatic)], now, true, "ok", "pro"));
        await repo.SaveUsageAsync(new UsageSnapshot(pFree.Id, [new QuotaWindow("5h", 18000, 100, now.AddHours(4), QuotaSource.Automatic)], now, true, "ok", "free"));
        await repo.SaveUsageAsync(new UsageSnapshot(pPaid.Id, [new QuotaWindow("5h", 18000, 20, now.AddHours(4), QuotaSource.Automatic)], now, true, "ok", "pro"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.NotNull(result);
        Assert.True(result.Triggered);
        Assert.Equal(pPaid.Id, result.NewProfile?.Id); // Must select Paid, not Free
    }

    [Fact]
    public async Task AutoFailover_WhenOnlyFreeCandidatesAvailable_DoesNotTrigger()
    {
        var (autoFailover, repo, vault, pActive, pFree) = await CreateTestHarnessAsync();

        // pFree has plan=free
        await repo.UpsertProfileAsync(pFree with { Note = "plan=free" });

        var now = DateTimeOffset.UtcNow;
        await repo.SaveUsageAsync(new UsageSnapshot(pActive.Id, [new QuotaWindow("5h", 18000, 0, now.AddHours(1), QuotaSource.Automatic)], now, true, "ok", "pro"));
        await repo.SaveUsageAsync(new UsageSnapshot(pFree.Id, [new QuotaWindow("5h", 18000, 100, now.AddHours(4), QuotaSource.Automatic)], now, true, "ok", "free"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.NotNull(result);
        Assert.False(result.Triggered);
        Assert.Contains("ineligible", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AutoFailover_ActiveFreeAccount_MayFailoverToEligiblePaidAccount()
    {
        var (autoFailover, repo, vault, pActiveFree, pPaid) = await CreateTestHarnessAsync();

        // Active account is Free
        await repo.UpsertProfileAsync(pActiveFree with { Note = "plan=free" });
        await repo.UpsertProfileAsync(pPaid with { Note = "plan=plus" });

        var now = DateTimeOffset.UtcNow;
        await repo.SaveUsageAsync(new UsageSnapshot(pActiveFree.Id, [new QuotaWindow("5h", 18000, 0, now.AddHours(1), QuotaSource.Automatic)], now, true, "ok", "free"));
        await repo.SaveUsageAsync(new UsageSnapshot(pPaid.Id, [new QuotaWindow("5h", 18000, 85, now.AddHours(4), QuotaSource.Automatic)], now, true, "ok", "plus"));

        var result = await autoFailover.EvaluateAndFailoverAsync(AccountProvider.Codex);

        Assert.NotNull(result);
        Assert.True(result.Triggered);
        Assert.Equal(pPaid.Id, result.NewProfile?.Id);
    }

    private async Task<(AutoFailoverService AutoFailover, SqliteProfileRepository Repo, DpapiCredentialVault Vault, AccountProfile P1, AccountProfile P2)> CreateTestHarnessAsync()
    {
        var paths = new AppPaths(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
        paths.EnsureDirectories();

        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();

        var vault = new DpapiCredentialVault(paths);
        var live = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();
        var backups = new EncryptedBackupService(paths);
        var switchService = new AccountSwitchService(repo, vault, inspector, live, new FakeProcesses(), backups);
        var claudeService = new FakeClaudeService();
        var antigravityService = new FakeAntigravityService();
        var dispatcher = new FakeDispatcher();

        var autoFailover = new AutoFailoverService(repo, vault, switchService, claudeService, antigravityService, dispatcher);

        await repo.SaveSettingsAsync(new AppSettings(paths.CodexHome, "Dark", false, AutoFailoverEnabled: true, AutoFailoverPolicy: "SmartHighestQuota", AutoFailoverThreshold: 5));

        var now = DateTimeOffset.UtcNow;
        var auth1 = AuthAndVaultTests.Auth("p1", "token-1");
        var auth2 = AuthAndVaultTests.Auth("p2", "token-2");
        var p1 = new AccountProfile(Guid.NewGuid(), "ActiveExhausted", "p1@example.com", "", "#176BCE", inspector.Inspect(auth1).Fingerprint, AccountStatus.Active, true, now, null, now, AccountProvider.Codex);
        var p2 = new AccountProfile(Guid.NewGuid(), "CandidateFull", "p2@example.com", "", "#28A745", inspector.Inspect(auth2).Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex);

        await repo.UpsertProfileAsync(p1);
        await repo.UpsertProfileAsync(p2);

        await vault.SaveAsync(p1.Id, auth1);
        await vault.SaveAsync(p2.Id, auth2);
        await live.ReplaceAtomicAsync(auth1);

        return (autoFailover, repo, vault, p1, p2);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class FailingSwitchService : IAccountSwitchService
    {
        public Task<SessionDescriptor?> GetLiveSessionAsync(CancellationToken cancellationToken = default) => Task.FromResult<SessionDescriptor?>(null);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string email, string note, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> PrepareNewLoginAsync(CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(false, null, Guid.Empty, null, "error"));
        public Task<SwitchResult> RestoreLatestAsync(CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(false, null, Guid.Empty, null, "error"));
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch = true, CancellationToken cancellationToken = default)
            => Task.FromResult(new SwitchResult(false, null, targetProfileId, null, "Active session token signature verification failed"));

        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default)
            => Task.FromResult(new SwitchResult(false, null, targetProfileId, null, "Active session token signature verification failed"));
    }

    private sealed class FakeProcesses : ICodexProcessService
    {
        public bool IsRunning() => false;
        public bool IsOpen() => false;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeClaudeService : IClaudeSessionService
    {
        public bool IsRunning() => false;
        public bool IsOpen() => false;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ClaudeSessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult<ClaudeSessionDescriptor?>(null);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string note = "", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(true, null, targetProfileId, null, "ok"));
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(true, null, targetProfileId, null, "ok"));
        public Task<bool> RefreshTokenIfExpiredAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeAntigravityService : IAntigravitySessionService
    {
        public bool IsRunning() => false;
        public bool IsOpen() => false;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AntigravitySessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult<AntigravitySessionDescriptor?>(null);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string email = "", string note = "", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(true, null, targetProfileId, null, "ok"));
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(true, null, targetProfileId, null, "ok"));
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeDispatcher : INotificationDispatcher
    {
        public List<NotificationEvent> Dispatched { get; } = [];
        public Task DispatchAsync(IEnumerable<NotificationEvent> notifications, CancellationToken cancellationToken = default)
        {
            Dispatched.AddRange(notifications);
            return Task.CompletedTask;
        }
        public Task RetryPendingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<NotificationDeliveryResult> TestAsync(NotificationChannelKind channel, NotificationChannelSettings settings, string? secret = null, CancellationToken cancellationToken = default) => Task.FromResult(new NotificationDeliveryResult(true, "ok"));
        public Task SendPeriodicStatusIfNeededAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
