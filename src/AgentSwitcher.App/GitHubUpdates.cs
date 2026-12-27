using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentSwitcher.App;

public sealed record AvailableUpdate(Version Version, Uri ReleasePage, UpdatePackage? Package = null);

public sealed record UpdatePackage(Uri Download, long Size, string Sha256);

public sealed class GitHubUpdates(HttpClient client)
{
    private static readonly Assembly AppAssembly = typeof(GitHubUpdates).Assembly;
    public static readonly Version Installed = AppAssembly.GetName().Version!;
    public static string Display(Version version) => version.ToString(version.Revision > 0 ? 4 : 3);
    public static readonly string Repository = AppAssembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "UpdateRepository").Value!;

    public async Task<AvailableUpdate?> CheckAsync(Version installed, CancellationToken token)
    {
        var release = await LatestAsync(installed, token).ConfigureAwait(false);
        return release?.Version > Normalize(installed) ? release : null;
    }

    public async Task<AvailableUpdate?> LatestAsync(Version installed, CancellationToken token)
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
            return new AvailableUpdate(latest, new Uri($"https://github.com/{Repository}/releases/tag/{tag}"),
                FindPackage(root, tag, latest));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
        catch (JsonException) { return null; }
    }

    private static UpdatePackage? FindPackage(JsonElement root, string tag, Version version)
    {
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        var name = $"AgentSwitcher-v{Display(version)}-win-x64.zip";
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object ||
                !asset.TryGetProperty("name", out var file) || file.ValueKind != JsonValueKind.String || file.GetString() != name ||
                !asset.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String || state.GetString() != "uploaded" ||
                !asset.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out var bytes) || bytes is <= 0 or > 256 * 1024 * 1024 ||
                !asset.TryGetProperty("digest", out var digest) || digest.ValueKind != JsonValueKind.String ||
                !Regex.IsMatch(digest.GetString()!, @"\Asha256:[a-fA-F0-9]{64}\z")) continue;

            // Build the URL from the configured repository, never from release text or asset links.
            return new UpdatePackage(new Uri($"https://github.com/{Repository}/releases/download/{tag}/{name}"),
                bytes, digest.GetString()![7..]);
        }
        return null;
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    public async Task MonitorAsync(Action<AvailableUpdate> notify, CancellationToken token, TimeProvider? clock = null,
        bool checkOnStart = true)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromDays(7), clock ?? TimeProvider.System);
        try
        {
            if (!checkOnStart && !await timer.WaitForNextTickAsync(token)) return;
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
