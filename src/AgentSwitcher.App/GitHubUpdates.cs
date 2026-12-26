using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentSwitcher.App;

public sealed record AvailableUpdate(Version Version, Uri ReleasePage);

public sealed class GitHubUpdates(HttpClient client)
{
    private static readonly Assembly AppAssembly = typeof(GitHubUpdates).Assembly;
    public static readonly Version Installed = AppAssembly.GetName().Version!;
    public static string Display(Version version) => version.ToString(version.Revision > 0 ? 4 : 3);
    public static readonly string Repository = AppAssembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "UpdateRepository").Value!;

    public async Task<AvailableUpdate?> CheckAsync(Version installed, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd($"AgentSwitcher/{Display(installed)}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        try
        {
            using var response = await client.SendAsync(request, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                !root.TryGetProperty("prerelease", out var preview) || preview.ValueKind != JsonValueKind.False ||
                !root.TryGetProperty("tag_name", out var tagName) || tagName.ValueKind != JsonValueKind.String)
                return null;

            var tag = tagName.GetString()!;
            if (!Regex.IsMatch(tag, @"\A[vV]?[0-9]+\.[0-9]+(?:\.[0-9]+){0,2}\z") ||
                !Version.TryParse(tag.TrimStart('v', 'V'), out var parsed)) return null;

            var latest = Normalize(parsed);
            if (latest <= Normalize(installed)) return null;
            // Only link to the configured project, never a URL from a release body or asset.
            return new AvailableUpdate(latest, new Uri($"https://github.com/{Repository}/releases/tag/{tag}"));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
        catch (JsonException) { return null; }
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    public async Task MonitorAsync(Action<AvailableUpdate> notify, CancellationToken token, TimeProvider? clock = null)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromDays(7), clock ?? TimeProvider.System);
        try
        {
            do
            {
                var update = await CheckAsync(Installed, token);
                if (!token.IsCancellationRequested && update is not null) notify(update);
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
