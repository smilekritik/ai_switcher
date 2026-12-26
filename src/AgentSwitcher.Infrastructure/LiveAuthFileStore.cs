using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class LiveAuthFileStore(AppPaths paths) : ILiveAuthStore
{
    public string CodexHome => paths.CodexHome;
    public string AuthPath => Path.Combine(paths.CodexHome, "auth.json");

    public async Task<byte[]?> ReadAsync(CancellationToken cancellationToken = default)
    {
        // The live Codex session is exactly what is in ~/.codex/auth.json. Do NOT fall back
        // to copying a stale auth.json from other folders — that silently changes which
        // account looks "live" and drives false session-mismatch / duplicate-profile bugs.
        if (File.Exists(AuthPath))
        {
            var bytes = await File.ReadAllBytesAsync(AuthPath, cancellationToken);
            if (bytes.Length > 0) return bytes;
        }
        return null;
    }

    public async Task ReplaceAtomicAsync(ReadOnlyMemory<byte> authBytes, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(CodexHome);
        var temp = Path.Combine(CodexHome, $"auth.{Guid.NewGuid():N}.tmp");
        var replaced = Path.Combine(CodexHome, $"auth.{Guid.NewGuid():N}.replaced");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await stream.WriteAsync(authBytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(true);
            }
            if (File.Exists(AuthPath))
            {
                File.Replace(temp, AuthPath, replaced, true);
                if (File.Exists(replaced)) File.Delete(replaced);
            }
            else File.Move(temp, AuthPath);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
            if (File.Exists(replaced)) File.Delete(replaced);
        }
    }

    public Task RemoveAsync(CancellationToken cancellationToken = default)
    {
        if (File.Exists(AuthPath)) File.Delete(AuthPath);
        return Task.CompletedTask;
    }
}

