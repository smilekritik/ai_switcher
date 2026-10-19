namespace AgentSwitcher.Core;

public sealed class AccountSwitchService(
    IProfileRepository profiles,
    ICredentialVault vault,
    IAuthSessionInspector inspector,
    ILiveAuthStore liveStore,
    ICodexProcessService processes,
    IBackupService backups) : IAccountSwitchService
{
    private const string MutexName = "Local\\AgentSwitcher.Switch";

    public async Task<SessionDescriptor?> GetLiveSessionAsync(CancellationToken cancellationToken = default)
    {
        var bytes = await liveStore.ReadAsync(cancellationToken);
        if (bytes is null || bytes.Length == 0) return null;
        try
        {
            return inspector.Inspect(bytes);
        }
        catch
        {
            return null;
        }
    }

    public async Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default)
    {
        var session = await GetLiveSessionAsync(cancellationToken);
        if (session is null) return null;
        var profile = await profiles.FindByFingerprintAsync(session.Fingerprint, cancellationToken);
        if (profile is null && !string.IsNullOrWhiteSpace(session.SuggestedEmail))
        {
            profile = (await profiles.GetProfilesAsync(cancellationToken))
                .FirstOrDefault(x => x.Provider == AccountProvider.Codex
                    && !string.IsNullOrWhiteSpace(x.Email)
                    && string.Equals(x.Email, session.SuggestedEmail, StringComparison.OrdinalIgnoreCase));
        }
        return profile?.Provider == AccountProvider.Codex ? profile : null;
    }

    public async Task<AccountProfile> CaptureCurrentAsync(
        string displayName,
        string email,
        string note,
        CancellationToken cancellationToken = default)
    {
        var session = await GetLiveSessionAsync(cancellationToken)
            ?? throw new InvalidOperationException("Current auth.json was not found. Please sign in to Codex first.");

        var existing = await profiles.FindByFingerprintAsync(session.Fingerprint, cancellationToken);
        if (existing is null && !string.IsNullOrWhiteSpace(session.SuggestedEmail))
        {
            // Same real account can re-auth with a rotated token. Match by email so a
            // re-capture updates the existing Codex profile in place instead of creating
            // a duplicate row that then can't be reconciled by fingerprint.
            existing = (await profiles.GetProfilesAsync(cancellationToken))
                .FirstOrDefault(x => x.Provider == AccountProvider.Codex
                    && !string.IsNullOrWhiteSpace(x.Email)
                    && string.Equals(x.Email, session.SuggestedEmail, StringComparison.OrdinalIgnoreCase));
        }
        var now = DateTimeOffset.UtcNow;
        var profile = existing is null
            ? new AccountProfile(Guid.NewGuid(), Clean(displayName, "New account"), Clean(email, session.SuggestedEmail ?? ""),
                note.Trim(), PickColor(session.Fingerprint), session.Fingerprint, AccountStatus.Active, true, now, now, now)
            : existing with
            {
                DisplayName = Clean(displayName, existing.DisplayName),
                Email = Clean(email, existing.Email),
                Note = note.Trim(),
                // The live session is the truth: a re-auth rotates the account_id hash, so a
                // row matched by e-mail must adopt the fresh fingerprint (Claude/Antigravity
                // captures already do this). Otherwise every later switch misidentifies the
                // session as "unknown" and the account looks knocked out.
                Fingerprint = session.Fingerprint,
                Status = AccountStatus.Active,
                IsActive = true,
                LastUsedAt = now,
                UpdatedAt = now
            };

        await vault.SaveAsync(profile.Id, session.AuthBytes, cancellationToken);
        await profiles.UpsertProfileAsync(profile, cancellationToken);
        await profiles.SetActiveAsync(profile.Id, now, cancellationToken);
        await profiles.AddHistoryAsync("capture", profile.Id, $"Codex: Saved session \"{profile.DisplayName}\"", true, cancellationToken);
        return profile with { IsActive = true };
    }

    public async Task<SwitchResult> PrepareNewLoginAsync(CancellationToken cancellationToken = default)
    {
        using var guard = AcquireMutex();
        var live = await GetLiveSessionAsync(cancellationToken);
        if (live is not null)
        {
            // Strict fingerprint match within Codex profiles only. A different fingerprint is
            // a different (unknown) session: block and keep it on disk instead of merging it
            // into a foreign vault slot by e-mail guess.
            var current = await profiles.FindByFingerprintAsync(live.Fingerprint, cancellationToken);
            if (current is not null && current.Provider != AccountProvider.Codex)
                current = null;

            if (current is null)
            {
                return new SwitchResult(false, null, null, null,
                    "Current session is not saved yet.", true);
            }

            await vault.SaveAsync(current.Id, live.AuthBytes, cancellationToken);
        }

        if (processes.IsRunning())
        {
            await processes.StopAsync(cancellationToken);
        }

        var backupId = await backups.CreateAsync(live?.AuthBytes, cancellationToken);
        await liveStore.RemoveAsync(cancellationToken);
        await processes.LaunchLoginAsync(cancellationToken);
        await profiles.AddHistoryAsync("new-login", null, "Codex: Opened sign-in for new account", true, cancellationToken);
        return new SwitchResult(true, null, null, backupId, "Sign in to your Codex account and save the session.");
    }

    public Task<SwitchResult> SwitchAsync(
        Guid targetProfileId,
        bool stopRunningCodex,
        CancellationToken cancellationToken = default) =>
        SwitchAsync(targetProfileId, stopRunningCodex, null, cancellationToken);

    public async Task<SwitchResult> SwitchAsync(
        Guid targetProfileId,
        bool stopRunningCodex,
        IProgress<SwitchProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        using var guard = AcquireMutex();
        var target = await profiles.GetProfileAsync(targetProfileId, cancellationToken)
            ?? throw new InvalidOperationException("Profile not found.");
        if (target.Provider != AccountProvider.Codex)
        {
            return new SwitchResult(false, null, targetProfileId, null,
                "Codex profile not found.", false, SwitchPhase.SavingCurrentSession);
        }

        var currentPhase = SwitchPhase.SavingCurrentSession;
        progress?.Report(new SwitchProgress(SwitchPhase.SavingCurrentSession, AccountProvider.Codex));

        var live = await GetLiveSessionAsync(cancellationToken);
        AccountProfile? previous = null;
        if (live is not null)
        {
            // Identify the live session strictly by fingerprint within Codex profiles.
            // A different fingerprint is a different (unknown) session: block and ask the
            // user to save it instead of silently overwriting a foreign vault slot — that
            // silent merge is what knocked saved accounts out with someone else's tokens.
            previous = await profiles.FindByFingerprintAsync(live.Fingerprint, cancellationToken);
            if (previous is not null && previous.Provider != AccountProvider.Codex)
                previous = null;

            if (previous is null)
            {
                return new SwitchResult(false, null, target.Id, null,
                    "Save the current unknown session before switching.", true, SwitchPhase.SavingCurrentSession);
            }
            await vault.SaveAsync(previous.Id, live.AuthBytes, cancellationToken);
        }

        currentPhase = SwitchPhase.ClosingProcesses;
        progress?.Report(new SwitchProgress(SwitchPhase.ClosingProcesses, AccountProvider.Codex));

        if (processes.IsRunning())
        {
            if (!stopRunningCodex)
            {
                return new SwitchResult(false, previous?.Id, target.Id, null, "Codex is running. Close it or allow the app to close it.", false, SwitchPhase.ClosingProcesses);
            }
            await processes.StopAsync(cancellationToken);
        }

        var backupId = await backups.CreateAsync(live?.AuthBytes, cancellationToken);
        try
        {
            currentPhase = SwitchPhase.RestoringTargetSession;
            progress?.Report(new SwitchProgress(SwitchPhase.RestoringTargetSession, AccountProvider.Codex));

            // The target session comes only from its own encrypted vault slot. Never fall
            // back to stray files on disk: activating foreign bytes here is exactly how a
            // saved account gets replaced by the wrong session.
            var targetBytes = await vault.ReadAsync(target.Id, cancellationToken);

            var expected = inspector.Inspect(targetBytes);
            var belongsToTarget = string.Equals(expected.Fingerprint, target.Fingerprint, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(expected.SuggestedEmail)
                    && !string.IsNullOrWhiteSpace(target.Email)
                    && string.Equals(expected.SuggestedEmail, target.Email, StringComparison.OrdinalIgnoreCase));
            if (!belongsToTarget)
            {
                throw new InvalidOperationException(
                    $"Saved session does not belong to account “{target.DisplayName}”. Click 'Repair session' or sign in again.");
            }

            await liveStore.ReplaceAtomicAsync(targetBytes, cancellationToken);

            currentPhase = SwitchPhase.VerifyingAccount;
            progress?.Report(new SwitchProgress(SwitchPhase.VerifyingAccount, AccountProvider.Codex));

            var written = await GetLiveSessionAsync(cancellationToken)
                ?? throw new InvalidOperationException("auth.json was not found after writing.");
            if (!string.Equals(expected.Fingerprint, written.Fingerprint, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Written session verification failed.");
            }

            var now = DateTimeOffset.UtcNow;
            await profiles.SetActiveAsync(target.Id, now, cancellationToken);
            var sourceName = previous?.DisplayName;
            var transition = sourceName is not null ? $"{sourceName} → {target.DisplayName}" : target.DisplayName;
            await profiles.AddHistoryAsync("switch", target.Id, $"Codex: {transition}", true, cancellationToken);

            currentPhase = SwitchPhase.Completed;
            progress?.Report(new SwitchProgress(SwitchPhase.Completed, AccountProvider.Codex));

            return new SwitchResult(true, previous?.Id, target.Id, backupId, $"Activated account “{target.DisplayName}”.");
        }
        catch (Exception ex)
        {
            // Restore the exact pre-switch session captured above — never a stale "latest"
            // backup file, which may belong to a days-old account and would knock the
            // current session out. When there was no live session, remove the partial
            // write instead of resurrecting an unrelated one.
            try
            {
                if (live?.AuthBytes is not null)
                    await liveStore.ReplaceAtomicAsync(live.AuthBytes, cancellationToken);
                else
                    await liveStore.RemoveAsync(cancellationToken);
            }
            catch { }
            var sourceName = previous?.DisplayName;
            var transition = sourceName is not null ? $"{sourceName} → {target.DisplayName}" : target.DisplayName;
            await profiles.AddHistoryAsync("switch", target.Id, $"Codex: {transition} — {ex.Message}", false, cancellationToken);
            var msg = ex is System.Security.Cryptography.CryptographicException or InvalidDataException
                ? "Encrypted session data is corrupted or from another user context. Click 'Repair session' or sign in again."
                : ex.Message;
            return new SwitchResult(false, previous?.Id, target.Id, backupId, $"Failed to switch account: {msg}", false, currentPhase);
        }
        finally
        {
            await backups.PruneAsync(cancellationToken);
        }
    }

    public async Task<SwitchResult> RestoreLatestAsync(CancellationToken cancellationToken = default)
    {
        using var guard = AcquireMutex();
        if (processes.IsRunning()) await processes.StopAsync(cancellationToken);
        var bytes = await backups.ReadLatestAsync(cancellationToken);
        if (bytes is null) return new SwitchResult(false, null, null, null, "No backups available.");
        inspector.Inspect(bytes);
        await liveStore.ReplaceAtomicAsync(bytes, cancellationToken);
        await profiles.AddHistoryAsync("restore", null, "Codex: Restored latest backup", true, cancellationToken);
        return new SwitchResult(true, null, null, null, "Latest backup was restored.");
    }

    private static IDisposable AcquireMutex()
    {
        var mutex = new Mutex(false, MutexName);
        if (!mutex.WaitOne(TimeSpan.FromSeconds(10)))
        {
            mutex.Dispose();
            throw new TimeoutException("Another switch operation is already in progress.");
        }
        return new MutexGuard(mutex);
    }

    private static string Clean(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string PickColor(string fingerprint)
    {
        string[] colors = ["#2F80ED", "#27AE60", "#9B51E0", "#F2994A", "#2193A6", "#6B7280"];
        return colors[Math.Abs(fingerprint.GetHashCode()) % colors.Length];
    }

    private sealed class MutexGuard(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
            mutex.Dispose();
        }
    }
}
