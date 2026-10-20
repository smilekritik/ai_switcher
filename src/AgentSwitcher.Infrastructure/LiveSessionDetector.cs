using System.Security.Cryptography;
using System.Text;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class LiveSessionDetector(
    IProfileRepository repository,
    ICredentialVault vault,
    ILiveAuthStore liveAuthStore,
    IAuthSessionInspector inspector,
    IUsageProvider codexUsageProvider,
    IClaudeSessionService claudeSessions,
    IClaudeUsageProvider claudeUsageProvider,
    IAntigravitySessionService antigravitySessions,
    IAntigravityUsageProvider antigravityUsageProvider,
    IAntigravityLiveClient antigravityLiveClient) : ILiveSessionDetector
{
    public async Task<DetectedLiveSession?> DetectAsync(
        AccountProvider provider,
        bool fetchUsage = true,
        CancellationToken cancellationToken = default)
    {
        var allProfiles = await repository.GetProfilesAsync(cancellationToken);
        var providerProfiles = allProfiles.Where(x => x.Provider == provider).ToList();
        var activeProfile = providerProfiles.FirstOrDefault(x => x.IsActive);

        DetectedLiveSession? detected = null;
        switch (provider)
        {
            case AccountProvider.Codex:
            {
                var bytes = await liveAuthStore.ReadAsync(cancellationToken);
                if (bytes is null || bytes.Length == 0)
                {
                    detected = null;
                    break;
                }

                SessionDescriptor desc;
                try
                {
                    desc = inspector.Inspect(bytes);
                }
                catch
                {
                    detected = null;
                    break;
                }

                var email = desc.SuggestedEmail ?? "";
                // Same rule as switching and refresh: never match a Codex session by e-mail alone.
                var matched = CodexSessionMatcher.Find(providerProfiles, desc)
                    ?? await RepairCodexProfileFromVaultAsync(allProfiles, desc, cancellationToken);
                string fingerprint;
                try
                {
                    fingerprint = matched?.Fingerprint ?? CodexSessionMatcher.FingerprintForNewProfile(allProfiles, desc);
                }
                catch (InvalidOperationException)
                {
                    // Indistinguishable from a saved workspace member: report it, but it cannot be saved separately.
                    fingerprint = desc.Fingerprint;
                }

                var isMismatch = matched is not null
                    ? (activeProfile is null || matched.Id != activeProfile.Id)
                    : (!string.IsNullOrWhiteSpace(email) || activeProfile is null);

                UsageSnapshot? usage = null;
                var plan = "";
                if (fetchUsage)
                {
                    try
                    {
                        usage = await codexUsageProvider.FetchAsync(matched?.Id ?? Guid.Empty, bytes, cancellationToken);
                        if (usage is not null && !string.IsNullOrWhiteSpace(usage.PlanType)) plan = usage.PlanType;
                    }
                    catch { }
                }

                var displayName = matched?.DisplayName ?? (!string.IsNullOrWhiteSpace(email) ? email.Split('@')[0] : "Codex Session");
                detected = new DetectedLiveSession(
                    AccountProvider.Codex,
                    email,
                    displayName,
                    fingerprint,
                    plan,
                    usage,
                    isMismatch,
                    matched,
                    bytes,
                    HasValidAuth: true);
                break;
            }

            case AccountProvider.Claude:
            {
                var live = await claudeSessions.InspectCurrentAsync(cancellationToken);
                if (live is null)
                {
                    detected = null;
                    break;
                }

                var email = live.SuggestedEmail ?? "";
                var fingerprint = live.Fingerprint;
                var matched = providerProfiles.FirstOrDefault(x =>
                    x.Fingerprint == fingerprint ||
                    (!string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(x.Email) && string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase)));

                var isMismatch = matched is not null
                    ? (activeProfile is null || matched.Id != activeProfile.Id)
                    : (!string.IsNullOrWhiteSpace(email) || activeProfile is null);

                UsageSnapshot? usage = null;
                var plan = live.PlanType;
                if (fetchUsage && live.BundleBytes.Length > 0)
                {
                    try
                    {
                        var tempProfile = matched ?? new AccountProfile(Guid.Empty, live.SuggestedName, email, "", "#D97757", fingerprint, AccountStatus.Available, false, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, AccountProvider.Claude);
                        usage = await claudeUsageProvider.FetchAsync(tempProfile, live.BundleBytes, cancellationToken);
                        if (usage is not null && !string.IsNullOrWhiteSpace(usage.PlanType)) plan = usage.PlanType;
                    }
                    catch { }
                }

                var displayName = matched?.DisplayName ?? (!string.IsNullOrWhiteSpace(live.SuggestedName) ? live.SuggestedName : (!string.IsNullOrWhiteSpace(email) ? email.Split('@')[0] : "Claude Session"));
                detected = new DetectedLiveSession(
                    AccountProvider.Claude,
                    email,
                    displayName,
                    fingerprint,
                    plan,
                    usage,
                    isMismatch,
                    matched,
                    live.BundleBytes,
                    HasValidAuth: true);
                break;
            }

            case AccountProvider.Antigravity:
            {
                var live = await antigravitySessions.InspectCurrentAsync(cancellationToken);
                AntigravityLiveData? liveData = null;
                // The live client hits the Antigravity language server over HTTPS on 127.0.0.1 with
                // a multi-second timeout and port scan. Only pay that cost when usage is actually
                // requested (explicit refresh / background poll). On a plain list render
                // (fetchUsage:false — e.g. selecting the Antigravity tab) identity/plan come from
                // the local InspectCurrentAsync read, exactly as Codex and Claude already behave;
                // fetching quota here made the tab visibly slow to populate.
                if (fetchUsage)
                {
                    try
                    {
                        liveData = await antigravityLiveClient.FetchAsync(cancellationToken);
                    }
                    catch { }
                }

                if (live is null && (liveData is null || string.IsNullOrWhiteSpace(liveData.Email) || liveData.Email.Equals("antigravity.user@google.com", StringComparison.OrdinalIgnoreCase)))
                {
                    detected = null;
                    break;
                }

                var email = (!string.IsNullOrWhiteSpace(liveData?.Email) && !liveData.Email.Equals("antigravity.user@google.com", StringComparison.OrdinalIgnoreCase))
                    ? liveData.Email
                    : (live?.SuggestedEmail ?? "");
                if (email.Equals("antigravity.user@google.com", StringComparison.OrdinalIgnoreCase)) email = "";

                var fingerprint = live?.Fingerprint ?? (liveData is not null ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email + ":" + liveData.Plan))) : "");
                var plan = !string.IsNullOrWhiteSpace(liveData?.Plan) ? liveData.Plan : (live?.PlanType ?? "Google AI Pro");

                var matched = providerProfiles.FirstOrDefault(x =>
                    (!string.IsNullOrWhiteSpace(fingerprint) && x.Fingerprint == fingerprint) ||
                    (!string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(x.Email) && string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase)));

                var isMismatch = matched is not null
                    ? (activeProfile is null || matched.Id != activeProfile.Id)
                    : (!string.IsNullOrWhiteSpace(email) || live?.HasProfileIdentityMarker == true || activeProfile is null);

                UsageSnapshot? usage = null;
                if (liveData is not null && liveData.Windows.Count > 0)
                {
                    usage = new UsageSnapshot(matched?.Id ?? Guid.Empty, liveData.Windows, DateTimeOffset.UtcNow, true, "Данные получены из Antigravity IDE", plan);
                }
                else if (fetchUsage && live is not null && live.BundleBytes.Length > 0)
                {
                    try
                    {
                        var tempProfile = matched ?? new AccountProfile(Guid.Empty, live.SuggestedName, email, "", "#4285F4", fingerprint, AccountStatus.Available, false, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, AccountProvider.Antigravity);
                        usage = await antigravityUsageProvider.FetchAsync(tempProfile, live.BundleBytes, cancellationToken);
                    }
                    catch { }
                }

                var displayName = matched?.DisplayName ?? (!string.IsNullOrWhiteSpace(liveData?.Name) ? liveData.Name : (!string.IsNullOrWhiteSpace(live?.SuggestedName) ? live.SuggestedName : (!string.IsNullOrWhiteSpace(email) ? email.Split('@')[0] : "Antigravity Session")));
                detected = new DetectedLiveSession(
                    AccountProvider.Antigravity,
                    email,
                    displayName,
                    fingerprint,
                    plan,
                    usage,
                    isMismatch,
                    matched,
                    live?.BundleBytes,
                    HasValidAuth: true);
                break;
            }

            default:
                detected = null;
                break;
        }

        // Reconcile saved profile active state with reality
        if (detected is null)
        {
            // Antigravity rewrites/locks state.vscdb while starting and immediately
            // after OAuth completes. A single unreadable probe is not proof of logout;
            // clearing the active profile here made Add account enter the destructive
            // new-login flow. A stopped IDE remains authoritative and is reconciled.
            var antigravityMayBeStarting = provider == AccountProvider.Antigravity && antigravitySessions.IsRunning();
            if (activeProfile is not null && !antigravityMayBeStarting)
            {
                await repository.ClearActiveAsync(provider, cancellationToken);
            }
        }
        else
        {
            if (detected.MatchedProfile is not null)
            {
                if (activeProfile?.Id != detected.MatchedProfile.Id)
                {
                    await repository.SetActiveAsync(detected.MatchedProfile.Id, DateTimeOffset.UtcNow, cancellationToken);
                }
            }
            else
            {
                // Live session exists but is unsaved: no saved profile should be considered active
                if (activeProfile is not null)
                {
                    await repository.ClearActiveAsync(provider, cancellationToken);
                }
            }
        }

        return detected;
    }

    public async Task<AccountProfile> ImportDetectedSessionAsync(
        DetectedLiveSession detected,
        string? customName = null,
        CancellationToken cancellationToken = default)
    {
        if (!detected.IsSaveable || detected.SessionBytes is null || detected.SessionBytes.Length == 0)
        {
            throw new InvalidOperationException("Cannot save or import an empty or unauthenticated live session.");
        }

        var now = DateTimeOffset.UtcNow;
        var name = !string.IsNullOrWhiteSpace(customName)
            ? customName.Trim()
            : (!string.IsNullOrWhiteSpace(detected.DisplayName)
                ? detected.DisplayName
                : (!string.IsNullOrWhiteSpace(detected.Email) ? detected.Email.Split('@')[0] : $"{detected.Provider} Account"));

        if (detected.Provider == AccountProvider.Codex)
            return await ImportCodexAsync(detected, name, customName, now, cancellationToken);

        AccountProfile profile;
        if (detected.MatchedProfile is not null)
        {
            profile = detected.MatchedProfile with
            {
                DisplayName = !string.IsNullOrWhiteSpace(customName) ? customName.Trim() : detected.MatchedProfile.DisplayName,
                Email = !string.IsNullOrWhiteSpace(detected.Email) ? detected.Email : detected.MatchedProfile.Email,
                Fingerprint = !string.IsNullOrWhiteSpace(detected.Fingerprint) ? detected.Fingerprint : detected.MatchedProfile.Fingerprint,
                Status = AccountStatus.Active,
                IsActive = true,
                LastUsedAt = now,
                UpdatedAt = now
            };
        }
        else
        {
            var color = PickColor(detected.Fingerprint, detected.Provider);
            var note = detected.Provider switch
            {
                AccountProvider.Claude => $"plan={detected.PlanType};desktop=True;code=True",
                AccountProvider.Antigravity => $"plan={detected.PlanType};ide=True;desktop=True",
                _ => ""
            };
            profile = new AccountProfile(
                Guid.NewGuid(),
                name,
                detected.Email,
                note,
                color,
                detected.Fingerprint,
                AccountStatus.Active,
                true,
                now,
                now,
                now,
                detected.Provider);
        }

        if (detected.SessionBytes is not null && detected.SessionBytes.Length > 0)
        {
            await vault.SaveAsync(profile.Id, detected.SessionBytes, cancellationToken);
        }

        await repository.UpsertProfileAsync(profile, cancellationToken);
        await repository.SetActiveAsync(profile.Id, now, cancellationToken);

        if (detected.Usage is not null && detected.Usage.Windows.Count > 0)
        {
            await repository.SaveUsageAsync(detected.Usage with { ProfileId = profile.Id }, cancellationToken);
        }

        await repository.AddHistoryAsync("live-import", profile.Id, $"{profile.Provider}: Imported live session \"{profile.DisplayName}\"", true, cancellationToken);
        return profile with { IsActive = true, Status = AccountStatus.Active };
    }

    // A profile saved by an older version may carry a fingerprint its own saved session no longer
    // produces. If that saved copy is this live session (same workspace, same person), fix the
    // stored fingerprint and treat the profile as matched instead of reporting a foreign session.
    private async Task<AccountProfile?> RepairCodexProfileFromVaultAsync(IReadOnlyList<AccountProfile> all, SessionDescriptor live, CancellationToken cancellationToken)
    {
        foreach (var profile in all.Where(x => x.Provider == AccountProvider.Codex))
        {
            SessionDescriptor saved;
            try
            {
                if (!await vault.ExistsAsync(profile.Id, cancellationToken)) continue;
                var bytes = await vault.ReadAsync(profile.Id, cancellationToken);
                try { saved = inspector.Inspect(bytes); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            catch { continue; }
            if (saved.Fingerprint != live.Fingerprint || saved.UserFingerprint != live.UserFingerprint) continue;
            if (CodexSessionMatcher.RepairedFingerprint(profile, saved, all) is not { } repaired) continue;
            var updated = CodexSessionMatcher.Stamp(profile with { Fingerprint = repaired, UpdatedAt = DateTimeOffset.UtcNow }, saved);
            if (!CodexSessionMatcher.Matches(updated, live)) continue;
            await repository.UpsertProfileAsync(updated, cancellationToken);
            return updated;
        }
        return null;
    }

    // Codex import re-checks the identity against the bytes being saved (the detection may be
    // a few seconds old) and never re-points an existing profile at a different person.
    private async Task<AccountProfile> ImportCodexAsync(DetectedLiveSession detected, string name, string? customName, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var session = inspector.Inspect(detected.SessionBytes!);
        var all = await repository.GetProfilesAsync(cancellationToken);
        var matched = CodexSessionMatcher.Find(all, session);
        var profile = matched is not null
            ? matched with
            {
                DisplayName = !string.IsNullOrWhiteSpace(customName) ? customName.Trim() : matched.DisplayName,
                Email = string.IsNullOrWhiteSpace(matched.Email) ? session.SuggestedEmail ?? "" : matched.Email,
                Status = AccountStatus.Active,
                IsActive = true,
                LastUsedAt = now,
                UpdatedAt = now
            }
            : new AccountProfile(Guid.NewGuid(), name, session.SuggestedEmail ?? detected.Email, "",
                PickColor(session.Fingerprint, AccountProvider.Codex), CodexSessionMatcher.FingerprintForNewProfile(all, session),
                AccountStatus.Active, true, now, now, now, AccountProvider.Codex);
        profile = CodexSessionMatcher.Stamp(profile, session);

        await vault.SaveAsync(profile.Id, session.AuthBytes, cancellationToken);
        await repository.UpsertProfileAsync(profile, cancellationToken);
        await repository.SetActiveAsync(profile.Id, now, cancellationToken);
        if (detected.Usage is not null && detected.Usage.Windows.Count > 0)
            await repository.SaveUsageAsync(detected.Usage with { ProfileId = profile.Id }, cancellationToken);
        await repository.AddHistoryAsync("live-import", profile.Id, $"{profile.Provider}: Imported live session \"{profile.DisplayName}\"", true, cancellationToken);
        return profile with { IsActive = true, Status = AccountStatus.Active };
    }

    private static string PickColor(string fingerprint, AccountProvider provider)
    {
        if (provider == AccountProvider.Antigravity) return "#4285F4";
        if (provider == AccountProvider.Claude) return "#D97757";
        string[] colors = ["#2F80ED", "#27AE60", "#9B51E0", "#F2994A", "#2193A6", "#10A37F"];
        return colors[Math.Abs(fingerprint.GetHashCode()) % colors.Length];
    }
}
