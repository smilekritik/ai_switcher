using System.Globalization;
using AgentSwitcher.Core;
using Microsoft.Data.Sqlite;

namespace AgentSwitcher.Infrastructure;

public sealed class SqliteProfileRepository(AppPaths paths) : IProfileRepository
{
    private long _usageHistoryVersion;
    public long? UsageHistoryVersion => Interlocked.Read(ref _usageHistoryVersion);
    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = paths.Database, Pooling = false }.ToString();

    // usage.db stores Unix seconds and interns repeated messages and quota kinds.
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        paths.EnsureDirectories();
        await using var connection = await OpenAsync(withUsage: true, cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS profiles (
              id TEXT PRIMARY KEY, display_name TEXT NOT NULL, email TEXT NOT NULL DEFAULT '', note TEXT NOT NULL DEFAULT '',
              color TEXT NOT NULL, fingerprint TEXT NOT NULL UNIQUE, status INTEGER NOT NULL, is_active INTEGER NOT NULL DEFAULT 0,
              created_at TEXT NOT NULL, last_used_at TEXT NULL, updated_at TEXT NOT NULL, is_paused INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS usage.accounts (
              uid INTEGER PRIMARY KEY AUTOINCREMENT, profile_id TEXT NOT NULL UNIQUE,
              code TEXT NOT NULL, plan TEXT NOT NULL DEFAULT '');
            CREATE TABLE IF NOT EXISTS usage.code_seq (prefix TEXT PRIMARY KEY, next INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS usage.messages (id INTEGER PRIMARY KEY AUTOINCREMENT, text TEXT NOT NULL UNIQUE);
            CREATE TABLE IF NOT EXISTS usage.kinds (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL UNIQUE, window_seconds REAL NULL);
            CREATE TABLE IF NOT EXISTS usage.snapshots (
              id INTEGER PRIMARY KEY AUTOINCREMENT, uid INTEGER NOT NULL, fetched_at INTEGER NOT NULL,
              success INTEGER NOT NULL, msg_id INTEGER NULL);
            CREATE TABLE IF NOT EXISTS usage.windows (
              id INTEGER PRIMARY KEY AUTOINCREMENT, snapshot_id INTEGER NOT NULL, kind_id INTEGER NOT NULL,
              percent_left REAL NULL, reset_at INTEGER NULL, source INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS usage.hist (
              id INTEGER PRIMARY KEY AUTOINCREMENT, occurred_at INTEGER NOT NULL, event_type TEXT NOT NULL,
              uid INTEGER NULL, message TEXT NOT NULL, success INTEGER NOT NULL);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnsureColumnAsync(connection, "profiles", "provider", "TEXT NOT NULL DEFAULT 'Codex'", cancellationToken);
        await EnsureColumnAsync(connection, "profiles", "is_paused", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, "snapshots", "skydive_left", "REAL", cancellationToken, "usage");
        await EnsureColumnAsync(connection, "snapshots", "skydive_reset", "INTEGER", cancellationToken, "usage");

        // One-time transform of any legacy wide usage tables (in app.db OR the first-gen usage.db)
        // into the compact schema above, then drop the old tables.
        await MigrateLegacyUsageAsync(connection, cancellationToken);
        // One-time transform of first-gen compact windows (kind TEXT + window_seconds) into the
        // kinds-dimension form (windows.kind_id).
        await MigrateWindowsToKindsAsync(connection, cancellationToken);
        command.CommandText = """
            CREATE TRIGGER IF NOT EXISTS usage.delete_snapshot_windows AFTER DELETE ON snapshots
            BEGIN DELETE FROM windows WHERE snapshot_id = OLD.id; END;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        var migrate = connection.CreateCommand();
        migrate.CommandText = """
            UPDATE profiles SET email = '' WHERE email = 'antigravity.user@google.com';
            UPDATE profiles SET is_paused = 1 WHERE is_paused = 0 AND (status = $pausedStatus OR instr(note, 'paused=true') > 0);
            UPDATE profiles SET status = CASE WHEN is_active = 1 THEN $activeStatus ELSE $availableStatus END WHERE status = $pausedStatus;
            """;
        Add(migrate, "$pausedStatus", (int)AccountStatus.Paused);
        Add(migrate, "$activeStatus", (int)AccountStatus.Active);
        Add(migrate, "$availableStatus", (int)AccountStatus.Available);
        await migrate.ExecuteNonQueryAsync(cancellationToken);

        // Normalize and clean legacy 'paused=true' marker from notes without clobbering user notes
        var cleanNotesCmd = connection.CreateCommand();
        cleanNotesCmd.CommandText = "SELECT id, note FROM profiles WHERE instr(note, 'paused=true') > 0;";
        var toUpdateNotes = new List<(string Id, string CleanedNote)>();
        await using (var r = await cleanNotesCmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await r.ReadAsync(cancellationToken))
            {
                var id = r.GetString(0);
                var note = r.GetString(1);
                var cleaned = AccountProfileExtensions.CleanInternalAutomationMetadata(note);
                if (cleaned != note)
                {
                    toUpdateNotes.Add((id, cleaned));
                }
            }
        }
        foreach (var (id, cleaned) in toUpdateNotes)
        {
            var updateNoteCmd = connection.CreateCommand();
            updateNoteCmd.CommandText = "UPDATE profiles SET note = $note WHERE id = $id;";
            Add(updateNoteCmd, "$note", cleaned);
            Add(updateNoteCmd, "$id", id);
            await updateNoteCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        // Best-effort maintenance: indexes + tiered downsample + history trim. Wrapped so a
        // failure never blocks startup.
        try
        {
            var busy = connection.CreateCommand();
            busy.CommandText = "PRAGMA busy_timeout=1500;";
            await busy.ExecuteNonQueryAsync(cancellationToken);

            var indexes = connection.CreateCommand();
            indexes.CommandText = """
                CREATE INDEX IF NOT EXISTS usage.ix_snap_uid ON snapshots(uid);
                CREATE INDEX IF NOT EXISTS usage.ix_snap_fetched ON snapshots(fetched_at);
                CREATE INDEX IF NOT EXISTS usage.ix_win_snap ON windows(snapshot_id);
                CREATE INDEX IF NOT EXISTS usage.ix_hist_uid ON hist(uid);
                """;
            await indexes.ExecuteNonQueryAsync(cancellationToken);

            var prune = connection.CreateCommand();
            prune.CommandText = BuildDownsampleSql(profileFilter: false)
                + "\nDELETE FROM usage.hist WHERE id IN (SELECT id FROM usage.hist ORDER BY id DESC LIMIT -1 OFFSET 1000);";
            await prune.ExecuteNonQueryAsync(cancellationToken);
        }
        catch { /* maintenance is optional; never block startup on it */ }
    }

    // Transforms first/second-generation wide usage tables (usage_snapshots/usage_windows/history,
    // wherever they live) into the compact schema. Runs in one transaction; a no-op once the old
    // tables are gone (fresh installs never had them). Accounts/settings are never touched.
    private async Task MigrateLegacyUsageAsync(SqliteConnection c, CancellationToken ct)
    {
        var oldSchema = await TableExistsAsync(c, "main", "usage_snapshots", ct) ? "main"
            : await TableExistsAsync(c, "usage", "usage_snapshots", ct) ? "usage" : null;
        if (oldSchema is null) return;

        await EnsureColumnAsync(c, "usage_snapshots", "plan_type", "TEXT NOT NULL DEFAULT ''", ct, oldSchema);

        await using var tx = await c.BeginTransactionAsync(ct);
        SqliteCommand Cmd(string sql) { var x = c.CreateCommand(); x.Transaction = (SqliteTransaction)tx; x.CommandText = sql; return x; }
        async Task Run(string sql) { await Cmd(sql).ExecuteNonQueryAsync(ct); }

        // 1) Build the accounts grid (short codes) from the distinct profiles that have usage,
        //    numbered per provider in first-seen order.
        var pids = new List<string>();
        var listCmd = Cmd($"SELECT profile_id FROM {oldSchema}.usage_snapshots GROUP BY profile_id ORDER BY MIN(id)");
        await using (var rr = await listCmd.ExecuteReaderAsync(ct))
            while (await rr.ReadAsync(ct)) pids.Add(rr.GetString(0));

        var counters = new Dictionary<string, int>();
        foreach (var pid in pids)
        {
            var provCmd = Cmd("SELECT provider FROM main.profiles WHERE id=$id"); Add(provCmd, "$id", pid);
            var prov = (await provCmd.ExecuteScalarAsync(ct)) as string;
            var prefix = prov is not null && Enum.TryParse<AccountProvider>(prov, true, out var p) ? Prefix(p) : "ac";
            counters[prefix] = counters.GetValueOrDefault(prefix) + 1;
            var planCmd = Cmd($"SELECT plan_type FROM {oldSchema}.usage_snapshots WHERE profile_id=$id ORDER BY id DESC LIMIT 1"); Add(planCmd, "$id", pid);
            var plan = (await planCmd.ExecuteScalarAsync(ct)) as string ?? "";
            var ins = Cmd("INSERT INTO usage.accounts(profile_id,code,plan) VALUES($pid,$code,$plan)");
            Add(ins, "$pid", pid); Add(ins, "$code", prefix + counters[prefix]); Add(ins, "$plan", plan);
            await ins.ExecuteNonQueryAsync(ct);
        }
        foreach (var (prefix, count) in counters)
        {
            var seq = Cmd("INSERT INTO usage.code_seq(prefix,next) VALUES($p,$n) ON CONFLICT(prefix) DO UPDATE SET next=$n");
            Add(seq, "$p", prefix); Add(seq, "$n", count + 1);
            await seq.ExecuteNonQueryAsync(ct);
        }

        // 2) Intern messages, then copy snapshots/windows/history converting time to UNIX seconds.
        await Run($"INSERT OR IGNORE INTO usage.messages(text) SELECT DISTINCT message FROM {oldSchema}.usage_snapshots WHERE message IS NOT NULL AND message <> ''");
        await Run($"""
            INSERT INTO usage.snapshots(id,uid,fetched_at,success,msg_id)
            SELECT s.id, a.uid, CAST(strftime('%s', s.fetched_at) AS INTEGER), s.success,
                   (SELECT m.id FROM usage.messages m WHERE m.text = s.message)
            FROM {oldSchema}.usage_snapshots s JOIN usage.accounts a ON a.profile_id = s.profile_id;
            """);
        await Run("INSERT OR IGNORE INTO usage.kinds(name,window_seconds) VALUES('weekly',604800)");
        if (await TableExistsAsync(c, oldSchema, "usage_windows", ct))
        {
            await Run($"INSERT OR IGNORE INTO usage.kinds(name,window_seconds) SELECT kind, MAX(window_seconds) FROM {oldSchema}.usage_windows GROUP BY kind");
            await Run($"""
                INSERT INTO usage.windows(id,snapshot_id,kind_id,percent_left,reset_at,source)
                SELECT w.id, w.snapshot_id, k.id, w.percent_left,
                       CASE WHEN w.reset_at IS NULL THEN NULL ELSE CAST(strftime('%s', w.reset_at) AS INTEGER) END, w.source
                FROM {oldSchema}.usage_windows w JOIN usage.kinds k ON k.name = w.kind;
                """);
        }
        // Legacy weekly-only rows (five_/week_ columns, no window row) → synthesize a weekly window.
        await Run($"""
            INSERT INTO usage.windows(snapshot_id,kind_id,percent_left,reset_at,source)
            SELECT s.id, (SELECT id FROM usage.kinds WHERE name='weekly'), s.week_percent,
                   CASE WHEN s.week_reset IS NULL THEN NULL ELSE CAST(strftime('%s', s.week_reset) AS INTEGER) END,
                   COALESCE(s.week_source,2)
            FROM {oldSchema}.usage_snapshots s
            WHERE (s.week_percent IS NOT NULL OR s.week_reset IS NOT NULL)
              AND NOT EXISTS (SELECT 1 FROM usage.windows w WHERE w.snapshot_id = s.id);
            """);
        if (await TableExistsAsync(c, oldSchema, "history", ct))
            await Run($"""
                INSERT INTO usage.hist(id,occurred_at,event_type,uid,message,success)
                SELECT h.id, CAST(strftime('%s', h.occurred_at) AS INTEGER), h.event_type,
                       (SELECT a.uid FROM usage.accounts a WHERE a.profile_id = h.profile_id), h.message, h.success
                FROM {oldSchema}.history h;
                """);

        // 3) Drop the old wide tables.
        if (await TableExistsAsync(c, oldSchema, "usage_windows", ct)) await Run($"DROP TABLE {oldSchema}.usage_windows;");
        await Run($"DROP TABLE {oldSchema}.usage_snapshots;");
        if (await TableExistsAsync(c, oldSchema, "history", ct)) await Run($"DROP TABLE {oldSchema}.history;");

        await tx.CommitAsync(ct);
        await ReclaimUsageAsync(c, ct);
    }

    // First-gen compact windows stored kind as text + a derivable window_seconds on every row.
    // Move those into the kinds dimension (windows.kind_id) so each name/duration is stored once.
    private async Task MigrateWindowsToKindsAsync(SqliteConnection c, CancellationToken ct)
    {
        if (!await ColumnExistsAsync(c, "usage", "windows", "kind", ct)) return; // already kind_id form

        await using var tx = await c.BeginTransactionAsync(ct);
        SqliteCommand Cmd(string sql) { var x = c.CreateCommand(); x.Transaction = (SqliteTransaction)tx; x.CommandText = sql; return x; }
        async Task Run(string sql) { await Cmd(sql).ExecuteNonQueryAsync(ct); }

        await Run("INSERT OR IGNORE INTO usage.kinds(name,window_seconds) SELECT kind, MAX(window_seconds) FROM usage.windows GROUP BY kind");
        await Run("""
            CREATE TABLE usage.windows_v2 (
              id INTEGER PRIMARY KEY AUTOINCREMENT, snapshot_id INTEGER NOT NULL, kind_id INTEGER NOT NULL,
              percent_left REAL NULL, reset_at INTEGER NULL, source INTEGER NOT NULL);
            """);
        await Run("""
            INSERT INTO usage.windows_v2(id,snapshot_id,kind_id,percent_left,reset_at,source)
            SELECT w.id, w.snapshot_id, k.id, w.percent_left, w.reset_at, w.source
            FROM usage.windows w JOIN usage.kinds k ON k.name = w.kind;
            """);
        await Run("DROP TABLE usage.windows;");
        await Run("ALTER TABLE usage.windows_v2 RENAME TO windows;");
        await tx.CommitAsync(ct);
        await ReclaimUsageAsync(c, ct);
    }

    // Best-effort VACUUM of the usage db after a one-time migration to reclaim freed pages.
    private static async Task ReclaimUsageAsync(SqliteConnection c, CancellationToken ct)
    {
        try
        {
            var busy = c.CreateCommand(); busy.CommandText = "PRAGMA busy_timeout=1500;"; await busy.ExecuteNonQueryAsync(ct);
            var vac = c.CreateCommand(); vac.CommandText = "VACUUM usage;"; await vac.ExecuteNonQueryAsync(ct);
        }
        catch { /* reclaim is optional; the compact schema is already in effect */ }
    }

    public async Task<IReadOnlyList<AccountProfile>> GetProfilesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM profiles ORDER BY is_active DESC, display_name COLLATE NOCASE";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<AccountProfile>();
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadProfile(reader));
        return result;
    }

    public async Task<AccountProfile?> GetProfileAsync(Guid id, CancellationToken cancellationToken = default) =>
        await SingleAsync("SELECT * FROM profiles WHERE id=$id", ("$id", id.ToString()), cancellationToken);

    public async Task<AccountProfile?> FindByFingerprintAsync(string fingerprint, CancellationToken cancellationToken = default) =>
        await SingleAsync("SELECT * FROM profiles WHERE fingerprint=$fingerprint", ("$fingerprint", fingerprint), cancellationToken);

    public async Task UpsertProfileAsync(AccountProfile profile, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await WriteProfileAsync(connection, null, profile, cancellationToken);
        Interlocked.Increment(ref _usageHistoryVersion);
    }

    public async Task<AccountProfile?> UpdateProfileAsync(Guid id, Func<AccountProfile, AccountProfile> update, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = "SELECT * FROM profiles WHERE id=$id";
        Add(select, "$id", id.ToString());
        AccountProfile profile;
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return null;
            profile = ReadProfile(reader);
        }
        var updated = update(profile);
        await WriteProfileAsync(connection, transaction, updated, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (profile.DisplayName != updated.DisplayName || profile.Provider != updated.Provider || profile.Note != updated.Note)
            Interlocked.Increment(ref _usageHistoryVersion);
        return updated;
    }

    private static async Task WriteProfileAsync(SqliteConnection connection, SqliteTransaction? transaction,
        AccountProfile profile, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO profiles(id,display_name,email,note,color,fingerprint,status,is_active,created_at,last_used_at,updated_at,provider,is_paused)
            VALUES($id,$name,$email,$note,$color,$fingerprint,$status,$active,$created,$last,$updated,$provider,$is_paused)
            ON CONFLICT(id) DO UPDATE SET display_name=$name,email=$email,note=$note,color=$color,fingerprint=$fingerprint,
              status=$status,is_active=$active,last_used_at=$last,updated_at=$updated,provider=$provider,is_paused=$is_paused
            """;
        Add(command, "$id", profile.Id.ToString()); Add(command, "$name", profile.DisplayName); Add(command, "$email", profile.Email);
        Add(command, "$note", profile.Note); Add(command, "$color", profile.Color); Add(command, "$fingerprint", profile.Fingerprint);
        Add(command, "$status", (int)profile.Status); Add(command, "$active", profile.IsActive ? 1 : 0);
        Add(command, "$created", profile.CreatedAt.ToString("O")); Add(command, "$last", profile.LastUsedAt?.ToString("O"));
        Add(command, "$updated", profile.UpdatedAt.ToString("O"));
        Add(command, "$provider", profile.Provider.ToString());
        Add(command, "$is_paused", profile.IsPaused ? 1 : 0);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteProfileAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(withUsage: true, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var uid = await AccountUidAsync(connection, (SqliteTransaction)transaction, id, cancellationToken);
        if (uid is not null)
        {
            foreach (var sql in new[]
            {
                "DELETE FROM usage.windows WHERE snapshot_id IN (SELECT id FROM usage.snapshots WHERE uid=$uid)",
                "DELETE FROM usage.snapshots WHERE uid=$uid",
                "DELETE FROM usage.hist WHERE uid=$uid",
                "DELETE FROM usage.accounts WHERE uid=$uid" // code_seq is monotonic — never decremented
            })
            {
                var cmd = connection.CreateCommand(); cmd.Transaction = (SqliteTransaction)transaction; cmd.CommandText = sql; Add(cmd, "$uid", uid.Value);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        var delProfile = connection.CreateCommand(); delProfile.Transaction = (SqliteTransaction)transaction;
        delProfile.CommandText = "DELETE FROM profiles WHERE id=$id"; Add(delProfile, "$id", id.ToString());
        await delProfile.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        Interlocked.Increment(ref _usageHistoryVersion);
    }

    public async Task SetActiveAsync(Guid id, DateTimeOffset when, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var clear = connection.CreateCommand(); clear.Transaction = (SqliteTransaction)transaction;
        clear.CommandText = "UPDATE profiles SET is_active=0, status=CASE WHEN status=$active THEN $available ELSE status END WHERE provider=(SELECT provider FROM profiles WHERE id=$id)";
        Add(clear, "$active", (int)AccountStatus.Active);
        Add(clear, "$available", (int)AccountStatus.Available);
        Add(clear, "$id", id.ToString());
        await clear.ExecuteNonQueryAsync(cancellationToken);
        var set = connection.CreateCommand(); set.Transaction = (SqliteTransaction)transaction;
        set.CommandText = "UPDATE profiles SET is_active=1,status=$status,last_used_at=$when,updated_at=$when WHERE id=$id";
        Add(set, "$status", (int)AccountStatus.Active); Add(set, "$when", when.ToString("O")); Add(set, "$id", id.ToString());
        await set.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ClearActiveAsync(AccountProvider provider, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE profiles SET is_active=0, status=CASE WHEN status=$active THEN $available ELSE status END WHERE provider=$provider AND is_active=1";
        Add(cmd, "$active", (int)AccountStatus.Active);
        Add(cmd, "$available", (int)AccountStatus.Available);
        Add(cmd, "$provider", provider.ToString());
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    // Tiered time-bucket retention over usage.snapshots (+ cascade to usage.windows). Keeps full
    // resolution < RawDays, one point/hour up to HourlyDays, one point/day up to DailyDays, drops
    // older, plus an absolute per-account backstop. fetched_at is UNIX seconds; strftime(..,'unixepoch')
    // buckets in UTC. When profileFilter is true the caller binds $uid.
    private const int RawDays = 2, HourlyDays = 30, DailyDays = 400, BackstopPerProfile = 3000;
    private static string Threshold(int days) => $"CAST(strftime('%s','now','-{days} days') AS INTEGER)";
    private static string BuildDownsampleSql(bool profileFilter)
    {
        const string Snap = "usage.snapshots", Win = "usage.windows";
        var f = profileFilter ? "uid=$uid AND " : string.Empty;
        var grpHour = profileFilter ? "strftime('%Y-%m-%dT%H', fetched_at, 'unixepoch')" : "uid, strftime('%Y-%m-%dT%H', fetched_at, 'unixepoch')";
        var grpDay = profileFilter ? "strftime('%Y-%m-%d', fetched_at, 'unixepoch')" : "uid, strftime('%Y-%m-%d', fetched_at, 'unixepoch')";
        var backstop = profileFilter
            ? $"DELETE FROM {Snap} WHERE uid=$uid AND id NOT IN (SELECT id FROM {Snap} WHERE uid=$uid ORDER BY id DESC LIMIT {BackstopPerProfile});"
            : $"DELETE FROM {Snap} WHERE id NOT IN (SELECT id FROM (SELECT id, ROW_NUMBER() OVER (PARTITION BY uid ORDER BY id DESC) rn FROM {Snap}) WHERE rn <= {BackstopPerProfile});";
        return $"""
            DELETE FROM {Snap}
            WHERE {f}fetched_at <  {Threshold(RawDays)} AND fetched_at >= {Threshold(HourlyDays)}
              AND id NOT IN (
                SELECT MAX(id) FROM {Snap}
                WHERE {f}fetched_at <  {Threshold(RawDays)} AND fetched_at >= {Threshold(HourlyDays)}
                GROUP BY {grpHour});
            DELETE FROM {Snap}
            WHERE {f}fetched_at <  {Threshold(HourlyDays)} AND fetched_at >= {Threshold(DailyDays)}
              AND id NOT IN (
                SELECT MAX(id) FROM {Snap}
                WHERE {f}fetched_at <  {Threshold(HourlyDays)} AND fetched_at >= {Threshold(DailyDays)}
                GROUP BY {grpDay});
            DELETE FROM {Snap} WHERE {f}fetched_at < {Threshold(DailyDays)};
            {backstop}
            {(profileFilter ? "" : $"DELETE FROM {Win} WHERE snapshot_id NOT IN (SELECT id FROM {Snap});")}
            """;
    }

    public async Task SaveUsageAsync(UsageSnapshot s, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(withUsage: true, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var tx = (SqliteTransaction)transaction;

        var uid = await EnsureAccountAsync(connection, tx, s.ProfileId, cancellationToken);
        if (!string.IsNullOrWhiteSpace(s.PlanType))
        {
            var setPlan = connection.CreateCommand(); setPlan.Transaction = tx;
            setPlan.CommandText = "UPDATE usage.accounts SET plan=$plan WHERE uid=$uid";
            Add(setPlan, "$plan", s.PlanType); Add(setPlan, "$uid", uid);
            await setPlan.ExecuteNonQueryAsync(cancellationToken);
        }
        var msgId = await EnsureMessageAsync(connection, tx, s.Message, cancellationToken);

        var command = connection.CreateCommand(); command.Transaction = tx;
        command.CommandText = "INSERT INTO usage.snapshots(uid,fetched_at,success,msg_id,skydive_left,skydive_reset) VALUES($uid,$fetched,$success,$msg,$sky,$skyReset); SELECT last_insert_rowid();";
        Add(command, "$sky", (object?)s.Skydive?.PercentLeft);
        Add(command, "$skyReset", (object?)ToUnixNullable(s.Skydive?.ResetAt));
        Add(command, "$uid", uid); Add(command, "$fetched", ToUnix(s.FetchedAt));
        Add(command, "$success", s.Success ? 1 : 0); Add(command, "$msg", (object?)msgId);
        var snapshotId = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidOperationException("Не удалось сохранить снимок лимитов."));

        foreach (var window in s.Windows)
        {
            var kindId = await EnsureKindAsync(connection, tx, window.Kind, window.WindowSeconds, cancellationToken);
            var insert = connection.CreateCommand(); insert.Transaction = tx;
            insert.CommandText = "INSERT INTO usage.windows(snapshot_id,kind_id,percent_left,reset_at,source) VALUES($snapshot,$kind,$percent,$reset,$source)";
            Add(insert, "$snapshot", snapshotId); Add(insert, "$kind", kindId);
            Add(insert, "$percent", window.PercentLeft); Add(insert, "$reset", (object?)ToUnixNullable(window.ResetAt)); Add(insert, "$source", (int)window.Source);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        var prune = connection.CreateCommand(); prune.Transaction = tx;
        prune.CommandText = BuildDownsampleSql(profileFilter: true);
        Add(prune, "$uid", uid);
        await prune.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        Interlocked.Increment(ref _usageHistoryVersion);
    }

    public async Task<UsageSnapshot?> GetLatestUsageAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(withUsage: true, cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.id, s.fetched_at, s.success, m.text, a.plan, s.skydive_left, s.skydive_reset
            FROM usage.snapshots s JOIN usage.accounts a ON a.uid = s.uid
            LEFT JOIN usage.messages m ON m.id = s.msg_id
            WHERE a.profile_id = $id ORDER BY s.id DESC LIMIT 1
            """;
        Add(command, "$id", profileId.ToString());
        await using var r = await command.ExecuteReaderAsync(cancellationToken);
        if (!await r.ReadAsync(cancellationToken)) return null;
        var snapshotId = r.GetInt64(0); var fetched = FromUnix(r.GetInt64(1)); var success = r.GetInt32(2) == 1;
        var message = r.IsDBNull(3) ? "" : r.GetString(3); var plan = r.GetString(4);
        var trial = r.IsDBNull(5) ? null : new SkydiveTrial(r.GetDouble(5), FromUnixNullable(r, 6));
        await r.DisposeAsync();
        var windowsCommand = connection.CreateCommand();
        windowsCommand.CommandText = "SELECT k.name,k.window_seconds,w.percent_left,w.reset_at,w.source FROM usage.windows w JOIN usage.kinds k ON k.id=w.kind_id WHERE w.snapshot_id=$id ORDER BY w.id ASC"; Add(windowsCommand, "$id", snapshotId);
        await using var wr = await windowsCommand.ExecuteReaderAsync(cancellationToken); var windows = new List<QuotaWindow>();
        while (await wr.ReadAsync(cancellationToken)) windows.Add(new QuotaWindow(wr.GetString(0), wr.IsDBNull(1) ? null : wr.GetDouble(1), wr.IsDBNull(2) ? null : wr.GetDouble(2), FromUnixNullable(wr, 3), (QuotaSource)wr.GetInt32(4)));
        return new UsageSnapshot(profileId, windows, fetched, success, message, plan, Skydive: trial);
    }

    public async Task<UsageSnapshot?> GetLatestUsageNotMatchingAsync(
        Guid profileId,
        IReadOnlyList<QuotaWindow> excludedWindows,
        CancellationToken cancellationToken = default)
    {
        if (excludedWindows.Count == 0) return await GetLatestUsageAsync(profileId, cancellationToken);

        await using var connection = await OpenAsync(withUsage: true, cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.id, s.fetched_at, s.success, m.text, a.plan,
                   k.name, k.window_seconds, w.percent_left, w.reset_at, w.source
            FROM usage.snapshots s
            JOIN usage.accounts a ON a.uid = s.uid
            LEFT JOIN usage.messages m ON m.id = s.msg_id
            JOIN usage.windows w ON w.snapshot_id = s.id
            JOIN usage.kinds k ON k.id = w.kind_id
            WHERE a.profile_id = $profileId
            ORDER BY s.id DESC, w.id ASC;
            """;
        Add(command, "$profileId", profileId.ToString());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        long? snapshotId = null;
        DateTimeOffset fetchedAt = default;
        bool success = false;
        string message = "";
        string planType = "";
        var windows = new List<QuotaWindow>();

        UsageSnapshot? CompleteCurrent()
        {
            if (snapshotId is null || windows.Count == 0 || WindowsMatch(windows, excludedWindows)) return null;
            return new UsageSnapshot(profileId, windows.ToArray(), fetchedAt, success, message, planType);
        }

        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt64(0);
            if (snapshotId is not null && id != snapshotId.Value)
            {
                var completed = CompleteCurrent();
                if (completed is not null) return completed;
                windows.Clear();
            }

            if (snapshotId != id)
            {
                snapshotId = id;
                fetchedAt = FromUnix(reader.GetInt64(1));
                success = reader.GetInt32(2) == 1;
                message = reader.IsDBNull(3) ? "" : reader.GetString(3);
                planType = reader.GetString(4);
            }

            windows.Add(new QuotaWindow(
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetDouble(6),
                reader.IsDBNull(7) ? null : reader.GetDouble(7),
                FromUnixNullable(reader, 8),
                (QuotaSource)reader.GetInt32(9)));
        }

        return CompleteCurrent();
    }

    private static bool WindowsMatch(IReadOnlyList<QuotaWindow> left, IReadOnlyList<QuotaWindow> right)
    {
        var comparableLeft = left.Where(x => x.PercentLeft is not null)
            .ToDictionary(x => x.Kind, x => x.PercentLeft!.Value, StringComparer.OrdinalIgnoreCase);
        var comparableRight = right.Where(x => x.PercentLeft is not null)
            .ToDictionary(x => x.Kind, x => x.PercentLeft!.Value, StringComparer.OrdinalIgnoreCase);
        return comparableLeft.Count == comparableRight.Count && comparableLeft.All(x =>
            comparableRight.TryGetValue(x.Key, out var value) && Math.Abs(x.Value - value) < 0.01);
    }

    public async Task<IReadOnlyList<QuotaHistoryPoint>> GetUsageHistoryAsync(
        Guid? profileId = null,
        AccountProvider? provider = null,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(withUsage: true, cancellationToken);
        var query = new System.Text.StringBuilder("""
            SELECT p.id, p.display_name, p.provider, p.color,
                   k.name, k.window_seconds, w.percent_left, w.reset_at, s.fetched_at, w.source
            FROM usage.windows w
            INNER JOIN usage.kinds k ON k.id = w.kind_id
            INNER JOIN usage.snapshots s ON s.id = w.snapshot_id
            INNER JOIN usage.accounts a ON a.uid = s.uid
            INNER JOIN profiles p ON p.id = a.profile_id
            WHERE w.percent_left IS NOT NULL
            """);

        if (profileId.HasValue) query.Append(" AND p.id = $profileId");
        if (provider.HasValue) query.Append(" AND p.provider = $provider");
        if (from.HasValue) query.Append(" AND s.fetched_at >= $from");
        if (to.HasValue) query.Append(" AND s.fetched_at <= $to");

        query.Append(" ORDER BY s.fetched_at ASC, w.id ASC");

        var command = connection.CreateCommand();
        command.CommandText = query.ToString();
        if (profileId.HasValue) Add(command, "$profileId", profileId.Value.ToString());
        if (provider.HasValue) Add(command, "$provider", provider.Value.ToString());
        if (from.HasValue) Add(command, "$from", ToUnix(from.Value));
        if (to.HasValue) Add(command, "$to", ToUnix(to.Value));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<QuotaHistoryPoint>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var pId = Guid.Parse(reader.GetString(0));
            var name = reader.GetString(1);
            var prov = Enum.TryParse<AccountProvider>(reader.GetString(2), out var pr) ? pr : AccountProvider.Codex;
            var color = reader.GetString(3);
            var kind = reader.GetString(4);
            var winSec = reader.IsDBNull(5) ? null : (double?)reader.GetDouble(5);
            var pct = reader.GetDouble(6);
            var resetAt = FromUnixNullable(reader, 7);
            var fetched = FromUnix(reader.GetInt64(8));
            var source = reader.IsDBNull(9) ? QuotaSource.Automatic : (QuotaSource)reader.GetInt32(9);

            list.Add(new QuotaHistoryPoint(pId, name, prov, color, kind, winSec, pct, resetAt, fetched, source));
        }
        return list;
    }

    public Task AddHistoryAsync(string eventType, Guid? profileId, string message, bool success, CancellationToken cancellationToken = default) =>
        AddHistoryAsync(eventType, profileId, message, success, null, cancellationToken);

    public async Task AddHistoryAsync(string eventType, Guid? profileId, string message, bool success, DateTimeOffset? occurredAt, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(withUsage: true, cancellationToken);
        long? uid = profileId is null ? null : await AccountUidAsync(connection, null, profileId.Value, cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO usage.hist(occurred_at,event_type,uid,message,success) VALUES($at,$type,$uid,$message,$success)";
        Add(command, "$at", ToUnix(occurredAt ?? DateTimeOffset.UtcNow)); Add(command, "$type", eventType); Add(command, "$uid", (object?)uid);
        Add(command, "$message", message); Add(command, "$success", success ? 1 : 0);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<HistoryEntry>> GetHistoryAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(withUsage: true, cancellationToken); var command = connection.CreateCommand();
        command.CommandText = "SELECT h.id,h.occurred_at,h.event_type,a.profile_id,h.message,h.success FROM usage.hist h LEFT JOIN usage.accounts a ON a.uid=h.uid ORDER BY h.id DESC LIMIT $limit";
        Add(command, "$limit", Math.Clamp(limit, 1, 1000));
        await using var r = await command.ExecuteReaderAsync(cancellationToken); var list = new List<HistoryEntry>();
        while (await r.ReadAsync(cancellationToken)) list.Add(new HistoryEntry(r.GetInt64(0), FromUnix(r.GetInt64(1)), r.GetString(2), r.IsDBNull(3) ? null : Guid.Parse(r.GetString(3)), r.GetString(4), r.GetInt32(5) == 1));
        return list;
    }

    public async Task ClearHistoryAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(withUsage: true, cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM usage.hist";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ClearUsageHistoryAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(withUsage: true, cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM usage.windows;
            DELETE FROM usage.snapshots;
            DELETE FROM usage.accounts;
            DELETE FROM usage.messages;
            DELETE FROM usage.kinds;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        Interlocked.Increment(ref _usageHistoryVersion);
    }

    public async Task VacuumDatabaseAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(withUsage: true, cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "VACUUM; VACUUM usage;";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<string> CheckIntegrityAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(withUsage: true, cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check; PRAGMA usage.integrity_check;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var results = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(reader.GetString(0));
        }
        if (await reader.NextResultAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                results.Add(reader.GetString(0));
            }
        }
        return results.All(r => r.Equals("ok", StringComparison.OrdinalIgnoreCase))
            ? "OK"
            : string.Join("; ", results);
    }

    public async Task<AppSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken); var command = connection.CreateCommand(); command.CommandText = "SELECT key,value FROM settings";
        await using var r = await command.ExecuteReaderAsync(cancellationToken); var values = new Dictionary<string, string>(); while (await r.ReadAsync(cancellationToken)) values[r.GetString(0)] = r.GetString(1);
        int.TryParse(values.GetValueOrDefault("auto_failover_threshold", "5"), out var threshold);
        int.TryParse(values.GetValueOrDefault("auto_refresh_interval_minutes", "5"), out var refreshInterval);
        if (refreshInterval <= 0) refreshInterval = 5;
        double.TryParse(values.GetValueOrDefault("window_width", "1120"), NumberStyles.Float, CultureInfo.InvariantCulture, out var windowWidth);
        double.TryParse(values.GetValueOrDefault("window_height", "760"), NumberStyles.Float, CultureInfo.InvariantCulture, out var windowHeight);
        if (windowWidth < 920) windowWidth = 1120;
        if (windowHeight < 620) windowHeight = 760;
        return new AppSettings(
            values.GetValueOrDefault("codex_home", paths.CodexHome),
            values.GetValueOrDefault("theme", "System"),
            values.GetValueOrDefault("launch_after_switch", "true") == "true",
            values.GetValueOrDefault("account_view", "Auto"),
            AccountSortModes.Normalize(values.GetValueOrDefault("account_sort")),
            values.GetValueOrDefault("language", "en-US"),
            values.GetValueOrDefault("tray_show_codex", "true") == "true",
            values.GetValueOrDefault("tray_show_claude", "true") == "true",
            values.GetValueOrDefault("tray_show_antigravity", "true") == "true",
            values.GetValueOrDefault("tray_antigravity_show_gemini", "true") == "true",
            values.GetValueOrDefault("tray_antigravity_show_claude", "false") == "true",
            values.GetValueOrDefault("auto_failover_enabled", "false") == "true",
            values.GetValueOrDefault("auto_failover_policy", "SmartHighestQuota"),
            threshold <= 0 ? 5 : threshold,
            values.GetValueOrDefault("auto_failover_codex", "true") == "true",
            values.GetValueOrDefault("auto_failover_claude", "true") == "true",
            values.GetValueOrDefault("auto_failover_antigravity", "true") == "true",
            values.GetValueOrDefault("auto_refresh_enabled", "true") == "true",
            refreshInterval,
            values.GetValueOrDefault("start_with_windows", "false") == "true",
            values.GetValueOrDefault("start_minimized_to_tray", "false") == "true",
            // Version 1.0.0 wrote a tray default without asking the user.
            values.GetValueOrDefault("window_close_action") switch
            {
                nameof(WindowCloseAction.MinimizeToTray) => WindowCloseAction.MinimizeToTray,
                nameof(WindowCloseAction.Quit) => WindowCloseAction.Quit,
                _ => WindowCloseAction.Ask
            },
            values.GetValueOrDefault("show_full_email_addresses", "false") == "true",
            values.GetValueOrDefault("analytics_range", "24h"),
            values.GetValueOrDefault("analytics_provider", "all"),
            values.GetValueOrDefault("analytics_account", "All"),
            values.GetValueOrDefault("analytics_windows", ""),
            values.GetValueOrDefault("quiet_hours_enabled", "false") == "true",
            values.GetValueOrDefault("quiet_hours_start", "23:00"),
            values.GetValueOrDefault("quiet_hours_end", "08:00"),
            values.GetValueOrDefault("quiet_hours_allow_critical", "false") == "true",
            values.GetValueOrDefault("continue_conversation_after_failover", "false") == "true",
            values.GetValueOrDefault("continue_conversation_codex", "true") == "true",
            values.GetValueOrDefault("continue_conversation_claude", "true") == "true",
            values.GetValueOrDefault("continue_conversation_antigravity", "false") == "true",
            values.GetValueOrDefault("continue_conversation_prompt", "Continue from where we left off."),
            windowWidth,
            windowHeight,
            values.GetValueOrDefault("track_codex", "true") == "true",
            values.GetValueOrDefault("track_claude", "true") == "true",
            values.GetValueOrDefault("track_antigravity", "true") == "true",
            values.GetValueOrDefault("desktop_notify_scheduled_reset", "false") == "true",
            values.GetValueOrDefault("desktop_notify_unscheduled_reset", "true") == "true",
            values.GetValueOrDefault("desktop_notify_reset_credit", "true") == "true",
            values.GetValueOrDefault("desktop_notify_scheduled_reset_weekly", "false") == "true",
            values.GetValueOrDefault("desktop_notify_unscheduled_reset_weekly", "true") == "true",
            values.GetValueOrDefault("auto_track_new_accounts", "true") == "true",
            values.GetValueOrDefault("show_skydive_limits") == "true");
    }

    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken); await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var (key, value) in new[] {
            ("codex_home", settings.CodexHome),
            ("theme", settings.Theme),
            ("launch_after_switch", settings.LaunchCodexAfterSwitch ? "true" : "false"),
            ("account_view", settings.AccountView),
            ("account_sort", settings.AccountSort),
            ("language", settings.Language),
            ("tray_show_codex", settings.TrayShowCodex ? "true" : "false"),
            ("tray_show_claude", settings.TrayShowClaude ? "true" : "false"),
            ("tray_show_antigravity", settings.TrayShowAntigravity ? "true" : "false"),
            ("tray_antigravity_show_gemini", settings.TrayAntigravityShowGemini ? "true" : "false"),
            ("tray_antigravity_show_claude", settings.TrayAntigravityShowClaude ? "true" : "false"),
            ("auto_failover_enabled", settings.AutoFailoverEnabled ? "true" : "false"),
            ("auto_failover_policy", settings.AutoFailoverPolicy),
            ("auto_failover_threshold", settings.AutoFailoverThreshold.ToString()),
            ("auto_failover_codex", settings.AutoFailoverCodex ? "true" : "false"),
            ("auto_failover_claude", settings.AutoFailoverClaude ? "true" : "false"),
            ("auto_failover_antigravity", settings.AutoFailoverAntigravity ? "true" : "false"),
            ("auto_refresh_enabled", settings.AutoRefreshEnabled ? "true" : "false"),
            ("auto_refresh_interval_minutes", settings.AutoRefreshIntervalMinutes.ToString()),
            ("start_with_windows", settings.StartWithWindows ? "true" : "false"),
            ("start_minimized_to_tray", settings.StartMinimizedToTray ? "true" : "false"),
            ("window_close_action", settings.CloseAction.ToString()),
            ("show_full_email_addresses", settings.ShowFullEmailAddresses ? "true" : "false"),
            ("analytics_range", settings.AnalyticsRange),
            ("analytics_provider", settings.AnalyticsProvider),
            ("analytics_account", settings.AnalyticsAccount),
            ("analytics_windows", settings.AnalyticsWindows),
            ("quiet_hours_enabled", settings.QuietHoursEnabled ? "true" : "false"),
            ("quiet_hours_start", settings.QuietHoursStart),
            ("quiet_hours_end", settings.QuietHoursEnd),
            ("quiet_hours_allow_critical", settings.QuietHoursAllowCritical ? "true" : "false"),
            ("continue_conversation_after_failover", settings.ContinueConversationAfterFailover ? "true" : "false"),
            ("continue_conversation_codex", settings.ContinueConversationCodex ? "true" : "false"),
            ("continue_conversation_claude", settings.ContinueConversationClaude ? "true" : "false"),
            ("continue_conversation_antigravity", settings.ContinueConversationAntigravity ? "true" : "false"),
            ("continue_conversation_prompt", settings.ContinueConversationPrompt ?? "Continue from where we left off."),
            ("window_width", settings.WindowWidth.ToString(CultureInfo.InvariantCulture)),
            ("window_height", settings.WindowHeight.ToString(CultureInfo.InvariantCulture)),
            ("track_codex", settings.TrackCodex ? "true" : "false"),
            ("track_claude", settings.TrackClaude ? "true" : "false"),
            ("track_antigravity", settings.TrackAntigravity ? "true" : "false"),
            ("auto_track_new_accounts", settings.AutoTrackNewAccounts ? "true" : "false"),
            ("show_skydive_limits", settings.ShowSkydiveLimits ? "true" : "false"),
            ("desktop_notify_scheduled_reset", settings.DesktopNotifyScheduledReset ? "true" : "false"),
            ("desktop_notify_unscheduled_reset", settings.DesktopNotifyUnscheduledReset ? "true" : "false"),
            ("desktop_notify_reset_credit", settings.DesktopNotifyResetCredit ? "true" : "false"),
            ("desktop_notify_scheduled_reset_weekly", settings.DesktopNotifyScheduledResetWeekly ? "true" : "false"),
            ("desktop_notify_unscheduled_reset_weekly", settings.DesktopNotifyUnscheduledResetWeekly ? "true" : "false")
        })
        { var c = connection.CreateCommand(); c.Transaction = (SqliteTransaction)transaction; c.CommandText = "INSERT INTO settings(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v"; Add(c, "$k", key); Add(c, "$v", value ?? ""); await c.ExecuteNonQueryAsync(cancellationToken); }
        await transaction.CommitAsync(cancellationToken);
    }

    private static string Prefix(AccountProvider provider) => provider switch
    {
        AccountProvider.Codex => "co",
        AccountProvider.Claude => "cl",
        AccountProvider.Antigravity => "ag",
        _ => "ac"
    };

    private static async Task<long?> AccountUidAsync(SqliteConnection c, SqliteTransaction? tx, Guid profileId, CancellationToken ct)
    {
        var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "SELECT uid FROM usage.accounts WHERE profile_id=$pid";
        Add(cmd, "$pid", profileId.ToString());
        return await cmd.ExecuteScalarAsync(ct) is long uid ? uid : null;
    }

    // Get-or-create the compact account row (assigning the next monotonic per-provider code).
    private static async Task<long> EnsureAccountAsync(SqliteConnection c, SqliteTransaction tx, Guid profileId, CancellationToken ct)
    {
        if (await AccountUidAsync(c, tx, profileId, ct) is long existing) return existing;

        var provCmd = c.CreateCommand(); provCmd.Transaction = tx; provCmd.CommandText = "SELECT provider FROM main.profiles WHERE id=$id"; Add(provCmd, "$id", profileId.ToString());
        var prov = await provCmd.ExecuteScalarAsync(ct) as string;
        var prefix = prov is not null && Enum.TryParse<AccountProvider>(prov, true, out var p) ? Prefix(p) : "ac";

        var nextCmd = c.CreateCommand(); nextCmd.Transaction = tx; nextCmd.CommandText = "SELECT next FROM usage.code_seq WHERE prefix=$p"; Add(nextCmd, "$p", prefix);
        var n = await nextCmd.ExecuteScalarAsync(ct) is long v ? v : 1;
        var seq = c.CreateCommand(); seq.Transaction = tx; seq.CommandText = "INSERT INTO usage.code_seq(prefix,next) VALUES($p,$n) ON CONFLICT(prefix) DO UPDATE SET next=$n";
        Add(seq, "$p", prefix); Add(seq, "$n", n + 1); await seq.ExecuteNonQueryAsync(ct);

        var ins = c.CreateCommand(); ins.Transaction = tx;
        ins.CommandText = "INSERT INTO usage.accounts(profile_id,code,plan) VALUES($pid,$code,''); SELECT last_insert_rowid();";
        Add(ins, "$pid", profileId.ToString()); Add(ins, "$code", prefix + n);
        return (long)(await ins.ExecuteScalarAsync(ct))!;
    }

    // Intern a status string; returns its id (null for empty).
    private static async Task<long?> EnsureMessageAsync(SqliteConnection c, SqliteTransaction tx, string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var ins = c.CreateCommand(); ins.Transaction = tx; ins.CommandText = "INSERT OR IGNORE INTO usage.messages(text) VALUES($t)"; Add(ins, "$t", text);
        await ins.ExecuteNonQueryAsync(ct);
        var sel = c.CreateCommand(); sel.Transaction = tx; sel.CommandText = "SELECT id FROM usage.messages WHERE text=$t"; Add(sel, "$t", text);
        return (long?)(await sel.ExecuteScalarAsync(ct));
    }

    private async Task<AccountProfile?> SingleAsync(string sql, (string, object) parameter, CancellationToken ct)
    { await using var c = await OpenAsync(ct); var cmd = c.CreateCommand(); cmd.CommandText = sql; Add(cmd, parameter.Item1, parameter.Item2); await using var r = await cmd.ExecuteReaderAsync(ct); return await r.ReadAsync(ct) ? ReadProfile(r) : null; }
    private Task<SqliteConnection> OpenAsync(CancellationToken ct) => OpenAsync(false, ct);
    // withUsage attaches the separate usage.db as schema "usage"; usage/history tables are only
    // referenced through that schema, so account-only operations never open the usage file at all.
    private async Task<SqliteConnection> OpenAsync(bool withUsage, CancellationToken ct)
    {
        var c = new SqliteConnection(ConnectionString);
        await c.OpenAsync(ct);
        if (withUsage)
        {
            var usagePath = paths.UsageDatabase.Replace("'", "''");
            var attach = c.CreateCommand();
            attach.CommandText = $"ATTACH DATABASE '{usagePath}' AS usage; PRAGMA usage.journal_mode=WAL;";
            await attach.ExecuteNonQueryAsync(ct);
        }
        return c;
    }
    private static async Task EnsureColumnAsync(SqliteConnection connection, string table, string column, string declaration, CancellationToken ct, string schema = "main")
    {
        var check = connection.CreateCommand(); check.CommandText = $"PRAGMA {schema}.table_info({table})";
        await using var reader = await check.ExecuteReaderAsync(ct); var exists = false;
        while (await reader.ReadAsync(ct)) if (reader.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
        await reader.DisposeAsync();
        if (!exists) { var alter = connection.CreateCommand(); alter.CommandText = $"ALTER TABLE {schema}.{table} ADD COLUMN {column} {declaration}"; await alter.ExecuteNonQueryAsync(ct); }
    }
    private static async Task<bool> TableExistsAsync(SqliteConnection c, string schema, string table, CancellationToken ct)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM {schema}.sqlite_master WHERE type='table' AND name=$n LIMIT 1";
        cmd.Parameters.AddWithValue("$n", table);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }
    private static async Task<bool> ColumnExistsAsync(SqliteConnection c, string schema, string table, string column, CancellationToken ct)
    {
        if (!await TableExistsAsync(c, schema, table, ct)) return false;
        var cmd = c.CreateCommand(); cmd.CommandText = $"PRAGMA {schema}.table_info({table})";
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) if (r.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
    // Intern a quota-window name (and its constant window_seconds); returns its kind id.
    private static async Task<long> EnsureKindAsync(SqliteConnection c, SqliteTransaction tx, string name, double? windowSeconds, CancellationToken ct)
    {
        var ins = c.CreateCommand(); ins.Transaction = tx; ins.CommandText = "INSERT OR IGNORE INTO usage.kinds(name,window_seconds) VALUES($n,$s)";
        Add(ins, "$n", name); Add(ins, "$s", (object?)windowSeconds); await ins.ExecuteNonQueryAsync(ct);
        if (windowSeconds is not null)
        {
            var upd = c.CreateCommand(); upd.Transaction = tx; upd.CommandText = "UPDATE usage.kinds SET window_seconds=$s WHERE name=$n AND window_seconds IS NULL";
            Add(upd, "$n", name); Add(upd, "$s", windowSeconds); await upd.ExecuteNonQueryAsync(ct);
        }
        var sel = c.CreateCommand(); sel.Transaction = tx; sel.CommandText = "SELECT id FROM usage.kinds WHERE name=$n"; Add(sel, "$n", name);
        return (long)(await sel.ExecuteScalarAsync(ct))!;
    }
    private static void Add(SqliteCommand command, string name, object? value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    private static long ToUnix(DateTimeOffset value) => value.ToUnixTimeSeconds();
    private static long? ToUnixNullable(DateTimeOffset? value) => value?.ToUnixTimeSeconds();
    private static DateTimeOffset FromUnix(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds);
    private static DateTimeOffset? FromUnixNullable(SqliteDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : FromUnix(r.GetInt64(ordinal));
    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    private static DateTimeOffset? ParseNullable(SqliteDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : Parse(r.GetString(ordinal));
    private static AccountProfile ReadProfile(SqliteDataReader r)
    {
        var isPaused = false;
        try
        {
            var isPausedOrd = r.GetOrdinal("is_paused");
            if (isPausedOrd >= 0 && !r.IsDBNull(isPausedOrd))
                isPaused = r.GetInt32(isPausedOrd) == 1;
        }
        catch { }

        return new AccountProfile(
            Guid.Parse(r.GetString(r.GetOrdinal("id"))),
            r.GetString(r.GetOrdinal("display_name")),
            r.GetString(r.GetOrdinal("email")),
            r.GetString(r.GetOrdinal("note")),
            r.GetString(r.GetOrdinal("color")),
            r.GetString(r.GetOrdinal("fingerprint")),
            (AccountStatus)r.GetInt32(r.GetOrdinal("status")),
            r.GetInt32(r.GetOrdinal("is_active")) == 1,
            Parse(r.GetString(r.GetOrdinal("created_at"))),
            ParseNullable(r, r.GetOrdinal("last_used_at")),
            Parse(r.GetString(r.GetOrdinal("updated_at"))),
            Enum.TryParse<AccountProvider>(r.GetString(r.GetOrdinal("provider")), true, out var provider) ? provider : AccountProvider.Codex,
            isPaused);
    }
}
