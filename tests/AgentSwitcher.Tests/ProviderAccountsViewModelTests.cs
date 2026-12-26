using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class ProviderAccountsViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "provider-vm-tests-" + Guid.NewGuid().ToString("N"));

    private (SqliteProfileRepository Repo, DpapiCredentialVault Vault, AppPaths Paths) CreateHarness()
    {
        var paths = new AppPaths(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
        paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        var vault = new DpapiCredentialVault(paths);
        return (repo, vault, paths);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }
        catch { }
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
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ClaudeSessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult<ClaudeSessionDescriptor?>(null);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string? userNote = null, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid profileId, bool launch, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SwitchResult(true, profileId, profileId, null, "OK"));
        public Task<SwitchResult> SwitchAsync(Guid profileId, bool launch, IProgress<SwitchProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SwitchResult(true, profileId, profileId, null, "OK"));
        public Task<bool> RefreshTokenIfExpiredAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class FakeAntigravityService : IAntigravitySessionService
    {
        public bool IsRunning() => false;
        public bool IsOpen() => false;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AntigravitySessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult<AntigravitySessionDescriptor?>(null);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string email = "", string note = "", CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid profileId, bool launch, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SwitchResult(true, profileId, profileId, null, "OK"));
        public Task<SwitchResult> SwitchAsync(Guid profileId, bool launch, IProgress<SwitchProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SwitchResult(true, profileId, profileId, null, "OK"));
    }

    private sealed class FakeLiveDetector : ILiveSessionDetector
    {
        public DetectedLiveSession? Current { get; set; }
        public int Imports { get; private set; }
        public int UsageChecks { get; private set; }
        public Task<DetectedLiveSession?> DetectAsync(AccountProvider provider, bool fetchUsage = false, CancellationToken cancellationToken = default)
        {
            if (fetchUsage) UsageChecks++;
            return Task.FromResult(Current is null || fetchUsage ? Current : Current with { Usage = null });
        }
        public Task<AccountProfile> ImportDetectedSessionAsync(DetectedLiveSession session, string? userNote = null, CancellationToken cancellationToken = default)
        {
            Imports++;
            throw new NotImplementedException();
        }
    }

    private sealed class FakeUsageRefresh : IUsageRefreshService
    {
        public event Action? Refreshed;
        public Task<UsageRefreshResult?> RefreshOneAsync(Guid profileId, CancellationToken ct = default)
        {
            Refreshed?.Invoke();
            return Task.FromResult<UsageRefreshResult?>(null);
        }
        public Task<IReadOnlyList<UsageRefreshResult>> RefreshAllAsync(bool parallel = false, CancellationToken ct = default)
        {
            Refreshed?.Invoke();
            return Task.FromResult<IReadOnlyList<UsageRefreshResult>>([]);
        }
    }

    private sealed class FakeSwitcher : IAccountSwitchService
    {
        public Task<SessionDescriptor?> GetLiveSessionAsync(CancellationToken cancellationToken = default) => Task.FromResult<SessionDescriptor?>(null);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string email = "", string note = "", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> PrepareNewLoginAsync(CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(true, null, null, null, "ok"));
        public Task<SwitchResult> SwitchAsync(Guid profileId, bool launch, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SwitchResult(true, profileId, profileId, null, "Switched"));
        public Task<SwitchResult> SwitchAsync(Guid profileId, bool launch, IProgress<SwitchProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SwitchResult(true, profileId, profileId, null, "Switched"));
        public Task<SwitchResult> RestoreLatestAsync(CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(true, null, null, null, "Restored"));
    }

    private sealed class FakeDispatcher : INotificationDispatcher
    {
        public Task DispatchAsync(IEnumerable<NotificationEvent> events, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RetryPendingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<NotificationDeliveryResult> TestAsync(NotificationChannelKind channel, NotificationChannelSettings settings, string? secret, CancellationToken cancellationToken = default) =>
            Task.FromResult(new NotificationDeliveryResult(true, "OK"));
        public Task SendPeriodicStatusIfNeededAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeStateSync : IStateSyncService
    {
        public string StateFilePath => "";
        public Task SyncStateAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task EditSubscription_PreservesConcurrentQuotaUpdatesAndAutomaticNames()
    {
        var (repo, vault, paths) = CreateHarness();
        await repo.InitializeAsync();
        var api = new ApiConnectionService(paths, vault, new HttpClient());
        await api.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var profile = new AccountProfile(Guid.NewGuid(), "Personal", "a@example.org", "note=Work;reset_credits=1",
            "#10A37F", "fp", AccountStatus.Available, false, now, null, now);
        await repo.UpsertProfileAsync(profile);
        var vm = new ProviderAccountsViewModel(repo, vault, new FakeSwitcher(), new FakeUsageRefresh(), new FakeProcesses(),
            new FakeClaudeService(), new FakeAntigravityService(), api, new FakeDispatcher(), new NotificationEventDetector(),
            new FakeLiveDetector(), new FakeStateSync());
        var row = new AccountRowViewModel(profile, null);
        await repo.UpdateProfileAsync(profile.Id, p => p with { Note = "note=Work;reset_credits=2" });
        await vm.EditAccountAsync(row, profile.DisplayName, profile.Email, "Updated", "2030-01-03");
        var saved = (await repo.GetProfileAsync(profile.Id))!;
        Assert.False(saved.HasManualDisplayName());
        var data = AccountProfileExtensions.ParseMetadata(saved.Note);
        Assert.Equal("2", data["reset_credits"]);
        Assert.Equal("Updated", data["note"]);
        Assert.Equal("2030-01-03", data["subscription_date"]);
        await vm.EditAccountAsync(new AccountRowViewModel(saved, null), "Renamed", saved.Email, "", null);
        var renamed = (await repo.GetProfileAsync(profile.Id))!;
        Assert.True(renamed.HasManualDisplayName());
        Assert.DoesNotContain("subscription_date", renamed.Note);
    }

    [Fact]
    public async Task SaveAccount_RefreshesTheBannerIfTheSignedInAccountChanged()
    {
        var (repo, vault, paths) = CreateHarness();
        await repo.InitializeAsync();
        var live = new FakeLiveDetector
        {
            Current = new DetectedLiveSession(AccountProvider.Codex, "a@example.org", "A", "first", "plus", null, true, null, [1])
        };
        var vm = new ProviderAccountsViewModel(repo, vault, new FakeSwitcher(), new FakeUsageRefresh(), new FakeProcesses(),
            new FakeClaudeService(), new FakeAntigravityService(), new ApiConnectionService(paths, vault, new HttpClient()),
            new FakeDispatcher(), new NotificationEventDetector(), live, new FakeStateSync());
        await vm.CheckLiveMismatchAsync();
        Assert.Equal("first", vm.LiveMismatch?.Session.Fingerprint);
        live.Current = live.Current with { Fingerprint = "second", Email = "b@example.org", SessionBytes = [2] };
        await vm.ImportLiveMismatchAsync();
        Assert.Equal(0, live.Imports);
        Assert.Equal("second", vm.LiveMismatch?.Session.Fingerprint);
        Assert.True(vm.ShowLiveMismatchBanner);
    }

    [Fact]
    public async Task TrackingNewAccounts_RespectsPreferenceAndReusesCurrentUsage()
    {
        var (repo, vault, paths) = CreateHarness();
        await repo.InitializeAsync();
        var api = new ApiConnectionService(paths, vault, new HttpClient());
        await api.InitializeAsync();
        var live = new FakeLiveDetector
        {
            Current = new DetectedLiveSession(AccountProvider.Codex, "user@example.org", "User", "test", "plus",
                new UsageSnapshot(Guid.Empty, [new("5h", 18000, 50, null, QuotaSource.Automatic)], DateTimeOffset.UtcNow, true, "ok"),
                true, null, [1])
        };
        var vm = new ProviderAccountsViewModel(repo, vault, new FakeSwitcher(), new FakeUsageRefresh(), new FakeProcesses(),
            new FakeClaudeService(), new FakeAntigravityService(), api, new FakeDispatcher(), new NotificationEventDetector(),
            live, new FakeStateSync());
        await vm.ReloadProfilesAsync();
        await vm.CheckLiveMismatchAsync();
        Assert.True(vm.LiveMismatch?.Tracking);
        Assert.True(vm.LiveMismatch?.HasQuotas);
        Assert.Equal(1, live.UsageChecks);
        await repo.SaveSettingsAsync(new AppSettings(AutoTrackNewAccounts: false, AccountSort: AccountSortModes.Weekly));
        Assert.Equal(AccountSortModes.Weekly, (await repo.GetSettingsAsync()).AccountSort);
        await vm.CheckLiveMismatchAsync();
        Assert.False(vm.LiveMismatch?.Tracking);
        Assert.False(vm.LiveMismatch?.HasQuotas);
        Assert.Equal(1, live.UsageChecks);
        Assert.Empty(await repo.GetProfilesAsync());
    }

    [Fact]
    public async Task ReloadProfilesAsync_FiltersAndSortsBySelectedProvider()
    {
        var (repo, vault, paths) = CreateHarness();
        await repo.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var pCodex1 = new AccountProfile(Guid.NewGuid(), "Codex A", "a@openai.com", "", "#10A37F", "fp-1", AccountStatus.Active, true, now, null, now, AccountProvider.Codex);
        var pCodex2 = new AccountProfile(Guid.NewGuid(), "Codex B", "b@openai.com", "", "#10A37F", "fp-2", AccountStatus.Available, false, now.AddHours(-1), null, now, AccountProvider.Codex);
        var pClaude1 = new AccountProfile(Guid.NewGuid(), "Claude A", "c@anthropic.com", "", "#D97757", "fp-3", AccountStatus.Active, true, now, null, now, AccountProvider.Claude);

        await repo.UpsertProfileAsync(pCodex1);
        await repo.UpsertProfileAsync(pCodex2);
        await repo.UpsertProfileAsync(pClaude1);
        await vault.SaveAsync(pCodex1.Id, System.Text.Encoding.UTF8.GetBytes("secret-1"));
        await vault.SaveAsync(pCodex2.Id, System.Text.Encoding.UTF8.GetBytes("secret-2"));
        await vault.SaveAsync(pClaude1.Id, System.Text.Encoding.UTF8.GetBytes("secret-3"));

        var apiService = new ApiConnectionService(paths, vault, new System.Net.Http.HttpClient());
        await apiService.InitializeAsync();

        var vm = new ProviderAccountsViewModel(
            repo,
            vault,
            new FakeSwitcher(),
            new FakeUsageRefresh(),
            new FakeProcesses(),
            new FakeClaudeService(),
            new FakeAntigravityService(),
            apiService,
            new FakeDispatcher(),
            new NotificationEventDetector(),
            new FakeLiveDetector(),
            new FakeStateSync());

        // When Codex is selected
        await vm.SetProviderAsync(AccountProvider.Codex);
        Assert.Equal(2, vm.Accounts.Count);
        Assert.True(vm.Accounts[0].IsCurrentlyUsed);
        Assert.Equal("Codex A", vm.Accounts[0].Profile.DisplayName);

        // When switching to Claude
        await vm.SetProviderAsync(AccountProvider.Claude);
        Assert.Single(vm.Accounts);
        Assert.Equal("Claude A", vm.Accounts[0].Profile.DisplayName);
    }

    [Fact]
    public async Task TogglePauseAsync_UpdatesProfileAndAddsHistory()
    {
        var (repo, vault, paths) = CreateHarness();
        await repo.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var p = new AccountProfile(Guid.NewGuid(), "Test User", "test@example.com", "", "#10A37F", "fp-1", AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(p);
        await vault.SaveAsync(p.Id, System.Text.Encoding.UTF8.GetBytes("secret"));

        var apiService = new ApiConnectionService(paths, vault, new System.Net.Http.HttpClient());
        await apiService.InitializeAsync();

        var vm = new ProviderAccountsViewModel(
            repo,
            vault,
            new FakeSwitcher(),
            new FakeUsageRefresh(),
            new FakeProcesses(),
            new FakeClaudeService(),
            new FakeAntigravityService(),
            apiService,
            new FakeDispatcher(),
            new NotificationEventDetector(),
            new FakeLiveDetector(),
            new FakeStateSync());

        await vm.SetProviderAsync(AccountProvider.Codex);
        var row = vm.Accounts.Single();
        Assert.False(row.IsPaused);

        // Toggle pause
        await vm.TogglePauseAsync(row);
        var updated = await repo.GetProfileAsync(p.Id);
        Assert.True(updated!.IsPaused);

        var history = await repo.GetHistoryAsync();
        Assert.Contains(history, h => h.EventType == "pause");
    }

    [Fact]
    public async Task ToggleExcludeFromAutoFailoverAsync_UpdatesProfile()
    {
        var (repo, vault, paths) = CreateHarness();
        await repo.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var p = new AccountProfile(Guid.NewGuid(), "Test User", "test@example.com", "", "#10A37F", "fp-1", AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(p);

        var apiService = new ApiConnectionService(paths, vault, new System.Net.Http.HttpClient());
        await apiService.InitializeAsync();

        var vm = new ProviderAccountsViewModel(
            repo,
            vault,
            new FakeSwitcher(),
            new FakeUsageRefresh(),
            new FakeProcesses(),
            new FakeClaudeService(),
            new FakeAntigravityService(),
            apiService,
            new FakeDispatcher(),
            new NotificationEventDetector(),
            new FakeLiveDetector(),
            new FakeStateSync());

        await vm.SetProviderAsync(AccountProvider.Codex);
        var row = vm.Accounts.Single();
        Assert.False(row.IsExcludedFromAutoFailover);

        await vm.ToggleExcludeFromAutoFailoverAsync(row);
        var updated = await repo.GetProfileAsync(p.Id);
        Assert.True(updated!.IsExcludedFromAutoFailover());
    }

    [Fact]
    public void DismissLiveMismatch_HidesBannerOnlyForTargetProvider()
    {
        var (repo, vault, paths) = CreateHarness();
        var apiService = new ApiConnectionService(paths, vault, new System.Net.Http.HttpClient());

        var vm = new ProviderAccountsViewModel(
            repo,
            vault,
            new FakeSwitcher(),
            new FakeUsageRefresh(),
            new FakeProcesses(),
            new FakeClaudeService(),
            new FakeAntigravityService(),
            apiService,
            new FakeDispatcher(),
            new NotificationEventDetector(),
            new FakeLiveDetector(),
            new FakeStateSync());

        vm.LiveMismatch = new DetectedLiveSessionViewModel(new DetectedLiveSession(AccountProvider.Codex, "live@openai.com", "Live User", "fp", "pro", null, IsMismatch: true, MatchedProfile: null));
        Assert.True(vm.ShowLiveMismatchBanner);

        vm.DismissLiveMismatch();
        Assert.False(vm.ShowLiveMismatchBanner);
    }
}
