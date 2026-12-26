using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class ClaudeUsageProvider(HttpClient httpClient) : IClaudeUsageProvider
{
    // Same endpoint Claude Code's /usage command reads. The old "/oauth/usage" path (without the
    // "/api" prefix) is not served and always produced "usage unavailable".
    private static readonly Uri UsageUri = new("https://api.anthropic.com/api/oauth/usage");
    // Anthropic's edge rejects requests without a Claude Code user agent (HTTP 403).
    internal const string UserAgent = "claude-code/2.1.71";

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
            request.Headers.UserAgent.ParseAdd(UserAgent);
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized)
                return Failed(profile.Id, "Claude login required.");
            // 403 is how the edge answers an account without a subscription or an organization
            // that disabled OAuth — not an expired login, so it must not trip "Sign-in required".
            if (response.StatusCode is HttpStatusCode.Forbidden)
                return Failed(profile.Id, "Claude usage unavailable: no active subscription or OAuth disabled by the organization (HTTP 403).");
            if (response.StatusCode is HttpStatusCode.TooManyRequests)
                return Failed(profile.Id, "Claude usage request was rate limited (HTTP 429).");
            if (!response.IsSuccessStatusCode) return Failed(profile.Id, $"Claude usage unavailable (HTTP {(int)response.StatusCode}).");
            await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var usage = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken);
            var windows = ParseWindows(usage.RootElement);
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

    // The response carries a structured "limits" array ({kind, percent, resets_at}); older
    // responses only had flat "five_hour"/"seven_day" objects with "utilization". Prefer the array
    // and fall back to the flat keys so both shapes keep working. Model-scoped weekly limits are
    // left out: the app models Claude as one 5h + one 7d window.
    internal static List<QuotaWindow> ParseWindows(JsonElement root)
    {
        var windows = new List<QuotaWindow>();
        if (root.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in limits.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var kind = entry.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                var (name, seconds) = kind switch
                {
                    "session" => ("five_hour", 5 * 3600d),
                    "weekly_all" => ("seven_day", 7 * 86400d),
                    _ => ("", 0d)
                };
                if (name.Length == 0 || windows.Any(x => x.Kind == name)) continue;
                AddWindow(entry, "percent", name, seconds, windows);
            }
        }
        if (!windows.Any(x => x.Kind == "five_hour") && root.TryGetProperty("five_hour", out var fiveHour) && fiveHour.ValueKind == JsonValueKind.Object)
            AddWindow(fiveHour, "utilization", "five_hour", 5 * 3600, windows);
        if (!windows.Any(x => x.Kind == "seven_day") && root.TryGetProperty("seven_day", out var sevenDay) && sevenDay.ValueKind == JsonValueKind.Object)
            AddWindow(sevenDay, "utilization", "seven_day", 7 * 86400, windows);
        return windows.OrderBy(x => x.WindowSeconds).ToList();
    }

    private static void AddWindow(JsonElement window, string usedProperty, string kind, double seconds, ICollection<QuotaWindow> result)
    {
        // A window with no reading reports null here; TryGetDouble would throw on it and fail the
        // whole refresh, so check the kind first.
        if (!window.TryGetProperty(usedProperty, out var utilization) || utilization.ValueKind != JsonValueKind.Number || !utilization.TryGetDouble(out var used)) return;
        DateTimeOffset? reset = null;
        if (window.TryGetProperty("resets_at", out var resets) && resets.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(resets.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) reset = parsed;
        result.Add(new QuotaWindow(kind, seconds, Math.Clamp(100d - used, 0d, 100d), reset, QuotaSource.Automatic));
    }

    private static UsageSnapshot Failed(Guid id, string message) => new(id, [], DateTimeOffset.UtcNow, false, message);
    private static string Plan(string note) => note.Split(';').Select(x => x.Split('=', 2)).FirstOrDefault(x => x.Length == 2 && x[0] == "plan")?.ElementAtOrDefault(1) ?? "";
}
