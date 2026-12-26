using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSwitcher.Core;
using Microsoft.Data.Sqlite;

namespace AgentSwitcher.Infrastructure;

public sealed class SqliteNotificationSettingsRepository(AppPaths paths) : INotificationSettingsRepository
{
    // Bumped when new event types are added, so channels saved earlier get sensible values for
    // them instead of silently missing them (unchecked options look identical to "off by choice").
    private const int EventsVersion = 1;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        paths.EnsureDirectories();
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS notification_settings (
              channel INTEGER PRIMARY KEY,
              enabled INTEGER NOT NULL DEFAULT 0,
              destination TEXT NOT NULL DEFAULT '',
              enabled_events INTEGER NOT NULL,
              discord_mode INTEGER NOT NULL DEFAULT 0,
              is_verified INTEGER NOT NULL DEFAULT 0,
              last_success_at TEXT NULL,
              last_error TEXT NOT NULL DEFAULT '');
            CREATE TABLE IF NOT EXISTS notification_delivery (
              channel INTEGER NOT NULL,
              dedupe_key TEXT NOT NULL,
              success INTEGER NOT NULL,
              attempted_at TEXT NOT NULL,
              status_code INTEGER NULL,
              message TEXT NOT NULL DEFAULT '',
              PRIMARY KEY(channel, dedupe_key));
            CREATE TABLE IF NOT EXISTS notification_outbox (
              channel INTEGER NOT NULL,
              dedupe_key TEXT NOT NULL,
              event_json TEXT NOT NULL,
              created_at TEXT NOT NULL,
              completed INTEGER NOT NULL DEFAULT 0,
              retryable INTEGER NOT NULL DEFAULT 1,
              PRIMARY KEY(channel, dedupe_key));
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        try
        {
            var migrate = connection.CreateCommand();
            migrate.CommandText = "ALTER TABLE notification_settings ADD COLUMN is_verified INTEGER NOT NULL DEFAULT 0";
            await migrate.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase)) { }
        try
        {
            var migrate = connection.CreateCommand();
            migrate.CommandText = "ALTER TABLE notification_settings ADD COLUMN status_interval_hours INTEGER NOT NULL DEFAULT 0";
            await migrate.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase)) { }
        try
        {
            var migrate = connection.CreateCommand();
            migrate.CommandText = "ALTER TABLE notification_settings ADD COLUMN last_status_at TEXT NULL";
            await migrate.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase)) { }
        try
        {
            var migrate = connection.CreateCommand();
            migrate.CommandText = "ALTER TABLE notification_settings ADD COLUMN events_version INTEGER NOT NULL DEFAULT 0";
            await migrate.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase)) { }
        await UpgradeEnabledEventsAsync(connection, cancellationToken);
    }

    // v1: resets were split into 5-hour and weekly. A channel that had a reset type enabled gets
    // its weekly counterpart too (the old option covered both); a channel saved before resets
    // existed at all gets the default reset alerts.
    private static async Task UpgradeEnabledEventsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        const long allResets = (long)(NotificationEventType.ScheduledReset | NotificationEventType.UnscheduledReset |
            NotificationEventType.ResetCreditAvailable | NotificationEventType.ScheduledResetWeekly | NotificationEventType.UnscheduledResetWeekly);
        const long defaultResets = (long)(NotificationEventType.UnscheduledReset | NotificationEventType.UnscheduledResetWeekly |
            NotificationEventType.ResetCreditAvailable);
        var select = connection.CreateCommand();
        select.CommandText = "SELECT channel, enabled_events FROM notification_settings WHERE events_version < $version";
        select.Parameters.AddWithValue("$version", EventsVersion);
        var rows = new List<(long Channel, long Events)>();
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) rows.Add((reader.GetInt64(0), reader.GetInt64(1)));

        foreach (var (channel, stored) in rows)
        {
            var events = (NotificationEventType)stored;
            if (((long)events & allResets) == 0)
                events |= (NotificationEventType)defaultResets;
            if (events.HasFlag(NotificationEventType.UnscheduledReset)) events |= NotificationEventType.UnscheduledResetWeekly;
            if (events.HasFlag(NotificationEventType.ScheduledReset)) events |= NotificationEventType.ScheduledResetWeekly;
            var update = connection.CreateCommand();
            update.CommandText = "UPDATE notification_settings SET enabled_events=$events, events_version=$version WHERE channel=$channel";
            update.Parameters.AddWithValue("$events", (long)events);
            update.Parameters.AddWithValue("$version", EventsVersion);
            update.Parameters.AddWithValue("$channel", channel);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task<NotificationChannelSettings> GetAsync(NotificationChannelKind channel, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT enabled,destination,enabled_events,discord_mode,last_success_at,last_error,is_verified,status_interval_hours,last_status_at FROM notification_settings WHERE channel=$channel";
        command.Parameters.AddWithValue("$channel", (int)channel);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return NotificationChannelSettings.Default(channel);
        return new NotificationChannelSettings(
            channel,
            reader.GetInt32(0) == 1,
            reader.GetString(1),
            (NotificationEventType)reader.GetInt64(2),
            (DiscordDeliveryMode)reader.GetInt32(3),
            reader.IsDBNull(4) ? null : DateTimeOffset.Parse(reader.GetString(4)),
            reader.GetString(5),
            reader.GetInt32(6) == 1,
            false,
            reader.FieldCount > 7 && !reader.IsDBNull(7) ? reader.GetInt32(7) : 0,
            reader.FieldCount > 8 && !reader.IsDBNull(8) ? DateTimeOffset.Parse(reader.GetString(8)) : null);
    }

    public async Task<IReadOnlyList<NotificationChannelSettings>> GetAllAsync(CancellationToken cancellationToken = default) =>
        [await GetAsync(NotificationChannelKind.Telegram, cancellationToken), await GetAsync(NotificationChannelKind.Discord, cancellationToken)];

    public async Task SaveAsync(NotificationChannelSettings settings, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO notification_settings(channel,enabled,destination,enabled_events,discord_mode,last_success_at,last_error,is_verified,status_interval_hours,last_status_at,events_version)
            VALUES($channel,$enabled,$destination,$events,$mode,$success,$error,$verified,$status_interval,$last_status,$events_version)
            ON CONFLICT(channel) DO UPDATE SET enabled=$enabled,destination=$destination,enabled_events=$events,
              discord_mode=$mode,last_success_at=COALESCE($success,last_success_at),last_error=$error,is_verified=$verified,
              last_status_at=CASE WHEN destination <> $destination OR status_interval_hours <> $status_interval
                THEN $last_status ELSE COALESCE($last_status,last_status_at) END,
              status_interval_hours=$status_interval,events_version=$events_version
            """;
        command.Parameters.AddWithValue("$channel", (int)settings.Channel);
        command.Parameters.AddWithValue("$enabled", settings.Enabled ? 1 : 0);
        command.Parameters.AddWithValue("$destination", settings.Destination.Trim());
        command.Parameters.AddWithValue("$events", (long)settings.EnabledEvents);
        command.Parameters.AddWithValue("$mode", (int)settings.DiscordMode);
        command.Parameters.AddWithValue("$success", (object?)settings.LastSuccessfulDeliveryAt?.ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", Clean(settings.LastError));
        command.Parameters.AddWithValue("$verified", settings.IsVerified ? 1 : 0);
        command.Parameters.AddWithValue("$status_interval", settings.StatusIntervalHours);
        command.Parameters.AddWithValue("$last_status", (object?)settings.LastStatusAt?.ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$events_version", EventsVersion);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> WasDeliveredAsync(NotificationChannelKind channel, string dedupeKey, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT success FROM notification_delivery WHERE channel=$channel AND dedupe_key=$key";
        command.Parameters.AddWithValue("$channel", (int)channel);
        command.Parameters.AddWithValue("$key", dedupeKey);
        return await command.ExecuteScalarAsync(cancellationToken) is long value && value == 1;
    }

    public async Task EnqueueAsync(NotificationChannelKind channel, NotificationEvent notification, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO notification_outbox(channel,dedupe_key,event_json,created_at,completed,retryable)
            VALUES($channel,$key,$json,$at,0,1) ON CONFLICT(channel,dedupe_key) DO NOTHING
            """;
        command.Parameters.AddWithValue("$channel", (int)channel);
        command.Parameters.AddWithValue("$key", notification.DedupeKey);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(notification));
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<NotificationOutboxItem>> GetPendingAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT channel,event_json FROM notification_outbox WHERE completed=0 AND retryable=1 ORDER BY created_at LIMIT 100";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<NotificationOutboxItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var notification = JsonSerializer.Deserialize<NotificationEvent>(reader.GetString(1));
            if (notification is not null) result.Add(new((NotificationChannelKind)reader.GetInt32(0), notification));
        }
        return result;
    }

    public async Task CompleteOutboxAsync(NotificationChannelKind channel, string dedupeKey, bool retryable, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE notification_outbox SET completed=$completed,retryable=$retryable WHERE channel=$channel AND dedupe_key=$key";
        command.Parameters.AddWithValue("$completed", retryable ? 0 : 1);
        command.Parameters.AddWithValue("$retryable", retryable ? 1 : 0);
        command.Parameters.AddWithValue("$channel", (int)channel);
        command.Parameters.AddWithValue("$key", dedupeKey);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SaveDeliveryAsync(NotificationChannelKind channel, string dedupeKey, NotificationDeliveryResult result, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var delivery = connection.CreateCommand();
        delivery.Transaction = (SqliteTransaction)transaction;
        delivery.CommandText = """
            INSERT INTO notification_delivery(channel,dedupe_key,success,attempted_at,status_code,message)
            VALUES($channel,$key,$success,$at,$status,$message)
            ON CONFLICT(channel,dedupe_key) DO UPDATE SET success=$success,attempted_at=$at,status_code=$status,message=$message
            """;
        delivery.Parameters.AddWithValue("$channel", (int)channel);
        delivery.Parameters.AddWithValue("$key", dedupeKey);
        delivery.Parameters.AddWithValue("$success", result.Success ? 1 : 0);
        delivery.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        delivery.Parameters.AddWithValue("$status", (object?)result.StatusCode ?? DBNull.Value);
        delivery.Parameters.AddWithValue("$message", Clean(result.Message));
        await delivery.ExecuteNonQueryAsync(cancellationToken);

        if (channel == NotificationChannelKind.Telegram && dedupeKey.StartsWith("tg:", StringComparison.Ordinal) &&
            !dedupeKey.StartsWith("tg:primary:", StringComparison.Ordinal))
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        var settings = connection.CreateCommand();
        settings.Transaction = (SqliteTransaction)transaction;
        settings.CommandText = result.Success
            ? "UPDATE notification_settings SET last_success_at=$at,last_error='' WHERE channel=$channel"
            : "UPDATE notification_settings SET last_error=$error WHERE channel=$channel";
        settings.Parameters.AddWithValue("$channel", (int)channel);
        settings.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        settings.Parameters.AddWithValue("$error", Clean(result.Message));
        await settings.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database, Pooling = false }.ToString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static string Clean(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Trim()[..Math.Min(value.Replace('\r', ' ').Replace('\n', ' ').Trim().Length, 300)];
}

public sealed class DpapiNotificationSecretStore(AppPaths paths) : INotificationSecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AgentSwitcher:notifications:v1");

    public async Task SaveAsync(NotificationChannelKind channel, string secret, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(secret)) throw new ArgumentException("Secret cannot be empty.", nameof(secret));
        paths.EnsureDirectories();
        var directory = DirectoryPath();
        Directory.CreateDirectory(directory);
        var clear = Encoding.UTF8.GetBytes(secret.Trim());
        var protectedBytes = ProtectedData.Protect(clear, Entropy, DataProtectionScope.CurrentUser);
        var target = FilePath(channel);
        var temporary = target + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(temporary, protectedBytes, cancellationToken);
            File.Move(temporary, target, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            CryptographicOperations.ZeroMemory(protectedBytes);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public async Task<string?> ReadAsync(NotificationChannelKind channel, CancellationToken cancellationToken = default)
    {
        var file = FilePath(channel);
        if (!File.Exists(file)) return null;
        byte[]? clear = null;
        try
        {
            var protectedBytes = await File.ReadAllBytesAsync(file, cancellationToken);
            clear = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(clear);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (clear is not null) CryptographicOperations.ZeroMemory(clear);
        }
    }

    public Task<bool> ExistsAsync(NotificationChannelKind channel, CancellationToken cancellationToken = default) => Task.FromResult(File.Exists(FilePath(channel)));

    public Task DeleteAsync(NotificationChannelKind channel, CancellationToken cancellationToken = default)
    {
        var file = FilePath(channel);
        if (File.Exists(file)) File.Delete(file);
        return Task.CompletedTask;
    }

    private string DirectoryPath() => Path.GetFullPath(Path.Combine(paths.Vault, "notifications"));
    private string FilePath(NotificationChannelKind channel) => Path.Combine(DirectoryPath(), channel == NotificationChannelKind.Telegram ? "telegram.dpapi" : "discord.dpapi");
}
