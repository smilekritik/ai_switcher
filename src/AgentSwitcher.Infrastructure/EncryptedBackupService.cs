using System.Security.Cryptography;
using System.Text;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class EncryptedBackupService(AppPaths paths) : IBackupService
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AgentSwitcher:backup:v1");

    public async Task<string?> CreateAsync(ReadOnlyMemory<byte>? authBytes, CancellationToken cancellationToken = default)
    {
        if (authBytes is null) return null;
        paths.EnsureDirectories();
        var id = $"backup-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}";
        var target = Path.Combine(paths.Backups, id + ".dpapi");
        var encrypted = ProtectedData.Protect(authBytes.Value.ToArray(), Entropy, DataProtectionScope.CurrentUser);
        try { await File.WriteAllBytesAsync(target, encrypted, cancellationToken); }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
        return id;
    }

    public async Task<byte[]?> ReadLatestAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(paths.Backups)) return null;
        var file = Directory.EnumerateFiles(paths.Backups, "backup-*.dpapi")
            .OrderByDescending(File.GetCreationTimeUtc).FirstOrDefault();
        if (file is null) return null;
        var encrypted = await File.ReadAllBytesAsync(file, cancellationToken);
        try { return ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
    }

    public Task PruneAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(paths.Backups)) return Task.CompletedTask;
        var cutoff = DateTime.UtcNow.AddDays(-30);
        var files = Directory.EnumerateFiles(paths.Backups, "backup-*.dpapi")
            .Select(path => new FileInfo(path)).OrderByDescending(x => x.CreationTimeUtc).ToArray();
        foreach (var file in files.Skip(10).Concat(files.Where(x => x.CreationTimeUtc < cutoff)).DistinctBy(x => x.FullName)) file.Delete();
        return Task.CompletedTask;
    }
}

