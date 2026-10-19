using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class ClaudeUsageProvider(HttpClient httpClient) : IClaudeUsageProvider
{
    private static readonly Uri UsageUri = new("https://api.anthropic.com/oauth/usage");

    public async Task<UsageSnapshot> FetchAsync(AccountProfile profile, ReadOnlyMemory<byte> sessionBundle, CancellationToken cancellationToken = default)
    {
        byte[]? credentials = null;
        byte[]? tokenBytes = null;
        try
        {
            using var archive = new ZipArchive(new MemoryStream(sessionBundle.ToArray(), false), ZipArchiveMode.Read);
            var entry = archive.GetEntry("code/.credentials.json");
            if (entry is null) return Failed(profile.Id, "Claude Code credentials are not present.");
            await using (var stream = entry.Open())
            await using (var output = new MemoryStream()) { await stream.CopyToAsync(output, cancellationToken); credentials = output.ToArray(); }
            using var document = JsonDocument.Parse(credentials);
            if (!document.RootElement.TryGetProperty("claudeAiOauth", out var oauth) || !oauth.TryGetProperty("accessToken", out var access) || access.ValueKind != JsonValueKind.String)
                return Failed(profile.Id, "Claude OAuth token is not present.");
            tokenBytes = System.Text.Encoding.UTF8.GetBytes(access.GetString()!);
            using var request = new HttpRequestMessage(HttpMethod.Get, UsageUri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", System.Text.Encoding.UTF8.GetString(tokenBytes));
            request.Headers.UserAgent.ParseAdd("claude-code/2.1.11");
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return Failed(profile.Id, "Claude login required.");
            if (!response.IsSuccessStatusCode) return Failed(profile.Id, $"Claude usage unavailable (HTTP {(int)response.StatusCode}).");
            await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var usage = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken);
            var windows = new List<QuotaWindow>();
            AddWindow(usage.RootElement, "five_hour", "five_hour", 5 * 3600, windows);
            AddWindow(usage.RootElement, "seven_day", "seven_day", 7 * 86400, windows);
            if (windows.Count == 0) return Failed(profile.Id, "Claude usage response contains no supported windows.");
            return new UsageSnapshot(profile.Id, windows, DateTimeOffset.UtcNow, true, "Claude usage updated.", Plan(profile.Note));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return Failed(profile.Id, "Claude usage request timed out."); }
        catch (Exception) { return Failed(profile.Id, "Claude usage is temporarily unavailable."); }
        finally
        {
            if (credentials is not null) CryptographicOperations.ZeroMemory(credentials);
            if (tokenBytes is not null) CryptographicOperations.ZeroMemory(tokenBytes);
        }
    }

    private static void AddWindow(JsonElement root, string property, string kind, double seconds, ICollection<QuotaWindow> result)
    {
        if (!root.TryGetProperty(property, out var window) || window.ValueKind != JsonValueKind.Object) return;
        if (!window.TryGetProperty("utilization", out var utilization) || !utilization.TryGetDouble(out var used)) return;
        DateTimeOffset? reset = null;
        if (window.TryGetProperty("resets_at", out var resets) && resets.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(resets.GetString(), out var parsed)) reset = parsed;
        result.Add(new QuotaWindow(kind, seconds, Math.Clamp(100d - used, 0d, 100d), reset, QuotaSource.Automatic));
    }

    private static UsageSnapshot Failed(Guid id, string message) => new(id, [], DateTimeOffset.UtcNow, false, message);
    private static string Plan(string note) => note.Split(';').Select(x => x.Split('=', 2)).FirstOrDefault(x => x.Length == 2 && x[0] == "plan")?.ElementAtOrDefault(1) ?? "";
}
