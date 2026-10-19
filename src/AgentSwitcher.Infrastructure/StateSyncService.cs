using System.Text.Json;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class StateSyncService(IProfileRepository repository) : IStateSyncService
{
    private static readonly string StateDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".agentswitcher");

    public string StateFilePath => Path.Combine(StateDirectory, "state.json");

    public async Task SyncStateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            Directory.CreateDirectory(StateDirectory);
            var allProfiles = await repository.GetProfilesAsync(cancellationToken);

            var activeProfiles = new Dictionary<string, ActiveProfileDto>();
            var profileDtos = new List<ProfileSummaryDto>();

            foreach (var p in allProfiles)
            {
                var usage = await repository.GetLatestUsageAsync(p.Id, cancellationToken);
                var minPct = usage?.Windows.Where(x => x.PercentLeft.HasValue).Select(x => x.PercentLeft!.Value).DefaultIfEmpty(100.0).Min() ?? 100.0;
                var resetAt = usage?.Windows.FirstOrDefault(x => x.ResetAt.HasValue)?.ResetAt;

                var dto = new ProfileSummaryDto(
                    p.Id,
                    p.DisplayName,
                    p.Email,
                    p.Provider.ToString(),
                    p.IsActive,
                    p.Status.ToString(),
                    usage?.PlanType ?? "",
                    minPct,
                    resetAt);

                profileDtos.Add(dto);

                if (p.IsActive)
                {
                    activeProfiles[p.Provider.ToString().ToLowerInvariant()] = new ActiveProfileDto(
                        p.Id,
                        p.DisplayName,
                        p.Email,
                        usage?.PlanType ?? "",
                        minPct,
                        resetAt);
                }
            }

            var root = new AppStateDto(
                DateTimeOffset.UtcNow,
                activeProfiles,
                profileDtos);

            var json = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
            var tempPath = StateFilePath + ".tmp";
            await File.WriteAllTextAsync(tempPath, json, cancellationToken);
            File.Move(tempPath, StateFilePath, overwrite: true);
        }
        catch
        {
            // State sync is best-effort and must never interrupt main operations.
        }
    }

    public sealed record AppStateDto(
        DateTimeOffset UpdatedAt,
        Dictionary<string, ActiveProfileDto> Active,
        List<ProfileSummaryDto> Profiles);

    public sealed record ActiveProfileDto(
        Guid Id,
        string Name,
        string Email,
        string Plan,
        double PercentLeft,
        DateTimeOffset? ResetAt);

    public sealed record ProfileSummaryDto(
        Guid Id,
        string Name,
        string Email,
        string Provider,
        bool IsActive,
        string Status,
        string Plan,
        double PercentLeft,
        DateTimeOffset? ResetAt);
}
