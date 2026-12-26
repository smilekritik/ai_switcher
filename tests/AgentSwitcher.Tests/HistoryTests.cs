using System.Text;
using System.Text.Json;
using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class HistoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "as-history-tests-" + Guid.NewGuid().ToString("N"));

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
    public async Task HistoryForStatisticsAndExportIncludesEventsOlderThanTheLatest200()
    {
        var repo = new SqliteProfileRepository(Paths());
        await repo.InitializeAsync();
        for (var i = 0; i < 201; i++)
            await repo.AddHistoryAsync("switch", null, $"Event {i}", true);
        var history = await repo.GetHistoryAsync(1000);
        Assert.Equal(201, history.Count);
        Assert.Equal("Event 0", history[^1].Message);
        Assert.Equal(50, (await repo.GetHistoryAsync()).Count);
    }

    [Fact]
    public async Task ManualSwitch_Success_LogsSourceAndDestination()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var p1Bytes = AuthJson("acc_1", "kritik@example.com");
        var p1Desc = inspector.Inspect(p1Bytes);
        var p1 = new AccountProfile(Guid.NewGuid(), "kritik", "kritik@example.com", "", "#2F80ED", p1Desc.Fingerprint, AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(p1);
        await vault.SaveAsync(p1.Id, p1Bytes);
        await liveStore.ReplaceAtomicAsync(p1Bytes);

        var p2Bytes = AuthJson("acc_2", "mulder2@example.com");
        var p2Desc = inspector.Inspect(p2Bytes);
        var p2 = new AccountProfile(Guid.NewGuid(), "mulder2", "mulder2@example.com", "", "#27AE60", p2Desc.Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(p2);
        await vault.SaveAsync(p2.Id, p2Bytes);

        var backups = new EncryptedBackupService(paths);
        var switcher = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeProcesses(), backups);

        var result = await switcher.SwitchAsync(p2.Id, stopRunningCodex: true);
        Assert.True(result.Success, result.Message);

        var history = await repo.GetHistoryAsync();
        var switchEntry = Assert.Single(history, h => h.EventType == "switch" && h.Success);
        Assert.Equal("Codex: kritik → mulder2", switchEntry.Message);
    }

    [Fact]
    public async Task ManualSwitch_Failure_LogsAttemptedTransitionAndReason()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var p1Bytes = AuthJson("acc_1", "kritik@example.com");
        var p1Desc = inspector.Inspect(p1Bytes);
        var p1 = new AccountProfile(Guid.NewGuid(), "kritik", "kritik@example.com", "", "#2F80ED", p1Desc.Fingerprint, AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(p1);
        await vault.SaveAsync(p1.Id, p1Bytes);
        await liveStore.ReplaceAtomicAsync(p1Bytes);

        var p2 = new AccountProfile(Guid.NewGuid(), "mulder2", "mulder2@example.com", "", "#27AE60", "fp_invalid", AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(p2);
        // Save corrupted unparseable bytes in vault for p2
        await vault.SaveAsync(p2.Id, "invalid-json-bytes"u8.ToArray());

        var backups = new EncryptedBackupService(paths);
        var switcher = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeProcesses(), backups);

        var result = await switcher.SwitchAsync(p2.Id, stopRunningCodex: true);
        Assert.False(result.Success);

        var history = await repo.GetHistoryAsync();
        var failEntry = Assert.Single(history, h => h.EventType == "switch" && !h.Success);
        Assert.StartsWith("Codex: kritik → mulder2 —", failEntry.Message);
    }

    [Fact]
    public async Task AutoFailover_LogsSourceAndDestinationTransition()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var p1Bytes = AuthJson("acc_1", "kritik@example.com");
        var p1Desc = inspector.Inspect(p1Bytes);
        var p1 = new AccountProfile(Guid.NewGuid(), "kritik", "kritik@example.com", "", "#2F80ED", p1Desc.Fingerprint, AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(p1);
        await vault.SaveAsync(p1.Id, p1Bytes);
        await liveStore.ReplaceAtomicAsync(p1Bytes);

        var p2Bytes = AuthJson("acc_2", "mulder2@example.com");
        var p2Desc = inspector.Inspect(p2Bytes);
        var p2 = new AccountProfile(Guid.NewGuid(), "mulder2", "mulder2@example.com", "", "#27AE60", p2Desc.Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(p2);
        await vault.SaveAsync(p2.Id, p2Bytes);

        // Usage snapshots: p1 has 0% remaining (exhausted), p2 has 90% remaining
        var win1 = new QuotaWindow("5h", 18000, 0, now.AddHours(5), QuotaSource.Automatic);
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [win1], now, true, "OK"));

        var win2 = new QuotaWindow("5h", 18000, 90, now.AddHours(5), QuotaSource.Automatic);
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [win2], now, true, "OK"));

        await repo.SaveSettingsAsync(new AppSettings(paths.CodexHome, "Dark", false, AutoFailoverEnabled: true, AutoFailoverPolicy: "SmartHighestQuota", AutoFailoverThreshold: 5));

        var backups = new EncryptedBackupService(paths);
        var switcher = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeProcesses(), backups);
        var failover = new AutoFailoverService(repo, vault, switcher, new FakeClaudeService(), new FakeAntigravityService(), new FakeDispatcher());
        failover.GracePeriodSeconds = 0;

        var result = await failover.EvaluateAndFailoverAsync(AccountProvider.Codex);
        Assert.NotNull(result);
        Assert.True(result.Triggered, result.Message);

        var history = await repo.GetHistoryAsync();
        var failoverEntry = Assert.Single(history, h => h.EventType == "auto_failover" && h.Success);
        Assert.StartsWith("Auto-Failover: kritik → mulder2", failoverEntry.Message);
        Assert.Contains("Selected because", failoverEntry.Message);
        Assert.Contains("90%", failoverEntry.Message);
    }

    [Fact]
    public async Task Capture_And_LiveImport_LogClearUserFacingMessages()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var pBytes = AuthJson("acc_1", "user@example.com");
        await liveStore.ReplaceAtomicAsync(pBytes);

        var backups = new EncryptedBackupService(paths);
        var switcher = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeProcesses(), backups);

        var captured = await switcher.CaptureCurrentAsync("Work Account", "user@example.com", "my note");
        Assert.NotNull(captured);

        var history = await repo.GetHistoryAsync();
        var capEntry = Assert.Single(history, h => h.EventType == "capture");
        Assert.Equal("Codex: Saved session \"Work Account\"", capEntry.Message);
    }

    [Fact]
    public async Task OrdinaryUsageRefresh_DoesNotWriteHistoryRows_ButPlanChangeDoes()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var pBytes = AuthJson("acc_1", "user@example.com");
        var desc = inspector.Inspect(pBytes);
        var profile = new AccountProfile(Guid.NewGuid(), "My Profile", "user@example.com", "", "#2F80ED", desc.Fingerprint, AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(profile);
        await vault.SaveAsync(profile.Id, pBytes);

        var win = new QuotaWindow("5h", 18000, 80, now.AddHours(5), QuotaSource.Automatic);

        // Sequence: sample 1 has Plan "Pro", sample 2 has Plan "Pro" (identical), sample 3 has Plan "Free" (changed)
        var seq = new SequenceUsageProvider(new Queue<UsageSnapshot>([
            new UsageSnapshot(profile.Id, [win], now, true, "OK", "Pro"),
            new UsageSnapshot(profile.Id, [win], now.AddMinutes(5), true, "OK", "Pro"),
            new UsageSnapshot(profile.Id, [win], now.AddMinutes(10), true, "OK", "Free")
        ]));

        var refresh = new UsageRefreshService(repo, vault, liveStore, inspector, seq,
            new FakeClaudeUsageProvider(), new FakeClaudeService(),
            new FakeAntigravityUsageProvider(), new FakeAntigravityService(),
            new NotificationEventDetector(), new FakeDispatcher());

        // Sample 1: first sample (no previous) → no history row
        await refresh.RefreshOneAsync(profile.Id);
        var hist1 = await repo.GetHistoryAsync();
        Assert.Empty(hist1);

        // Sample 2: regular refresh with identical plan "Pro" → STILL no history row
        await refresh.RefreshOneAsync(profile.Id);
        var hist2 = await repo.GetHistoryAsync();
        Assert.Empty(hist2);

        // Sample 3: plan changed from "Pro" to "Free" → exactly ONE history row logged
        await refresh.RefreshOneAsync(profile.Id);
        var hist3 = await repo.GetHistoryAsync();
        var planEntry = Assert.Single(hist3);
        Assert.Equal("plan_changed", planEntry.EventType);
        Assert.Equal("My Profile: Pro → Free", planEntry.Message);
    }

    [Theory]
    [InlineData("English", "SWITCH", "Codex: kritik → mulder2")]
    [InlineData("Russian", "СМЕНА", "Codex: kritik → mulder2")]
    public void HistoryRowViewModel_FormatsManualSwitch(string language, string expectedBadge, string expectedMessage)
    {
        var english = language == "English";
        var entry = new HistoryEntry(1, DateTimeOffset.UtcNow, "switch", Guid.NewGuid(), "Codex: kritik → mulder2", true);
        var vm = new HistoryRowViewModel(entry, english);

        Assert.Equal(expectedBadge, vm.BadgeText);
        Assert.Equal(expectedMessage, vm.Message);
    }

    [Theory]
    [InlineData("English", "SAVED", "Codex: Saved session \"kritik\"")]
    [InlineData("Russian", "СОХРАНЕНО", "Codex: сохранена сессия \"kritik\"")]
    public void HistoryRowViewModel_FormatsSavedSession(string language, string expectedBadge, string expectedMessage)
    {
        var english = language == "English";
        var entry = new HistoryEntry(1, DateTimeOffset.UtcNow, "capture", Guid.NewGuid(), "Codex: Saved session \"kritik\"", true);
        var vm = new HistoryRowViewModel(entry, english);

        Assert.Equal(expectedBadge, vm.BadgeText);
        Assert.Equal(expectedMessage, vm.Message);
    }

    [Theory]
    [InlineData("English", "DELETE", "Deleted account \"old_account\"")]
    [InlineData("Russian", "УДАЛЕНИЕ", "Удалён аккаунт \"old_account\"")]
    public void HistoryRowViewModel_FormatsDeletedAccount(string language, string expectedBadge, string expectedMessage)
    {
        var english = language == "English";
        var entry = new HistoryEntry(1, DateTimeOffset.UtcNow, "delete", Guid.NewGuid(), "Deleted account \"old_account\"", true);
        var vm = new HistoryRowViewModel(entry, english);

        Assert.Equal(expectedBadge, vm.BadgeText);
        Assert.Equal(expectedMessage, vm.Message);
    }

    [Theory]
    [InlineData("English", "FAILOVER", "Auto-Failover: kritik → mulder2 (Codex, 90% remaining)")]
    [InlineData("Russian", "АВТОСМЕНА", "Автосмена: kritik → mulder2 (Codex, 90% осталось)")]
    public void HistoryRowViewModel_FormatsAutoFailover(string language, string expectedBadge, string expectedMessage)
    {
        var english = language == "English";
        var entry = new HistoryEntry(1, DateTimeOffset.UtcNow, "auto_failover", Guid.NewGuid(), "Auto-Failover: kritik → mulder2 (Codex, 90% remaining)", true);
        var vm = new HistoryRowViewModel(entry, english);

        Assert.Equal(expectedBadge, vm.BadgeText);
        Assert.Equal(expectedMessage, vm.Message);
    }

    [Theory]
    [InlineData("English", "ERROR", "Codex: kritik → mulder2 — verification failed")]
    [InlineData("Russian", "СБОЙ", "Codex: kritik → mulder2 — verification failed")]
    public void HistoryRowViewModel_FormatsFailure(string language, string expectedBadge, string expectedMessage)
    {
        var english = language == "English";
        var entry = new HistoryEntry(1, DateTimeOffset.UtcNow, "switch", Guid.NewGuid(), "Codex: kritik → mulder2 — verification failed", false);
        var vm = new HistoryRowViewModel(entry, english);

        Assert.Equal(expectedBadge, vm.BadgeText);
        Assert.Equal(expectedMessage, vm.Message);
    }

    [Fact]
    public async Task RefreshOneAsync_UpdatesStatusToRateLimitedOnZeroQuota_AndRestoresOnRecovery()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var pBytes = AuthJson("acc_rl", "rl@example.com");
        var desc = inspector.Inspect(pBytes);
        var profile = new AccountProfile(Guid.NewGuid(), "RateTest", "rl@example.com", "", "#2F80ED", desc.Fingerprint, AccountStatus.Available, false, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(profile);
        await vault.SaveAsync(profile.Id, pBytes);

        var seq = new SequenceUsageProvider(new Queue<UsageSnapshot>([
            new UsageSnapshot(profile.Id, [
                new QuotaWindow("hourly", 18000, 100, now.AddHours(5), QuotaSource.Automatic),
                new QuotaWindow("weekly", 604800, 0, now.AddDays(2), QuotaSource.Automatic)
            ], now, true, "OK", "Plus"),
            new UsageSnapshot(profile.Id, [
                new QuotaWindow("hourly", 18000, 100, now.AddHours(5), QuotaSource.Automatic),
                new QuotaWindow("weekly", 604800, 80, now.AddDays(7), QuotaSource.Automatic)
            ], now.AddMinutes(5), true, "OK", "Plus")
        ]));

        var refresh = new UsageRefreshService(repo, vault, liveStore, inspector, seq,
            new FakeClaudeUsageProvider(), new FakeClaudeService(),
            new FakeAntigravityUsageProvider(), new FakeAntigravityService(),
            new NotificationEventDetector(), new FakeDispatcher());

        var r1 = await refresh.RefreshOneAsync(profile.Id);
        Assert.NotNull(r1);
        Assert.Equal(AccountStatus.RateLimited, r1.CurrentStatus);
        Assert.Equal(AccountStatus.RateLimited, (await repo.GetProfileAsync(profile.Id))!.Status);

        var r2 = await refresh.RefreshOneAsync(profile.Id);
        Assert.NotNull(r2);
        Assert.Equal(AccountStatus.Available, r2.CurrentStatus);
        Assert.Equal(AccountStatus.Available, (await repo.GetProfileAsync(profile.Id))!.Status);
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

    private sealed class SequenceUsageProvider(Queue<UsageSnapshot> snapshots) : IUsageProvider
    {
        public Task<UsageSnapshot> FetchAsync(Guid profileId, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshots.Count > 0 ? snapshots.Dequeue() : new UsageSnapshot(profileId, [], DateTimeOffset.UtcNow, true, "OK"));
    }

    private sealed class FakeClaudeUsageProvider : IClaudeUsageProvider
    {
        public Task<UsageSnapshot> FetchAsync(AccountProfile profile, ReadOnlyMemory<byte> credentialsBundle, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UsageSnapshot(profile.Id, [], DateTimeOffset.UtcNow, true, "OK", "Claude Pro"));
    }

    private sealed class FakeAntigravityUsageProvider : IAntigravityUsageProvider
    {
        public Task<UsageSnapshot> FetchAsync(AccountProfile profile, ReadOnlyMemory<byte> sessionBundle, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UsageSnapshot(profile.Id, [], DateTimeOffset.UtcNow, true, "OK", "Google AI Pro"));
    }
}
