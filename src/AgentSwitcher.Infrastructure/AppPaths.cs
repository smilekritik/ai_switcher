namespace AgentSwitcher.Infrastructure;

public sealed record AppPaths(string Root, string Database, string Vault, string Backups, string CodexHome)
{
    // Usage history and the activity log live in their OWN database file, separate from the
    // accounts/settings in Database (app.db). This keeps the high-churn, disposable usage data
    // (snapshots, quota points, history) from sharing a file with the precious account records,
    // so pruning/bloat/corruption on one can never take out the other. Derived from Root so it
    // needs no extra constructor argument at the many call sites.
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
