using System.IO;
using System.Text.Json;
using AgentSwitcher.Core;

namespace AgentSwitcher.App;

internal sealed record WindowReset(Guid ProfileId, string Key, DateTimeOffset Detected);
internal sealed record WindowPreferences(bool Enabled, HashSet<Guid> Excluded, Dictionary<Guid, string> LastSent);

internal sealed class WindowAutomation(string root, TimeProvider clock)
{
    private readonly string _file = Path.Combine(root, "auto-five-hour.json");
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private WindowPreferences _prefs = new(false, [], []);
    private readonly Dictionary<Guid, DateTimeOffset> _due = [];
    private readonly Dictionary<Guid, WindowReset> _pending = [];
    private readonly Dictionary<Guid, DateTimeOffset> _retry = [];
    private readonly Dictionary<Guid, DateTimeOffset> _manual = [];
    private readonly Dictionary<Guid, UsageSnapshot> _last = [];
    private DateTimeOffset _enabledSince = clock.GetUtcNow();
    private readonly Dictionary<Guid, DateTimeOffset> _resumed = [];

    internal bool Enabled { get { lock (_gate) return _prefs.Enabled; } }
    internal bool Included(Guid id) { lock (_gate) return !_prefs.Excluded.Contains(id); }

    internal void Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_file)) return;
                _prefs = JsonSerializer.Deserialize<WindowPreferences>(File.ReadAllText(_file)) is
                    { Excluded: not null, LastSent: not null } saved ? saved : throw new JsonException();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _prefs = new(false, [], []);
            }
        }
    }

    private void Save(WindowPreferences preferences)
    {
        File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(preferences));
        File.Move(_file + ".tmp", _file, true);
        _prefs = preferences;
    }

    internal void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_prefs.Enabled == enabled) return;
            Save(_prefs with { Enabled = enabled });
            _enabledSince = clock.GetUtcNow();
            _pending.Clear();
            _retry.Clear();
            Signal();
        }
    }

    internal void SetIncluded(Guid id, bool included)
    {
        lock (_gate)
        {
            var excluded = new HashSet<Guid>(_prefs.Excluded);
            if (included) excluded.Remove(id);
            else excluded.Add(id);
            Save(_prefs with { Excluded = excluded });
            _resumed[id] = clock.GetUtcNow();
            _pending.Remove(id);
            _retry.Remove(id);
            Signal();
        }
    }

    private static QuotaWindow? FiveHours(UsageSnapshot? snapshot) =>
        snapshot is { Success: true } ? snapshot.Windows.FirstOrDefault(w =>
            w.Source == QuotaSource.Automatic && w.WindowSeconds == 18000 && w.PercentLeft is >= 0 and <= 100) : null;

    private bool Allowed(AccountProfile profile) => _prefs.Enabled && !_prefs.Excluded.Contains(profile.Id) &&
        profile.Provider == AccountProvider.Codex && !profile.IsPaused &&
        profile.Status is not (AccountStatus.Paused or AccountStatus.MissingCredentials or AccountStatus.ReauthRequired);

    private bool Unclaimed(WindowReset reset)
    {
        var id = reset.ProfileId;
        return reset.Detected >= _enabledSince && reset.Detected >= _resumed.GetValueOrDefault(id) &&
            _prefs.LastSent.GetValueOrDefault(id) != reset.Key &&
            (!_manual.TryGetValue(id, out var manual) || reset.Detected > manual);
    }

    internal void Observe(UsageRefreshResult change, IReadOnlyList<NotificationEvent> events)
    {
        if (change.Profile.Provider != AccountProvider.Codex || change.Current is not { Success: true } current ||
            change.Profile.Id != current.ProfileId || FiveHours(current) is not { } after) return;
        lock (_gate)
        {
            var id = change.Profile.Id;
            var prior = _last.GetValueOrDefault(id);
            if (prior?.FetchedAt >= current.FetchedAt) return;
            _last[id] = current;
            if (after.ResetAt is { } next && next > current.FetchedAt)
                _due[id] = next.AddSeconds(35); // ResetAt is rounded to the nearest minute.
            else _due.Remove(id);
            if (!Allowed(change.Profile) || AccountStatusMapper.IsQuotaExhausted(AccountProvider.Codex, current))
            {
                _pending.Remove(id);
                Signal();
                return;
            }

            var evt = events.FirstOrDefault(e => e.ProfileId == id &&
                e.Type is NotificationEventType.ScheduledReset or NotificationEventType.UnscheduledReset &&
                e.WindowKind == after.Kind);
            var key = evt?.DedupeKey;
            if (evt?.Type == NotificationEventType.ScheduledReset && FiveHours(change.Previous)?.ResetAt is { } scheduled &&
                (scheduled < _enabledSince || scheduled < _resumed.GetValueOrDefault(id))) return;
            // A short prompt can leave the displayed quota at 100%. The notification
            // threshold then misses the end of a previously observed five-hour window.
            if (key == null && FiveHours(prior) is { ResetAt: { } due } before && after.PercentLeft == 100)
            {
                var elapsed = prior!.FetchedAt < due && due <= current.FetchedAt &&
                    (after.ResetAt == null || after.ResetAt > due.AddMinutes(1)) &&
                    (before.PercentLeft < 100 || due - prior.FetchedAt < TimeSpan.FromMinutes(297));
                var gift = before.PercentLeft < 100 && current.FetchedAt < due &&
                    (after.ResetAt != due || current.ResetCreditsAvailable < prior.ResetCreditsAvailable);
                if ((elapsed && due >= _enabledSince && due >= _resumed.GetValueOrDefault(id)) || gift)
                    key = $"5h:{due.UtcTicks}";
            }
            if (key != null)
            {
                var reset = new WindowReset(id, key, current.FetchedAt);
                if (Unclaimed(reset) && !_pending.ContainsKey(id)) _pending[id] = reset;
            }
            Signal();
        }
    }

    internal bool CanSend(WindowReset reset, AccountProfile profile, UsageSnapshot current)
    {
        lock (_gate)
        {
            return profile.Id == reset.ProfileId && current.ProfileId == profile.Id && Allowed(profile) &&
                _pending.GetValueOrDefault(profile.Id) == reset && Unclaimed(reset) &&
                clock.GetUtcNow() - reset.Detected < TimeSpan.FromMinutes(15) &&
                current.FetchedAt >= reset.Detected && FiveHours(current)?.PercentLeft >= 90 &&
                _last.TryGetValue(profile.Id, out var latest) && FiveHours(latest)?.PercentLeft >= 90 &&
                !AccountStatusMapper.IsQuotaExhausted(AccountProvider.Codex, current);
        }
    }

    internal bool Reserve(WindowReset reset, AccountProfile profile, UsageSnapshot current)
    {
        lock (_gate)
        {
            if (!CanSend(reset, profile, current)) return false;
            var sent = new Dictionary<Guid, string>(_prefs.LastSent) { [profile.Id] = reset.Key };
            // Commit before turn/start. Never replay a turn with an unknown outcome.
            Save(_prefs with { LastSent = sent });
            Finish(reset);
            return true;
        }
    }

    internal void ManualSend(Guid id)
    {
        lock (_gate)
        {
            _manual[id] = clock.GetUtcNow();
            _pending.Remove(id);
            _retry.Remove(id);
        }
    }

    internal void Finish(WindowReset reset, bool retry = false)
    {
        lock (_gate)
        {
            if (_pending.GetValueOrDefault(reset.ProfileId) != reset) return;
            if (retry && clock.GetUtcNow() - reset.Detected < TimeSpan.FromMinutes(12))
                _retry[reset.ProfileId] = clock.GetUtcNow().AddMinutes(2);
            else
            {
                _pending.Remove(reset.ProfileId);
                _retry.Remove(reset.ProfileId);
            }
        }
    }

    internal (WindowReset? Reset, Guid? Check, TimeSpan Wait) Next()
    {
        lock (_gate)
        {
            if (!_prefs.Enabled) return (null, null, Timeout.InfiniteTimeSpan);
            var now = clock.GetUtcNow();
            var wait = TimeSpan.FromMinutes(1);
            foreach (var reset in _pending.Values)
            {
                var retry = _retry.GetValueOrDefault(reset.ProfileId);
                if (retry <= now) return (reset, null, TimeSpan.Zero);
                if (retry - now < wait) wait = retry - now;
            }
            foreach (var (id, when) in _due)
            {
                if (_prefs.Excluded.Contains(id) || _pending.ContainsKey(id)) continue;
                if (when <= now)
                {
                    _due[id] = now.AddMinutes(2);
                    return (null, id, TimeSpan.Zero);
                }
                if (when - now < wait) wait = when - now;
            }
            return (null, null, wait);
        }
    }

    internal void ForgetTimer(Guid id) { lock (_gate) _due.Remove(id); }
    private void Signal() { if (_wake.CurrentCount == 0) _wake.Release(); }
    internal Task WaitAsync(TimeSpan wait, CancellationToken token) => _wake.WaitAsync(wait, token);
}
