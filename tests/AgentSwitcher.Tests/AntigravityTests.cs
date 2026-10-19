using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Microsoft.Data.Sqlite;

namespace AgentSwitcher.Tests;

public sealed class AntigravityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cas-anti-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ClearAuthenticationState_RemovesOnlyAccountKeys()
    {
        Directory.CreateDirectory(_root);
        var database = Path.Combine(_root, "state.vscdb");
        await using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            await connection.OpenAsync();
            var setup = connection.CreateCommand();
            setup.CommandText = """
                CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value BLOB);
                INSERT INTO ItemTable(key, value) VALUES
                    ('antigravityUnifiedStateSync.oauthToken', 'token'),
                    ('antigravityUnifiedStateSync.userStatus', 'user'),
                    ('antigravityUnifiedStateSync.modelCredits', 'credits'),
                    ('workbench.activityBar.location', 'default');
                """;
            await setup.ExecuteNonQueryAsync();
        }

        await AntigravitySessionService.ClearAuthenticationStateAsync(database);

        await using var verify = new SqliteConnection($"Data Source={database};Pooling=False");
        await verify.OpenAsync();
        var query = verify.CreateCommand();
        query.CommandText = "SELECT key FROM ItemTable ORDER BY key;";
        var keys = new List<string>();
        await using var reader = await query.ExecuteReaderAsync();
        while (await reader.ReadAsync()) keys.Add(reader.GetString(0));
        Assert.Equal(["workbench.activityBar.location"], keys);
    }

    [Fact]
    public async Task ReadCurrentIdentity_IgnoresHistoricalEmailAndDecodesCurrentAccount()
    {
        Directory.CreateDirectory(_root);
        var database = Path.Combine(_root, "identity.vscdb");
        var currentPayload = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("signed-in:new.account@example.com"));
        await using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            await connection.OpenAsync();
            var setup = connection.CreateCommand();
            setup.CommandText = """
                CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value BLOB);
                INSERT INTO ItemTable(key, value) VALUES
                    ('old.notification', 'old.account@example.com'),
                    ('antigravityUnifiedStateSync.userStatus', $current);
                """;
            setup.Parameters.AddWithValue("$current", currentPayload);
            await setup.ExecuteNonQueryAsync();
        }

        var identity = await AntigravitySessionService.ReadCurrentIdentityAsync(database, CancellationToken.None);

        Assert.Equal("new.account@example.com", identity.Email);
        Assert.DoesNotContain("old.account@example.com", identity.Payload);
    }

    [Fact]
    public async Task RestoreDestination_WaitsForTransientFileLock()
    {
        Directory.CreateDirectory(_root);
        var destination = Path.Combine(_root, "state.vscdb");
        await File.WriteAllTextAsync(destination, "old");
        var blocker = new FileStream(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var opening = AntigravitySessionService.OpenDestinationForRestoreAsync(
            destination, TimeSpan.FromSeconds(2), CancellationToken.None);
        await Task.Delay(300);
        Assert.False(opening.IsCompleted);
        await blocker.DisposeAsync();

        await using var restored = await opening;
        Assert.True(restored.CanWrite);
    }

    [Fact]
    public async Task LiveAuthFileStore_ReadsPrimaryAuthJson_AndDoesNotFallBackToLegacyDirectory()
    {
        // The legacy ~/.codex-accounts recovery was removed on purpose (it silently changed which
        // account looked "live"). Read must reflect ~/.codex/auth.json exactly: null when absent,
        // the real bytes when present.
        var codexHome = Path.Combine(_root, ".codex");
        Directory.CreateDirectory(codexHome);
        var paths = new AppPaths(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), codexHome);
        var liveStore = new LiveAuthFileStore(paths);

        Assert.Null(await liveStore.ReadAsync());

        var payload = System.Text.Encoding.UTF8.GetBytes("{\"tokens\":{\"account_id\":\"acc\"}}");
        await liveStore.ReplaceAtomicAsync(payload);
        var bytes = await liveStore.ReadAsync();
        Assert.NotNull(bytes);
        Assert.Equal(payload, bytes);
    }

    [Fact]
    public async Task AntigravityUsageProvider_MapsLiveLanguageServerData()
    {
        var windows = new[]
        {
            new QuotaWindow("gemini_5h", 18000, 70.0, DateTimeOffset.UtcNow.AddHours(2), QuotaSource.Automatic),
            new QuotaWindow("gemini_weekly", 604800, 87.0, DateTimeOffset.UtcNow.AddDays(6), QuotaSource.Automatic),
            new QuotaWindow("claude_gpt_5h", 18000, 100.0, DateTimeOffset.UtcNow.AddHours(5), QuotaSource.Automatic),
            new QuotaWindow("claude_gpt_weekly", 604800, 100.0, DateTimeOffset.UtcNow.AddDays(7), QuotaSource.Automatic)
        };
        var provider = new AntigravityUsageProvider(new StubLiveClient(new AntigravityLiveData(windows, "k@example.com", "Kritik", "Google AI Pro")));
        var profile = new AccountProfile(Guid.NewGuid(), "Antigravity Pro", "k@example.com", "plan=pro", "#4285F4", "fingerprint", AccountStatus.Available, false, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, AccountProvider.Antigravity);

        var result = await provider.FetchAsync(profile, ReadOnlyMemory<byte>.Empty);

        Assert.True(result.Success, result.Message);
        Assert.Equal("Pro", result.PlanType); // raw "Google AI Pro" normalised to the short tier
        Assert.Equal(4, result.Windows.Count);
        Assert.Equal(70.0, result.Windows.First(x => x.Kind == "gemini_5h").PercentLeft);
        Assert.Equal(87.0, result.Windows.First(x => x.Kind == "gemini_weekly").PercentLeft);
    }

    [Theory]
    // The real decoded state.vscdb payload carries the tier token AND upsell copy naming other
    // tiers. The tier must come from the token, not the free text (a Pro account was mislabelled
    // Ultra because the blob says "upgrade to a Google AI Ultra plan").
    [InlineData("...g1-pro-tier Google AI Pro You can upgrade to a Google AI Ultra plan to receive...", "Pro")]
    [InlineData("...g1-ultra-tier Google AI Ultra...", "Ultra")]
    [InlineData("...g1-advanced-tier...", "Advanced")]
    [InlineData("no tier token, just upgrade to a Google AI Ultra plan text", null)]
    public void ParseTierFromPayload_UsesTierToken_NotUpsellText(string payload, string? expected)
    {
        Assert.Equal(expected, AntigravitySessionService.ParseTierFromPayload(payload));
    }

    [Fact]
    public async Task AntigravityUsageProvider_DoesNotApplyLiveLimitsToDifferentAccount()
    {
        var windows = new[] { new QuotaWindow("gemini_5h", 18000, 100.0, DateTimeOffset.UtcNow.AddHours(5), QuotaSource.Automatic) };
        var provider = new AntigravityUsageProvider(new StubLiveClient(
            new AntigravityLiveData(windows, "current@example.com", "Current", "Google AI Pro")));
        var otherProfile = new AccountProfile(Guid.NewGuid(), "Other", "other@example.com", "plan=pro", "#4285F4", "fp", AccountStatus.Available, false, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, AccountProvider.Antigravity);

        var result = await provider.FetchAsync(otherProfile, ReadOnlyMemory<byte>.Empty);

        Assert.False(result.Success);
        Assert.Equal(AntigravityUsageProvider.DifferentAccountMessage, result.Message);
        Assert.Single(result.Windows);
    }

    [Fact]
    public async Task Repository_FindsLatestUsageThatDiffersFromCurrentLiveAccount()
    {
        Directory.CreateDirectory(_root);
        var paths = new AppPaths(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, "codex"));
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var profileId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var profile = new AccountProfile(profileId, "AG", "old@example.com", "plan=pro", "#4285F4", "fp", AccountStatus.Available, false, now, null, now, AccountProvider.Antigravity);
        await repo.UpsertProfileAsync(profile);
        await repo.SaveUsageAsync(new UsageSnapshot(profileId,
            [new QuotaWindow("gemini_weekly", 604800, 17, now.AddDays(3), QuotaSource.Automatic)], now.AddMinutes(-10), true, "old", "Pro"));
        var liveWindows = new[] { new QuotaWindow("gemini_weekly", 604800, 100, now.AddDays(7), QuotaSource.Automatic) };
        await repo.SaveUsageAsync(new UsageSnapshot(profileId, liveWindows, now, true, "wrong account", "Pro"));

        var cached = await repo.GetLatestUsageNotMatchingAsync(profileId, liveWindows);

        Assert.NotNull(cached);
        Assert.Equal(17, cached.Windows.Single().PercentLeft);
    }

    [Fact]
    public async Task AntigravityUsageProvider_WhenIdeClosedAndNoData_ReportsOpenIdePrompt()
    {
        // No live language server and no usage snapshot on disk: the provider must
        // report failure with an "open the IDE" message instead of inventing full-quota
        // placeholders, so the UI can prompt the user rather than mislead them.
        var provider = new AntigravityUsageProvider(new OfflineLiveClient());
        var profile = new AccountProfile(Guid.NewGuid(), "Antigravity Default", "anti@example.com", "plan=pro", "#4285F4", "fingerprint", AccountStatus.Available, false, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, AccountProvider.Antigravity);

        var result = await provider.FetchAsync(profile, ReadOnlyMemory<byte>.Empty);

        Assert.False(result.Success);
        Assert.Empty(result.Windows);
        Assert.Contains("IDE", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AntigravitySessionService_CapturesAndSwitches_Profiles()
    {
        var paths = Paths();
        paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);

        var agPaths = AntigravityPaths.FromRoot(_root);
        Directory.CreateDirectory(agPaths.IdeGlobalStorage);

        var currentPayload = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("signed-in:developer@example.com ...g1-pro-tier Google AI Pro..."));
        await using (var connection = new SqliteConnection($"Data Source={agPaths.IdeStateDb};Pooling=False"))
        {
            await connection.OpenAsync();
            var setup = connection.CreateCommand();
            setup.CommandText = """
                CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value BLOB);
                INSERT INTO ItemTable(key, value) VALUES
                    ('antigravityUnifiedStateSync.oauthToken', 'test-token'),
                    ('antigravityUnifiedStateSync.userStatus', $current);
                """;
            setup.Parameters.AddWithValue("$current", currentPayload);
            await setup.ExecuteNonQueryAsync();
        }

        var fakeProcessController = new FakeAntigravityProcessController();
        var service = new AntigravitySessionService(repo, vault, paths: agPaths, processController: fakeProcessController);

        // Verify service inspects the isolated synthetic session
        var descriptor = await service.InspectCurrentAsync();
        Assert.NotNull(descriptor);
        Assert.True(descriptor.HasIde);
        Assert.Equal("developer@example.com", descriptor.SuggestedEmail);
        Assert.Equal("Pro", descriptor.PlanType);
        Assert.False(string.IsNullOrWhiteSpace(descriptor.Fingerprint));
        Assert.NotEqual("antigravity.user@google.com", descriptor.SuggestedEmail);

        // Verify capture saves session to vault and repository
        var profile1 = await service.CaptureCurrentAsync("Work Antigravity");
        Assert.Equal("Work Antigravity", profile1.DisplayName);
        Assert.Equal("developer@example.com", profile1.Email);
        Assert.True(profile1.IsActive);
        Assert.True(await vault.ExistsAsync(profile1.Id));

        var stored = await repo.GetProfileAsync(profile1.Id);
        Assert.NotNull(stored);
        Assert.True(stored.IsActive);

        // Verify GetLiveProfile resolves the active profile
        var liveProfile = await service.GetLiveProfileAsync();
        Assert.NotNull(liveProfile);
        Assert.Equal(profile1.Id, liveProfile.Id);

        // Prepare second account state on synthetic disk
        var secondPayload = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("signed-in:personal@example.com ...g1-ultra-tier Google AI Ultra..."));
        await using (var connection = new SqliteConnection($"Data Source={agPaths.IdeStateDb};Pooling=False"))
        {
            await connection.OpenAsync();
            var update = connection.CreateCommand();
            update.CommandText = "UPDATE ItemTable SET value = $second WHERE key = 'antigravityUnifiedStateSync.userStatus';";
            update.Parameters.AddWithValue("$second", secondPayload);
            await update.ExecuteNonQueryAsync();
        }

        // Capture second profile
        var profile2 = await service.CaptureCurrentAsync("Personal Antigravity");
        Assert.Equal("Personal Antigravity", profile2.DisplayName);
        Assert.Equal("personal@example.com", profile2.Email);
        Assert.True(profile2.IsActive);

        // Switch back to profile 1
        var switchResult = await service.SwitchAsync(profile1.Id, relaunch: false);
        Assert.True(switchResult.Success, switchResult.Message);
        Assert.Equal(1, fakeProcessController.StopCallCount);
        Assert.Equal(0, fakeProcessController.LaunchCallCount);

        var activeAfterSwitch = await service.GetLiveProfileAsync();
        Assert.NotNull(activeAfterSwitch);
        Assert.Equal(profile1.Id, activeAfterSwitch.Id);

        var restoredIdentity = await AntigravitySessionService.ReadCurrentIdentityAsync(agPaths.IdeStateDb, CancellationToken.None);
        Assert.Equal("developer@example.com", restoredIdentity.Email);
    }

    [Fact]
    public async Task AntigravitySessionService_Switch_ReportsPhasesInOrder()
    {
        var paths = Paths();
        paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var agPaths = AntigravityPaths.FromRoot(Path.Combine(_root, "antigravity-phases"));
        Directory.CreateDirectory(Path.GetDirectoryName(agPaths.IdeStateDb)!);

        var firstPayload = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("signed-in:developer@example.com ...g1-pro-tier Google AI Pro..."));
        await using (var connection = new SqliteConnection($"Data Source={agPaths.IdeStateDb};Pooling=False"))
        {
            await connection.OpenAsync();
            var setup = connection.CreateCommand();
            setup.CommandText = """
                CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value BLOB);
                INSERT INTO ItemTable(key, value) VALUES
                    ('antigravityUnifiedStateSync.userStatus', $val);
                """;
            setup.Parameters.AddWithValue("$val", firstPayload);
            await setup.ExecuteNonQueryAsync();
        }

        var fakeProcessController = new FakeAntigravityProcessController();
        var service = new AntigravitySessionService(repo, vault, paths: agPaths, processController: fakeProcessController);
        var profile1 = await service.CaptureCurrentAsync("Developer Account");

        var secondPayload = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("signed-in:personal@example.com ...g1-ultra-tier Google AI Ultra..."));
        await using (var connection = new SqliteConnection($"Data Source={agPaths.IdeStateDb};Pooling=False"))
        {
            await connection.OpenAsync();
            var update = connection.CreateCommand();
            update.CommandText = "UPDATE ItemTable SET value = $second WHERE key = 'antigravityUnifiedStateSync.userStatus';";
            update.Parameters.AddWithValue("$second", secondPayload);
            await update.ExecuteNonQueryAsync();
        }
        var profile2 = await service.CaptureCurrentAsync("Personal Account");

        var reportedPhases = new List<SwitchPhase>();
        var progress = new SyncProgress<SwitchProgress>(p => reportedPhases.Add(p.Phase));

        var switchResult = await service.SwitchAsync(profile1.Id, relaunch: false, progress);
        Assert.True(switchResult.Success, switchResult.Message);
        Assert.Equal(1, fakeProcessController.StopCallCount);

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
    public async Task AntigravitySessionService_Switch_FailsAndRestoresRollback_WhenVerificationFails()
    {
        var paths = Paths();
        paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var agPaths = AntigravityPaths.FromRoot(Path.Combine(_root, "antigravity-fail-verify"));
        Directory.CreateDirectory(Path.GetDirectoryName(agPaths.IdeStateDb)!);

        var firstPayload = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("signed-in:live@example.com ...g1-pro-tier Google AI Pro..."));
        await using (var connection = new SqliteConnection($"Data Source={agPaths.IdeStateDb};Pooling=False"))
        {
            await connection.OpenAsync();
            var setup = connection.CreateCommand();
            setup.CommandText = """
                CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value BLOB);
                INSERT INTO ItemTable(key, value) VALUES
                    ('antigravityUnifiedStateSync.userStatus', $val);
                """;
            setup.Parameters.AddWithValue("$val", firstPayload);
            await setup.ExecuteNonQueryAsync();
        }

        var fakeProcessController = new FakeAntigravityProcessController();
        var service = new AntigravitySessionService(repo, vault, paths: agPaths, processController: fakeProcessController);
        var profile1 = await service.CaptureCurrentAsync("Live Account");

        var targetPayload = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("signed-in:target@example.com ...g1-ultra-tier Google AI Ultra..."));
        await using (var connection = new SqliteConnection($"Data Source={agPaths.IdeStateDb};Pooling=False"))
        {
            await connection.OpenAsync();
            var update = connection.CreateCommand();
            update.CommandText = "UPDATE ItemTable SET value = $target WHERE key = 'antigravityUnifiedStateSync.userStatus';";
            update.Parameters.AddWithValue("$target", targetPayload);
            await update.ExecuteNonQueryAsync();
        }

        var profile2 = await service.CaptureCurrentAsync("Target Account");

        // Switch back to profile 1
        var switch1 = await service.SwitchAsync(profile1.Id, relaunch: false);
        Assert.True(switch1.Success, switch1.Message);

        // Alter target profile in repository to expect a different email/fingerprint so restore verification fails
        var mismatchedProfile = (await repo.GetProfileAsync(profile2.Id))! with { Email = "mismatched@example.com", Fingerprint = "fp_mismatch" };
        await repo.UpsertProfileAsync(mismatchedProfile);

        // Attempt switch to target with mismatched identity
        var reportedPhases = new List<SwitchPhase>();
        var progress = new SyncProgress<SwitchProgress>(p => reportedPhases.Add(p.Phase));
        var result = await service.SwitchAsync(profile2.Id, relaunch: false, progress);

        // Assert switch failed at verification phase
        Assert.False(result.Success);
        Assert.Equal(SwitchPhase.VerifyingAccount, result.FailedPhase);

        // Assert target is NOT active in repository
        var reloadedTarget = await repo.GetProfileAsync(profile2.Id);
        Assert.NotNull(reloadedTarget);
        Assert.False(reloadedTarget!.IsActive);
        Assert.Equal(AccountStatus.ReauthRequired, reloadedTarget.Status);

        // Assert current session was rolled back and restored to disk
        var restoredIdentity = await AntigravitySessionService.ReadCurrentIdentityAsync(agPaths.IdeStateDb, CancellationToken.None);
        Assert.Equal("live@example.com", restoredIdentity.Email);
    }

    [Fact]
    public async Task AntigravitySessionService_SwitchesSessionsThatOnlyHaveNewProfileMarker()
    {
        var paths = Paths();
        paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var agPaths = AntigravityPaths.FromRoot(Path.Combine(_root, "antigravity-profile-marker"));
        Directory.CreateDirectory(Path.GetDirectoryName(agPaths.IdeStateDb)!);

        await using (var connection = new SqliteConnection($"Data Source={agPaths.IdeStateDb};Pooling=False"))
        {
            await connection.OpenAsync();
            var setup = connection.CreateCommand();
            setup.CommandText = """
                CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value BLOB);
                INSERT INTO ItemTable(key, value) VALUES ('antigravity.profileUrl', $marker);
                """;
            setup.Parameters.AddWithValue("$marker", "https://lh3.googleusercontent.com/a/account-one");
            await setup.ExecuteNonQueryAsync();
        }

        var processes = new FakeAntigravityProcessController { Running = true, Open = true };
        var service = new AntigravitySessionService(repo, vault, paths: agPaths, processController: processes);
        var first = await service.CaptureCurrentAsync("First");

        await using (var connection = new SqliteConnection($"Data Source={agPaths.IdeStateDb};Pooling=False"))
        {
            await connection.OpenAsync();
            var update = connection.CreateCommand();
            update.CommandText = "UPDATE ItemTable SET value = $marker WHERE key = 'antigravity.profileUrl';";
            update.Parameters.AddWithValue("$marker", "https://lh3.googleusercontent.com/a/account-two");
            await update.ExecuteNonQueryAsync();
        }
        var second = await service.CaptureCurrentAsync("Second");
        Assert.NotEqual(first.Fingerprint, second.Fingerprint);

        var result = await service.SwitchAsync(first.Id, relaunch: false);

        Assert.True(result.Success, result.Message);
        Assert.True((await repo.GetProfileAsync(first.Id))!.IsActive);
        Assert.False((await repo.GetProfileAsync(second.Id))!.IsActive);
        Assert.EndsWith(
            "/account-one",
            await AntigravitySessionService.ReadProfileIdentityMarkerAsync(agPaths.IdeStateDb, CancellationToken.None));
    }

    [Fact]
    public async Task AntigravitySessionService_Switch_WithRelaunch_CallsFakeLaunch()
    {
        var paths = Paths();
        paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var agPaths = AntigravityPaths.FromRoot(Path.Combine(_root, "antigravity-relaunch"));
        Directory.CreateDirectory(Path.GetDirectoryName(agPaths.IdeStateDb)!);

        var firstPayload = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("signed-in:dev@example.com ...g1-pro-tier Google AI Pro..."));
        await using (var connection = new SqliteConnection($"Data Source={agPaths.IdeStateDb};Pooling=False"))
        {
            await connection.OpenAsync();
            var setup = connection.CreateCommand();
            setup.CommandText = """
                CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value BLOB);
                INSERT INTO ItemTable(key, value) VALUES ('antigravityUnifiedStateSync.userStatus', $val);
                """;
            setup.Parameters.AddWithValue("$val", firstPayload);
            await setup.ExecuteNonQueryAsync();
        }

        var fakeProcessController = new FakeAntigravityProcessController();
        var service = new AntigravitySessionService(repo, vault, paths: agPaths, processController: fakeProcessController);
        var profile1 = await service.CaptureCurrentAsync("Dev Account");

        var secondPayload = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("signed-in:other@example.com ...g1-ultra-tier Google AI Ultra..."));
        await using (var connection = new SqliteConnection($"Data Source={agPaths.IdeStateDb};Pooling=False"))
        {
            await connection.OpenAsync();
            var update = connection.CreateCommand();
            update.CommandText = "UPDATE ItemTable SET value = $second WHERE key = 'antigravityUnifiedStateSync.userStatus';";
            update.Parameters.AddWithValue("$second", secondPayload);
            await update.ExecuteNonQueryAsync();
        }
        var profile2 = await service.CaptureCurrentAsync("Other Account");

        // Switch with relaunch: true
        var switchResult = await service.SwitchAsync(profile1.Id, relaunch: true);
        Assert.True(switchResult.Success, switchResult.Message);
        Assert.Equal(1, fakeProcessController.StopCallCount);
        Assert.Equal(1, fakeProcessController.LaunchCallCount);
    }

    [Fact]
    public async Task AntigravitySessionService_Switch_WhenStopFails_PropagatesErrorGracefully()
    {
        var paths = Paths();
        paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var agPaths = AntigravityPaths.FromRoot(Path.Combine(_root, "antigravity-stop-fail"));
        Directory.CreateDirectory(Path.GetDirectoryName(agPaths.IdeStateDb)!);

        var firstPayload = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("signed-in:dev@example.com ...g1-pro-tier Google AI Pro..."));
        await using (var connection = new SqliteConnection($"Data Source={agPaths.IdeStateDb};Pooling=False"))
        {
            await connection.OpenAsync();
            var setup = connection.CreateCommand();
            setup.CommandText = """
                CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value BLOB);
                INSERT INTO ItemTable(key, value) VALUES ('antigravityUnifiedStateSync.userStatus', $val);
                """;
            setup.Parameters.AddWithValue("$val", firstPayload);
            await setup.ExecuteNonQueryAsync();
        }

        var fakeProcessController = new FakeAntigravityProcessController();
        var service = new AntigravitySessionService(repo, vault, paths: agPaths, processController: fakeProcessController);
        var profile1 = await service.CaptureCurrentAsync("Dev Account");

        // Set simulated stop failure
        fakeProcessController.StopException = new InvalidOperationException("Simulated process stop failure");

        var switchResult = await service.SwitchAsync(profile1.Id, relaunch: false);
        Assert.False(switchResult.Success);
        Assert.Contains("Simulated process stop failure", switchResult.Message);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    [Fact]
    public async Task SqliteProfileRepository_PersistsTrayShowAntigravity()
    {
        var paths = Paths();
        paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();

        var originalSettings = await repo.GetSettingsAsync();
        var updated = originalSettings with { TrayShowAntigravity = false };
        await repo.SaveSettingsAsync(updated);

        var reloaded = await repo.GetSettingsAsync();
        Assert.False(reloaded.TrayShowAntigravity);

        // Revert back
        await repo.SaveSettingsAsync(originalSettings);
        var restored = await repo.GetSettingsAsync();
        Assert.Equal(originalSettings.TrayShowAntigravity, restored.TrayShowAntigravity);
    }

    private AppPaths Paths() => new(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));

    private sealed class OfflineLiveClient : IAntigravityLiveClient
    {
        public Task<AntigravityLiveData?> FetchAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<AntigravityLiveData?>(null);
    }

    private sealed class StubLiveClient(AntigravityLiveData data) : IAntigravityLiveClient
    {
        public Task<AntigravityLiveData?> FetchAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<AntigravityLiveData?>(data);
    }

    private sealed class FakeAntigravityProcessController : IAntigravityProcessController
    {
        public bool Running { get; set; }
        public bool Open { get; set; }
        public int StopCallCount { get; private set; }
        public int LaunchCallCount { get; private set; }
        public Exception? StopException { get; set; }
        public Exception? LaunchException { get; set; }

        public bool IsRunning() => Running;
        public bool IsOpen() => Open;

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StopCallCount++;
            if (StopException is not null) throw StopException;
            Running = false;
            Open = false;
            return Task.CompletedTask;
        }

        public Task LaunchAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LaunchCallCount++;
            if (LaunchException is not null) throw LaunchException;
            Running = true;
            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}
