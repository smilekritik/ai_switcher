using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace AgentSwitcher.Tests;

public sealed class RepositoryAndSwitchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cas-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Repository_PersistsProfilesUsageHistoryAndSettings()
    {
        var paths = Paths(); var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow; var profile = new AccountProfile(Guid.NewGuid(), "Work", "work@example.com", "", "#176BCE", "fingerprint", AccountStatus.Available, false, now, null, now);
        await repo.UpsertProfileAsync(profile); await repo.SetActiveAsync(profile.Id, now);
        await repo.SaveUsageAsync(new UsageSnapshot(profile.Id, [new QuotaWindow("weekly", 604800, 31, now.AddDays(2), QuotaSource.Automatic)], now, true, "ok", "plus"));
        await repo.AddHistoryAsync("switch", profile.Id, "switched", true);
        await repo.SaveSettingsAsync(new AppSettings(paths.CodexHome, "Light", false, TrayShowCodex: false, TrayShowClaude: true));
        Assert.True((await repo.GetProfileAsync(profile.Id))!.IsActive);
        var usage = (await repo.GetLatestUsageAsync(profile.Id))!;
        Assert.Equal(31, usage.Windows.Single().PercentLeft);
        Assert.Equal("plus", usage.PlanType);
        Assert.Single(await repo.GetHistoryAsync());
        Assert.Equal("Light", (await repo.GetSettingsAsync()).Theme);
        Assert.False((await repo.GetSettingsAsync()).TrayShowCodex);
        Assert.True((await repo.GetSettingsAsync()).TrayShowClaude);
    }

    [Fact]
    public async Task DeleteProfile_RemovesEvenWhenActive_SoRedundantDuplicatesCanBeCleanedUp()
    {
        // A duplicated profile can end up flagged active; the repository must still be able to
        // delete it (the "keep at least one" safety lives in the view model, not the SQL).
        var paths = Paths(); var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var keep = new AccountProfile(Guid.NewGuid(), "Keep", "same@example.com", "", "#176BCE", "fp_keep", AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        var dupe = new AccountProfile(Guid.NewGuid(), "Dupe", "same@example.com", "", "#176BCE", "fp_dupe", AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(keep);
        await repo.UpsertProfileAsync(dupe);
        await repo.SetActiveAsync(dupe.Id, now); // dupe becomes the active one
        await repo.SaveUsageAsync(new UsageSnapshot(
            dupe.Id,
            [new QuotaWindow("weekly", 604800, 25, now.AddDays(7), QuotaSource.Automatic)],
            now,
            true,
            "ok"));
        await repo.AddHistoryAsync("switch", dupe.Id, "switched duplicate", true);

        await repo.DeleteProfileAsync(dupe.Id);

        Assert.Null(await repo.GetProfileAsync(dupe.Id));
        Assert.NotNull(await repo.GetProfileAsync(keep.Id));
        Assert.Empty(await repo.GetUsageHistoryAsync(dupe.Id));
        Assert.DoesNotContain(await repo.GetHistoryAsync(), entry => entry.ProfileId == dupe.Id);
    }

    [Fact]
    public async Task Switch_RequiresCaptureForUnknownLiveSession_ThenSwitchesSafely()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths); var inspector = new JsonAuthSessionInspector(); var live = new LiveAuthFileStore(paths); var backups = new EncryptedBackupService(paths);
        var service = new AccountSwitchService(repo, vault, inspector, live, new FakeProcesses(), backups);
        await live.ReplaceAtomicAsync(AuthAndVaultTests.Auth("unknown", "unknown-token"));
        var targetBytes = AuthAndVaultTests.Auth("target", "target-token"); var targetSession = inspector.Inspect(targetBytes); var now = DateTimeOffset.UtcNow;
        var target = new AccountProfile(Guid.NewGuid(), "Target", "target@example.com", "", "#176BCE", targetSession.Fingerprint, AccountStatus.Available, false, now, null, now);
        await repo.UpsertProfileAsync(target); await vault.SaveAsync(target.Id, targetBytes);
        var blocked = await service.SwitchAsync(target.Id, true);
        Assert.True(blocked.RequiresCurrentSessionCapture);
        await service.CaptureCurrentAsync("Unknown", "unknown@example.com", "");
        var switched = await service.SwitchAsync(target.Id, true);
        Assert.True(switched.Success);
        Assert.Equal("target", (await service.GetLiveSessionAsync())!.AccountId);
        Assert.True((await repo.GetProfileAsync(target.Id))!.IsActive);
    }

    [Fact]
    public async Task Migration_PreservesVerifiedWeeklyButDropsAmbiguousFiveHourValue()
    {
        var paths = Paths(); paths.EnsureDirectories(); var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow.ToString("O");
        await using (var connection = new SqliteConnection($"Data Source={paths.Database};Pooling=False"))
        {
            await connection.OpenAsync(); var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE usage_snapshots (id INTEGER PRIMARY KEY AUTOINCREMENT, profile_id TEXT NOT NULL, fetched_at TEXT NOT NULL, success INTEGER NOT NULL,
                  message TEXT NOT NULL, five_percent REAL NULL, five_reset TEXT NULL, five_source INTEGER NULL,
                  week_percent REAL NULL, week_reset TEXT NULL, week_source INTEGER NULL);
                INSERT INTO usage_snapshots(profile_id,fetched_at,success,message,five_percent,five_source,week_percent,week_source)
                  VALUES($id,$now,1,'legacy',64,0,31,0);
                """;
            command.Parameters.AddWithValue("$id", id.ToString()); command.Parameters.AddWithValue("$now", now); await command.ExecuteNonQueryAsync();
        }
        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var usage = await repo.GetLatestUsageAsync(id);
        Assert.NotNull(usage); Assert.Single(usage!.Windows); Assert.Equal("weekly", usage.Windows[0].Kind); Assert.Equal(31, usage.Windows[0].PercentLeft);
    }

    [Fact]
    public async Task Repository_KeepsOneActiveProfilePerProvider_AndPersistsLanguage()
    {
        var paths = Paths(); var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var codex = new AccountProfile(Guid.NewGuid(), "Codex", "", "", "#176BCE", "codex-fp", AccountStatus.Available, false, now, null, now);
        var claude = new AccountProfile(Guid.NewGuid(), "Claude", "", "", "#D97757", "claude-fp", AccountStatus.Available, false, now, null, now, AccountProvider.Claude);
        await repo.UpsertProfileAsync(codex); await repo.UpsertProfileAsync(claude);
        await repo.SetActiveAsync(codex.Id, now); await repo.SetActiveAsync(claude.Id, now);
        Assert.True((await repo.GetProfileAsync(codex.Id))!.IsActive);
        Assert.True((await repo.GetProfileAsync(claude.Id))!.IsActive);
        await repo.SaveSettingsAsync(new AppSettings(paths.CodexHome, "Dark", true, "Detailed", "Recommended", "en-US"));
        Assert.Equal("en-US", (await repo.GetSettingsAsync()).Language);
    }

    [Fact]
    public async Task AutoRefreshSettings_PersistAndDefaultCorrectly()
    {
        var paths = Paths(); var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var defaults = await repo.GetSettingsAsync();
        Assert.True(defaults.AutoRefreshEnabled);
        Assert.Equal(5, defaults.AutoRefreshIntervalMinutes);

        await repo.SaveSettingsAsync(defaults with { AutoRefreshEnabled = false, AutoRefreshIntervalMinutes = 15 });
        var loaded = await repo.GetSettingsAsync();
        Assert.False(loaded.AutoRefreshEnabled);
        Assert.Equal(15, loaded.AutoRefreshIntervalMinutes);
    }

    [Fact]
    public async Task ApiConnection_StoresKeyOnlyInDpapi_AndWritesCredentialHelperConfig()
    {
        var paths = Paths(); paths.EnsureDirectories();
        await File.WriteAllTextAsync(Path.Combine(paths.CodexHome, "config.toml"), "model = \"gpt-test\"\n[shell_environment_policy]\ninherit = \"all\"\n");
        var vault = new DpapiCredentialVault(paths);
        var service = new ApiConnectionService(paths, vault, new HttpClient());
        await service.InitializeAsync(); var now = DateTimeOffset.UtcNow;
        var profile = new ApiConnectionProfile(Guid.NewGuid(), "Gateway", "https://gateway.example/v1", ApiConnectionKind.Gateway,
            ApiAuthScheme.Bearer, ApiTarget.Codex, false, false, now, now);
        const string secret = "sk-test-secret-never-plaintext";
        const string adminSecret = "sk-admin-test-never-plaintext";
        await service.SaveAsync(profile, secret, adminSecret);
        await service.ApplyAsync(profile.Id, ApiTarget.Codex);
        var config = await File.ReadAllTextAsync(Path.Combine(paths.CodexHome, "config.toml"));
        Assert.Contains("model_provider = \"agent_switcher\"", config);
        Assert.Contains("--credential-helper", config);
        Assert.Contains("model = \"gpt-test\"", config);
        Assert.DoesNotContain(secret, config);
        var encrypted = await File.ReadAllBytesAsync(Path.Combine(paths.Vault, profile.Id.ToString("N"), "auth.dpapi"));
        Assert.DoesNotContain(secret, System.Text.Encoding.UTF8.GetString(encrypted));
        var encryptedUsage = await File.ReadAllBytesAsync(Path.Combine(paths.Vault, profile.Id.ToString("N"), "usage.dpapi"));
        Assert.DoesNotContain(adminSecret, System.Text.Encoding.UTF8.GetString(encryptedUsage));
        Assert.True((await service.GetAsync(profile.Id))!.IsActiveCodex);
        await service.DeactivateAsync(ApiTarget.Codex);
        var restored = await File.ReadAllTextAsync(Path.Combine(paths.CodexHome, "config.toml"));
        Assert.Equal("model = \"gpt-test\"\n[shell_environment_policy]\ninherit = \"all\"\n", restored.Replace("\r\n", "\n"));
        Assert.False((await service.GetAsync(profile.Id))!.IsActiveCodex);
    }

    [Fact]
    public async Task ApiConnection_ClaudeProbe_DoesNotRequireUnsupportedModelsEndpoint()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var handler = new StubHttpHandler(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized));
        var service = new ApiConnectionService(paths, new DpapiCredentialVault(paths), new HttpClient(handler));
        await service.InitializeAsync(); var now = DateTimeOffset.UtcNow;
        var profile = new ApiConnectionProfile(Guid.NewGuid(), "Claude gateway", "https://gateway.example", ApiConnectionKind.Gateway,
            ApiAuthScheme.Bearer, ApiTarget.Claude, false, false, now, now);
        var result = await service.TestAsync(profile, "test-key");
        Assert.True(result.Success);
        Assert.Contains("endpoint доступен", result.Message);
        Assert.Contains(handler.RequestUris, x => x.ToString() == "https://gateway.example/");
    }

    [Fact]
    public async Task ApiConnection_ReadsGatewayBalance_AndPersistsUnlimitedBudget()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var response = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("{\"data\":{\"limit_remaining\":42.5,\"usage\":7.5}}", System.Text.Encoding.UTF8, "application/json")
        };
        var service = new ApiConnectionService(paths, new DpapiCredentialVault(paths), new HttpClient(new StubHttpHandler(response)));
        await service.InitializeAsync(); var now = DateTimeOffset.UtcNow;
        var profile = new ApiConnectionProfile(Guid.NewGuid(), "OpenRouter-like", "https://router.example/v1", ApiConnectionKind.Gateway,
            ApiAuthScheme.Bearer, ApiTarget.Codex, false, false, now, now, null);
        await service.SaveAsync(profile, "test-key");
        var usage = await service.RefreshUsageAsync(profile.Id);
        Assert.True(usage.Success); Assert.Equal(42.5m, usage.BalanceUsd); Assert.Equal(7.5m, usage.MonthlyCostUsd);
        var saved = await service.GetAsync(profile.Id);
        Assert.Null(saved!.MonthlyTokenLimit); Assert.Equal(42.5m, saved.BalanceUsd);
    }

    [Fact]
    public async Task Repository_GetUsageHistory_ReturnsOrderedFilteredPoints()
    {
        var paths = Paths(); var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var p1 = new AccountProfile(Guid.NewGuid(), "Work", "work@example.com", "", "#176BCE", "fp1", AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        var p2 = new AccountProfile(Guid.NewGuid(), "Claude Pro", "claude@example.com", "", "#D97757", "fp2", AccountStatus.Available, false, now, null, now, AccountProvider.Claude);
        await repo.UpsertProfileAsync(p1);
        await repo.UpsertProfileAsync(p2);

        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("weekly", 604800, 80, now.AddDays(7), QuotaSource.Automatic)], now.AddHours(-2), true, "ok", "plus"));
        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("weekly", 604800, 75, now.AddDays(7), QuotaSource.Automatic)], now.AddHours(-1), true, "ok", "plus"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [new QuotaWindow("claude_5h", 18000, 100, now.AddHours(5), QuotaSource.Automatic)], now.AddHours(-1), true, "ok", "pro"));

        var allHistory = await repo.GetUsageHistoryAsync();
        Assert.Equal(3, allHistory.Count);
        Assert.Equal(80, allHistory[0].PercentLeft);
        Assert.Equal(75, allHistory[1].PercentLeft);
        Assert.Equal("Work", allHistory[0].AccountName);

        var codexHistory = await repo.GetUsageHistoryAsync(provider: AccountProvider.Codex);
        Assert.Equal(2, codexHistory.Count);
        Assert.All(codexHistory, x => Assert.Equal(AccountProvider.Codex, x.Provider));

        var p2History = await repo.GetUsageHistoryAsync(profileId: p2.Id);
        Assert.Single(p2History);
        Assert.Equal("Claude Pro", p2History[0].AccountName);
    }

    [Fact]
    public async Task SaveUsage_DownsamplesOldHistory_KeepingRawRecentHourlyMidAndDailyOld()
    {
        // Tiered retention: <2d full resolution, 2-30d one point/hour, 30-400d one point/day,
        // >400d dropped. Keeps long history without letting the tables grow unbounded.
        var paths = Paths(); var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow; var p = new AccountProfile(Guid.NewGuid(), "Work", "work@example.com", "", "#176BCE", "fp", AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(p);

        // Anchor to noon UTC of a fixed day so same-bucket rows can't straddle an hour/day
        // boundary regardless of the wall-clock time the test happens to run at.
        var noon = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).AddHours(12);
        async Task Save(DateTimeOffset at, double percent) =>
            await repo.SaveUsageAsync(new UsageSnapshot(p.Id, [new QuotaWindow("weekly", 604800, percent, at.AddDays(7), QuotaSource.Automatic)], at, true, "ok", "plus"));

        await Save(noon.AddDays(-500), 1);              // >400d  -> dropped
        await Save(noon.AddDays(-50), 10);              // 30-400d, day D-50
        await Save(noon.AddDays(-50).AddHours(3), 11);  // same day D-50 -> collapses, newest (11) wins
        await Save(noon.AddDays(-5), 20);               // 2-30d, hour 12
        await Save(noon.AddDays(-5).AddMinutes(10), 21);// same hour 12
        await Save(noon.AddDays(-5).AddMinutes(20), 22);// same hour 12 -> collapses, newest (22) wins
        await Save(now.AddMinutes(-30), 30);           // <2d raw
        await Save(now.AddMinutes(-5), 31);            // <2d raw

        var history = await repo.GetUsageHistoryAsync(profileId: p.Id);
        var percents = history.Select(x => x.PercentLeft).OrderBy(x => x).ToArray();
        Assert.Equal(new double[] { 11, 22, 30, 31 }, percents);
    }

    [Fact]
    public async Task UsageAndHistory_LiveInSeparateDatabaseFile_NotInAppDb()
    {
        // Accounts stay in app.db; usage snapshots/windows and the activity log live in usage.db.
        var paths = Paths(); var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var p = new AccountProfile(Guid.NewGuid(), "Work", "w@e.com", "", "#176BCE", "fp", AccountStatus.Available, false, now, null, now);
        await repo.UpsertProfileAsync(p);
        await repo.SaveUsageAsync(new UsageSnapshot(p.Id, [new QuotaWindow("weekly", 604800, 50, now.AddDays(7), QuotaSource.Automatic)], now, true, "ok", "plus"));
        await repo.AddHistoryAsync("switch", p.Id, "x", true);

        Assert.True(File.Exists(paths.UsageDatabase));

        await using var appDb = new SqliteConnection($"Data Source={paths.Database};Pooling=False");
        await appDb.OpenAsync();
        async Task<bool> MainHas(string t)
        {
            var c = appDb.CreateCommand(); c.CommandText = "SELECT 1 FROM main.sqlite_master WHERE type='table' AND name=$n"; c.Parameters.AddWithValue("$n", t);
            return await c.ExecuteScalarAsync() is not null;
        }
        Assert.True(await MainHas("profiles"));                    // accounts in app.db
        Assert.False(await MainHas("usage_snapshots"));            // usage NOT in app.db
        Assert.False(await MainHas("usage_windows"));
        Assert.False(await MainHas("history"));

        // Still readable through the repo (served from usage.db).
        Assert.Equal(50, (await repo.GetLatestUsageAsync(p.Id))!.Windows.Single().PercentLeft);
        Assert.Single(await repo.GetHistoryAsync());
    }

    [Fact]
    public async Task Initialize_MigratesLegacyUsageTablesFromAppDbIntoUsageDb()
    {
        // Simulate an old install where usage/history lived inside app.db, then verify Initialize
        // moves them into usage.db (dropping them from main) without disturbing profiles.
        var paths = Paths(); paths.EnsureDirectories();
        var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow.ToString("O");
        await using (var appDb = new SqliteConnection($"Data Source={paths.Database};Pooling=False"))
        {
            await appDb.OpenAsync(); var c = appDb.CreateCommand();
            c.CommandText = """
                CREATE TABLE usage_snapshots (id INTEGER PRIMARY KEY AUTOINCREMENT, profile_id TEXT NOT NULL, fetched_at TEXT NOT NULL, success INTEGER NOT NULL,
                  message TEXT NOT NULL, five_percent REAL NULL, five_reset TEXT NULL, five_source INTEGER NULL,
                  week_percent REAL NULL, week_reset TEXT NULL, week_source INTEGER NULL);
                CREATE TABLE usage_windows (id INTEGER PRIMARY KEY AUTOINCREMENT, snapshot_id INTEGER NOT NULL, kind TEXT NOT NULL,
                  window_seconds REAL NULL, percent_left REAL NULL, reset_at TEXT NULL, source INTEGER NOT NULL);
                CREATE TABLE history (id INTEGER PRIMARY KEY AUTOINCREMENT, occurred_at TEXT NOT NULL, event_type TEXT NOT NULL, profile_id TEXT NULL, message TEXT NOT NULL, success INTEGER NOT NULL);
                INSERT INTO usage_snapshots(profile_id,fetched_at,success,message) VALUES($id,$now,1,'legacy');
                INSERT INTO usage_windows(snapshot_id,kind,window_seconds,percent_left,reset_at,source) VALUES(1,'weekly',604800,42,$now,2);
                INSERT INTO history(occurred_at,event_type,profile_id,message,success) VALUES($now,'switch',$id,'legacy',1);
                """;
            c.Parameters.AddWithValue("$id", id.ToString()); c.Parameters.AddWithValue("$now", now); await c.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();

        // Legacy tables gone from main; data preserved and served from usage.db.
        await using var check = new SqliteConnection($"Data Source={paths.Database};Pooling=False");
        await check.OpenAsync();
        var q = check.CreateCommand(); q.CommandText = "SELECT count(*) FROM main.sqlite_master WHERE type='table' AND name IN ('usage_snapshots','usage_windows','history')";
        Assert.Equal(0L, (long)(await q.ExecuteScalarAsync())!);
        Assert.Equal(42, (await repo.GetLatestUsageAsync(id))!.Windows.Single().PercentLeft);
        Assert.Single(await repo.GetHistoryAsync());
    }

    [Fact]
    public async Task Usage_CompactSchema_AssignsCodes_InternsMessages_StoresUnixTime()
    {
        var paths = Paths(); var repo = new SqliteProfileRepository(paths); await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        AccountProfile P(string name, string fp, AccountProvider prov) =>
            new(Guid.NewGuid(), name, "", "", "#176BCE", fp, AccountStatus.Available, false, now, null, now, prov);
        var co = P("kritik", "fp-co", AccountProvider.Codex);
        var cl = P("cl", "fp-cl", AccountProvider.Claude);
        var ag = P("ag", "fp-ag", AccountProvider.Antigravity);
        foreach (var p in new[] { co, cl, ag }) await repo.UpsertProfileAsync(p);
        var win = new QuotaWindow("weekly", 604800, 50, now.AddDays(7), QuotaSource.Automatic);
        await repo.SaveUsageAsync(new UsageSnapshot(co.Id, [win], now, true, "Лимиты обновлены.", "plus"));
        await repo.SaveUsageAsync(new UsageSnapshot(co.Id, [win], now, true, "Лимиты обновлены.", "plus")); // same message again
        await repo.SaveUsageAsync(new UsageSnapshot(cl.Id, [win], now, true, "OK", "pro"));
        await repo.SaveUsageAsync(new UsageSnapshot(ag.Id, [win], now, true, "OK2", "Pro"));

        await using var db = new SqliteConnection($"Data Source={paths.UsageDatabase};Pooling=False");
        await db.OpenAsync();
        async Task<string> S(string sql) { var c = db.CreateCommand(); c.CommandText = sql; return (await c.ExecuteScalarAsync())?.ToString() ?? ""; }

        Assert.Equal("co1", await S($"SELECT code FROM accounts WHERE profile_id='{co.Id}'"));
        Assert.Equal("cl1", await S($"SELECT code FROM accounts WHERE profile_id='{cl.Id}'"));
        Assert.Equal("ag1", await S($"SELECT code FROM accounts WHERE profile_id='{ag.Id}'"));
        Assert.Equal("plus", await S($"SELECT plan FROM accounts WHERE profile_id='{co.Id}'"));      // plan lives on the account, not per point
        Assert.Equal("1", await S("SELECT count(*) FROM messages WHERE text='Лимиты обновлены.'"));  // interned once despite two saves
        Assert.Equal("integer", await S("SELECT typeof(fetched_at) FROM snapshots LIMIT 1"));         // UNIX seconds, not ISO text

        // Quota-window names are interned into `kinds` (name + window_seconds once), and the
        // windows table holds only integers — no repeated kind text or derivable window_seconds.
        Assert.Equal("0", await S("SELECT count(*) FROM pragma_table_info('windows') WHERE name IN ('kind','window_seconds')"));
        Assert.Equal("1", await S("SELECT count(*) FROM kinds WHERE name='weekly'")); // interned once across all rows

        var latest = await repo.GetLatestUsageAsync(co.Id);
        Assert.Equal("plus", latest!.PlanType);
        Assert.Equal("Лимиты обновлены.", latest.Message);
        Assert.Equal("weekly", latest.Windows[0].Kind);
        Assert.Equal(604800, latest.Windows[0].WindowSeconds); // restored from the kinds dimension

        // Monotonic codes: a second Codex account is co2; after deleting co1 a new one becomes co3.
        var co2 = P("co2acc", "fp-co2", AccountProvider.Codex); await repo.UpsertProfileAsync(co2);
        await repo.SaveUsageAsync(new UsageSnapshot(co2.Id, [win], now, true, "OK", "plus"));
        Assert.Equal("co2", await S($"SELECT code FROM accounts WHERE profile_id='{co2.Id}'"));
        await repo.DeleteProfileAsync(co.Id);
        var co3 = P("co3acc", "fp-co3", AccountProvider.Codex); await repo.UpsertProfileAsync(co3);
        await repo.SaveUsageAsync(new UsageSnapshot(co3.Id, [win], now, true, "OK", "plus"));
        Assert.Equal("co3", await S($"SELECT code FROM accounts WHERE profile_id='{co3.Id}'"));
    }

    private AppPaths Paths() => new(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private sealed class FakeProcesses : ICodexProcessService
    {
        public bool IsRunning() => false;
        public bool IsOpen() => false;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubHttpHandler(System.Net.Http.HttpResponseMessage response) : HttpMessageHandler
    {
        public Uri? LastRequestUri { get; private set; }
        public List<Uri> RequestUris { get; } = [];
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            if (request.RequestUri is not null) RequestUris.Add(request.RequestUri);
            return Task.FromResult(response);
        }
    }
}
