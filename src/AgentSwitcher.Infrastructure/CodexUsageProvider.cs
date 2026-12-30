using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class CodexUsageProvider(HttpClient client, IAuthSessionInspector inspector, IProfileRepository? repository = null) : IUsageProvider, ICodexResetCreditService
{
    private static readonly Uri ResetCreditsEndpoint = new("https://chatgpt.com/backend-api/wham/rate-limit-reset-credits");
    private static readonly Uri RedeemResetCreditEndpoint = new("https://chatgpt.com/backend-api/wham/rate-limit-reset-credits/consume");

    // The endpoint the Codex CLI itself reads; the second is the newer alias, tried on 404.
    private static readonly Uri Endpoint = new("https://chatgpt.com/backend-api/wham/usage");
    private static readonly Uri SkydiveEndpoint = new(Endpoint, "?source=skydive");
    private static readonly Uri FallbackEndpoint = new("https://chatgpt.com/backend-api/codex/usage");

    public async Task<UsageSnapshot> FetchAsync(Guid profileId, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            var (accessToken, accountId, subscriptionUntil) = ReadCredentials(authBytes);
            var response = await SendAsync(Endpoint, accessToken, accountId, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                response.Dispose();
                response = await SendAsync(FallbackEndpoint, accessToken, accountId, cancellationToken);
            }
            using var _ = response;
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return Failed(profileId, now, "Требуется повторный вход.");
            // A 403 with an HTML body is the edge's bot check, not a revoked login. Only a JSON
            // 403 from the API itself means the session is no longer accepted.
            if (response.StatusCode == HttpStatusCode.Forbidden)
                return response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true
                    ? Failed(profileId, now, "Требуется повторный вход.")
                    : Failed(profileId, now, "Сервис лимитов временно отклонил запрос (HTTP 403).");
            if (!response.IsSuccessStatusCode)
                return Failed(profileId, now, $"Сервис лимитов вернул HTTP {(int)response.StatusCode}.");
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var usage = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var candidates = new List<Candidate>();
            // The documented shape keeps the account's own limits under rate_limit
            // (primary_window / secondary_window); code review and additional limits live in
            // sibling objects and must not be mistaken for the main 5h/weekly windows.
            var root = usage.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Failed(profileId, now, "Формат ответа лимитов не распознан.");
            if (root.TryGetProperty("rate_limit", out var rateLimit))
                Collect(rateLimit, "rate_limit", candidates);
            else
                foreach (var name in new[] { "primary_window", "secondary_window", "windows" })
                    if (root.TryGetProperty(name, out var window)) Collect(window, name, candidates);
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
            var reportedUntil = ParseDate(ReadString(usage.RootElement, "subscription_active_until"));
            var currentUntil = planType.Equals("free", StringComparison.OrdinalIgnoreCase) ? null
                : reportedUntil?.LocalDateTime.Date >= now.LocalDateTime.Date ? reportedUntil : subscriptionUntil;
            int? resetCredits = usage.RootElement.ValueKind == JsonValueKind.Object &&
                usage.RootElement.TryGetProperty("rate_limit_reset_credits", out var credits) && credits.ValueKind == JsonValueKind.Object &&
                credits.TryGetProperty("available_count", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var parsedCount)
                    ? Math.Max(0, parsedCount)
                    : null;
            return windows.Length == 0
                ? Failed(profileId, now, "Формат ответа лимитов не распознан.", planType)
                : new UsageSnapshot(profileId, windows, now, true, "Лимиты обновлены.", planType, resetCredits,
                    currentUntil, await ReadSkydiveAsync(accessToken, accountId, cancellationToken));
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

    private async Task<SkydiveTrial?> ReadSkydiveAsync(string token, string? accountId, CancellationToken ct)
    {
        if (repository is null || DateTimeOffset.UtcNow >= SkydiveTrial.EndsAt) return null;
        try
        {
            if (!(await repository.GetSettingsAsync(ct)).ShowSkydiveLimits) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            using var response = await SendAsync(SkydiveEndpoint, token, accountId, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            return ParseSkydive(document.RootElement);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            // An optional trial lookup must never invalidate the main account limits.
            return null;
        }
    }

    internal static SkydiveTrial? ParseSkydive(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty("skydive_rate_limit", out var limit) || limit.ValueKind != JsonValueKind.Object)
            if (!root.TryGetProperty("rate_limit", out limit) || limit.ValueKind != JsonValueKind.Object) return null;

        foreach (var key in new[] { "primary_window", "secondary_window" })
        {
            if (!limit.TryGetProperty(key, out var window) || window.ValueKind != JsonValueKind.Object ||
                !window.TryGetProperty("is_trial", out var trial) || trial.ValueKind != JsonValueKind.True ||
                Number(window, "limit_window_seconds") != 604800) continue;
            var reset = Reset(window);
            var exhausted = limit.TryGetProperty("limit_reached", out var reached) && reached.ValueKind == JsonValueKind.True ||
                limit.TryGetProperty("allowed", out var allowed) && allowed.ValueKind == JsonValueKind.False ||
                reset.HasValue && root.TryGetProperty("rate_limit_upsell", out var banner) && banner.ValueKind == JsonValueKind.Object &&
                ReadString(banner, "banner_type")?.EndsWith("_rate_limit_reached", StringComparison.Ordinal) == true &&
                Reset(banner) == reset;
            double? left = exhausted ? 0 : Number(window, "remaining_percent") ?? 100 - Number(window, "used_percent");
            if (left is not (>= 0 and <= 100)) continue;
            if (window.TryGetProperty("will_reset", out var renew) && renew.ValueKind == JsonValueKind.False ||
                reset >= SkydiveTrial.EndsAt) reset = null;
            return new SkydiveTrial(left.Value, reset);
        }
        return null;
    }

    public async Task<IReadOnlyList<ResetCredit>> ListAsync(ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default)
    {
        var (accessToken, accountId, _) = ReadCredentials(authBytes);
        using var response = await SendAsync(ResetCreditsEndpoint, accessToken, accountId, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("Требуется повторный вход в Codex.");
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var result = new List<ResetCredit>();
        if (!document.RootElement.TryGetProperty("credits", out var credits) || credits.ValueKind != JsonValueKind.Array) return result;
        foreach (var credit in credits.EnumerateArray())
        {
            if (credit.ValueKind != JsonValueKind.Object || ReadString(credit, "id") is not { Length: > 0 } id) continue;
            // Only credits that are ready to redeem; redeemed/expired ones are history.
            if (ReadString(credit, "status") is { } status && !status.Equals("available", StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(new ResetCredit(id, ReadString(credit, "title") ?? "", ReadString(credit, "description") ?? "",
                ParseDate(ReadString(credit, "granted_at")), ParseDate(ReadString(credit, "expires_at"))));
        }
        return result;
    }

    public async Task<ResetCreditRedeemResult> RedeemAsync(ReadOnlyMemory<byte> authBytes, string? creditId = null, CancellationToken cancellationToken = default)
    {
        var (accessToken, accountId, _) = ReadCredentials(authBytes);
        using var request = CreateRequest(HttpMethod.Post, RedeemResetCreditEndpoint, accessToken, accountId);
        // The backend de-duplicates on redeem_request_id, so a retried click cannot spend two credits.
        var body = new Dictionary<string, string> { ["redeem_request_id"] = Guid.NewGuid().ToString() };
        if (!string.IsNullOrWhiteSpace(creditId)) body["credit_id"] = creditId;
        request.Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return new(false, "unauthorized", 0, "Требуется повторный вход в Codex.");
        if (!response.IsSuccessStatusCode)
            return new(false, "http_" + (int)response.StatusCode, 0, $"Сервис вернул HTTP {(int)response.StatusCode}.");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var code = ReadString(document.RootElement, "code") ?? "";
        var windowsReset = document.RootElement.TryGetProperty("windows_reset", out var w) && w.TryGetInt32(out var n) ? n : 0;
        return code switch
        {
            "reset" => new(true, code, windowsReset, "Лимиты сброшены."),
            "nothing_to_reset" => new(false, code, 0, "Сбрасывать нечего: лимиты и так полные. Ресет не потрачен."),
            "no_credit" => new(false, code, 0, "Нет доступных сохранённых ресетов."),
            "already_redeemed" => new(false, code, 0, "Этот ресет уже использован."),
            _ => new(false, code, windowsReset, "Неизвестный ответ сервиса: " + code)
        };
    }

    private (string AccessToken, string? AccountId, DateTimeOffset? SubscriptionUntil) ReadCredentials(ReadOnlyMemory<byte> authBytes)
    {
        var session = inspector.Inspect(authBytes.Span);
        using var document = JsonDocument.Parse(authBytes);
        var root = document.RootElement;
        var tokens = root.TryGetProperty("tokens", out var node) && node.ValueKind == JsonValueKind.Object ? node : root;
        var accessToken = ReadString(tokens, "access_token") ?? ReadString(root, "access_token")
            ?? throw new InvalidDataException("В сессии отсутствует access_token.");
        return (accessToken, session.AccountId, session.SubscriptionUntil);
    }

    private static DateTimeOffset? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;

    private async Task<HttpResponseMessage> SendAsync(Uri endpoint, string accessToken, string? accountId, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, endpoint, accessToken, accountId);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, Uri endpoint, string accessToken, string? accountId)
    {
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (!string.IsNullOrWhiteSpace(accountId)) request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", accountId);
        // Identify like the Codex CLI does; generic user agents are more likely to hit the bot check.
        request.Headers.TryAddWithoutValidation("originator", "codex_cli_rs");
        request.Headers.UserAgent.ParseAdd("codex_cli_rs/0.50.0");
        request.Headers.UserAgent.ParseAdd("(AgentSwitcher)");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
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
            if (left is < 0 or > 100) left = null;
            if (left is null && Number(element, "used_percent") is double used && used >= 0)
                left = Math.Max(0, 100 - used);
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
            if (Number(element, name) is double unix)
            {
                if (unix is > 0 and <= 10_000_000_000) return DateTimeOffset.FromUnixTimeSeconds((long)unix);
                if (unix is > 10_000_000_000 and <= 253402300799999) return DateTimeOffset.FromUnixTimeMilliseconds((long)unix);
            }
            else if (value.ValueKind == JsonValueKind.String && ParseDate(value.GetString()) is { } parsed)
                return parsed;
        }
        return Number(element, "reset_after_seconds") is double delay && delay is >= 0 and <= 31536000
            ? DateTimeOffset.UtcNow.AddSeconds(delay) : null;
    }

    private static double? Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ValueKind switch
    {
        JsonValueKind.Number when v.TryGetDouble(out var n) && double.IsFinite(n) => n,
        JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) => n,
        _ => null
    } : null;
    private static string? ReadString(JsonElement e, string name) => e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private sealed record Candidate(string Path, double? PercentLeft, DateTimeOffset? ResetAt, double? WindowSeconds);
}
