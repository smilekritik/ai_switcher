using System.Text.RegularExpressions;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed partial class CredentialStoreConfigurator(AppPaths paths) : ICredentialStoreConfigurator
{
    private string ConfigPath => Path.Combine(paths.CodexHome, "config.toml");

    public string GetState()
    {
        if (!File.Exists(ConfigPath)) return "Not configured";
        var text = File.ReadAllText(ConfigPath);
        var match = StoreRegex().Match(text);
        return !match.Success ? "Not configured" : match.Groups[1].Value.Equals("file", StringComparison.OrdinalIgnoreCase) ? "Configured" : $"Using {match.Groups[1].Value}";
    }

    public async Task<string> EnableFileStorageAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(paths.CodexHome);
        var text = File.Exists(ConfigPath) ? await File.ReadAllTextAsync(ConfigPath, cancellationToken) : "";
        if (File.Exists(ConfigPath)) File.Copy(ConfigPath, ConfigPath + ".account-switcher.bak", true);
        text = StoreRegex().IsMatch(text)
            ? StoreRegex().Replace(text, "cli_auth_credentials_store = \"file\"")
            : "cli_auth_credentials_store = \"file\"" + Environment.NewLine + text;
        await File.WriteAllTextAsync(ConfigPath, text, cancellationToken);
        return "File storage enabled; config.toml was backed up.";
    }

    [GeneratedRegex("(?m)^\\s*cli_auth_credentials_store\\s*=\\s*\"([^\"]+)\"\\s*$")]
    private static partial Regex StoreRegex();
}
