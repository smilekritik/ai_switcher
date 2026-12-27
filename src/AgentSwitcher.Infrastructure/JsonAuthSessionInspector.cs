using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class JsonAuthSessionInspector : IAuthSessionInspector
{
    public SessionDescriptor Inspect(ReadOnlySpan<byte> authBytes)
    {
        if (authBytes.IsEmpty) throw new InvalidDataException("auth.json is empty.");
        using var document = JsonDocument.Parse(authBytes.ToArray());
        var root = document.RootElement;
        var tokens = root.TryGetProperty("tokens", out var tokenNode) && tokenNode.ValueKind == JsonValueKind.Object ? tokenNode : root;
        var accessToken = ReadString(tokens, "access_token") ?? ReadString(root, "access_token");
        var accountId = ReadString(tokens, "account_id") ?? ReadString(root, "account_id") ?? ReadAccountIdFromJwt(accessToken);
        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(accountId))
        {
            throw new InvalidDataException("access_token or account_id not found in auth.json.");
        }

        var idToken = ReadString(tokens, "id_token") ?? ReadString(root, "id_token");
        var email = ReadClaim(idToken, "email") ?? ReadClaim(accessToken, "email");
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accountId))).ToLowerInvariant();
        // account_id is the workspace; the user id tells members of one workspace apart.
        var userId = ReadClaim(idToken, "chatgpt_user_id") ?? ReadClaim(accessToken, "chatgpt_user_id")
            ?? ReadClaim(idToken, "user_id") ?? ReadClaim(accessToken, "user_id");
        string? userFingerprint = null, userKey = null;
        if (!string.IsNullOrWhiteSpace(userId))
        {
            userFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accountId + "|" + userId))).ToLowerInvariant();
            userKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("user|" + userId)))[..16].ToLowerInvariant();
        }
        var today = DateTime.Today;
        DateTimeOffset? SubscriptionDate(string? token) =>
            DateTimeOffset.TryParse(ReadClaim(token, "chatgpt_subscription_active_until"),
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal,
                out var end) && end.LocalDateTime.Date >= today ? end : null;

        // The ID token may still describe the previous billing period after a renewal.
        var until = SubscriptionDate(idToken) ?? SubscriptionDate(accessToken);
        return new SessionDescriptor(fingerprint, accountId, email, authBytes.ToArray(), userFingerprint, userKey, until);
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ReadAccountIdFromJwt(string? token) =>
        ReadClaim(token, "chatgpt_account_id") ?? ReadClaim(token, "account_id");

    private static string? ReadClaim(string? token, string claim)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        try
        {
            var parts = token.Split('.');
            if (parts.Length < 2) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var json = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (json.RootElement.TryGetProperty(claim, out var value) && value.ValueKind == JsonValueKind.String) return value.GetString();
            if (json.RootElement.TryGetProperty("https://api.openai.com/auth", out var auth) && auth.ValueKind == JsonValueKind.Object &&
                auth.TryGetProperty(claim, out value) && value.ValueKind == JsonValueKind.String) return value.GetString();
        }
        catch (Exception) { }
        return null;
    }
}
