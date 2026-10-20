using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class NotificationMonitor(
    IUsageRefreshService usageRefresh,
    IApiConnectionService apiConnections,
    INotificationEventDetector detector,
    INotificationDispatcher dispatcher,
    IProfileRepository profileRepository,
    IAutoFailoverService? autoFailover = null,
    IStateSyncService? stateSync = null) : INotificationMonitor, IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly SemaphoreSlim _cycleLock = new(1, 1);
    private Task? _worker;

    public void Start() => _worker ??= Task.Run(RunAsync);

    public async Task StopAsync()
    {
        if (!_cancellation.IsCancellationRequested) _cancellation.Cancel();
        if (_worker is not null)
        {
            try { await _worker; }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        }
    }

    private async Task RunAsync()
    {
        try
        {
            await dispatcher.RetryPendingAsync(_cancellation.Token);
            await dispatcher.SendPeriodicStatusIfNeededAsync(_cancellation.Token);
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { return; }
        catch { /* A pending delivery must not prevent periodic monitoring. */ }

        if (stateSync is not null)
        {
            try { await stateSync.SyncStateAsync(_cancellation.Token); }
            catch { }
        }

        DateTimeOffset lastRefresh = DateTimeOffset.UtcNow;
        while (!_cancellation.IsCancellationRequested)
        {
            // How long to sleep before the next wake. The refresh cadence is measured in
            // minutes, so there is no reason to wake every few seconds: doing so reopened the
            // (unpooled) settings database on every tick just to discover nothing was due yet,
            // producing a deterministic idle-CPU pulse. Sleep until the next refresh is actually
            // due instead, capped at one minute so changes to the interval / enabled toggle are
            // picked up promptly. Task.Delay honours the cancellation token, so a long sleep
            // still shuts down instantly.
            TimeSpan wait = TimeSpan.FromMinutes(1);
            try
            {
                var settings = await profileRepository.GetSettingsAsync(_cancellation.Token);
                if (settings.AutoRefreshEnabled)
                {
                    var interval = TimeSpan.FromMinutes(Math.Max(1, settings.AutoRefreshIntervalMinutes));
                    var elapsed = DateTimeOffset.UtcNow - lastRefresh;
                    if (elapsed >= interval)
                    {
                        if (await _cycleLock.WaitAsync(0, _cancellation.Token))
                        {
                            try
                            {
                                try
                                {
                                    await usageRefresh.RefreshAllAsync(includePaused: false, _cancellation.Token);
                                    foreach (var profile in await apiConnections.GetAllAsync(_cancellation.Token))
                                    {
                                        var snapshot = await apiConnections.RefreshUsageAsync(profile.Id, _cancellation.Token);
                                        await dispatcher.DispatchAsync(detector.DetectApiBudget(profile, snapshot), _cancellation.Token);
                                    }

                                    if (autoFailover is not null && settings.AutoFailoverEnabled)
                                    {
                                        foreach (var prov in new[] { AccountProvider.Codex, AccountProvider.Claude, AccountProvider.Antigravity })
                                        {
                                            if (!settings.IsTracked(prov)) continue;
                                            await autoFailover.EvaluateAndFailoverAsync(prov, _cancellation.Token);
                                        }
                                    }

                                    if (stateSync is not null)
                                    {
                                        await stateSync.SyncStateAsync(_cancellation.Token);
                                    }

                                    await dispatcher.SendPeriodicStatusIfNeededAsync(_cancellation.Token);
                                    lastRefresh = DateTimeOffset.UtcNow;
                                }
                                catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { throw; }
                                catch { /* Delivery/refresh errors are persisted by their services; the monitor must stay alive. */ }
                            }
                            finally { _cycleLock.Release(); }
                        }
                        wait = interval;
                    }
                    else
                    {
                        wait = interval - elapsed;
                    }
                }
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { break; }
            catch { }

            // Cap the sleep so an interval/enable change is honoured within a minute, and floor it
            // so a due-but-contended cycle cannot spin.
            if (wait > TimeSpan.FromMinutes(1)) wait = TimeSpan.FromMinutes(1);
            if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);

            try
            {
                await Task.Delay(wait, _cancellation.Token);
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _cancellation.Dispose();
        _cycleLock.Dispose();
    }
}
