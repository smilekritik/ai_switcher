using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentSwitcher.Core;
using Microsoft.Data.Sqlite;

namespace AgentSwitcher.Infrastructure;

public sealed class ProfileIdentityService(
    IProfileRepository repository,
    ICredentialVault vault,
    AppPaths paths,
    HttpClient http) : IProfileIdentityService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromDays(1);
    private static readonly Regex GoogleToken = new(@"ya29\.[A-Za-z0-9_\-]{30,}", RegexOptions.Compiled);
    private const string GoogleOAuthKey = "antigravityUnifiedStateSync.oauthToken";
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    public async Task RefreshDueAsync(CancellationToken cancellationToken = default)
    {
        if (!await _refreshGate.WaitAsync(0, cancellationToken)) return;
        try
        {
            foreach (var profile in await repository.GetProfilesAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (profile.GetIdentityCheckedAt() is { } checkedAt && DateTimeOffset.UtcNow - checkedAt < RefreshInterval)
                    continue;
                await RefreshCoreAsync(profile, DateTimeOffset.UtcNow, cancellationToken);
            }
        }
        finally { _refreshGate.Release(); }
    }

    public async Task RefreshAsync(Guid profileId, bool force = false, CancellationToken cancellationToken = default)
    {
        var profile = await repository.GetProfileAsync(profileId, cancellationToken);
        if (profile is null) return;
        var now = DateTimeOffset.UtcNow;
        if (!force && profile.GetIdentityCheckedAt() is { } checkedAt && now - checkedAt < RefreshInterval)
            return;

        await _refreshGate.WaitAsync(cancellationToken);
        try { await RefreshCoreAsync(profile, now, cancellationToken); }
        finally { _refreshGate.Release(); }
    }

    private async Task RefreshCoreAsync(AccountProfile profile, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string officialName = "";
        string pictureUrl = "";
        var identityResolved = false;
        try
        {
            var credentials = await vault.ReadAsync(profile.Id, cancellationToken);
            try
            {
                (officialName, pictureUrl, identityResolved) = profile.Provider switch
                {
                    AccountProvider.Codex => ReadCodexIdentity(credentials),
                    AccountProvider.Claude => ReadClaudeIdentity(credentials),
                    AccountProvider.Antigravity => await ReadGoogleIdentityAsync(credentials, cancellationToken),
                    _ => ("", "", false)
                };
            }
            finally
            {
                CryptographicOperations.ZeroMemory(credentials);
            }
        }
        catch
        {
            // Identity is cosmetic. Missing/expired credentials must never affect
            // switching or quota refresh, but the failed probe is still throttled.
        }

        var oldAvatar = profile.GetAvatarPath();
        var avatar = await CacheAvatarAsync(profile.Id, pictureUrl, cancellationToken) ?? oldAvatar;
        if (identityResolved && string.IsNullOrWhiteSpace(pictureUrl) && !string.IsNullOrWhiteSpace(oldAvatar))
        {
            TryDelete(oldAvatar);
            avatar = "";
        }

        // The network request may overlap a user toggling quota visibility or editing
        // the account. Merge identity into the freshest profile so the slow cosmetic
        // refresh can never resurrect stale settings.
        var latest = await repository.GetProfileAsync(profile.Id, cancellationToken) ?? profile;
        await repository.UpsertProfileAsync(latest.WithOfficialIdentity(officialName, avatar, now), cancellationToken);
    }

    private static (string Name, string Picture, bool Resolved) ReadCodexIdentity(byte[] credentials)
    {
        using var document = JsonDocument.Parse(credentials);
        var root = document.RootElement;
        var tokens = root.TryGetProperty("tokens", out var tokenNode) && tokenNode.ValueKind == JsonValueKind.Object
            ? tokenNode
            : root;
        var idToken = ReadText(tokens, "id_token") ?? ReadText(root, "id_token");
        var accessToken = ReadText(tokens, "access_token") ?? ReadText(root, "access_token");
        return (
            ReadJwtClaim(idToken, "name") ?? ReadJwtClaim(accessToken, "name") ?? "",
            ReadJwtClaim(idToken, "picture") ?? ReadJwtClaim(accessToken, "picture") ?? "",
            true);
    }

    private static (string Name, string Picture, bool Resolved) ReadClaudeIdentity(byte[] credentials)
    {
        using var archive = new ZipArchive(new MemoryStream(credentials, writable: false), ZipArchiveMode.Read);
        var entry = archive.GetEntry("code/oauth-account.json");
        if (entry is null) return ("", "", false);
        using var stream = entry.Open();
        using var document = JsonDocument.Parse(stream);
        var account = document.RootElement;
        return (
            ReadText(account, "displayName") ?? ReadText(account, "name") ?? "",
            ReadText(account, "picture") ?? ReadText(account, "avatarUrl") ??
            ReadText(account, "profilePictureUrl") ?? ReadText(account, "imageUrl") ?? "",
            true);
    }

    private async Task<(string Name, string Picture, bool Resolved)> ReadGoogleIdentityAsync(byte[] credentials, CancellationToken cancellationToken)
    {
        var accessToken = await ReadGoogleAccessTokenAsync(credentials, cancellationToken);
        if (string.IsNullOrWhiteSpace(accessToken)) return ("", "", false);

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://openidconnect.googleapis.com/v1/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode) return ("", "", false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return (ReadText(document.RootElement, "name") ?? "", ReadText(document.RootElement, "picture") ?? "", true);
    }

    private static async Task<string?> ReadGoogleAccessTokenAsync(byte[] credentials, CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(new MemoryStream(credentials, writable: false), ZipArchiveMode.Read);
        var entry = archive.GetEntry("ide/state.vscdb");
        if (entry is null) return null;

        var temp = Path.Combine(Path.GetTempPath(), "agentswitcher-identity-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            await using (var source = entry.Open())
            await using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await source.CopyToAsync(target, cancellationToken);

            var builder = new SqliteConnectionStringBuilder { DataSource = temp, Mode = SqliteOpenMode.ReadOnly };
            await using var connection = new SqliteConnection(builder.ToString());
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM ItemTable WHERE key = $key";
            command.Parameters.AddWithValue("$key", GoogleOAuthKey);
            var encoded = await command.ExecuteScalarAsync(cancellationToken) as string;
            if (string.IsNullOrWhiteSpace(encoded)) return null;
            return FindGoogleToken(Convert.FromBase64String(encoded), 0);
        }
        catch
        {
            return null;
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private async Task<string?> CacheAvatarAsync(Guid profileId, string pictureUrl, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(pictureUrl, UriKind.Absolute, out var uri) || !IsTrustedAvatarUri(uri)) return null;
        try
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 2_000_000) return null;
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            if (!mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (bytes.Length is 0 or > 2_000_000) return null;

            Directory.CreateDirectory(paths.Avatars);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()[..12];
            var extension = mediaType.ToLowerInvariant() switch
            {
                "image/png" => ".png",
                "image/webp" => ".webp",
                _ => ".jpg"
            };
            var destination = Path.Combine(paths.Avatars, $"{profileId:N}-{hash}{extension}");
            if (!File.Exists(destination)) await File.WriteAllBytesAsync(destination, bytes, cancellationToken);
            foreach (var stale in Directory.EnumerateFiles(paths.Avatars, $"{profileId:N}-*").Where(x => !x.Equals(destination, StringComparison.OrdinalIgnoreCase)))
                TryDelete(stale);
            return destination;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsTrustedAvatarUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.IsLoopback) return false;
        var host = uri.DnsSafeHost;
        string[] trusted = ["googleusercontent.com", "ggpht.com", "gravatar.com", "openai.com", "anthropic.com", "claude.ai", "auth0.com"];
        return trusted.Any(domain => host.Equals(domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
    }

    private static string? FindGoogleToken(byte[] data, int depth)
    {
        var text = Encoding.Latin1.GetString(data);
        var direct = GoogleToken.Match(text);
        if (direct.Success) return direct.Value;
        if (depth >= 2) return null;
        foreach (Match run in Regex.Matches(text, @"[A-Za-z0-9+/]{40,}={0,2}"))
        {
            var candidate = run.Value;
            var trimmed = candidate[..(candidate.Length - candidate.Length % 4)];
            if (trimmed.Length < 40) continue;
            try
            {
                var inner = FindGoogleToken(Convert.FromBase64String(trimmed), depth + 1);
                if (inner is not null) return inner;
            }
            catch { }
        }
        return null;
    }

    private static string? ReadJwtClaim(string? token, string claim)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        try
        {
            var parts = token.Split('.');
            if (parts.Length < 2) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (ReadText(document.RootElement, claim) is { } direct) return direct;
            if (document.RootElement.TryGetProperty("https://api.openai.com/auth", out var auth))
                return ReadText(auth, claim);
        }
        catch { }
        return null;
    }

    private static string? ReadText(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static void TryDelete(string path)
    {
        try { if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path); } catch { }
    }
}
