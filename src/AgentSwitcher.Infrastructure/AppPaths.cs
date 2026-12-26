namespace AgentSwitcher.Infrastructure;

public sealed record AppPaths(string Root, string Database, string Vault, string Backups, string CodexHome)
{
    // History can be cleared independently of accounts and settings.
    public string UsageDatabase => Path.Combine(Root, "usage.db");
    public string Avatars => Path.Combine(Root, "avatars");

    public static AppPaths ForCurrentUser()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentSwitcher");
        var legacyRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexAccountSwitcher");
        if (!Directory.Exists(root) && Directory.Exists(legacyRoot))
        {
            try { Directory.Move(legacyRoot, root); }
            catch { }
        }
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(codexHome))
        {
            codexHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        }
        return new AppPaths(root, Path.Combine(root, "app.db"), Path.Combine(root, "vault"), Path.Combine(root, "backups"), Path.GetFullPath(codexHome));
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Vault);
        Directory.CreateDirectory(Backups);
        Directory.CreateDirectory(Avatars);
        Directory.CreateDirectory(CodexHome);
    }
}
