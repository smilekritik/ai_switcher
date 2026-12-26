using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class NotificationMonitor(
    IUsageRefreshService usageRefresh,
    IApiConnectionService apiConnections,
    INotificationEventDetector detector,
    INotificationDispatcher dispatcher,
    IProfileRepository profileRepository,
    IAutoFailoverService? autoFailover = null,
    IStateSyncService? stateSync = null,
    TelegramBot? telegramBot = null) : INotificationMonitor, IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _worker;
    private Task? _deliveryWorker;
    private Task? _telegramWorker;

    public void Start()
    {
        var token = _cancellation.Token;
        _worker ??= Task.Run(() => RunAsync(token));
        _deliveryWorker ??= Task.Run(() => RunDeliveryAsync(token));
        if (telegramBot is not null)
            _telegramWorker ??= Task.Run(() => telegramBot.RunAsync(token));
    }

    public async Task StopAsync()
    {
        if (!_cancellation.IsCancellationRequested) _cancellation.Cancel();
        foreach (var worker in new[] { _worker, _deliveryWorker, _telegramWorker })
        {
            if (worker is null) continue;
            try { await worker; }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        if (stateSync is not null)
        {
            try { await stateSync.SyncStateAsync(cancellationToken); }
            catch { }
        }

        DateTimeOffset lastRefresh = DateTimeOffset.UtcNow;
        while (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan wait = TimeSpan.FromMinutes(1);
            try
            {
                var settings = await profileRepository.GetSettingsAsync(cancellationToken);
                if (settings.AutoRefreshEnabled)
                {
                    var interval = TimeSpan.FromMinutes(Math.Max(1, settings.AutoRefreshIntervalMinutes));
                    var elapsed = DateTimeOffset.UtcNow - lastRefresh;
                    if (elapsed >= interval)
                    {
                        try
                        {
                            await usageRefresh.RefreshAllAsync(includePaused: true, cancellationToken);
                            foreach (var profile in await apiConnections.GetAllAsync(cancellationToken))
                            {
                                var snapshot = await apiConnections.RefreshUsageAsync(profile.Id, cancellationToken);
                                await dispatcher.DispatchAsync(detector.DetectApiBudget(profile, snapshot), cancellationToken);
                            }

                            if (autoFailover is not null && settings.AutoFailoverEnabled)
                            {
                                foreach (var prov in new[] { AccountProvider.Codex, AccountProvider.Claude, AccountProvider.Antigravity })
                                {
                                    if (!settings.IsTracked(prov)) continue;
                                    await autoFailover.EvaluateAndFailoverAsync(prov, cancellationToken);
                                }
                            }
                            if (stateSync is not null) await stateSync.SyncStateAsync(cancellationToken);
                        }
                        finally { lastRefresh = DateTimeOffset.UtcNow; }
                        wait = interval;
                    }
                    else
                    {
                        wait = interval - elapsed;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch { }

            // Check for interval and enable changes at least once per minute.
            if (wait > TimeSpan.FromMinutes(1)) wait = TimeSpan.FromMinutes(1);
            await Task.Delay(wait, cancellationToken);
        }
    }

    private async Task RunDeliveryAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try { await dispatcher.RetryPendingAsync(cancellationToken); }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
            try { await dispatcher.SendPeriodicStatusIfNeededAsync(cancellationToken); }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
            await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
        }
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _cancellation.Dispose();
    }
}
