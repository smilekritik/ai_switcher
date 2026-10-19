using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentSwitcher.Core;
using Microsoft.Data.Sqlite;

namespace AgentSwitcher.Infrastructure;

/// <summary>
/// Talks to the local Antigravity language server (Codeium/Exa) over its
/// Connect-RPC endpoint to read the real quota summary and signed-in user.
/// The server only runs while Antigravity IDE is open, on a random loopback
/// port announced in the IDE logs, and requires the OAuth access token stored
/// in state.vscdb plus a per-instance CSRF token.
/// </summary>
public sealed class AntigravityLanguageServerClient : IAntigravityLiveClient
{
    private const string ServicePrefix = "/exa.language_server_pb.LanguageServerService/";

    private static readonly string Roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static readonly string IdeRoot = Path.Combine(Roaming, "Antigravity IDE");
    private static readonly string LogsRoot = Path.Combine(IdeRoot, "logs");
    private static readonly string StateDb = Path.Combine(IdeRoot, "User", "globalStorage", "state.vscdb");
    private const string OAuthKey = "antigravityUnifiedStateSync.oauthToken";

    private static readonly HttpClient Http = CreateClient();

    private (int Port, string Csrf)? _lastWorking;

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            // The language server presents a self-signed certificate on 127.0.0.1.
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
    }

    public async Task<AntigravityLiveData?> FetchAsync(CancellationToken cancellationToken = default)
    {
        var token = TryReadAccessToken();
        if (string.IsNullOrEmpty(token)) return null;

        var endpoints = DiscoverEndpoints();
        if (endpoints.Count == 0) return null;

        // Prefer the last combination that worked to avoid re-probing every port.
        if (_lastWorking is { } cached)
            endpoints = new[] { cached }.Concat(endpoints.Where(e => e != cached)).ToList();

        foreach (var (port, csrf) in endpoints)
        {
            var quotaJson = await PostAsync(port, csrf, token, "RetrieveUserQuotaSummary", cancellationToken);
            if (quotaJson is null) continue;

            _lastWorking = (port, csrf);
            var windows = ParseQuota(quotaJson);

            var email = "";
            var name = "";
            var plan = "";
            var statusJson = await PostAsync(port, csrf, token, "GetUserStatus", cancellationToken);
            if (statusJson is not null) (email, name, plan) = ParseUserStatus(statusJson);

            return new AntigravityLiveData(windows, email, name, plan);
        }

        _lastWorking = null;
        return null;
    }

    private static async Task<string?> PostAsync(int port, string csrf, string token, string method, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{port}{ServicePrefix}{method}")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
            request.Headers.TryAddWithoutValidation("x-codeium-csrf-token", csrf);

            using var response = await Http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadAsStringAsync(ct);
        }
        catch
        {
            return null;
        }
    }

    private static List<QuotaWindow> ParseQuota(string json)
    {
        var windows = new List<QuotaWindow>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("response", out var response)) return windows;
            if (!response.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array) return windows;

            foreach (var group in groups.EnumerateArray())
            {
                if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) continue;
                foreach (var bucket in buckets.EnumerateArray())
                {
                    var bucketId = bucket.TryGetProperty("bucketId", out var b) ? b.GetString() ?? "" : "";
                    var window = bucket.TryGetProperty("window", out var w) ? w.GetString() ?? "" : "";
                    var isWeekly = window.Contains("week", StringComparison.OrdinalIgnoreCase)
                        || bucketId.Contains("week", StringComparison.OrdinalIgnoreCase);
                    var isGemini = bucketId.Contains("gemini", StringComparison.OrdinalIgnoreCase);

                    var prefix = isGemini ? "gemini" : "claude_gpt";
                    var kind = isWeekly ? $"{prefix}_weekly" : $"{prefix}_5h";
                    var windowSeconds = isWeekly ? 604800d : 18000d;

                    var fraction = bucket.TryGetProperty("remainingFraction", out var f) && f.ValueKind == JsonValueKind.Number
                        ? f.GetDouble()
                        : 1d;
                    var percent = Math.Clamp(fraction * 100d, 0, 100);

                    DateTimeOffset? reset = null;
                    if (bucket.TryGetProperty("resetTime", out var r) && r.ValueKind == JsonValueKind.String
                        && DateTimeOffset.TryParse(r.GetString(), out var parsed))
                        reset = parsed;

                    windows.Add(new QuotaWindow(kind, windowSeconds, percent, reset, QuotaSource.Automatic));
                }
            }
        }
        catch { }
        return windows
            .OrderBy(w => w.Kind.StartsWith("gemini", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(w => w.WindowSeconds ?? double.MaxValue)
            .ToList();
    }

    private static (string Email, string Name, string Plan) ParseUserStatus(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("userStatus", out var status)) return ("", "", "");
            var email = status.TryGetProperty("email", out var e) ? e.GetString() ?? "" : "";
            var name = status.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            var plan = "";
            if (status.TryGetProperty("userTier", out var tier) && tier.TryGetProperty("name", out var tn))
                plan = tn.GetString() ?? "";
            return (email, name, plan);
        }
        catch
        {
            return ("", "", "");
        }
    }

    /// <summary>
    /// Reads the OAuth access token (ya29.*) from state.vscdb. The value is a
    /// base64-encoded protobuf that nests another base64 blob containing the token.
    /// </summary>
    private static string? TryReadAccessToken()
    {
        if (!File.Exists(StateDb)) return null;
        try
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = StateDb,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Shared
            };
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM ItemTable WHERE key = $k";
            command.Parameters.AddWithValue("$k", OAuthKey);
            if (command.ExecuteScalar() is not string encoded || encoded.Length == 0) return null;

            var raw = Convert.FromBase64String(encoded);
            return FindAccessToken(raw, depth: 0);
        }
        catch
        {
            return null;
        }
    }

    private static string? FindAccessToken(byte[] data, int depth)
    {
        var text = Encoding.Latin1.GetString(data);
        var direct = Regex.Match(text, @"ya29\.[A-Za-z0-9_\-]{30,}");
        if (direct.Success) return direct.Value;
        if (depth >= 2) return null;

        foreach (Match run in Regex.Matches(text, @"[A-Za-z0-9+/]{40,}={0,2}"))
        {
            var candidate = run.Value;
            var trimmed = candidate[..(candidate.Length - candidate.Length % 4)];
            if (trimmed.Length < 40) continue;
            byte[] decoded;
            try { decoded = Convert.FromBase64String(trimmed); }
            catch { continue; }
            var inner = FindAccessToken(decoded, depth + 1);
            if (inner is not null) return inner;
        }
        return null;
    }

    /// <summary>
    /// Extracts candidate (HTTPS port, CSRF token) pairs from the most recent
    /// Antigravity IDE log directory. The server logs its random port and each
    /// language-server instance is launched with a "--csrf_token" argument.
    /// </summary>
    private static List<(int Port, string Csrf)> DiscoverEndpoints()
    {
        var result = new List<(int, string)>();
        try
        {
            if (!Directory.Exists(LogsRoot)) return result;
            var newest = new DirectoryInfo(LogsRoot).GetDirectories()
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .FirstOrDefault();
            if (newest is null) return result;

            var text = new StringBuilder();
            foreach (var name in new[] { "Antigravity IDE.log", "ls-main.log" })
            {
                var path = Path.Combine(newest.FullName, name);
                if (File.Exists(path))
                {
                    try
                    {
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var reader = new StreamReader(stream);
                        text.AppendLine(reader.ReadToEnd());
                    }
                    catch { }
                }
            }

            var content = text.ToString();
            var ports = Regex.Matches(content, @"listening on random port at (\d+) for HTTPS")
                .Select(m => int.Parse(m.Groups[1].Value))
                .Distinct()
                .ToList();
            var csrfs = Regex.Matches(content, @"--csrf_token ([0-9a-fA-F\-]{36})")
                .Select(m => m.Groups[1].Value)
                .Distinct()
                .ToList();

            foreach (var port in ports)
                foreach (var csrf in csrfs)
                    result.Add((port, csrf));
        }
        catch { }
        return result;
    }
}
