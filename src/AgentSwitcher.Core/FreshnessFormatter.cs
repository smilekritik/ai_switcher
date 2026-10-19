using System;

namespace AgentSwitcher.Core;

public static class FreshnessFormatter
{
    public static string FormatRelative(DateTimeOffset? timestamp, DateTimeOffset now, bool english = false)
    {
        if (timestamp is null)
        {
            return english ? "Usage has not been refreshed yet" : "Лимиты ещё не загружены";
        }

        var diff = now - timestamp.Value;
        if (diff < TimeSpan.FromMinutes(1))
        {
            return english ? "Updated just now" : "Обновлено только что";
        }

        if (diff < TimeSpan.FromHours(1))
        {
            var minutes = Math.Max(1, (int)diff.TotalMinutes);
            return english
                ? $"Updated {minutes} min ago"
                : $"Обновлено {minutes} мин назад";
        }

        var localTime = timestamp.Value.ToLocalTime();
        var localNow = now.ToLocalTime();

        if (localTime.Date == localNow.Date)
        {
            return english
                ? $"Updated at {localTime:HH:mm}"
                : $"Обновлено в {localTime:HH:mm}";
        }

        return english
            ? $"Updated {localTime:dd MMM, HH:mm}"
            : $"Обновлено {localTime:dd MMM, HH:mm}";
    }

    public static string FormatRelative(DateTimeOffset? timestamp, bool english = false) =>
        FormatRelative(timestamp, DateTimeOffset.UtcNow, english);

    public static string FormatTimeAgo(DateTimeOffset timestamp, DateTimeOffset now, bool english = false)
    {
        var diff = now - timestamp;
        if (diff <= TimeSpan.Zero || diff < TimeSpan.FromMinutes(1))
            return english ? "just now" : "только что";
        if (diff < TimeSpan.FromHours(1))
        {
            var minutes = Math.Max(1, (int)diff.TotalMinutes);
            return english ? $"{minutes}m ago" : $"{minutes}м назад";
        }
        if (diff < TimeSpan.FromDays(1))
        {
            var hours = (int)diff.TotalHours;
            return english ? $"{hours}h ago" : $"{hours}ч назад";
        }
        var days = (int)diff.TotalDays;
        return english ? $"{days}d ago" : $"{days}д назад";
    }

    public static string FormatTimeAgo(DateTimeOffset timestamp, bool english = false) =>
        FormatTimeAgo(timestamp, DateTimeOffset.UtcNow, english);

    public static string FormatFreshnessBadge(QuotaSource source, DateTimeOffset? fetchedAt, bool english = false)
    {
        return source switch
        {
            QuotaSource.Cached => fetchedAt > DateTimeOffset.UnixEpoch
                ? (english ? $"Cached · {fetchedAt.Value.ToLocalTime():HH:mm}" : $"Кэш · {fetchedAt.Value.ToLocalTime():HH:mm}")
                : (english ? "Cached" : "Кэш"),
            QuotaSource.Manual => fetchedAt > DateTimeOffset.UnixEpoch
                ? (english ? $"Manual · {fetchedAt.Value.ToLocalTime():HH:mm}" : $"Вручную · {fetchedAt.Value.ToLocalTime():HH:mm}")
                : (english ? "Manual" : "Вручную"),
            _ => ""
        };
    }

    public static string FormatFreshnessTooltip(QuotaSource source, DateTimeOffset? fetchedAt, bool english = false)
    {
        return source switch
        {
            QuotaSource.Cached => fetchedAt > DateTimeOffset.UnixEpoch
                ? (english ? $"Cached data • measured at {fetchedAt.Value.ToLocalTime():HH:mm}" : $"Кэшированные данные • измерено в {fetchedAt.Value.ToLocalTime():HH:mm}")
                : (english ? "Cached data" : "Кэшированные данные"),
            QuotaSource.Manual => fetchedAt > DateTimeOffset.UnixEpoch
                ? (english ? $"Entered manually • {fetchedAt.Value.ToLocalTime():HH:mm}" : $"Введено вручную • {fetchedAt.Value.ToLocalTime():HH:mm}")
                : (english ? "Entered manually" : "Введено вручную"),
            _ => ""
        };
    }
}
