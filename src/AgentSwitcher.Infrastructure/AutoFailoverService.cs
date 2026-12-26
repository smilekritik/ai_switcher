using System.Collections.Concurrent;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class AutoFailoverService(
    IProfileRepository repository,
    ICredentialVault vault,
    IAccountSwitchService switchService,
    IClaudeSessionService claudeService,
    IAntigravitySessionService antigravityService,
    INotificationDispatcher notificationDispatcher,
    IConversationContinuationService? continuationService = null) : IAutoFailoverService
{
    private readonly SemaphoreSlim _failoverLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _suppressionUntil = new();

    public Func<AutoFailoverPendingContext, CancellationToken, Task<bool>>? GracePeriodHandler { get; set; }
    public Func<bool>? IsManualSwitchRunning { get; set; }
    public int GracePeriodSeconds { get; set; } = 0; // Default 0 for non-UI/tests; UI configures 10

    public void Suppress(Guid profileId, TimeSpan duration)
    {
        _suppressionUntil[profileId] = DateTimeOffset.UtcNow.Add(duration);
    }

    public void ClearSuppression(Guid profileId)
    {
        _suppressionUntil.TryRemove(profileId, out _);
    }

    public static bool IsActiveAccount5hExhausted(AccountProfile activeProfile, UsageSnapshot? activeUsage)
    {
        if (activeProfile.Status == AccountStatus.RateLimited)
            return true;

        if (activeUsage is null || activeUsage.Windows.Count == 0)
            return false;

        var shortWindows = activeUsage.Windows.Where(AccountRecommendationEngine.IsShortBlockingWindow).ToList();
        if (shortWindows.Count > 0)
        {
            var minShort = shortWindows.Where(w => w.PercentLeft.HasValue).Select(w => w.PercentLeft!.Value).DefaultIfEmpty(100.0).Min();
            return minShort <= 0.0;
        }

        return false;
    }

    public async Task<AutoFailoverResult?> EvaluateAndFailoverAsync(AccountProvider provider, CancellationToken cancellationToken = default)
    {
        var settings = await repository.GetSettingsAsync(cancellationToken);
        if (!settings.AutoFailoverEnabled) return null;

        var providerEnabled = provider switch
        {
            AccountProvider.Codex => settings.AutoFailoverCodex,
            AccountProvider.Claude => settings.AutoFailoverClaude,
            AccountProvider.Antigravity => settings.AutoFailoverAntigravity,
            _ => true
        };
        if (!providerEnabled || !settings.IsTracked(provider)) return null;

        if (IsManualSwitchRunning?.Invoke() == true)
            return null;

        if (!await _failoverLock.WaitAsync(0, cancellationToken))
            return null;

        try
        {
            if (cancellationToken.IsCancellationRequested || IsManualSwitchRunning?.Invoke() == true)
                return null;

            var allProfiles = await repository.GetProfilesAsync(cancellationToken);
            var providerProfiles = allProfiles.Where(x => x.Provider == provider).ToList();
            if (providerProfiles.Count <= 1) return null;

            var activeProfile = providerProfiles.FirstOrDefault(x => x.IsActive);
            if (activeProfile is null) return null;

            var activeUsage = await repository.GetLatestUsageAsync(activeProfile.Id, cancellationToken);
            var isExhausted = IsActiveAccount5hExhausted(activeProfile, activeUsage);

            if (!isExhausted)
            {
                _suppressionUntil.TryRemove(activeProfile.Id, out _);
                return null;
            }

            if (_suppressionUntil.TryGetValue(activeProfile.Id, out var cooldown) && DateTimeOffset.UtcNow < cooldown)
            {
                return null;
            }

            var usages = new Dictionary<Guid, UsageSnapshot?>();
            var vaultIds = new HashSet<Guid>();
            foreach (var p in providerProfiles)
            {
                usages[p.Id] = await repository.GetLatestUsageAsync(p.Id, cancellationToken);
                if (await vault.ExistsAsync(p.Id, cancellationToken))
                    vaultIds.Add(p.Id);
            }

            var recResult = AccountRecommendationEngine.Evaluate(provider, providerProfiles, usages, vaultIds);
            if (!recResult.HasRecommendation || recResult.RecommendedCandidate is null)
                return new AutoFailoverResult(false, provider, activeProfile, null, null, $"All {provider} accounts have exhausted their quota or are ineligible.");

            var best = recResult.RecommendedCandidate;
            var bestPercent = best.LongWindowPercent > 0 ? best.LongWindowPercent : best.ShortWindowPercent;

            if (GracePeriodSeconds > 0)
            {
                if (GracePeriodHandler is not null)
                {
                    var context = new AutoFailoverPendingContext(provider, activeProfile, best, GracePeriodSeconds);
                    var proceed = await GracePeriodHandler(context, cancellationToken);
                    if (!proceed)
                    {
                        _suppressionUntil[activeProfile.Id] = DateTimeOffset.UtcNow.AddMinutes(15);
                        return new AutoFailoverResult(false, provider, activeProfile, best.Profile, bestPercent, $"Auto-Failover canceled for {activeProfile.DisplayName}.");
                    }
                }
                else
                {
                    for (var i = GracePeriodSeconds; i > 0; i--)
                    {
                        if (cancellationToken.IsCancellationRequested || IsManualSwitchRunning?.Invoke() == true)
                        {
                            return null;
                        }
                        await Task.Delay(1000, cancellationToken);
                    }
                }
            }

            if (cancellationToken.IsCancellationRequested || IsManualSwitchRunning?.Invoke() == true)
                return null;

            ConversationContinuationContext? continuationContext = null;
            if (settings.ContinueConversationAfterFailover && continuationService is not null)
            {
                var continuationEnabled = provider switch
                {
                    AccountProvider.Codex => settings.ContinueConversationCodex,
                    AccountProvider.Claude => settings.ContinueConversationClaude,
                    AccountProvider.Antigravity => false,
                    _ => false
                };

                if (continuationEnabled)
                {
                    try
                    {
                        continuationContext = await continuationService.CaptureContextAsync(provider, cancellationToken);
                    }
                    catch
                    {
                        // Continuation capture failure must not block failover
                    }
                }
            }

            var hasReliableContinuation = continuationContext is not null && continuationContext.IsReliableContext;
            var launchApp = settings.LaunchCodexAfterSwitch && !hasReliableContinuation;
            var switchResult = provider switch
            {
                AccountProvider.Claude => await claudeService.SwitchAsync(best.Profile.Id, launchApp, cancellationToken),
                AccountProvider.Antigravity => await antigravityService.SwitchAsync(best.Profile.Id, launchApp, cancellationToken),
                _ => await switchService.SwitchAsync(best.Profile.Id, !hasReliableContinuation, cancellationToken)
            };

            if (!switchResult.Success)
            {
                var failMsg = $"{activeProfile.DisplayName} → {best.Profile.DisplayName} · Switch verification failed: {switchResult.Message}";
                await repository.AddHistoryAsync("auto_failover", best.Profile.Id, failMsg, false, cancellationToken);
                return new AutoFailoverResult(false, provider, activeProfile, best.Profile, bestPercent, $"Auto-failover error: {switchResult.Message}");
            }

            var reason = best.FormatExplanation(true);
            var historyMsg = string.IsNullOrWhiteSpace(reason)
                ? $"Auto-Failover: {activeProfile.DisplayName} → {best.Profile.DisplayName} · 5-hour quota exhausted"
                : $"Auto-Failover: {activeProfile.DisplayName} → {best.Profile.DisplayName} · 5-hour quota exhausted (Selected because {reason})";

            await repository.AddHistoryAsync("auto_failover", best.Profile.Id, historyMsg, true, cancellationToken);

            if (hasReliableContinuation && continuationService is not null)
            {
                try
                {
                    var resumeResult = await continuationService.ResumeConversationAsync(
                        continuationContext!,
                        settings.ContinueConversationPrompt,
                        cancellationToken);

                    if (resumeResult.Success)
                    {
                        var eventMsg = resumeResult.Outcome == ContinuationOutcome.ContextReopenRequested
                            ? "Workspace context reopen requested"
                            : "Conversation continuation requested";
                        await repository.AddHistoryAsync("conversation_continuation", best.Profile.Id, eventMsg, true, cancellationToken);
                    }
                    else
                    {
                        await repository.AddHistoryAsync("conversation_continuation", best.Profile.Id, "Conversation continuation unavailable", false, cancellationToken);
                    }
                }
                catch
                {
                    await repository.AddHistoryAsync("conversation_continuation", best.Profile.Id, "Conversation continuation unavailable", false, cancellationToken);
                }
            }

            var evt = new NotificationEvent(
                NotificationEventType.AutoFailover,
                $"autofailover_{provider}_{best.Profile.Id}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
                best.Profile.Id,
                provider.ToString(),
                best.Profile.DisplayName,
                "",
                0,
                bestPercent,
                null,
                DateTimeOffset.UtcNow,
                historyMsg,
                RelatedProfileId: activeProfile.Id);

            await notificationDispatcher.DispatchAsync([evt], cancellationToken);

            return new AutoFailoverResult(true, provider, activeProfile, best.Profile, bestPercent, historyMsg);
        }
        finally
        {
            _failoverLock.Release();
        }
    }
}
