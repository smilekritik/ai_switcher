using System.Text;
using System.Text.Json;
using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class LiveSessionMismatchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "as-mismatch-tests-" + Guid.NewGuid().ToString("N"));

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
    public async Task DetectAsync_WhenLiveEmailDiffersFromActiveProfile_ReturnsMismatchWithLimits()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var activeProfile = new AccountProfile(Guid.NewGuid(), "Active Account", "active@example.com", "", "#2F80ED", "fp_active", AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(activeProfile);
        await vault.SaveAsync(activeProfile.Id, AuthJson("acc_active", "active@example.com"));

        // Put a DIFFERENT session on disk
        var liveBytes = AuthJson("acc_external", "external@example.com");
        await liveStore.ReplaceAtomicAsync(liveBytes);

        var fakeUsage = new FakeUsageProvider(new UsageSnapshot(Guid.Empty, [new QuotaWindow("5h", 18000, 82.5, now.AddHours(3), QuotaSource.Automatic)], now, true, "OK", "Plus"));
        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, fakeUsage,
            new FakeClaudeSessionService(), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Codex, fetchUsage: true);

        Assert.NotNull(detected);
        Assert.True(detected.IsMismatch);
        Assert.Equal("external@example.com", detected.Email);
        Assert.Equal("Plus", detected.PlanType);
        Assert.NotNull(detected.Usage);
        Assert.Single(detected.Usage.Windows);
        Assert.Equal(82.5, detected.Usage.Windows[0].PercentLeft);
    }

    [Fact]
    public async Task DetectAsync_WhenLiveEmailMatchesActiveProfile_ReturnsNoMismatch()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var liveBytes = AuthJson("acc_active", "user@example.com");
        var desc = inspector.Inspect(liveBytes);

        var activeProfile = new AccountProfile(Guid.NewGuid(), "My Profile", "user@example.com", "", "#2F80ED", desc.Fingerprint, AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(activeProfile);
        await vault.SaveAsync(activeProfile.Id, liveBytes);
        await liveStore.ReplaceAtomicAsync(liveBytes);

        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, new FakeUsageProvider(null),
            new FakeClaudeSessionService(), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Codex, fetchUsage: false);

        Assert.NotNull(detected);
        Assert.False(detected.IsMismatch);
        Assert.Equal("user@example.com", detected.Email);
    }

    [Fact]
    public async Task DetectAsync_WhenActiveProfileFingerprintRotatedButEmailMatches_ReturnsNoMismatch()
    {
        // The same account can re-auth with a rotated token (new fingerprint). As long as the
        // email still matches the active profile, this is NOT an external session.
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var liveBytes = AuthJson("acc_rotated", "user@example.com", "token_new");
        // Active profile deliberately stores a STALE fingerprint that no longer matches the live one.
        var activeProfile = new AccountProfile(Guid.NewGuid(), "My Profile", "user@example.com", "", "#2F80ED", "fp_stale_rotated", AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(activeProfile);
        await vault.SaveAsync(activeProfile.Id, liveBytes);
        await liveStore.ReplaceAtomicAsync(liveBytes);

        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, new FakeUsageProvider(null),
            new FakeClaudeSessionService(), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Codex, fetchUsage: false);

        Assert.NotNull(detected);
        Assert.False(detected.IsMismatch);
        Assert.NotNull(detected.MatchedProfile);
        Assert.Equal(activeProfile.Id, detected.MatchedProfile!.Id);
    }

    [Fact]
    public async Task DetectAsync_WhenAntigravityIdeClosedAndNoLiveEmail_DoesNotFalselyReportMismatch()
    {
        // Antigravity IDE closed: no live client data and no readable email, but the live
        // file fingerprint has drifted from what was stored. This must NOT be reported as an
        // external session — we simply can't read the identity, so assume it's the active one.
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var activeProfile = new AccountProfile(Guid.NewGuid(), "AG", "", "", "#4285F4", "fp_stored", AccountStatus.Active, true, now, now, now, AccountProvider.Antigravity);
        await repo.UpsertProfileAsync(activeProfile);

        var liveSession = new AntigravitySessionDescriptor("fp_live_drifted", true, false, "Google AI Pro", [], "", "AG");
        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, new FakeUsageProvider(null),
            new FakeClaudeSessionService(), new FakeClaudeUsageProvider(),
            new ConfigurableAntigravitySessionService(liveSession), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Antigravity, fetchUsage: false);

        Assert.NotNull(detected);
        Assert.False(detected.IsMismatch);
    }

    [Fact]
    public async Task ImportDetectedSessionAsync_CreatesNewActiveProfileAndSavesUsage()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var oldActive = new AccountProfile(Guid.NewGuid(), "Old Active", "old@example.com", "", "#2F80ED", "fp_old", AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(oldActive);

        var liveBytes = AuthJson("acc_new", "newbie@example.com");
        var desc = inspector.Inspect(liveBytes);
        var snapshot = new UsageSnapshot(Guid.Empty, [new QuotaWindow("5h", 18000, 95.0, now.AddHours(4), QuotaSource.Automatic)], now, true, "OK", "Pro");

        var detected = new DetectedLiveSession(
            AccountProvider.Codex,
            "newbie@example.com",
            "newbie",
            desc.Fingerprint,
            "Pro",
            snapshot,
            true,
            null,
            liveBytes);

        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, new FakeUsageProvider(null),
            new FakeClaudeSessionService(), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var imported = await detector.ImportDetectedSessionAsync(detected);

        Assert.NotNull(imported);
        Assert.True(imported.IsActive);
        Assert.Equal("newbie@example.com", imported.Email);

        // Check old profile is no longer active
        var oldProfileAfter = await repo.GetProfileAsync(oldActive.Id);
        Assert.NotNull(oldProfileAfter);
        Assert.False(oldProfileAfter.IsActive);

        // Check vault has the session bytes
        Assert.True(await vault.ExistsAsync(imported.Id));
        var readBytes = await vault.ReadAsync(imported.Id);
        Assert.Equal(liveBytes, readBytes);

        // Check usage was saved for the new profile
        var savedUsage = await repo.GetLatestUsageAsync(imported.Id);
        Assert.NotNull(savedUsage);
        Assert.Equal(95.0, savedUsage.Windows[0].PercentLeft);
    }

    [Fact]
    public async Task UsageRefreshService_WhenLiveFileHasDifferentAccount_PreservesActiveProfileCredentialsInVault()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var activeProfileBytes = AuthJson("acc_original", "original@example.com", "token_original");
        var activeDesc = inspector.Inspect(activeProfileBytes);

        var activeProfile = new AccountProfile(Guid.NewGuid(), "Original User", "original@example.com", "", "#2F80ED", activeDesc.Fingerprint, AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(activeProfile);
        await vault.SaveAsync(activeProfile.Id, activeProfileBytes);

        // Live file on disk belongs to a completely different user
        var foreignBytes = AuthJson("acc_foreign", "foreign@example.com", "token_foreign");
        await liveStore.ReplaceAtomicAsync(foreignBytes);

        var fakeUsage = new FakeUsageProvider(new UsageSnapshot(activeProfile.Id, [new QuotaWindow("5h", 18000, 70.0, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"));
        var refreshService = new UsageRefreshService(
            repo, vault, liveStore, inspector, fakeUsage,
            new FakeClaudeUsageProvider(), new FakeClaudeSessionService(),
            new FakeAntigravityUsageProvider(), new FakeAntigravitySessionService(),
            new NotificationEventDetector(), new FakeNotificationDispatcher());

        var result = await refreshService.RefreshOneAsync(activeProfile.Id);

        Assert.NotNull(result);
        // Ensure vault was NOT overwritten by foreignBytes
        var vaultBytes = await vault.ReadAsync(activeProfile.Id);
        var vaultDesc = inspector.Inspect(vaultBytes);
        Assert.Equal("original@example.com", vaultDesc.SuggestedEmail);
        Assert.Equal(activeDesc.Fingerprint, vaultDesc.Fingerprint);
    }

    [Fact]
    public async Task UsageRefreshService_TransientLoginRequired_OnlyFlipsToReauthAfterRepeatedFailures()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths); var liveStore = new LiveAuthFileStore(paths); var inspector = new JsonAuthSessionInspector();
        var now = DateTimeOffset.UtcNow;
        var bytes = AuthJson("acc1", "user@example.com", "tok"); var desc = inspector.Inspect(bytes);
        var profile = new AccountProfile(Guid.NewGuid(), "User", "user@example.com", "", "#2F80ED", desc.Fingerprint, AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(profile); await vault.SaveAsync(profile.Id, bytes); await liveStore.ReplaceAtomicAsync(bytes);

        var failing = new FakeUsageProvider(new UsageSnapshot(profile.Id, [], now, false, "login required."));
        var svc = new UsageRefreshService(repo, vault, liveStore, inspector, failing,
            new FakeClaudeUsageProvider(), new FakeClaudeSessionService(),
            new FakeAntigravityUsageProvider(), new FakeAntigravitySessionService(),
            new NotificationEventDetector(), new FakeNotificationDispatcher());

        await svc.RefreshOneAsync(profile.Id);
        Assert.Equal(AccountStatus.Active, (await repo.GetProfileAsync(profile.Id))!.Status);        // 1st transient failure: no flip
        await svc.RefreshOneAsync(profile.Id);
        Assert.Equal(AccountStatus.ReauthRequired, (await repo.GetProfileAsync(profile.Id))!.Status); // 2nd consecutive: flips
    }

    [Fact]
    public async Task UsageRefreshService_LogsSubscriptionChange_WhenPlanDiffersBetweenRefreshes()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths); var liveStore = new LiveAuthFileStore(paths); var inspector = new JsonAuthSessionInspector();
        var now = DateTimeOffset.UtcNow;
        var bytes = AuthJson("acc1", "user@example.com", "tok"); var desc = inspector.Inspect(bytes);
        var profile = new AccountProfile(Guid.NewGuid(), "User", "user@example.com", "", "#2F80ED", desc.Fingerprint, AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(profile); await vault.SaveAsync(profile.Id, bytes); await liveStore.ReplaceAtomicAsync(bytes);

        var win = new QuotaWindow("5h", 18000, 50.0, now.AddHours(2), QuotaSource.Automatic);
        var seq = new SequenceUsageProvider(new Queue<UsageSnapshot>([
            new UsageSnapshot(profile.Id, [win], now, true, "OK", "Pro"),
            new UsageSnapshot(profile.Id, [win], now, true, "OK", "Free")]));
        var svc = new UsageRefreshService(repo, vault, liveStore, inspector, seq,
            new FakeClaudeUsageProvider(), new FakeClaudeSessionService(),
            new FakeAntigravityUsageProvider(), new FakeAntigravitySessionService(),
            new NotificationEventDetector(), new FakeNotificationDispatcher());

        await svc.RefreshOneAsync(profile.Id); // first sample: previous plan unknown → no log
        await svc.RefreshOneAsync(profile.Id); // Pro → Free → logged
        var history = await repo.GetHistoryAsync();
        Assert.Contains(history, h => h.EventType == "plan_changed" && h.Message.Contains("Pro") && h.Message.Contains("Free"));
    }

    [Fact]
    public async Task DetectAsync_WhenNoLiveSession_HasUnsavedLiveSessionIsFalse()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, new FakeUsageProvider(null),
            new FakeClaudeSessionService(), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Codex, fetchUsage: false);

        Assert.Null(detected);
        var hasUnsaved = detected is not null && detected.MatchedProfile is null;
        Assert.False(hasUnsaved);
    }

    [Fact]
    public async Task DetectAsync_WhenLiveSessionMatchesActiveProfile_HasUnsavedIsFalse()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var liveBytes = AuthJson("acc_active", "user@example.com");
        var desc = inspector.Inspect(liveBytes);

        var activeProfile = new AccountProfile(Guid.NewGuid(), "My Profile", "user@example.com", "", "#2F80ED", desc.Fingerprint, AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(activeProfile);
        await vault.SaveAsync(activeProfile.Id, liveBytes);
        await liveStore.ReplaceAtomicAsync(liveBytes);

        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, new FakeUsageProvider(null),
            new FakeClaudeSessionService(), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Codex, fetchUsage: false);

        Assert.NotNull(detected);
        Assert.NotNull(detected.MatchedProfile);
        Assert.Equal(activeProfile.Id, detected.MatchedProfile!.Id);
        var hasUnsaved = detected is not null && detected.MatchedProfile is null;
        Assert.False(hasUnsaved);
    }

    [Fact]
    public async Task DetectAsync_WhenLiveSessionMatchesAnotherSavedProfile_HasUnsavedIsFalse_AndIsMismatchIsTrue()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var activeBytes = AuthJson("acc_active", "active@example.com");
        var activeDesc = inspector.Inspect(activeBytes);
        var activeProfile = new AccountProfile(Guid.NewGuid(), "Active Profile", "active@example.com", "", "#2F80ED", activeDesc.Fingerprint, AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(activeProfile);
        await vault.SaveAsync(activeProfile.Id, activeBytes);

        var otherBytes = AuthJson("acc_other", "other@example.com");
        var otherDesc = inspector.Inspect(otherBytes);
        var otherProfile = new AccountProfile(Guid.NewGuid(), "Other Profile", "other@example.com", "", "#27AE60", otherDesc.Fingerprint, AccountStatus.Available, false, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(otherProfile);
        await vault.SaveAsync(otherProfile.Id, otherBytes);

        // Live file matches the other profile (not active)
        await liveStore.ReplaceAtomicAsync(otherBytes);

        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, new FakeUsageProvider(null),
            new FakeClaudeSessionService(), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Codex, fetchUsage: false);

        Assert.NotNull(detected);
        Assert.True(detected.IsMismatch);
        Assert.NotNull(detected.MatchedProfile);
        Assert.Equal(otherProfile.Id, detected.MatchedProfile!.Id);
        var hasUnsaved = detected is not null && detected.MatchedProfile is null;
        Assert.False(hasUnsaved);
    }

    [Fact]
    public async Task DetectAsync_WhenLiveSessionIsUnsaved_HasUnsavedLiveSessionIsTrue()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var activeBytes = AuthJson("acc_active", "active@example.com");
        var activeDesc = inspector.Inspect(activeBytes);
        var activeProfile = new AccountProfile(Guid.NewGuid(), "Active Profile", "active@example.com", "", "#2F80ED", activeDesc.Fingerprint, AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(activeProfile);
        await vault.SaveAsync(activeProfile.Id, activeBytes);

        // Put a completely unknown unsaved session on disk
        var unsavedBytes = AuthJson("acc_unsaved", "unsaved@example.com");
        await liveStore.ReplaceAtomicAsync(unsavedBytes);

        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, new FakeUsageProvider(null),
            new FakeClaudeSessionService(), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Codex, fetchUsage: false);

        Assert.NotNull(detected);
        Assert.True(detected.IsMismatch);
        Assert.Null(detected.MatchedProfile);
        var hasUnsaved = detected is not null && detected.MatchedProfile is null;
        Assert.True(hasUnsaved);
    }

    [Fact]
    public async Task DetectAsync_Claude_WhenLiveSessionIsUnsaved_HasUnsavedLiveSessionIsTrue()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var claudeDesc = new ClaudeSessionDescriptor("fp_claude_live", true, false, "Pro", Encoding.UTF8.GetBytes("bundle"), "claude.user@example.com", "Claude User");
        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, new FakeUsageProvider(null),
            new ConfigurableClaudeSessionService(claudeDesc), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Claude, fetchUsage: false);

        Assert.NotNull(detected);
        Assert.Null(detected.MatchedProfile);
        Assert.Equal("claude.user@example.com", detected.Email);
        var hasUnsaved = detected is not null && detected.MatchedProfile is null;
        Assert.True(hasUnsaved);
    }

    [Fact]
    public async Task DetectAsync_Antigravity_WhenLiveSessionIsUnsaved_HasUnsavedLiveSessionIsTrue()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var antiDesc = new AntigravitySessionDescriptor("fp_anti_live", true, false, "Google AI Pro", Encoding.UTF8.GetBytes("bundle"), "anti.user@example.com", "Anti User");
        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, new FakeUsageProvider(null),
            new FakeClaudeSessionService(), new FakeClaudeUsageProvider(),
            new ConfigurableAntigravitySessionService(antiDesc), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detected = await detector.DetectAsync(AccountProvider.Antigravity, fetchUsage: false);

        Assert.NotNull(detected);
        Assert.Null(detected.MatchedProfile);
        Assert.Equal("anti.user@example.com", detected.Email);
        var hasUnsaved = detected is not null && detected.MatchedProfile is null;
        Assert.True(hasUnsaved);
    }

    [Fact]
    public async Task ImportDetectedSessionAsync_TransitionsHasUnsavedLiveSessionToFalse()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var liveBytes = AuthJson("acc_first", "first@example.com");
        await liveStore.ReplaceAtomicAsync(liveBytes);

        var detector = new LiveSessionDetector(
            repo, vault, liveStore, inspector, new FakeUsageProvider(null),
            new FakeClaudeSessionService(), new FakeClaudeUsageProvider(),
            new FakeAntigravitySessionService(), new FakeAntigravityUsageProvider(),
            new FakeAntigravityLiveClient());

        var detectedBefore = await detector.DetectAsync(AccountProvider.Codex, fetchUsage: false);
        Assert.NotNull(detectedBefore);
        Assert.Null(detectedBefore.MatchedProfile);
        Assert.True(detectedBefore is not null && detectedBefore.MatchedProfile is null);

        var savedProfile = await detector.ImportDetectedSessionAsync(detectedBefore);
        Assert.NotNull(savedProfile);

        var detectedAfter = await detector.DetectAsync(AccountProvider.Codex, fetchUsage: false);
        Assert.NotNull(detectedAfter);
        Assert.NotNull(detectedAfter.MatchedProfile);
        Assert.Equal(savedProfile.Id, detectedAfter.MatchedProfile!.Id);
        Assert.False(detectedAfter is not null && detectedAfter.MatchedProfile is null);
    }

    [Theory]
    [InlineData(AccountProvider.Codex, "English", "No Codex accounts saved yet", "Sign in to a Codex account and save the session to switch back to it later.")]
    [InlineData(AccountProvider.Claude, "English", "No Claude accounts saved yet", "Sign in to a Claude account and save the session to switch back to it later.")]
    [InlineData(AccountProvider.Antigravity, "English", "No Antigravity IDE accounts saved yet", "Sign in to an Antigravity IDE account and save the session to switch back to it later.")]
    [InlineData(AccountProvider.Codex, "Russian", "Сохранённых аккаунтов Codex пока нет", "Войдите в аккаунт Codex и сохраните сессию, чтобы переключаться на неё позже.")]
    [InlineData(AccountProvider.Claude, "Russian", "Сохранённых аккаунтов Claude пока нет", "Войдите в аккаунт Claude и сохраните сессию, чтобы переключаться на неё позже.")]
    [InlineData(AccountProvider.Antigravity, "Russian", "Сохранённых аккаунтов Antigravity IDE пока нет", "Войдите в аккаунт Antigravity IDE и сохраните сессию, чтобы переключаться на неё позже.")]
    public void EmptyState_StateA_NoProfilesNoLiveSession_ProducesProviderSpecificCopy(
        AccountProvider provider, string language, string expectedTitle, string expectedHelp)
    {
        L10n.Apply(language);
        var title = L10n.Format("NoAccountsProvider", ProviderDisplay.Name(provider));

        var providerArg = L10n.IsEnglish
            ? (provider == AccountProvider.Antigravity ? "an Antigravity IDE" : $"a {ProviderDisplay.Name(provider)}")
            : ProviderDisplay.Name(provider);
        var help = L10n.Format("NoAccountsHelpProvider", providerArg);

        Assert.Equal(expectedTitle, title);
        Assert.Equal(expectedHelp, help);
    }

    [Theory]
    [InlineData("English", "Current session is not saved yet", "Save the currently signed-in session so you can restore it later.", "Save current session")]
    [InlineData("Russian", "Текущая сессия ещё не сохранена", "Сохраните текущую авторизованную сессию, чтобы иметь возможность восстановить её позже.", "Сохранить текущую сессию")]
    public void EmptyState_StateB_NoProfilesUnsavedLiveSession_ProducesSaveCurrentSessionCopy(
        string language, string expectedTitle, string expectedHelp, string expectedButton)
    {
        L10n.Apply(language);
        var title = L10n.Get("UnsavedLiveSessionTitle");
        var help = L10n.Get("UnsavedLiveSessionHelp");
        var btn = L10n.Get("SaveCurrentSession");

        Assert.Equal(expectedTitle, title);
        Assert.Equal(expectedHelp, help);
        Assert.Equal(expectedButton, btn);
    }

    [Fact]
    public async Task AddAccount_PreservesFstTokenBundleInVault_BeforeLoginFlow()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var initialBytes = AuthJson("acc_1", "user@example.com", "tok_initial");
        var desc = inspector.Inspect(initialBytes);
        var profile = new AccountProfile(Guid.NewGuid(), "My Profile", "user@example.com", "", "#2F80ED", desc.Fingerprint, AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(profile);
        await vault.SaveAsync(profile.Id, initialBytes);

        // Tokens rotated during use on disk
        var rotatedBytes = AuthJson("acc_1", "user@example.com", "tok_rotated_freshest");
        await liveStore.ReplaceAtomicAsync(rotatedBytes);

        var backups = new EncryptedBackupService(paths);
        var switcher = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeProcesses(), backups);

        // Simulate Add Account safety capture
        var known = await switcher.GetLiveProfileAsync();
        Assert.NotNull(known);
        await switcher.CaptureCurrentAsync(known!.DisplayName, known.Email, known.Note);

        // Verify vault now has the freshest rotated tokens before any login would overwrite liveStore
        var savedInVault = await vault.ReadAsync(profile.Id);
        Assert.Equal(rotatedBytes, savedInVault);
    }

    [Fact]
    public async Task CodexSwitch_ReportsPhasesInOrder()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var profile1Bytes = AuthJson("acc_1", "p1@example.com");
        var p1Desc = inspector.Inspect(profile1Bytes);
        var profile1 = new AccountProfile(Guid.NewGuid(), "P1", "p1@example.com", "", "#2F80ED", p1Desc.Fingerprint, AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(profile1);
        await vault.SaveAsync(profile1.Id, profile1Bytes);
        await liveStore.ReplaceAtomicAsync(profile1Bytes);

        var profile2Bytes = AuthJson("acc_2", "p2@example.com");
        var p2Desc = inspector.Inspect(profile2Bytes);
        var profile2 = new AccountProfile(Guid.NewGuid(), "P2", "p2@example.com", "", "#27AE60", p2Desc.Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(profile2);
        await vault.SaveAsync(profile2.Id, profile2Bytes);

        var backups = new EncryptedBackupService(paths);
        var switcher = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeProcesses(), backups);

        var reportedPhases = new List<SwitchPhase>();
        var progress = new SyncProgress<SwitchProgress>(p => reportedPhases.Add(p.Phase));

        var result = await switcher.SwitchAsync(profile2.Id, stopRunningCodex: true, progress);

        Assert.True(result.Success, result.Message);
        Assert.Equal(
            [
                SwitchPhase.SavingCurrentSession,
                SwitchPhase.ClosingProcesses,
                SwitchPhase.RestoringTargetSession,
                SwitchPhase.VerifyingAccount,
                SwitchPhase.Completed
            ],
            reportedPhases);
    }

    [Fact]
    public async Task ClaudeSwitch_ReportsPhasesInOrder()
    {
        var claudeService = new PhaseRecordingClaudeSessionService();

        var reportedPhases = new List<SwitchPhase>();
        var progress = new SyncProgress<SwitchProgress>(p => reportedPhases.Add(p.Phase));

        var result = await claudeService.SwitchAsync(Guid.NewGuid(), relaunch: false, progress);

        Assert.True(result.Success, result.Message);
        Assert.Equal(
            [
                SwitchPhase.SavingCurrentSession,
                SwitchPhase.ClosingProcesses,
                SwitchPhase.RestoringTargetSession,
                SwitchPhase.VerifyingAccount,
                SwitchPhase.Completed
            ],
            reportedPhases);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class PhaseRecordingClaudeSessionService : IClaudeSessionService
    {
        public bool IsOpen() => false;
        public bool IsRunning() => false;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ClaudeSessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult<ClaudeSessionDescriptor?>(null);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string note = "", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default) =>
            SwitchAsync(targetProfileId, relaunch, null, cancellationToken);
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default)
        {
            progress?.Report(new SwitchProgress(SwitchPhase.SavingCurrentSession, AccountProvider.Claude));
            progress?.Report(new SwitchProgress(SwitchPhase.ClosingProcesses, AccountProvider.Claude));
            progress?.Report(new SwitchProgress(SwitchPhase.RestoringTargetSession, AccountProvider.Claude));
            progress?.Report(new SwitchProgress(SwitchPhase.VerifyingAccount, AccountProvider.Claude));
            progress?.Report(new SwitchProgress(SwitchPhase.Completed, AccountProvider.Claude));
            return Task.FromResult(new SwitchResult(true, null, targetProfileId, null, "Claude session switched."));
        }
        public Task<bool> RefreshTokenIfExpiredAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    [Fact]
    public async Task Switch_WhenLiveSessionIsUnknown_HaltsAndPreservesPhase()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();

        var now = DateTimeOffset.UtcNow;
        var targetBytes = AuthJson("acc_target", "target@example.com");
        var desc = inspector.Inspect(targetBytes);
        var targetProfile = new AccountProfile(Guid.NewGuid(), "Target", "target@example.com", "", "#2F80ED", desc.Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(targetProfile);
        await vault.SaveAsync(targetProfile.Id, targetBytes);

        // Put an unknown unsaved session on disk
        var unknownBytes = AuthJson("acc_unknown", "unknown@example.com");
        await liveStore.ReplaceAtomicAsync(unknownBytes);

        var backups = new EncryptedBackupService(paths);
        var switcher = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeProcesses(), backups);

        var result = await switcher.SwitchAsync(targetProfile.Id, stopRunningCodex: true);

        Assert.False(result.Success);
        Assert.True(result.RequiresCurrentSessionCapture);
        Assert.Equal(SwitchPhase.SavingCurrentSession, result.FailedPhase);

        // Live file was NOT overwritten
        var liveOnDisk = await liveStore.ReadAsync();
        Assert.Equal(unknownBytes, liveOnDisk);
    }

    [Theory]
    [InlineData("English", "Switch", "Switching…")]
    [InlineData("Russian", "Переключить", "Переключение...")]
    public void AccountRowViewModel_SwitchButtonText_ReflectsIsSwitchingState(
        string language, string expectedIdle, string expectedSwitching)
    {
        L10n.Apply(language);
        var profile = new AccountProfile(
            Guid.NewGuid(), "Test Profile", "user@example.com", "", "#2F80ED", "fp",
            AccountStatus.Available, false, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, AccountProvider.Codex);

        var row = new AccountRowViewModel(profile, null, L10n.IsEnglish, false);

        Assert.True(row.CanSwitch);
        Assert.Equal(expectedIdle, row.SwitchButtonText);

        row.IsSwitching = true;
        Assert.False(row.CanSwitch);
        Assert.Equal(expectedSwitching, row.SwitchButtonText);

        row.IsSwitching = false;
        Assert.True(row.CanSwitch);
        Assert.Equal(expectedIdle, row.SwitchButtonText);
    }

    private sealed class FakeUsageProvider(UsageSnapshot? snapshot) : IUsageProvider
    {
        public Task<UsageSnapshot> FetchAsync(Guid profileId, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshot ?? new UsageSnapshot(profileId, [], DateTimeOffset.UtcNow, true, "OK"));
    }

    private sealed class SequenceUsageProvider(Queue<UsageSnapshot> snapshots) : IUsageProvider
    {
        public Task<UsageSnapshot> FetchAsync(Guid profileId, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshots.Count > 0 ? snapshots.Dequeue() : new UsageSnapshot(profileId, [], DateTimeOffset.UtcNow, true, "OK"));
    }

    private sealed class FakeClaudeUsageProvider : IClaudeUsageProvider
    {
        public Task<UsageSnapshot> FetchAsync(AccountProfile profile, ReadOnlyMemory<byte> sessionBundle, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UsageSnapshot(profile.Id, [], DateTimeOffset.UtcNow, true, "OK", "Pro"));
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

    private sealed class ConfigurableClaudeSessionService(ClaudeSessionDescriptor? live) : IClaudeSessionService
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

    private sealed class FakeAntigravityUsageProvider : IAntigravityUsageProvider
    {
        public Task<UsageSnapshot> FetchAsync(AccountProfile profile, ReadOnlyMemory<byte> sessionBundle, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UsageSnapshot(profile.Id, [], DateTimeOffset.UtcNow, true, "OK", "Google AI Pro"));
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

    private sealed class ConfigurableAntigravitySessionService(AntigravitySessionDescriptor? live) : IAntigravitySessionService
    {
        public bool IsOpen() => false;
        public bool IsRunning() => false;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AntigravitySessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult(live);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string email = "", string note = "", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FakeAntigravityLiveClient : IAntigravityLiveClient
    {
        public Task<AntigravityLiveData?> FetchAsync(CancellationToken cancellationToken = default) => Task.FromResult<AntigravityLiveData?>(null);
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
