using System.Security.Cryptography;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class UsageRefreshService(
    IProfileRepository repository,
    ICredentialVault vault,
    ILiveAuthStore liveAuthStore,
    IAuthSessionInspector inspector,
    IUsageProvider provider,
    IClaudeUsageProvider claudeProvider,
    IClaudeSessionService claudeSessions,
    IAntigravityUsageProvider antigravityProvider,
    IAntigravitySessionService antigravitySessions,
    INotificationEventDetector notificationDetector,
    INotificationDispatcher notificationDispatcher) : IUsageRefreshService
{
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    // Codex/Claude access tokens expire and a single stale-token refresh returns "login required"
    // even when the account is fine (the next cycle recovers). Require two CONSECUTIVE auth
    // failures before flipping to ReauthRequired, so a transient blip doesn't fire a false
    // "Sign-in required" notification.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> _authFailStreak = new();
    private const int ReauthFailureThreshold = 2;
    public event Action? Refreshed;
    public event Action<UsageRefreshResult, IReadOnlyList<NotificationEvent>>? AccountRefreshed;

    public async Task<IReadOnlyList<UsageRefreshResult>> RefreshAllAsync(bool includePaused = true, CancellationToken cancellationToken = default)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            var profiles = await repository.GetProfilesAsync(cancellationToken);
            var settings = await repository.GetSettingsAsync(cancellationToken);
            var targets = profiles
                .Where(p => settings.IsTracked(p.Provider))
                .Where(p => includePaused || (!p.IsPaused && p.Status != AccountStatus.Paused))
                .ToList();

            var tasks = targets.Select(async profile =>
            {
                try
                {
                    return await RefreshOneCoreAsync(profile.Id, settings, cancellationToken);
                }
                catch
                {
                    // Skip failing profile to allow others to refresh successfully
                    return null;
                }
            });
            var results = await Task.WhenAll(tasks);
            var list = results.Where(r => r is not null).Cast<UsageRefreshResult>().ToList();
            Refreshed?.Invoke();
            return list;
        }
        finally { _refreshLock.Release(); }
    }

    public async Task<UsageRefreshResult?> RefreshOneAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            var result = await RefreshOneCoreAsync(profileId, null, cancellationToken);
            Refreshed?.Invoke();
            return result;
        }
        finally { _refreshLock.Release(); }
    }

    private async Task<UsageRefreshResult?> RefreshOneCoreAsync(Guid profileId, AppSettings? settings, CancellationToken cancellationToken)
    {
        var profile = await repository.GetProfileAsync(profileId, cancellationToken);
        if (profile is null) return null;
        settings ??= await repository.GetSettingsAsync(cancellationToken);
        if (!settings.IsTracked(profile.Provider)) return null;
        if (!profile.IsActive && !await vault.ExistsAsync(profile.Id, cancellationToken)) return null;
        var previous = await repository.GetLatestUsageAsync(profile.Id, cancellationToken);
        var previousStatus = profile.Status;
        byte[] authBytes;
        try
        {
            if (profile.Provider == AccountProvider.Claude && profile.IsActive)
            {
                // Claude access tokens expire ~daily. Refresh in-place using the stored
                // refresh token so usage keeps working without a manual re-login, then read
                // the freshly-rotated bundle.
                await claudeSessions.RefreshTokenIfExpiredAsync(cancellationToken);
                var live = await claudeSessions.InspectCurrentAsync(cancellationToken);
                var matches = live is not null && (live.Fingerprint == profile.Fingerprint ||
                    (!string.IsNullOrWhiteSpace(live.SuggestedEmail) && !string.IsNullOrWhiteSpace(profile.Email) && string.Equals(live.SuggestedEmail, profile.Email, StringComparison.OrdinalIgnoreCase)));
                if (live is not null && matches)
                {
                    await vault.SaveAsync(profile.Id, live.BundleBytes, cancellationToken);
                    profile = await repository.UpdateProfileAsync(profile.Id, current => current with
                    {
                        Email = string.IsNullOrWhiteSpace(live.SuggestedEmail) ? current.Email : live.SuggestedEmail,
                        Note = AccountProfileExtensions.MergeMetadata(current.Note,
                            ("plan", live.PlanType), ("desktop", live.HasDesktop.ToString()), ("code", live.HasCode.ToString())),
                        UpdatedAt = DateTimeOffset.UtcNow
                    }, cancellationToken) ?? profile;
                    authBytes = live.BundleBytes;
                }
                else authBytes = await vault.ReadAsync(profile.Id, cancellationToken);
            }
            else if (profile.Provider == AccountProvider.Antigravity && profile.IsActive)
            {
                var live = await antigravitySessions.InspectCurrentAsync(cancellationToken);
                var matches = live is not null && (live.Fingerprint == profile.Fingerprint ||
                    (!string.IsNullOrWhiteSpace(live.SuggestedEmail) && !string.IsNullOrWhiteSpace(profile.Email) && string.Equals(live.SuggestedEmail, profile.Email, StringComparison.OrdinalIgnoreCase)));
                if (live is not null && matches)
                {
                    await vault.SaveAsync(profile.Id, live.BundleBytes, cancellationToken);
                    profile = await repository.UpdateProfileAsync(profile.Id, current => current with
                    {
                        Fingerprint = live.Fingerprint,
                        Email = string.IsNullOrWhiteSpace(live.SuggestedEmail) ? current.Email : live.SuggestedEmail,
                        Note = AccountProfileExtensions.MergeMetadata(current.Note,
                            ("plan", live.PlanType), ("ide", live.HasIde.ToString()), ("desktop", live.HasDesktop.ToString())),
                        UpdatedAt = DateTimeOffset.UtcNow
                    }, cancellationToken) ?? profile;
                    authBytes = live.BundleBytes;
                }
                else authBytes = await vault.ReadAsync(profile.Id, cancellationToken);
            }
            else if (profile.Provider == AccountProvider.Codex && profile.IsActive)
            {
                var liveBytes = await liveAuthStore.ReadAsync(cancellationToken);
                if (liveBytes is not null && liveBytes.Length > 0)
                {
                    try
                    {
                        var liveDesc = inspector.Inspect(liveBytes);
                        // Copy the live tokens into this profile's vault slot only when they are
                        // provably the same person in the same workspace. An e-mail match alone
                        // (personal plan vs. company seat) used to overwrite the saved account.
                        if (CodexSessionMatcher.Matches(profile, liveDesc))
                        {
                            await vault.SaveAsync(profile.Id, liveBytes, cancellationToken);
                            var updated = CodexSessionMatcher.Stamp(profile, liveDesc);
                            if (string.IsNullOrWhiteSpace(updated.Email) && !string.IsNullOrWhiteSpace(liveDesc.SuggestedEmail))
                                updated = updated with { Email = liveDesc.SuggestedEmail };
                            if (!ReferenceEquals(updated, profile))
                            {
                                profile = await repository.UpdateProfileAsync(profile.Id, current =>
                                {
                                    var stamped = CodexSessionMatcher.Stamp(current, liveDesc);
                                    return stamped with
                                    {
                                        Email = string.IsNullOrWhiteSpace(stamped.Email) ? liveDesc.SuggestedEmail ?? "" : stamped.Email,
                                        UpdatedAt = DateTimeOffset.UtcNow
                                    };
                                }, cancellationToken) ?? profile;
                            }
                            authBytes = liveBytes;
                        }
                        else
                        {
                            authBytes = await vault.ReadAsync(profile.Id, cancellationToken);
                        }
                    }
                    catch
                    {
                        authBytes = await vault.ReadAsync(profile.Id, cancellationToken);
                    }
                }
                else authBytes = await vault.ReadAsync(profile.Id, cancellationToken);
            }
            else authBytes = await vault.ReadAsync(profile.Id, cancellationToken);
        }
        catch (Exception)
        {
            // If encrypted credential in vault is invalid / corrupted, mark profile as ReauthRequired without failing the whole refresh cycle
            if (profile.Status != AccountStatus.ReauthRequired)
            {
                await SetStatusAsync(profile.Id, AccountStatus.ReauthRequired, cancellationToken);
            }
            return null;
        }

        if (authBytes is null || authBytes.Length == 0)
        {
            if (profile.Status != AccountStatus.MissingCredentials)
            {
                await SetStatusAsync(profile.Id, AccountStatus.MissingCredentials, cancellationToken);
            }
            var updatedProfile = await repository.GetProfileAsync(profile.Id, cancellationToken) ?? profile;
            var emptySnapshot = new UsageSnapshot(profile.Id, Array.Empty<QuotaWindow>(), DateTimeOffset.UtcNow, false, "Токен не добавлен.");
            return new UsageRefreshResult(updatedProfile, previous, emptySnapshot, previousStatus, updatedProfile.Status);
        }

        try
        {
            var snapshot = profile.Provider switch
            {
                AccountProvider.Claude => await claudeProvider.FetchAsync(profile, authBytes, cancellationToken),
                AccountProvider.Antigravity => await antigravityProvider.FetchAsync(profile, authBytes, cancellationToken),
                _ => await provider.FetchAsync(profile.Id, authBytes, cancellationToken)
            };
            var isAuthFailure = !snapshot.Success && (snapshot.Message.Contains("повторный вход", StringComparison.OrdinalIgnoreCase) || snapshot.Message.Contains("login required", StringComparison.OrdinalIgnoreCase));
            // See the auth-failure handling below: a saved Codex account's access token simply aged out.
            var savedCodexTokenExpired = isAuthFailure && profile.Provider == AccountProvider.Codex && !profile.IsActive;
            if (savedCodexTokenExpired)
                snapshot = snapshot with { Message = "Токен доступа устарел — Codex обновит его при переключении на этот аккаунт. Показаны сохранённые данные." };
            if (!snapshot.Success)
            {
                var cachedPrevious = profile.Provider == AccountProvider.Antigravity &&
                    snapshot.Message == AntigravityUsageProvider.DifferentAccountMessage &&
                    snapshot.Windows.Count > 0
                        ? await repository.GetLatestUsageNotMatchingAsync(profile.Id, snapshot.Windows, cancellationToken)
                        : await repository.GetLatestUsageAsync(profile.Id, cancellationToken);
                if (cachedPrevious?.Windows.Count > 0)
                    snapshot = snapshot with
                    {
                        Windows = PreserveManualWindowsForCachedFallback(cachedPrevious.Windows),
                        FetchedAt = cachedPrevious.FetchedAt,
                        PlanType = cachedPrevious.PlanType
                    };
                else
                    snapshot = snapshot with { Windows = Array.Empty<QuotaWindow>() };
            }
            // Log subscription changes (Pro → Free, Free → Max, etc.) to the activity history.
            if (snapshot.Success && !string.IsNullOrWhiteSpace(snapshot.PlanType)
                && previous is not null && !string.IsNullOrWhiteSpace(previous.PlanType)
                && !string.Equals(previous.PlanType, snapshot.PlanType, StringComparison.OrdinalIgnoreCase))
            {
                await repository.AddHistoryAsync("plan_changed", profile.Id, $"{profile.DisplayName}: {previous.PlanType} → {snapshot.PlanType}", true, cancellationToken);
            }

            await repository.SaveUsageAsync(snapshot, cancellationToken);

            if (snapshot.Success && profile.Provider == AccountProvider.Codex)
            {
                var until = snapshot.PlanType.Equals("free", StringComparison.OrdinalIgnoreCase)
                    ? "" : snapshot.SubscriptionUntil?.ToUniversalTime().ToString("O") ?? "";
                if (Metadata(profile.Note, "subscription_until") != until)
                    profile = await repository.UpdateProfileAsync(profile.Id, current => current with
                    {
                        Note = AccountProfileExtensions.MergeMetadata(current.Note, ("subscription_until", until))
                    }, cancellationToken) ?? profile;
            }

            // Track the provider's saved-reset count on the profile so a newly granted reset can
            // be detected (and shown) across refreshes and app restarts.
            int? previousResetCredits = int.TryParse(Metadata(profile.Note, "reset_credits"), out var storedCredits) ? storedCredits : null;
            if (snapshot.Success && snapshot.ResetCreditsAvailable is int resetCredits && resetCredits != previousResetCredits)
            {
                profile = await repository.UpdateProfileAsync(profile.Id, current => current with
                {
                    Note = AccountProfileExtensions.MergeMetadata(current.Note, ("reset_credits", resetCredits.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                    UpdatedAt = DateTimeOffset.UtcNow
                }, cancellationToken) ?? profile;
            }
            if (snapshot.Success)
            {
                _authFailStreak.TryRemove(profile.Id, out _);
                if (profile.Status != AccountStatus.Paused)
                {
                    var targetStatus = AccountStatusMapper.IsQuotaExhausted(profile.Provider, snapshot)
                        ? AccountStatus.RateLimited
                        : (profile.IsActive ? AccountStatus.Active : AccountStatus.Available);
                    if (profile.Status != targetStatus)
                    {
                        await repository.UpdateProfileAsync(profile.Id, current => current with
                        {
                            Status = targetStatus == AccountStatus.RateLimited
                                ? AccountStatus.RateLimited
                                : (current.IsActive ? AccountStatus.Active : AccountStatus.Available),
                            UpdatedAt = DateTimeOffset.UtcNow
                        }, cancellationToken);
                    }
                }
            }
            else if (savedCodexTokenExpired)
            {
                // A saved (not live) Codex account only has its last access token, which expires
                // after some days while its refresh token stays valid; Codex renews it on the
                // first start after switching. Marking it "Sign-in required" blocked switching to
                // a perfectly good account, so keep it switchable and just show cached data.
                _authFailStreak.TryRemove(profile.Id, out _);
                if (profile.Status == AccountStatus.ReauthRequired)
                {
                    var fallbackStatus = AccountStatusMapper.IsQuotaExhausted(profile.Provider, snapshot)
                        ? AccountStatus.RateLimited
                        : AccountStatus.Available;
                    await SetStatusAsync(profile.Id, fallbackStatus, cancellationToken);
                }
            }
            else if (isAuthFailure)
            {
                // Only mark ReauthRequired (and thus notify) after repeated failures — one stale
                // token refresh isn't proof the account is signed out.
                var streak = _authFailStreak.AddOrUpdate(profile.Id, 1, (_, n) => n + 1);
                if (streak >= ReauthFailureThreshold && profile.Status != AccountStatus.ReauthRequired)
                    await SetStatusAsync(profile.Id, AccountStatus.ReauthRequired, cancellationToken);
            }
            var updatedProfile = await repository.GetProfileAsync(profile.Id, cancellationToken) ?? profile;
            var result = new UsageRefreshResult(updatedProfile, previous, snapshot, previousStatus, updatedProfile.Status, previousResetCredits);
            var events = notificationDetector.Detect(result);
            AccountRefreshed?.Invoke(result, events);
            foreach (var evt in events)
            {
                // Free resets go to the activity log too, so they can be looked up later.
                if (evt.Type.IsUnscheduledReset())
                    await repository.AddHistoryAsync("free_reset", profile.Id,
                        evt.Detail.Contains("credit-used", StringComparison.Ordinal)
                            ? $"{profile.DisplayName}: saved reset redeemed ({evt.WindowKind} {evt.PreviousPercent:0}% → {evt.CurrentPercent:0}%)"
                            : $"{profile.DisplayName}: unscheduled reset ({evt.WindowKind} {evt.PreviousPercent:0}% → {evt.CurrentPercent:0}%)",
                        true, cancellationToken);
                else if (evt.Type == NotificationEventType.ResetCreditAvailable)
                    await repository.AddHistoryAsync("reset_credit", profile.Id, $"{profile.DisplayName}: saved resets available: {evt.Detail}", true, cancellationToken);
            }
            if (updatedProfile.IsVisibleInTrayAndTelegram() && settings.IsVisibleInTrayAndTelegram(updatedProfile.Provider))
                LocalNotificationFeed.Publish(events.Where(x => settings.IsQuotaVisibleInTrayAndTelegram(updatedProfile, x.WindowKind)).ToArray());
            await notificationDispatcher.DispatchAsync(events, cancellationToken);
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(authBytes); }
    }

    private Task SetStatusAsync(Guid id, AccountStatus status, CancellationToken cancellationToken) =>
        repository.UpdateProfileAsync(id, current => current with { Status = status, UpdatedAt = DateTimeOffset.UtcNow }, cancellationToken);

    public static IReadOnlyList<QuotaWindow> PreserveManualWindowsForCachedFallback(
        IReadOnlyList<QuotaWindow> windows) =>
        windows.Select(x => x.Source == QuotaSource.Manual
            ? x
            : x with { Source = QuotaSource.Cached }).ToArray();

    private static string Metadata(string note, string key) => note.Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Select(x => x.Split('=', 2))
        .FirstOrDefault(x => x.Length == 2 && x[0].Equals(key, StringComparison.OrdinalIgnoreCase))?
        .ElementAtOrDefault(1) ?? "";
}
