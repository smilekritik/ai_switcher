namespace AgentSwitcher.Infrastructure;

public sealed record AntigravityPaths(
    string Roaming,
    string LocalApp,
    string UserProfile,
    IReadOnlyList<string>? ProcessNames = null,
    IReadOnlyList<string>? OwnedProcessNames = null)
{
    public static AntigravityPaths Default => new(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ["Antigravity IDE", "Antigravity", "antigravity"],
        ["Antigravity IDE", "Antigravity", "antigravity", "language_server_windows_x64", "language_server"]);

    public static AntigravityPaths FromRoot(string root) => new(
        Path.Combine(root, "AppData", "Roaming"),
        Path.Combine(root, "AppData", "Local"),
        Path.Combine(root, "UserProfile"),
        ["Antigravity IDE", "Antigravity", "antigravity"],
        ["Antigravity IDE", "Antigravity", "antigravity", "language_server_windows_x64", "language_server"]);

    public IReadOnlyList<string> ProcessNames { get; init; } = ProcessNames ?? ["Antigravity IDE", "Antigravity", "antigravity"];
    public IReadOnlyList<string> OwnedProcessNames { get; init; } = OwnedProcessNames ?? ["Antigravity IDE", "Antigravity", "antigravity", "language_server_windows_x64", "language_server"];

    public string IdeGlobalStorage => Path.Combine(Roaming, "Antigravity IDE", "User", "globalStorage");
    public string IdeStateDb => Path.Combine(IdeGlobalStorage, "state.vscdb");
    public string IdeStateDbBackup => Path.Combine(IdeGlobalStorage, "state.vscdb.backup");
    public string IdeStorageJson => Path.Combine(IdeGlobalStorage, "storage.json");

    public string DesktopRoot => Path.Combine(Roaming, "Antigravity");
    public string DesktopAppStorage => Path.Combine(DesktopRoot, "app_storage.json");
    public string DesktopPreferences => Path.Combine(DesktopRoot, "Preferences");
    public string DesktopLocalState => Path.Combine(DesktopRoot, "Local State");

    public string GeminiRoot => Path.Combine(UserProfile, ".gemini");
    public string GeminiSettings => Path.Combine(GeminiRoot, "settings.json");
    public string GeminiConfig => Path.Combine(GeminiRoot, "config", "config.json");
    public string GeminiState => Path.Combine(GeminiRoot, "antigravity", "antigravity_state.pbtxt");
}
