using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSwitcher.Core;
using Microsoft.Data.Sqlite;

namespace AgentSwitcher.Infrastructure;

public sealed record TelegramProfile(
    string Key, long ChatId, string Name, bool IsPrimary, bool AlertsEnabled,
    NotificationEventType Events, int StatusHours, DateTimeOffset? LastStatusAt, Guid[]? Accounts)
{
    public bool Follows(Guid? account) => Accounts is null || account is { } id && Accounts.Contains(id);

    public NotificationChannelSettings DeliverySettings => new(NotificationChannelKind.Telegram,
        AlertsEnabled, ChatId.ToString(CultureInfo.InvariantCulture), Events,
        IsVerified: true, StatusIntervalHours: StatusHours, LastStatusAt: LastStatusAt);
}

public sealed class TelegramProfiles(AppPaths paths)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await OpenAsync(cancellationToken);
        using var command = Command(db, """
            CREATE TABLE IF NOT EXISTS telegram_profiles (
              bot TEXT NOT NULL, chat_id INTEGER NOT NULL, profile_key TEXT NOT NULL, name TEXT NOT NULL,
              is_primary INTEGER NOT NULL, alerts INTEGER NOT NULL, events INTEGER NOT NULL,
              status_hours INTEGER NOT NULL, last_status_at TEXT NULL, accounts TEXT NULL,
              PRIMARY KEY(bot, chat_id));
            CREATE TABLE IF NOT EXISTS telegram_invites (
              bot TEXT NOT NULL, digest TEXT NOT NULL, expires_at INTEGER NOT NULL, PRIMARY KEY(bot,digest));
            """);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static string BotKey(string token)
    {
        var colon = token.IndexOf(':');
        return colon > 0 && long.TryParse(token.AsSpan(0, colon), out var id)
            ? id.ToString(CultureInfo.InvariantCulture)
            : Hash(token);
    }

    public async Task<string> CreateInviteAsync(string bot, CancellationToken cancellationToken = default)
    {
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        await using var db = await OpenAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        using var command = Command(db, """
            DELETE FROM telegram_invites WHERE expires_at <= $now;
            INSERT INTO telegram_invites(bot,digest,expires_at) VALUES($bot,$digest,$expiry);
            """, ("$bot", bot), ("$digest", Hash(code)), ("$now", now.ToUnixTimeSeconds()), ("$expiry", now.AddMinutes(10).ToUnixTimeSeconds()));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return code;
    }

    public async Task<bool> AcceptInviteAsync(string bot, string code, long chatId, string name, CancellationToken cancellationToken)
    {
        if (chatId <= 0 || code.Length != 24 || !code.All(Uri.IsHexDigit)) return false;
        await using var db = await OpenAsync(cancellationToken);
        using var tx = db.BeginTransaction();
        using var consume = Command(db, "DELETE FROM telegram_invites WHERE bot=$bot AND digest=$digest AND expires_at>$now",
            ("$bot", bot), ("$digest", Hash(code.ToUpperInvariant())), ("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        consume.Transaction = tx;
        if (await consume.ExecuteNonQueryAsync(cancellationToken) == 0) return false;
        using var add = Command(db, """
            INSERT INTO telegram_profiles(bot,chat_id,profile_key,name,is_primary,alerts,events,status_hours)
            VALUES($bot,$chat,$key,$name,0,1,$events,0)
            ON CONFLICT(bot,chat_id) DO NOTHING
            """, ("$bot", bot), ("$chat", chatId), ("$key", Guid.NewGuid().ToString("N")),
            ("$name", name), ("$events", (long)NotificationChannelSettings.DefaultEvents));
        add.Transaction = tx;
        if (await add.ExecuteNonQueryAsync(cancellationToken) == 0) return false;
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<TelegramProfile>> GetAsync(string bot, NotificationChannelSettings primary, CancellationToken cancellationToken)
    {
        if (!primary.IsVerified) return [];
        await using var db = await OpenAsync(cancellationToken);
        using var command = Command(db, """
            SELECT profile_key,chat_id,name,is_primary,alerts,events,status_hours,last_status_at,accounts
            FROM telegram_profiles WHERE bot=$bot ORDER BY name,chat_id
            """, ("$bot", bot));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var profiles = new List<TelegramProfile>();
        long.TryParse(primary.Destination, CultureInfo.InvariantCulture, out var primaryId);
        Guid[]? primaryAccounts = null;
        while (await reader.ReadAsync(cancellationToken))
        {
            var profile = new TelegramProfile(reader.GetString(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetBoolean(3), reader.GetBoolean(4), (NotificationEventType)reader.GetInt64(5),
                reader.GetInt32(6), reader.IsDBNull(7) ? null : DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture),
                reader.IsDBNull(8) ? null : JsonSerializer.Deserialize<Guid[]>(reader.GetString(8)));
            if (profile.ChatId == primaryId) primaryAccounts = profile.Accounts;
            else if (!profile.IsPrimary) profiles.Add(profile);
        }

        // Existing groups/channels can still receive scheduled reports and events.
        if (primaryId != 0)
            profiles.Insert(0, new TelegramProfile($"primary:{bot}:{primaryId}", primaryId, "", true, primary.Enabled,
                primary.EnabledEvents, primary.StatusIntervalHours, primary.LastStatusAt, primaryAccounts));
        return profiles;
    }

    public async Task SetAccountsAsync(string bot, TelegramProfile profile, Guid[]? accounts, CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken);
        var json = accounts is null ? null : JsonSerializer.Serialize(accounts);
        using var command = profile.IsPrimary
            ? Command(db, """
                INSERT INTO telegram_profiles(bot,chat_id,profile_key,name,is_primary,alerts,events,status_hours,accounts)
                VALUES($bot,$chat,$key,'',1,0,0,0,$accounts)
                ON CONFLICT(bot,chat_id) DO UPDATE SET accounts=$accounts, is_primary=1
                """, ("$bot", bot), ("$chat", profile.ChatId), ("$key", profile.Key), ("$accounts", json))
            : Command(db, "UPDATE telegram_profiles SET accounts=$accounts WHERE bot=$bot AND profile_key=$key",
                ("$bot", bot), ("$key", profile.Key), ("$accounts", json));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetPreferencesAsync(string bot, TelegramProfile profile, CancellationToken cancellationToken,
        bool? alerts = null, int? hours = null, NotificationEventType eventType = NotificationEventType.None, bool enableEvent = false)
    {
        await using var db = await OpenAsync(cancellationToken);
        var mask = (long)eventType;
        var set = enableEvent ? mask : 0;
        var keep = enableEvent ? -1 : ~mask;
        using var command = profile.IsPrimary
            ? Command(db, """
                UPDATE notification_settings SET enabled=COALESCE($alerts,enabled), enabled_events=(enabled_events & $keep) | $set,
                  last_status_at=CASE WHEN status_interval_hours <> $hours THEN NULL ELSE last_status_at END,
                  status_interval_hours=COALESCE($hours,status_interval_hours)
                WHERE channel=$channel AND CAST(destination AS INTEGER)=$chat AND is_verified=1
                """, ("$channel", (int)NotificationChannelKind.Telegram),
                ("$chat", profile.ChatId), ("$alerts", alerts), ("$keep", keep), ("$set", set), ("$hours", hours))
            : Command(db, """
                UPDATE telegram_profiles SET alerts=COALESCE($alerts,alerts), events=(events & $keep) | $set,
                  last_status_at=CASE WHEN status_hours <> $hours THEN NULL ELSE last_status_at END,
                  status_hours=COALESCE($hours,status_hours)
                WHERE bot=$bot AND profile_key=$key
                """, ("$bot", bot), ("$key", profile.Key),
                ("$alerts", alerts), ("$keep", keep), ("$set", set), ("$hours", hours));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task MarkStatusSentAsync(string bot, TelegramProfile profile, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken);
        using var command = profile.IsPrimary
            ? Command(db, """
                UPDATE notification_settings SET last_status_at=$at
                WHERE channel=$channel AND CAST(destination AS INTEGER)=$chat AND status_interval_hours=$hours
                """, ("$channel", (int)NotificationChannelKind.Telegram),
                ("$chat", profile.ChatId), ("$at", at.ToString("O")), ("$hours", profile.StatusHours))
            : Command(db, "UPDATE telegram_profiles SET last_status_at=$at WHERE bot=$bot AND profile_key=$key AND status_hours=$hours",
                ("$bot", bot), ("$key", profile.Key), ("$at", at.ToString("O")), ("$hours", profile.StatusHours));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RevokeAsync(string bot, string key, CancellationToken cancellationToken = default)
    {
        await using var db = await OpenAsync(cancellationToken);
        using var command = Command(db, "DELETE FROM telegram_profiles WHERE bot=$bot AND profile_key=$key AND is_primary=0",
            ("$bot", bot), ("$key", key));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        paths.EnsureDirectories();
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database, Pooling = false }.ToString());
        await db.OpenAsync(cancellationToken);
        return db;
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
