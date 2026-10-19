using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class ClaudeSessionService(
    IProfileRepository repository,
    ICredentialVault vault) : IClaudeSessionService
{
    // Resolved through the shared CLAUDE_CONFIG_DIR-aware helper (properties, not cached fields, so
    // an override set after type load is honoured) — keeps every Claude-config path consistent with
    // ApiConnectionService and lets tests redirect them off the real profile.
    private static string CodeCredentials => ClaudeConfigPaths.CodeCredentials;
    private static string ClaudeMetadata => ClaudeConfigPaths.Metadata;
    private static readonly string DesktopRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", "Claude_pzs8sxrjxfjjc", "LocalCache", "Local", "Claude-3p");
    private static readonly string[] DesktopFiles = ["Network/Cookies", "Network/Cookies-journal", "Preferences", "Local State"];
    private static readonly string[] DesktopDirectories = ["Local Storage/leveldb", "IndexedDB/app_localhost_0.indexeddb.leveldb"];
    // SemaphoreSlim (not a thread-affine Mutex): held across awaits and WaitAsync never
    // blocks the UI thread the way Mutex.WaitOne(8s) did.
    private static readonly SemaphoreSlim SwitchGate = new(1, 1);

    public bool IsRunning()
    {
        var processes = Process.GetProcessesByName("Claude");
        try { return processes.Length > 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }
    public bool IsOpen()
    {
        var processes = Process.GetProcessesByName("Claude");
        try { return processes.Any(HasVisibleWindow); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    // InspectCurrentAsync is called on every UI reload, refresh cycle and live-session check, and
    // building the bundle zips Claude Desktop's whole Local Storage / IndexedDB. Reuse the last
    // result while none of the source files changed (path + size + write time).
    private static readonly SemaphoreSlim InspectGate = new(1, 1);
    private static string? _inspectStamp;
    private static ClaudeSessionDescriptor? _inspectCached;

    public async Task<ClaudeSessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default)
    {
        await InspectGate.WaitAsync(cancellationToken);
        try
        {
            var stamp = ComputeSourceStamp();
            if (stamp == _inspectStamp)
                return _inspectCached is null ? null : _inspectCached with { BundleBytes = (byte[])_inspectCached.BundleBytes.Clone() };
            var result = await InspectCurrentCoreAsync(cancellationToken);
            // Only cache when the sources did not change while we were reading them.
            if (ComputeSourceStamp() == stamp)
            {
                _inspectStamp = stamp;
                _inspectCached = result is null ? null : result with { BundleBytes = (byte[])result.BundleBytes.Clone() };
            }
            else
            {
                _inspectStamp = null;
                _inspectCached = null;
            }
            return result;
        }
        finally { InspectGate.Release(); }
    }

    private static void InvalidateInspectCache()
    {
        _inspectStamp = null;
        _inspectCached = null;
    }

    private static string ComputeSourceStamp()
    {
        var sb = new StringBuilder();
        void AddFile(string path)
        {
            var info = new FileInfo(path);
            sb.Append(path).Append('|');
            if (info.Exists) sb.Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks);
            sb.Append(';');
        }
        AddFile(CodeCredentials);
        AddFile(ClaudeMetadata);
        foreach (var relative in DesktopFiles) AddFile(DesktopPath(relative));
        foreach (var relative in DesktopDirectories)
        {
            var directory = DesktopPath(relative);
            if (!Directory.Exists(directory)) { sb.Append(directory).Append("|-;"); continue; }
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)) AddFile(file);
            }
            catch (IOException) { sb.Append(Guid.NewGuid()); }
            catch (UnauthorizedAccessException) { sb.Append(Guid.NewGuid()); }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private async Task<ClaudeSessionDescriptor?> InspectCurrentCoreAsync(CancellationToken cancellationToken)
    {
        var hasCode = File.Exists(CodeCredentials);
        var hasDesktop = DesktopFiles.Any(x => File.Exists(DesktopPath(x))) || DesktopDirectories.Any(x => Directory.Exists(DesktopPath(x)));
        if (!hasCode && !hasDesktop) return null;

        var fingerprintMaterial = Array.Empty<byte>();
        var plan = "";
        var email = "";
        var name = "";
        JsonElement? oauthAccount = null;
        byte[]? accountUuidBytes = null;
        if (File.Exists(ClaudeMetadata))
        {
            var metadataBytes = await File.ReadAllBytesAsync(ClaudeMetadata, cancellationToken);
            try
            {
                using var metadata = JsonDocument.Parse(metadataBytes);
                if (metadata.RootElement.TryGetProperty("oauthAccount", out var account))
                {
                    oauthAccount = account.Clone();
                    email = ReadText(account, "emailAddress") ?? "";
                    name = ReadText(account, "displayName") ?? "";
                    plan = ReadText(account, "seatTier") ?? ReadText(account, "billingType") ?? "";
                    accountUuidBytes = ReadSecret(account, "accountUuid");
                }
            }
            finally { CryptographicOperations.ZeroMemory(metadataBytes); }
        }
        if (hasCode)
        {
            var bytes = await File.ReadAllBytesAsync(CodeCredentials, cancellationToken);
            try
            {
                using var json = JsonDocument.Parse(bytes);
                if (json.RootElement.TryGetProperty("claudeAiOauth", out var oauth))
                {
                    fingerprintMaterial = ReadSecret(oauth, "refreshToken") ?? ReadSecret(oauth, "accessToken") ?? [];
                    var codePlan = ReadText(oauth, "subscriptionType") ?? ReadText(oauth, "rateLimitTier");
                    if (!string.IsNullOrWhiteSpace(codePlan)) plan = codePlan;
                }
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        if (fingerprintMaterial.Length == 0)
        {
            var cookies = DesktopPath("Network/Cookies");
            if (File.Exists(cookies))
            {
                var cookieBytes = await File.ReadAllBytesAsync(cookies, cancellationToken);
                if (cookieBytes.Length > 0) fingerprintMaterial = cookieBytes;
            }
        }
        // If neither Claude Code credentials nor Claude Desktop cookies exist, the session is logged out!
        if (fingerprintMaterial.Length == 0) return null;

        if (accountUuidBytes is { Length: > 0 })
        {
            fingerprintMaterial = accountUuidBytes;
        }

        var fingerprint = Convert.ToHexString(SHA256.HashData(fingerprintMaterial));
        CryptographicOperations.ZeroMemory(fingerprintMaterial);
        var bundle = await CreateBundleAsync(oauthAccount, cancellationToken);
        return new ClaudeSessionDescriptor(fingerprint, hasDesktop, hasCode, plan, bundle, email, name);
    }

    public async Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default)
    {
        var session = await InspectCurrentAsync(cancellationToken);
        if (session is null) return null;
        var profile = await repository.FindByFingerprintAsync(session.Fingerprint, cancellationToken);
        return profile?.Provider == AccountProvider.Claude ? profile : null;
    }

    public async Task<AccountProfile> CaptureCurrentAsync(string displayName, string note = "", CancellationToken cancellationToken = default)
    {
        var wasRunning = IsRunning();
        if (wasRunning) await StopAsync(cancellationToken);
        try
        {
            var session = await InspectCurrentAsync(cancellationToken) ?? throw new InvalidOperationException("Active Claude session not found.");
            var existing = await repository.FindByFingerprintAsync(session.Fingerprint, cancellationToken)
                ?? (await repository.GetProfilesAsync(cancellationToken)).FirstOrDefault(x => x.Provider == AccountProvider.Claude && x.IsActive);
            var now = DateTimeOffset.UtcNow;
            var resolvedName = (displayName.Contains("current session", StringComparison.OrdinalIgnoreCase) || displayName.Contains("текущая сессия", StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrWhiteSpace(session.SuggestedName) ? session.SuggestedName : Clean(displayName);
            var metadata = AccountProfileExtensions.MergeMetadata(
                existing?.Note ?? "",
                ("plan", session.PlanType),
                ("desktop", session.HasDesktop.ToString()),
                ("code", session.HasCode.ToString()),
                ("note", string.IsNullOrWhiteSpace(note) ? null : note.Trim()));
            var profile = existing is { Provider: AccountProvider.Claude }
                ? existing with
                {
                    DisplayName = resolvedName,
                    Email = session.SuggestedEmail,
                    Note = metadata,
                    Fingerprint = session.Fingerprint,
                    Status = AccountStatus.Active,
                    IsActive = true,
                    LastUsedAt = now,
                    UpdatedAt = now
                }
                : new AccountProfile(Guid.NewGuid(), resolvedName, session.SuggestedEmail, metadata, "#D97757", session.Fingerprint,
                    AccountStatus.Active, true, now, now, now, AccountProvider.Claude);
            await vault.SaveAsync(profile.Id, session.BundleBytes, cancellationToken);
            await repository.UpsertProfileAsync(profile, cancellationToken);
            await repository.SetActiveAsync(profile.Id, now, cancellationToken);
            await repository.AddHistoryAsync("claude-capture", profile.Id, $"Claude: Saved session \"{profile.DisplayName}\"", true, cancellationToken);
            return profile with { IsActive = true, Status = AccountStatus.Active };
        }
        finally { if (wasRunning) await LaunchAsync(cancellationToken); }
    }

    public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default) =>
        SwitchAsync(targetProfileId, relaunch, null, cancellationToken);

    public async Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default)
    {
        var locked = false;
        byte[]? rollback = null;
        var currentPhase = SwitchPhase.SavingCurrentSession;
        AccountProfile? current = null;
        try
        {
            locked = await SwitchGate.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
            if (!locked) return new(false, null, targetProfileId, null, "Another Claude switch is already in progress.");
            var target = await repository.GetProfileAsync(targetProfileId, cancellationToken);
            if (target is null || target.Provider != AccountProvider.Claude) return new(false, null, targetProfileId, null, "Claude profile not found.");

            currentPhase = SwitchPhase.SavingCurrentSession;
            progress?.Report(new SwitchProgress(SwitchPhase.SavingCurrentSession, AccountProvider.Claude));

            current = await GetLiveProfileAsync(cancellationToken);
            var currentSession = await InspectCurrentAsync(cancellationToken);
            if (currentSession is not null && current is null)
                return new(false, null, targetProfileId, null, "Current Claude session is not saved yet.", true, SwitchPhase.SavingCurrentSession);

            currentPhase = SwitchPhase.ClosingProcesses;
            progress?.Report(new SwitchProgress(SwitchPhase.ClosingProcesses, AccountProvider.Claude));

            await StopAsync(cancellationToken);
            var live = await InspectCurrentAsync(cancellationToken);
            rollback = live?.BundleBytes;
            if (current is not null && live is not null) await vault.SaveAsync(current.Id, live.BundleBytes, cancellationToken);

            currentPhase = SwitchPhase.RestoringTargetSession;
            progress?.Report(new SwitchProgress(SwitchPhase.RestoringTargetSession, AccountProvider.Claude));

            var targetBundle = await vault.ReadAsync(targetProfileId, cancellationToken);
            await RestoreBundleAsync(targetBundle, cancellationToken);

            currentPhase = SwitchPhase.VerifyingAccount;
            progress?.Report(new SwitchProgress(SwitchPhase.VerifyingAccount, AccountProvider.Claude));

            var verified = await InspectCurrentAsync(cancellationToken);
            var identityOk = verified is not null && (
                verified.Fingerprint == target.Fingerprint ||
                (!string.IsNullOrWhiteSpace(verified.SuggestedEmail) && !string.IsNullOrWhiteSpace(target.Email) &&
                 string.Equals(verified.SuggestedEmail, target.Email, StringComparison.OrdinalIgnoreCase)));
            if (!identityOk) throw new CryptographicException("Claude session verification failed after switch.");
            await repository.SetActiveAsync(target.Id, DateTimeOffset.UtcNow, cancellationToken);
            var sourceName = current?.DisplayName;
            var transition = sourceName is not null ? $"{sourceName} → {target.DisplayName}" : target.DisplayName;
            await repository.AddHistoryAsync("claude-switch", target.Id, $"Claude: {transition}", true, cancellationToken);

            if (relaunch)
            {
                currentPhase = SwitchPhase.LaunchingProcesses;
                progress?.Report(new SwitchProgress(SwitchPhase.LaunchingProcesses, AccountProvider.Claude));
                await LaunchAsync(cancellationToken);
            }

            currentPhase = SwitchPhase.Completed;
            progress?.Report(new SwitchProgress(SwitchPhase.Completed, AccountProvider.Claude));

            return new(true, current?.Id, target.Id, null, "Claude session switched.");
        }
        catch (Exception ex)
        {
            if (rollback is not null) try { await RestoreBundleAsync(rollback, cancellationToken); } catch { }
            var sourceName = current?.DisplayName;
            var targetProfile = await repository.GetProfileAsync(targetProfileId, cancellationToken);
            var targetName = targetProfile?.DisplayName ?? targetProfileId.ToString();
            var transition = sourceName is not null ? $"{sourceName} → {targetName}" : targetName;
            await repository.AddHistoryAsync("claude-switch", targetProfileId, $"Claude: {transition} — {ex.Message}", false, cancellationToken);
            if (relaunch) await LaunchAsync(cancellationToken);
            return new(false, null, targetProfileId, null, "Failed to switch Claude. Original session restored: " + ex.Message, false, currentPhase);
        }
        finally
        {
            if (rollback is not null) CryptographicOperations.ZeroMemory(rollback);
            if (locked) SwitchGate.Release();
        }
    }

    private const string OAuthTokenEndpoint = "https://api.anthropic.com/v1/oauth/token";
    private const string ClaudeCodeClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public async Task<bool> RefreshTokenIfExpiredAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(CodeCredentials)) return false;
            var bytes = await File.ReadAllBytesAsync(CodeCredentials, cancellationToken);
            var node = System.Text.Json.Nodes.JsonNode.Parse(bytes);
            var oauth = node?["claudeAiOauth"];
            var refreshToken = oauth?["refreshToken"]?.GetValue<string>();
            if (string.IsNullOrEmpty(refreshToken)) return false;

            // Refresh only when the access token is expired or within 5 minutes of expiry;
            // otherwise leave the freshly-rotated token Claude Code itself may hold untouched.
            var expiresAt = oauth?["expiresAt"]?.GetValue<long>() ?? 0;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (expiresAt > nowMs + 300_000) return false;

            using var request = new HttpRequestMessage(HttpMethod.Post, OAuthTokenEndpoint)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { grant_type = "refresh_token", refresh_token = refreshToken, client_id = ClaudeCodeClientId }),
                    Encoding.UTF8, "application/json")
            };
            // Without a Claude Code user agent the edge answers 403 and the token is never renewed.
            request.Headers.UserAgent.ParseAdd(ClaudeUsageProvider.UserAgent);
            using var response = await Http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return false;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            var root = doc.RootElement;
            var newAccess = root.TryGetProperty("access_token", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            if (string.IsNullOrEmpty(newAccess)) return false;
            var newRefresh = root.TryGetProperty("refresh_token", out var rr) && rr.ValueKind == JsonValueKind.String ? rr.GetString() : refreshToken;
            var expiresIn = root.TryGetProperty("expires_in", out var ei) && ei.TryGetInt64(out var v) ? v : 3600;

            oauth!["accessToken"] = newAccess;
            oauth["refreshToken"] = newRefresh;
            oauth["expiresAt"] = nowMs + expiresIn * 1000;

            // Anthropic rotates refresh tokens. If Claude Code renewed the token while our request
            // was in flight, its file already holds the newer pair: keep it rather than overwrite
            // it with ours (one of the two would be signed out).
            var latest = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllBytesAsync(CodeCredentials, cancellationToken));
            if (latest?["claudeAiOauth"]?["refreshToken"]?.GetValue<string>() != refreshToken) return false;

            // Atomic write-back so a crash mid-write can't leave a truncated credentials file.
            var outBytes = Encoding.UTF8.GetBytes(node!.ToJsonString());
            var temp = CodeCredentials + ".switch-" + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllBytesAsync(temp, outBytes, cancellationToken);
                File.Move(temp, CodeCredentials, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public Task LaunchAsync(CancellationToken cancellationToken = default)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", "shell:AppsFolder\\Claude_pzs8sxrjxfjjc!Claude") { UseShellExecute = true });
        return Task.CompletedTask;
    }

    public async Task LaunchLoginAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(new ProcessStartInfo(
            "powershell.exe",
            "-NoProfile -Command \"claude auth login\"")
        {
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Normal
        }) ?? throw new InvalidOperationException("Could not start Claude Code sign-in.");
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0) throw new InvalidOperationException("Claude Code sign-in did not complete successfully.");
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        var clearPasses = 0;
        while (DateTimeOffset.UtcNow < deadline && clearPasses < 3)
        {
            ct.ThrowIfCancellationRequested();
            var processes = Process.GetProcessesByName("Claude");
            if (processes.Length == 0)
            {
                clearPasses++;
                await Task.Delay(250, ct);
                continue;
            }

            clearPasses = 0;
            foreach (var process in processes)
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                finally { process.Dispose(); }
            }
            await Task.Delay(300, ct);
        }

        var remaining = Process.GetProcessesByName("Claude");
        try
        {
            if (remaining.Length > 0)
                throw new InvalidOperationException("Claude processes did not terminate completely. Switch cancelled before modifying files.");
        }
        finally { foreach (var process in remaining) process.Dispose(); }

        await WaitForDesktopFilesUnlockedAsync(ct);
    }

    private static bool HasVisibleWindow(Process process)
    {
        try { return process.MainWindowHandle != IntPtr.Zero && IsWindowVisible(process.MainWindowHandle); }
        catch (InvalidOperationException) { return false; }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    private static async Task<byte[]> CreateBundleAsync(JsonElement? oauthAccount, CancellationToken ct)
    {
        await using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            if (File.Exists(CodeCredentials)) await AddFileAsync(archive, CodeCredentials, "code/.credentials.json", ct);
            if (oauthAccount is not null)
            {
                var entry = archive.CreateEntry("code/oauth-account.json", CompressionLevel.Fastest);
                await using var stream = entry.Open();
                await JsonSerializer.SerializeAsync(stream, oauthAccount.Value, cancellationToken: ct);
            }
            foreach (var relative in DesktopFiles)
                if (File.Exists(DesktopPath(relative))) await AddFileAsync(archive, DesktopPath(relative), "desktop/" + relative.Replace('\\', '/'), ct);
            foreach (var relative in DesktopDirectories)
                if (Directory.Exists(DesktopPath(relative)))
                    foreach (var file in Directory.EnumerateFiles(DesktopPath(relative), "*", SearchOption.AllDirectories))
                        await AddFileAsync(archive, file, "desktop/" + Path.GetRelativePath(DesktopRoot, file).Replace('\\', '/'), ct);
        }
        return output.ToArray();
    }

    private static async Task RestoreBundleAsync(byte[] bundle, CancellationToken ct)
    {
        InvalidateInspectCache();
        var temp = Path.Combine(Path.GetTempPath(), "claude-switch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using var archive = new ZipArchive(new MemoryStream(bundle, false), ZipArchiveMode.Read);
            foreach (var entry in archive.Entries)
            {
                var destination = SafeCombine(temp, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await using var source = entry.Open();
                await using var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                await source.CopyToAsync(target, ct);
            }
            foreach (var relative in DesktopDirectories)
            {
                var source = Path.Combine(temp, "desktop", relative.Replace('/', Path.DirectorySeparatorChar));
                if (!Directory.Exists(source)) continue;
                var target = DesktopPath(relative);
                EnsureUnder(target, DesktopRoot);
                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Directory.Move(source, target);
            }
            foreach (var relative in DesktopFiles)
            {
                var source = Path.Combine(temp, "desktop", relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(source)) await AtomicCopyAsync(source, DesktopPath(relative), ct);
            }
            // Commit the identity-bearing Code metadata only after every Desktop
            // file has been restored. A sharing violation can no longer leave a
            // target identity paired with the previous Desktop session.
            var code = Path.Combine(temp, "code", ".credentials.json");
            if (File.Exists(code)) await AtomicCopyAsync(code, CodeCredentials, ct);
            var oauth = Path.Combine(temp, "code", "oauth-account.json");
            if (File.Exists(oauth)) await MergeOauthAccountAsync(oauth, ct);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            InvalidateInspectCache();
        }
    }

    private static async Task AddFileAsync(ZipArchive archive, string source, string name, CancellationToken ct)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, true);
        await using var output = entry.Open();
        await input.CopyToAsync(output, ct);
    }

    private static async Task AtomicCopyAsync(string source, string destination, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + ".switch-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var input = File.OpenRead(source))
            await using (var output = File.Create(temp))
                await input.CopyToAsync(output, ct);
            for (var attempt = 0; ; attempt++)
            {
                try { File.Move(temp, destination, true); break; }
                catch (IOException) when (attempt < 19) { await Task.Delay(250, ct); }
            }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static async Task WaitForDesktopFilesUnlockedAsync(CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
        foreach (var relative in DesktopFiles)
        {
            var path = DesktopPath(relative);
            if (!File.Exists(path)) continue;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    break;
                }
                catch (IOException) when (DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(250, ct);
                }
                catch (UnauthorizedAccessException) when (DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(250, ct);
                }
            }
        }
    }

    private static async Task MergeOauthAccountAsync(string oauthPath, CancellationToken ct)
    {
        var account = JsonDocument.Parse(await File.ReadAllBytesAsync(oauthPath, ct)).RootElement.Clone();
        var root = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (File.Exists(ClaudeMetadata))
        {
            using var existing = JsonDocument.Parse(await File.ReadAllBytesAsync(ClaudeMetadata, ct));
            foreach (var property in existing.RootElement.EnumerateObject()) root[property.Name] = property.Value.Clone();
        }
        root["oauthAccount"] = account;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(root);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ClaudeMetadata)!);
            var temp = ClaudeMetadata + ".switch-" + Guid.NewGuid().ToString("N");
            await File.WriteAllBytesAsync(temp, bytes, ct);
            File.Move(temp, ClaudeMetadata, true);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string DesktopPath(string relative) { var path = Path.GetFullPath(Path.Combine(DesktopRoot, relative.Replace('/', Path.DirectorySeparatorChar))); EnsureUnder(path, DesktopRoot); return path; }
    private static string SafeCombine(string root, string relative) { var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar))); EnsureUnder(path, root); return path; }
    private static void EnsureUnder(string path, string root) { if (!path.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid path in Claude session."); }
    private static byte[]? ReadSecret(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? Encoding.UTF8.GetBytes(value.GetString()!) : null;
    private static string? ReadText(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string Clean(string value) => string.IsNullOrWhiteSpace(value) ? "Claude — current session" : value.Trim();
}
