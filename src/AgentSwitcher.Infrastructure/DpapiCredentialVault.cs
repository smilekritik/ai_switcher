using System.Security.Cryptography;
using System.Text;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class DpapiCredentialVault(AppPaths paths) : ICredentialVault
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AgentSwitcher:v1");

    public async Task SaveAsync(Guid profileId, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default)
        => await SaveNamedAsync(profileId, "auth", authBytes, cancellationToken);

    public async Task SaveNamedAsync(Guid profileId, string name, ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default)
    {
        paths.EnsureDirectories();
        var directory = GetDirectory(profileId);
        Directory.CreateDirectory(directory);
        var protectedBytes = ProtectedData.Protect(authBytes.ToArray(), Entropy, DataProtectionScope.CurrentUser);
        var target = Path.Combine(directory, FileName(name));
        var temp = target + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(temp, protectedBytes, cancellationToken);
            File.Move(temp, target, true);
            var roundTrip = await ReadNamedAsync(profileId, name, cancellationToken);
            if (!roundTrip.AsSpan().SequenceEqual(authBytes.Span)) throw new CryptographicException("Encrypted session integrity check failed.");
            CryptographicOperations.ZeroMemory(roundTrip);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedBytes);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public async Task<byte[]> ReadAsync(Guid profileId, CancellationToken cancellationToken = default)
        => await ReadNamedAsync(profileId, "auth", cancellationToken);

    public async Task<byte[]> ReadNamedAsync(Guid profileId, string name, CancellationToken cancellationToken = default)
    {
        var file = Path.Combine(GetDirectory(profileId), FileName(name));
        if (!File.Exists(file)) throw new FileNotFoundException("Profile has no saved session.", file);
        var protectedBytes = await File.ReadAllBytesAsync(file, cancellationToken);
        try { return ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(protectedBytes); }
    }

    public Task<bool> ExistsAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        ExistsNamedAsync(profileId, "auth", cancellationToken);

    public Task<bool> ExistsNamedAsync(Guid profileId, string name, CancellationToken cancellationToken = default) =>
        Task.FromResult(File.Exists(Path.Combine(GetDirectory(profileId), FileName(name))));

    public Task DeleteNamedAsync(Guid profileId, string name, CancellationToken cancellationToken = default)
    {
        var file = Path.Combine(GetDirectory(profileId), FileName(name));
        if (File.Exists(file)) File.Delete(file);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        var directory = GetDirectory(profileId);
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        return Task.CompletedTask;
    }

    private string GetDirectory(Guid profileId)
    {
        var directory = Path.GetFullPath(Path.Combine(paths.Vault, profileId.ToString("N")));
        if (!directory.StartsWith(Path.GetFullPath(paths.Vault) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid profile path.");
        return directory;
    }

    private static string FileName(string name) => name switch
    {
        "auth" => "auth.dpapi",
        "usage" => "usage.dpapi",
        _ => throw new ArgumentOutOfRangeException(nameof(name), "Unknown secret type.")
    };
}
