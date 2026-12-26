using AgentSwitcher.Core;

namespace AgentSwitcher.App;

// Keep only the small forecast results. Charts still read the selected period on every load.
internal sealed class ForecastCache
{
    private sealed record Entry(long Version, long Created, IReadOnlyList<WindowActiveBurnAnalysis> Forecasts);
    private readonly Dictionary<(AccountProvider? Provider, bool English), Entry> _entries = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<(IReadOnlyList<QuotaHistoryPoint> Points, IReadOnlyList<WindowActiveBurnAnalysis> Forecasts)> LoadAsync(
        IProfileRepository repository, AccountProvider? provider, bool english,
        DateTimeOffset? from = null, DateTimeOffset? to = null, CancellationToken token = default,
        IReadOnlyDictionary<Guid, string>? plans = null)
    {
        await _gate.WaitAsync(token);
        try
        {
            var version = repository.UsageHistoryVersion;
            var key = (provider, english);
            // External writers (e.g. the CLI) don't share the in-process revision.
            if (_entries.TryGetValue(key, out var entry) && entry.Version == version
                && Environment.TickCount64 - entry.Created < 60_000)
            {
                IReadOnlyList<QuotaHistoryPoint> points = from.HasValue
                    ? await repository.GetUsageHistoryAsync(null, provider, from, to, token) : [];
                return (points, entry.Forecasts);
            }

            var history = await repository.GetUsageHistoryAsync(null, provider, null, to, token);
            token.ThrowIfCancellationRequested();
            var forecasts = AnalyticsDataCalculator.AnalyzeForecasts(history, plans, english: english);
            if (version.HasValue && version == repository.UsageHistoryVersion)
                _entries[key] = new Entry(version.Value, Environment.TickCount64, forecasts);
            return (from.HasValue ? history.Where(x => x.FetchedAt >= from.Value).ToList() : [], forecasts);
        }
        finally { _gate.Release(); }
    }
}
