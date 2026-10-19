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

    private readonly SemaphoreSlim _repairGate = new(1, 1);
    private bool _identitiesRepaired;

    public async Task RepairProfileIdentitiesAsync(CancellationToken cancellationToken = default)
    {
        if (_identitiesRepaired) return;
        await _repairGate.WaitAsync(cancellationToken);
        try
        {
            if (_identitiesRepaired) return;
            var all = (await profiles.GetProfilesAsync(cancellationToken)).ToList();
            foreach (var profile in all.Where(x => x.Provider == AccountProvider.Codex).ToList())
            {
                SessionDescriptor saved;
                try
                {
                    if (!await vault.ExistsAsync(profile.Id, cancellationToken)) continue;
                    saved = inspector.Inspect(await vault.ReadAsync(profile.Id, cancellationToken));
                }
                catch { continue; } // unreadable slot: leave the profile exactly as it is

                var updated = profile;
                var ownsFingerprint = profile.Fingerprint == saved.Fingerprint ||
                    (!string.IsNullOrEmpty(saved.UserFingerprint) && profile.Fingerprint == saved.UserFingerprint);
                if (!ownsFingerprint)
                {
                    // An older version stored a fingerprint that the profile's own saved session no
                    // longer produces. Adopt the session's identity when it is plainly the same
                    // account (same or unknown e-mail) and no other profile already holds it.
                    var sameEmail = string.IsNullOrWhiteSpace(profile.Email) || string.IsNullOrWhiteSpace(saved.SuggestedEmail) ||
                        string.Equals(profile.Email.Trim(), saved.SuggestedEmail.Trim(), StringComparison.OrdinalIgnoreCase);
                    if (!sameEmail) continue;
                    string? free = new[] { saved.Fingerprint, saved.UserFingerprint }
                        .FirstOrDefault(fp => !string.IsNullOrEmpty(fp) && all.All(x => x.Fingerprint != fp));
                    if (free is null) continue;
                    updated = updated with { Fingerprint = free };
                }
                // Record who the saved session belongs to unless the profile already says otherwise.
                updated = CodexSessionMatcher.Stamp(updated, saved);
                if (ReferenceEquals(updated, profile)) continue;
                updated = updated with { UpdatedAt = DateTimeOffset.UtcNow };
                await profiles.UpsertProfileAsync(updated, cancellationToken);
                all[all.FindIndex(x => x.Id == updated.Id)] = updated;
            }
            _identitiesRepaired = true;
        }
        finally { _repairGate.Release(); }
    }

    public async Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default)
    {
        await RepairProfileIdentitiesAsync(cancellationToken);
        var session = await GetLiveSessionAsync(cancellationToken);
        if (session is null) return null;
        return CodexSessionMatcher.Find(await profiles.GetProfilesAsync(cancellationToken), session);
    }

    public async Task<AccountProfile> CaptureCurrentAsync(
        string displayName,
        string email,
        string note,
        CancellationToken cancellationToken = default)
    {
        await RepairProfileIdentitiesAsync(cancellationToken);
        var session = await GetLiveSessionAsync(cancellationToken)
            ?? throw new InvalidOperationException("Current auth.json was not found. Please sign in to Codex first.");

        // Only the same person in the same workspace updates an existing profile. An e-mail
        // match alone is not enough: one e-mail can own a personal plan and a company seat, and
        // merging them overwrote the other account's saved tokens (see CodexSessionMatcher).
        var all = await profiles.GetProfilesAsync(cancellationToken);
        var existing = CodexSessionMatcher.Find(all, session);
        if (existing is null && !string.IsNullOrWhiteSpace(session.SuggestedEmail))
        {
            // A leftover row for this e-mail that has no saved session at all (e.g. its slot was
            // lost) is safe to reuse: there are no tokens in it that could be overwritten.
            foreach (var candidate in all.Where(x => x.Provider == AccountProvider.Codex &&
                         string.Equals(x.Email.Trim(), session.SuggestedEmail.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                if (await vault.ExistsAsync(candidate.Id, cancellationToken)) continue;
                existing = candidate with { Fingerprint = CodexSessionMatcher.FingerprintForNewProfile(all.Where(x => x.Id != candidate.Id), session) };
                break;
            }
        }
        var now = DateTimeOffset.UtcNow;
        var profile = existing is null
            ? new AccountProfile(Guid.NewGuid(), Clean(displayName, "New account"), Clean(email, session.SuggestedEmail ?? ""),
                note.Trim(), PickColor(session.Fingerprint), CodexSessionMatcher.FingerprintForNewProfile(all, session),
                AccountStatus.Active, true, now, now, now)
            : existing with
            {
                DisplayName = Clean(displayName, existing.DisplayName),
                Email = Clean(email, existing.Email),
                Note = MergeUserNote(existing.Note, note),
                Status = AccountStatus.Active,
                IsActive = true,
                LastUsedAt = now,
                UpdatedAt = now
            };
        profile = CodexSessionMatcher.Stamp(profile, session);

        await vault.SaveAsync(profile.Id, session.AuthBytes, cancellationToken);
        await profiles.UpsertProfileAsync(profile, cancellationToken);
        await profiles.SetActiveAsync(profile.Id, now, cancellationToken);
        await profiles.AddHistoryAsync("capture", profile.Id, $"Codex: Saved session \"{profile.DisplayName}\"", true, cancellationToken);
        return profile with { IsActive = true };
    }

    public async Task<SwitchResult> PrepareNewLoginAsync(CancellationToken cancellationToken = default)
    {
        await RepairProfileIdentitiesAsync(cancellationToken);
        using var guard = AcquireSwitchLock();
        var live = await GetLiveSessionAsync(cancellationToken);
        AccountProfile? current = null;
        if (live is not null)
        {
            // A session that matches no saved profile is unknown: block and keep it on disk
            // instead of merging it into another account's vault slot.
            current = CodexSessionMatcher.Find(await profiles.GetProfilesAsync(cancellationToken), live);
            if (current is null)
            {
                return new SwitchResult(false, null, null, null,
                    "Current session is not saved yet.", true);
            }
        }

        // Close Codex before touching auth.json: a running Codex keeps the old account's tokens in
        // memory and can write a refreshed (rotated) copy back over whatever we put there.
        if (processes.IsRunning())
        {
            await processes.StopAsync(cancellationToken);
        }

        if (current is not null && live is not null)
            live = await SaveFreshestAsync(current, live, cancellationToken);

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
        await RepairProfileIdentitiesAsync(cancellationToken);
        using var guard = AcquireSwitchLock();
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
            previous = CodexSessionMatcher.Find(await profiles.GetProfilesAsync(cancellationToken), live);

            if (previous is null)
            {
                return new SwitchResult(false, null, target.Id, null,
                    "Save the current unknown session before switching.", true, SwitchPhase.SavingCurrentSession);
            }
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

        // Save the outgoing account only after Codex is closed: it may have rotated the tokens
        // while running or exiting, and saving the older copy would leave the vault with a
        // refresh token the server no longer accepts.
        if (previous is not null && live is not null)
            live = await SaveFreshestAsync(previous, live, cancellationToken);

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
            if (!CodexSessionMatcher.Matches(target, expected))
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
        using var guard = AcquireSwitchLock();
        if (processes.IsRunning()) await processes.StopAsync(cancellationToken);
        var bytes = await backups.ReadLatestAsync(cancellationToken);
        if (bytes is null) return new SwitchResult(false, null, null, null, "No backups available.");
        inspector.Inspect(bytes);
        await liveStore.ReplaceAtomicAsync(bytes, cancellationToken);
        await profiles.AddHistoryAsync("restore", null, "Codex: Restored latest backup", true, cancellationToken);
        return new SwitchResult(true, null, null, null, "Latest backup was restored.");
    }

    // Re-reads auth.json (Codex is closed by now) and stores the freshest copy of the outgoing
    // account in its vault slot. If the file meanwhile holds someone else, the copy read before
    // closing is kept — foreign tokens are never written into this account's slot.
    private async Task<SessionDescriptor> SaveFreshestAsync(AccountProfile owner, SessionDescriptor earlier, CancellationToken cancellationToken)
    {
        var fresh = await GetLiveSessionAsync(cancellationToken);
        var session = fresh is not null && CodexSessionMatcher.Matches(owner, fresh) ? fresh : earlier;
        await vault.SaveAsync(owner.Id, session.AuthBytes, cancellationToken);
        var stamped = CodexSessionMatcher.Stamp(owner, session);
        if (!ReferenceEquals(stamped, owner)) await profiles.UpsertProfileAsync(stamped with { UpdatedAt = DateTimeOffset.UtcNow }, cancellationToken);
        return session;
    }

    // In-process gate plus a machine-wide named mutex (shared with the `as` CLI). A Mutex is owned
    // by the thread that acquired it, but a switch awaits and resumes on other threads (always so
    // for Auto-Failover, which runs on the thread pool), so releasing it there failed and left the
    // mutex held. The mutex now lives on a dedicated thread for the duration of the switch.
    private static readonly SemaphoreSlim LocalSwitchGate = new(1, 1);

    private static IDisposable AcquireSwitchLock()
    {
        if (!LocalSwitchGate.Wait(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("Another switch operation is already in progress.");
        try
        {
            return CrossProcessLock.Acquire(MutexName, TimeSpan.FromSeconds(10), LocalSwitchGate);
        }
        catch
        {
            LocalSwitchGate.Release();
            throw;
        }
    }

    // Keeps the app's own metadata on the profile (plan, reset credits, user stamp…) and only
    // replaces the user's note. Callers either pass the profile's full note back or a plain note
    // typed by the user; an empty note leaves the existing one untouched.
    private static string MergeUserNote(string existingNote, string note)
    {
        var trimmed = note.Trim();
        if (trimmed.Length == 0 || trimmed == existingNote) return existingNote;
        if (trimmed.Contains('=')) return trimmed;
        return AccountProfileExtensions.MergeMetadata(existingNote, ("note", trimmed));
    }

    private static string Clean(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string PickColor(string fingerprint)
    {
        string[] colors = ["#2F80ED", "#27AE60", "#9B51E0", "#F2994A", "#2193A6", "#6B7280"];
        return colors[Math.Abs(fingerprint.GetHashCode()) % colors.Length];
    }

    private sealed class CrossProcessLock : IDisposable
    {
        private readonly ManualResetEventSlim _release = new(false);
        private readonly SemaphoreSlim _localGate;
        private readonly Thread _owner;
        private int _disposed;

        private CrossProcessLock(SemaphoreSlim localGate, Thread owner)
        {
            _localGate = localGate;
            _owner = owner;
        }

        public static CrossProcessLock Acquire(string name, TimeSpan timeout, SemaphoreSlim localGate)
        {
            var acquired = new ManualResetEventSlim(false);
            Exception? failure = null;
            CrossProcessLock? result = null;
            var thread = new Thread(() =>
            {
                using var mutex = new Mutex(false, name);
                bool owned;
                try { owned = mutex.WaitOne(timeout); }
                catch (AbandonedMutexException) { owned = true; } // previous holder died; we own it now
                if (!owned)
                {
                    failure = new TimeoutException("Another switch operation is already in progress.");
                    acquired.Set();
                    return;
                }
                acquired.Set();
                result!._release.Wait();
                try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
            }) { IsBackground = true, Name = "AgentSwitcher switch lock" };
            result = new CrossProcessLock(localGate, thread);
            thread.Start();
            acquired.Wait();
            if (failure is not null) throw failure;
            return result;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            _release.Set();
            _owner.Join(TimeSpan.FromSeconds(5));
            _localGate.Release();
        }
    }
}
