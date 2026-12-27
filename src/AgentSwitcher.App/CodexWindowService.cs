using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.App;

internal sealed record WindowModel(string Id, string Name);
internal enum WindowOutcome { Scanned, Sent, Unavailable, Login, Exhausted, Duplicate, Timeout, Failed, MissingCli }
internal sealed record WindowResult(string Name, WindowOutcome Outcome, IReadOnlyList<WindowModel>? Models = null,
    DateTimeOffset? ResetAt = null, DateTimeOffset? PreviousReset = null)
{
    public bool SameWindow => PreviousReset is { } before && ResetAt is { } after &&
        (after - before).Duration() <= TimeSpan.FromMinutes(1);
}

internal sealed record WindowStep(int Index, int Total, Guid Id, string Name, WindowResult? Result);
internal sealed record WindowRequest(WindowModel Model, IReadOnlySet<Guid> ProfileIds);

internal sealed class WindowSelection
{
    private readonly HashSet<Guid> _excluded = [];

    public void Set(Guid id, bool selected)
    {
        if (selected) _excluded.Remove(id);
        else _excluded.Add(id);
    }

    public static bool Supports(WindowStep step, WindowModel? model) =>
        model != null && step.Result?.Models?.Any(m => m.Id == model.Id) == true;

    public WindowRequest? CreateRequest(IEnumerable<WindowStep> rows, WindowModel? model)
    {
        if (model == null) return null;
        var ids = rows.Where(r => Supports(r, model) && !_excluded.Contains(r.Id)).Select(r => r.Id).ToHashSet();
        return ids.Count == 0 ? null : new WindowRequest(model, ids);
    }
}

public sealed class CodexWindowService(AppPaths paths, IProfileRepository repository, ICredentialVault vault,
    ILiveAuthStore live, IAuthSessionInspector inspector, IUsageRefreshService usage)
{
    private readonly string _settings = Path.Combine(paths.Root, "codex-window-model.json");
    private int _running;

    internal WindowModel? Selected { get; private set; }

    internal void Load()
    {
        try
        {
            if (File.Exists(_settings) && JsonSerializer.Deserialize<WindowModel>(File.ReadAllText(_settings)) is { } model &&
                !string.IsNullOrWhiteSpace(model.Id) && !string.IsNullOrWhiteSpace(model.Name)) Selected = model;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    internal void Save(WindowModel model)
    {
        File.WriteAllText(_settings + ".tmp", JsonSerializer.Serialize(model));
        File.Move(_settings + ".tmp", _settings, true);
        Selected = model;
    }

    internal static IEnumerable<AccountProfile> Targets(IEnumerable<AccountProfile> profiles, WindowRequest? request = null) =>
        profiles.Where(p => p.Provider == AccountProvider.Codex && !p.IsPaused && p.Status != AccountStatus.Paused &&
                            (request == null || request.ProfileIds.Contains(p.Id)))
            .OrderByDescending(p => p.IsActive).ThenBy(p => p.DisplayName);

    internal static IEnumerable<(WindowModel Model, int Count)> Choices(IEnumerable<WindowResult> results) =>
        results.SelectMany(r => r.Models ?? []).GroupBy(m => m.Id, StringComparer.Ordinal)
            .Select(g => (Model: g.First(), Count: g.Count()))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Model.Name);

    internal async Task RunAsync(WindowRequest? request, IProgress<WindowStep> progress,
        CancellationToken token)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) throw new InvalidOperationException();
        try
        {
            var model = request?.Model;
            var profiles = Targets(await repository.GetProfilesAsync(token), request).ToList();
            var seen = new HashSet<string>();
            for (var i = 0; i < profiles.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var profile = profiles[i];
                progress.Report(new(i, profiles.Count, profile.Id, profile.DisplayName, null));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(model == null ? 30 : 80));
                WindowResult result;
                try { result = await ProcessAsync(profile, model, seen, timeout.Token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (OperationCanceledException) { result = new(profile.DisplayName, WindowOutcome.Timeout); }
                catch (FileNotFoundException ex) when (ex.Message == "Codex CLI") { result = new(profile.DisplayName, WindowOutcome.MissingCli); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or CryptographicException or InvalidDataException or FileNotFoundException)
                {
                    result = new(profile.DisplayName, WindowOutcome.Login);
                }
                catch (Exception) { result = new(profile.DisplayName, WindowOutcome.Failed); }
                progress.Report(new(i + 1, profiles.Count, profile.Id, profile.DisplayName, result));
            }
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private async Task<WindowResult> ProcessAsync(AccountProfile profile, WindowModel? model, HashSet<string> seen, CancellationToken token)
    {
        DateTimeOffset? previousReset = null;
        if (model != null)
        {
            var refreshed = await usage.RefreshOneAsync(profile.Id, token);
            if (refreshed?.Current is not { Success: true } current)
                return new(profile.DisplayName, refreshed?.CurrentStatus == AccountStatus.ReauthRequired ? WindowOutcome.Login : WindowOutcome.Failed);
            if (AccountStatusMapper.IsQuotaExhausted(AccountProvider.Codex, current))
                return new(profile.DisplayName, WindowOutcome.Exhausted);
            previousReset = current.Windows.FirstOrDefault(q => q.WindowSeconds == 18000)?.ResetAt;
        }

        await using (var server = new CodexWindowClient())
        {
            var client = server.Protocol;
            var session = await SessionAsync(profile, token);
            try
            {
                var identity = session.UserFingerprint ?? session.Fingerprint;
                if (!seen.Add(identity)) return new(profile.DisplayName, WindowOutcome.Duplicate);
                using var document = JsonDocument.Parse(session.AuthBytes);
                var root = document.RootElement;
                var tokens = root.TryGetProperty("tokens", out var nested) ? nested : root;
                var access = tokens.TryGetProperty("access_token", out var value) ? value.GetString() : root.GetProperty("access_token").GetString();
                if (string.IsNullOrEmpty(access)) throw new UnauthorizedAccessException();
                await client.LoginAsync(access, session.AccountId, token);
            }
            finally { CryptographicOperations.ZeroMemory(session.AuthBytes); }

            var models = await client.ModelsAsync(token);
            if (model == null) return new(profile.DisplayName, WindowOutcome.Scanned, models);
            if (!models.Any(m => m.Id == model.Id)) return new(profile.DisplayName, WindowOutcome.Unavailable);
            await client.SendOneAsync(model.Id, token);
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
