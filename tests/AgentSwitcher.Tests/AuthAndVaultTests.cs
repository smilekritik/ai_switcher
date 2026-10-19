using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.Tests;

public sealed class AuthAndVaultTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cas-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Inspector_UsesStableAccountFingerprint()
    {
        var inspector = new JsonAuthSessionInspector();
        var first = inspector.Inspect(Auth("account-123", "token-one"));
        var second = inspector.Inspect(Auth("account-123", "token-two"));
        var other = inspector.Inspect(Auth("account-456", "token-one"));
        Assert.Equal(first.Fingerprint, second.Fingerprint);
        Assert.NotEqual(first.Fingerprint, other.Fingerprint);
        Assert.DoesNotContain("token", first.Fingerprint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Vault_RoundTripsWithCurrentUserDpapi()
    {
        var paths = Paths(); var vault = new DpapiCredentialVault(paths); var id = Guid.NewGuid(); var source = Auth("account-123", "secret-token");
        await vault.SaveAsync(id, source);
        var restored = await vault.ReadAsync(id);
        Assert.Equal(source, restored);
        Assert.True(await vault.ExistsAsync(id));
        var onDisk = await File.ReadAllBytesAsync(Path.Combine(paths.Vault, id.ToString("N"), "auth.dpapi"));
        Assert.DoesNotContain("secret-token", Encoding.UTF8.GetString(onDisk), StringComparison.Ordinal);
        CryptographicOperations.ZeroMemory(restored);
    }

    [Fact]
    public async Task LiveStore_ReplacesAuthAtomically()
    {
        var store = new LiveAuthFileStore(Paths());
        await store.ReplaceAtomicAsync(Auth("first", "one"));
        await store.ReplaceAtomicAsync(Auth("second", "two"));
        var session = new JsonAuthSessionInspector().Inspect((await store.ReadAsync())!);
        Assert.Equal("second", session.AccountId);
        Assert.Empty(Directory.EnumerateFiles(store.CodexHome, "*.tmp"));
    }

    private AppPaths Paths() => new(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
    internal static byte[] Auth(string accountId, string token) => JsonSerializer.SerializeToUtf8Bytes(new { tokens = new { access_token = token, account_id = accountId } });
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
