using System.Security.Cryptography;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class LegacyMigrationService(
    IProfileRepository profiles,
    ICredentialVault vault,
    IAuthSessionInspector inspector) : IMigrationService
{
    private readonly string _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex-accounts");

    public IReadOnlyList<MigrationCandidate> Discover() => !Directory.Exists(_root) ? [] :
        Directory.EnumerateFiles(_root, "auth.json", SearchOption.AllDirectories)
            .Select(path => new MigrationCandidate(new DirectoryInfo(Path.GetDirectoryName(path)!).Name, path)).ToArray();

    public async Task<IReadOnlyList<AccountProfile>> ImportAsync(IEnumerable<MigrationCandidate> candidates, CancellationToken cancellationToken = default)
    {
        var imported = new List<AccountProfile>();
        foreach (var candidate in candidates)
        {
            var bytes = await File.ReadAllBytesAsync(candidate.AuthPath, cancellationToken);
            try
            {
                var session = inspector.Inspect(bytes);
                var existing = await profiles.FindByFingerprintAsync(session.Fingerprint, cancellationToken);
                if (existing is not null) continue;
                var now = DateTimeOffset.UtcNow;
                var profile = new AccountProfile(Guid.NewGuid(), candidate.Name, session.SuggestedEmail ?? "", "Imported from legacy profile", PickColor(session.Fingerprint), session.Fingerprint, AccountStatus.Available, false, now, null, now);
                await vault.SaveAsync(profile.Id, bytes, cancellationToken);
                await profiles.UpsertProfileAsync(profile, cancellationToken);
                await profiles.AddHistoryAsync("import", profile.Id, $"Imported profile {profile.DisplayName}", true, cancellationToken);
                imported.Add(profile);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        return imported;
    }

    private static string PickColor(string fingerprint)
    {
        string[] colors = ["#2F80ED", "#27AE60", "#9B51E0", "#F2994A", "#2193A6", "#6B7280"];
        return colors[(int)(Convert.ToUInt32(fingerprint[..8], 16) % colors.Length)];
    }
}
