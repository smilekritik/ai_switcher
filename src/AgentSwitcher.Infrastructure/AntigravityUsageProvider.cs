using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class AntigravityUsageProvider(IAntigravityLiveClient liveClient) : IAntigravityUsageProvider
{
    internal const string IdeClosedMessage = "Откройте Antigravity IDE, чтобы обновить лимиты.";
    internal const string DifferentAccountMessage = "В Antigravity IDE открыт другой аккаунт. Переключитесь на этот аккаунт и откройте IDE, чтобы обновить его лимиты.";

    public async Task<UsageSnapshot> FetchAsync(AccountProfile profile, ReadOnlyMemory<byte> sessionBundle, CancellationToken cancellationToken = default)
    {
        try
        {
            // The only reliable source of Antigravity limits is the local language
            // server, which runs while the IDE is open. When it is unreachable we report
            // failure so the UI can prompt the user to open the IDE; the refresh service
            // keeps showing the last known values (marked cached) in the meantime.
            var live = await liveClient.FetchAsync(cancellationToken);
            if (live is not { Windows.Count: > 0 })
                return Failed(profile.Id, IdeClosedMessage);

            if (!string.IsNullOrWhiteSpace(live.Email) &&
                !string.IsNullOrWhiteSpace(profile.Email) &&
                !string.Equals(live.Email, profile.Email, StringComparison.OrdinalIgnoreCase))
            {
                return new UsageSnapshot(profile.Id, live.Windows, DateTimeOffset.UtcNow, false,
                    DifferentAccountMessage, ExtractPlan(profile.Note));
            }

            var plan = string.IsNullOrWhiteSpace(live.Plan) ? ExtractPlan(profile.Note) : NormalizePlan(live.Plan);
            if (string.IsNullOrWhiteSpace(plan)) plan = "Pro";

            return new UsageSnapshot(profile.Id, live.Windows, DateTimeOffset.UtcNow, true,
                "Лимиты моделей Antigravity обновлены.", plan);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed(profile.Id, "Обновление лимитов Antigravity превысило время ожидания.");
        }
        catch (Exception ex)
        {
            return Failed(profile.Id, "Не удалось обновить лимиты Antigravity: " + ex.Message);
        }
    }

    private static UsageSnapshot Failed(Guid id, string message) =>
        new(id, Array.Empty<QuotaWindow>(), DateTimeOffset.UtcNow, false, message);

    private static string ExtractPlan(string note) =>
        note.Split(';').Select(x => x.Split('=', 2)).FirstOrDefault(x => x.Length == 2 && x[0] == "plan")?.ElementAtOrDefault(1) ?? "";

    // Collapse Google's raw tier name to a short display tier (matches AntigravitySessionService).
    private static string NormalizePlan(string raw)
    {
        var v = raw.Trim();
        if (v.Contains("ultra", StringComparison.OrdinalIgnoreCase)) return "Ultra";
        if (v.Contains("advanced", StringComparison.OrdinalIgnoreCase)) return "Advanced";
        if (v.Contains("pro", StringComparison.OrdinalIgnoreCase)) return "Pro";
        if (v.Contains("free", StringComparison.OrdinalIgnoreCase)) return "Free";
        return v;
    }
}
