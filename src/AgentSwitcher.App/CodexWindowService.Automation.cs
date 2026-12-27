using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.App;

public sealed partial class CodexWindowService
{
    internal async Task MonitorResetsAsync(CancellationToken token)
    {
        if (usage is not UsageRefreshService source) return;
        source.AccountRefreshed += Automation.Observe;
        try
        {
            await Task.Run(() => ProcessResetsAsync(token), token);
        }
        finally { source.AccountRefreshed -= Automation.Observe; }
    }

    private async Task ProcessResetsAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var (reset, check, wait) = Automation.Next();
            try
            {
                if (reset != null) await RunResetAsync(reset, token);
                else if (check is { } id)
                {
                    if (Automation.Enabled && Automation.Included(id) &&
                        (await repository.GetSettingsAsync(token)).TrackCodex &&
                        await repository.GetProfileAsync(id, token) is { Provider: AccountProvider.Codex, IsPaused: false } profile &&
                        profile.Status is not (AccountStatus.Paused or AccountStatus.MissingCredentials or AccountStatus.ReauthRequired))
                        await usage.RefreshOneAsync(id, token);
                    else Automation.ForgetTimer(id);
                }
                else await Automation.WaitAsync(wait, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (reset != null) Automation.Finish(reset, retry: true);
                System.Diagnostics.Debug.WriteLine(ex.GetType().Name);
            }
        }
    }

    private async Task RunResetAsync(WindowReset reset, CancellationToken stopping)
    {
        await _running.WaitAsync(stopping);
        var outcome = WindowOutcome.Skipped;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var token = timeout.Token;
            var id = reset.ProfileId;
            if (!Automation.Enabled || !Automation.Included(id) || !(await repository.GetSettingsAsync(token)).TrackCodex ||
                await repository.GetProfileAsync(id, token) is not { Provider: AccountProvider.Codex, IsPaused: false } profile)
                return;

            var catalog = Catalog.Current;
            if (!Catalog.Fresh)
            {
                try { catalog = await ModelsAsync(profile, token); }
                catch (Exception) when (catalog != null && !token.IsCancellationRequested) { }
            }
            var choice = Selected?.Id ?? catalog?.RecommendedId;
            var model = catalog?.Models.FirstOrDefault(x => x.Id == choice);
            if (model == null) outcome = WindowOutcome.Unavailable;
            else
            {
                try { outcome = (await ProcessAsync(profile, model, [], token, reset)).Outcome; }
                catch (WindowSkippedException) { return; }
                catch (NotSupportedException)
                {
                    outcome = WindowOutcome.Unavailable;
                    try { await ModelsAsync(profile, token, catalog); }
                    catch (Exception) when (!token.IsCancellationRequested) { }
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { outcome = WindowOutcome.Timeout; }
        catch (Exception) { outcome = WindowOutcome.Failed; }
        finally
        {
            _running.Release();
            Automation.Finish(reset, retry: outcome is WindowOutcome.Failed or WindowOutcome.Timeout);
        }

        if (outcome != WindowOutcome.Skipped)
            await repository.AddHistoryAsync("auto_5h", reset.ProfileId, $"Codex · 5h · {outcome}",
                outcome == WindowOutcome.Sent, stopping);
    }
}
