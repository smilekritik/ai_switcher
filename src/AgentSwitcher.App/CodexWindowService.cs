using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.App;

internal sealed record WindowModel(string Id, string Name);
internal enum WindowOutcome { Sent, Unavailable, Login, Exhausted, Duplicate, Timeout, Failed, MissingCli, Skipped }
internal sealed class WindowSkippedException : Exception;
internal sealed record WindowResult(string Name, WindowOutcome Outcome, DateTimeOffset? ResetAt = null, DateTimeOffset? PreviousReset = null)
{
    public bool SameWindow => PreviousReset is { } before && ResetAt is { } after &&
        (after - before).Duration() <= TimeSpan.FromMinutes(1);
}

internal sealed record WindowStep(int Index, int Total, Guid Id, string Name, WindowResult? Result);
internal sealed record WindowRequest(WindowModel Model, IReadOnlySet<Guid> ProfileIds);

internal sealed class WindowSelection
{
    private readonly HashSet<Guid> _excluded = [];
    public bool Includes(Guid id) => !_excluded.Contains(id);

    public void Set(Guid id, bool selected)
    {
        if (selected) _excluded.Remove(id);
        else _excluded.Add(id);
    }

    public WindowRequest? CreateRequest(IEnumerable<Guid> profiles, WindowModel? model)
    {
        if (model == null) return null;
        var ids = profiles.Where(Includes).ToHashSet();
        return ids.Count == 0 ? null : new WindowRequest(model, ids);
    }
}

