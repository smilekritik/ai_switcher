using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class CodexUsageProvider(HttpClient client, IAuthSessionInspector inspector) : IUsageProvider
{
    private static readonly Uri Endpoint = new("https://chatgpt.com/backend-api/wham/usage");

    public async Task<UsageSnapshot> FetchAsync(Guid profileId, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            var session = inspector.Inspect(authBytes.Span);
            using var document = JsonDocument.Parse(authBytes);
            var root = document.RootElement;
            var tokens = root.TryGetProperty("tokens", out var node) && node.ValueKind == JsonValueKind.Object ? node : root;
            var accessToken = ReadString(tokens, "access_token") ?? ReadString(root, "access_token")
                ?? throw new InvalidDataException("В сессии отсутствует access_token.");
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", session.AccountId);
            request.Headers.UserAgent.ParseAdd("AgentSwitcher/1.0");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return Failed(profileId, now, "Требуется повторный вход.");
            if (!response.IsSuccessStatusCode)
                return Failed(profileId, now, $"Сервис лимитов вернул HTTP {(int)response.StatusCode}.");
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var usage = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var candidates = new List<Candidate>(); Collect(usage.RootElement, "", candidates);
            var usableCandidates = candidates.Any(x => x.WindowSeconds is not null)
                ? candidates.Where(x => x.WindowSeconds is not null)
                : candidates.Where(x => x.PercentLeft is not null);
            var windows = usableCandidates
                .Where(x => x.PercentLeft is not null || x.ResetAt is not null)
                .GroupBy(x => x.WindowSeconds is null ? x.Path : x.WindowSeconds.Value.ToString(CultureInfo.InvariantCulture))
                .Select(x => x.First())
                .Select(ToWindow)
                .OrderBy(x => x.WindowSeconds ?? double.MaxValue)
                .ToArray();
            var planType = FindPlanType(usage.RootElement);
            return windows.Length == 0
                ? Failed(profileId, now, "Формат ответа лимитов не распознан.", planType)
                : new UsageSnapshot(profileId, windows, now, true, "Лимиты обновлены.", planType);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed(profileId, now, "Обновление лимитов превысило время ожидания.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException)
        {
            return Failed(profileId, now, "Не удалось обновить лимиты: " + ex.Message);
        }
    }

    private static UsageSnapshot Failed(Guid id, DateTimeOffset at, string message, string plan = "") =>
        new(id, Array.Empty<QuotaWindow>(), at, false, message, plan);

    private static QuotaWindow ToWindow(Candidate candidate)
    {
        var seconds = candidate.WindowSeconds;
        var kind = seconds switch
        {
            >= 576000 and <= 691200 => "weekly",
            >= 2160000 and <= 2851200 => "monthly",
            > 0 and <= 86400 => "hourly",
            _ when candidate.Path.Contains("week", StringComparison.OrdinalIgnoreCase) => "weekly",
            _ when candidate.Path.Contains("month", StringComparison.OrdinalIgnoreCase) => "monthly",
            _ => "limit"
        };
        return new QuotaWindow(kind, seconds, candidate.PercentLeft, candidate.ResetAt, QuotaSource.Automatic);
    }

    private static string FindPlanType(JsonElement root)
    {
        foreach (var name in new[] { "plan_type", "subscription_plan", "plan" })
            if (TryFindString(root, name, out var value)) return value;
        return "";
    }

    private static bool TryFindString(JsonElement element, string name, out string value)
    {
        value = "";
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                { value = property.Value.GetString() ?? ""; return value.Length > 0; }
                if (TryFindString(property.Value, name, out value)) return true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) if (TryFindString(item, name, out value)) return true;
        return false;
    }

    private static void Collect(JsonElement element, string path, List<Candidate> result)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var left = Number(element, "percent_left") ?? Number(element, "remaining_percent");
            var used = Number(element, "used_percent"); if (left is null && used is not null) left = Math.Clamp(100 - used.Value, 0, 100);
            var reset = Reset(element);
            var windowSeconds = Number(element, "limit_window_seconds") ?? Number(element, "window_seconds");
            if (left is not null || reset is not null) result.Add(new Candidate(path, left, reset, windowSeconds));
            foreach (var property in element.EnumerateObject()) Collect(property.Value, string.IsNullOrEmpty(path) ? property.Name : path + "." + property.Name, result);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0; foreach (var item in element.EnumerateArray()) Collect(item, $"{path}[{index++}]", result);
        }
    }

    private static DateTimeOffset? Reset(JsonElement element)
    {
        foreach (var name in new[] { "reset_at", "resets_at", "next_reset_at", "reset_time" })
        {
            if (!element.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), out var parsed)) return parsed;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var unix)) return unix > 10_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(unix) : DateTimeOffset.FromUnixTimeSeconds(unix);
        }
        return null;
    }

    private static double? Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ValueKind switch
    { JsonValueKind.Number when v.TryGetDouble(out var n) => n, JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) => n, _ => null } : null;
    private static string? ReadString(JsonElement e, string name) => e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private sealed record Candidate(string Path, double? PercentLeft, DateTimeOffset? ResetAt, double? WindowSeconds);
}
