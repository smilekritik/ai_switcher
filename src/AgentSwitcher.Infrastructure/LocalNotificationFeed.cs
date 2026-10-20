using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

// In-process fan-out of detected notification events, for desktop (tray) notifications. The
// Telegram/Discord dispatcher has its own per-channel settings; this feed lets the UI pick the
// events it shows locally without changing the dispatcher contract.
public static class LocalNotificationFeed
{
    public static event Action<IReadOnlyList<NotificationEvent>>? Published;

    public static void Publish(IReadOnlyList<NotificationEvent> events)
    {
        if (events.Count == 0) return;
        try { Published?.Invoke(events); }
        catch { /* A UI subscriber failure must not break the refresh cycle. */ }
    }
}