public sealed partial class CodexWindowService(AppPaths paths, IProfileRepository repository, ICredentialVault vault,
    ILiveAuthStore live, IAuthSessionInspector inspector, IUsageRefreshService usage)
{
    private readonly string _settings = Path.Combine(paths.Root, "codex-window-model.json");
    internal WindowModelCatalog Catalog { get; } = new(paths.Root, TimeProvider.System);
    private readonly SemaphoreSlim _running = new(1, 1);
    internal WindowAutomation Automation { get; } = new(paths.Root, TimeProvider.System);

    internal WindowModel? Selected { get; private set; }

    internal void Load()
    {
        Catalog.Load();
        Automation.Load();
        try
        {
            if (File.Exists(_settings) && JsonSerializer.Deserialize<WindowModel>(File.ReadAllText(_settings)) is { } model &&
                !string.IsNullOrWhiteSpace(model.Id) && !string.IsNullOrWhiteSpace(model.Name)) Selected = model;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    internal void Save(WindowModel? model)
    {
        if (model == null)
        {
            File.Delete(_settings);
            Selected = null;
            return;
        }
        File.WriteAllText(_settings + ".tmp", JsonSerializer.Serialize(model));
        File.Move(_settings + ".tmp", _settings, true);
        Selected = model;
    }

    internal static IEnumerable<AccountProfile> Targets(IEnumerable<AccountProfile> profiles, WindowRequest? request = null) =>
        profiles.Where(p => p.Provider == AccountProvider.Codex && !p.IsPaused && p.Status != AccountStatus.Paused &&
                            (request == null || request.ProfileIds.Contains(p.Id)))
            .OrderByDescending(p => p.IsActive).ThenBy(p => p.DisplayName);

    internal async Task<List<AccountProfile>> AccountsAsync(Guid? only, CancellationToken token) =>
        Targets(await repository.GetProfilesAsync(token)).Where(p => only == null || p.Id == only).ToList();

    internal static AccountProfile? CatalogAccount(IEnumerable<AccountProfile> accounts) =>
        accounts.FirstOrDefault(x => x.Status != AccountStatus.ReauthRequired);

    internal Task<ModelCatalog> ModelsAsync(AccountProfile account, CancellationToken token, ModelCatalog? rejected = null) =>
        Catalog.GetAsync(async ct =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await using var server = new CodexWindowClient();
            await LoginAsync(server.Protocol, account, null, timeout.Token);
            return await server.Protocol.ModelsAsync(timeout.Token);
        }, token, rejected);

    internal async Task MaintainCatalogAsync(CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), token);
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!Catalog.Fresh && (await repository.GetSettingsAsync(token)).TrackCodex)
                {
                    var first = CatalogAccount(await AccountsAsync(null, token));
                    if (first != null) await Task.Run(() => ModelsAsync(first, token), token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception) { /* Keep the last successful list available offline. */ }
            var age = DateTimeOffset.UtcNow - Catalog.Current?.UpdatedAt;
            var delay = age is { } elapsed && elapsed >= TimeSpan.Zero && elapsed < WindowModelCatalog.Lifetime
                ? WindowModelCatalog.Lifetime - elapsed : WindowModelCatalog.Lifetime;
            await Task.Delay(delay, token);
        }
    }

    internal async Task RunAsync(WindowRequest request, IProgress<WindowStep> progress,
        CancellationToken token)
    {
        await _running.WaitAsync(token);
        try
        {
            var model = request.Model;
            var catalog = Catalog.Current;
            AccountProfile? rejected = null;
            var profiles = Targets(await repository.GetProfilesAsync(token), request).ToList();
            var seen = new HashSet<string>();
            for (var i = 0; i < profiles.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var profile = profiles[i];
                progress.Report(new(i, profiles.Count, profile.Id, profile.DisplayName, null));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(80));
                WindowResult result;
                try { result = await ProcessAsync(profile, model, seen, timeout.Token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (OperationCanceledException) { result = new(profile.DisplayName, WindowOutcome.Timeout); }
                catch (FileNotFoundException ex) when (ex.Message == "Codex CLI") { result = new(profile.DisplayName, WindowOutcome.MissingCli); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or CryptographicException or InvalidDataException or FileNotFoundException)
                {
                    result = new(profile.DisplayName, WindowOutcome.Login);
                }
                catch (NotSupportedException)
                {
                    rejected ??= profile;
                    result = new(profile.DisplayName, WindowOutcome.Unavailable);
                }
                catch (Exception) { result = new(profile.DisplayName, WindowOutcome.Failed); }
                progress.Report(new(i + 1, profiles.Count, profile.Id, profile.DisplayName, result));
            }
            if (rejected != null && catalog != null && !token.IsCancellationRequested)
            {
                // Refresh once per batch. A failed turn must never be resubmitted.
                try { await ModelsAsync(rejected, token, catalog); }
                catch (Exception) { /* Keep the original account results. */ }
            }
        }
        finally { _running.Release(); }
    }

    private async Task<bool> LoginAsync(CodexWindowProtocol client, AccountProfile profile, HashSet<string>? seen, CancellationToken token)
    {
        var session = await SessionAsync(profile, token);
        try
        {
            var identity = session.UserFingerprint ?? session.Fingerprint;
            if (seen != null && !seen.Add(identity)) return false;
            using var document = JsonDocument.Parse(session.AuthBytes);
            var root = document.RootElement;
            var tokens = root.TryGetProperty("tokens", out var nested) ? nested : root;
            var access = tokens.TryGetProperty("access_token", out var value) ? value.GetString() : root.GetProperty("access_token").GetString();
            if (string.IsNullOrEmpty(access)) throw new UnauthorizedAccessException();
            await client.LoginAsync(access, session.AccountId, token);
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(session.AuthBytes); }
    }

    private async Task<WindowResult> ProcessAsync(AccountProfile profile, WindowModel model, HashSet<string> seen,
        CancellationToken token, WindowReset? resetEvent = null)
    {
        var refreshed = await usage.RefreshOneAsync(profile.Id, token);
        if (refreshed?.Current is not { Success: true } current)
            return new(profile.DisplayName, refreshed?.CurrentStatus == AccountStatus.ReauthRequired ? WindowOutcome.Login : WindowOutcome.Failed);
        if (AccountStatusMapper.IsQuotaExhausted(AccountProvider.Codex, current))
            return new(profile.DisplayName, WindowOutcome.Exhausted);
        if (resetEvent != null && !Automation.CanSend(resetEvent, refreshed.Profile, current))
            return new(profile.DisplayName, WindowOutcome.Skipped);
        var previousReset = current.Windows.FirstOrDefault(q => q.WindowSeconds == 18000)?.ResetAt;

        await using (var server = new CodexWindowClient())
        {
            if (!await LoginAsync(server.Protocol, profile, seen, token))
                return new(profile.DisplayName, WindowOutcome.Duplicate);
            await server.Protocol.SendOneAsync(model.Id, token, async () =>
            {
                if (resetEvent == null)
                {
                    Automation.ManualSend(profile.Id);
                    return true;
                }
                if (!(await repository.GetSettingsAsync(token)).TrackCodex ||
                    await repository.GetProfileAsync(profile.Id, token) is not { } latest ||
                    latest.Fingerprint != refreshed.Profile.Fingerprint) return false;
                return Automation.Reserve(resetEvent, latest, current);
            });
        }

        DateTimeOffset? reset = null;
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(3), token);
                var after = await usage.RefreshOneAsync(profile.Id, token);
                if (after?.Current is { Success: true } updated)
                    reset = updated.Windows.FirstOrDefault(q => q.WindowSeconds == 18000)?.ResetAt;
                if (reset > DateTimeOffset.UtcNow) break;
            }
        }
        catch (Exception) { /* A missing refresh does not undo a completed turn. */ }
        return new(profile.DisplayName, WindowOutcome.Sent, ResetAt: reset, PreviousReset: previousReset);
    }

    private async Task<SessionDescriptor> SessionAsync(AccountProfile profile, CancellationToken token)
    {
        SessionDescriptor? Match(byte[] bytes)
        {
            try
            {
                var session = inspector.Inspect(bytes);
                if (CodexSessionMatcher.Matches(profile, session)) return session;
                CryptographicOperations.ZeroMemory(session.AuthBytes);
                return null;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        if (profile.IsActive && await live.ReadAsync(token) is { Length: > 0 } current && Match(current) is { } matched)
            return matched;
        return Match(await vault.ReadAsync(profile.Id, token)) ?? throw new UnauthorizedAccessException();
    }
}
