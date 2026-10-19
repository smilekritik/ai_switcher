namespace AgentSwitcher.Infrastructure;

// Single source of truth for where Claude's config lives, honouring CLAUDE_CONFIG_DIR — the same
// environment variable Claude Code itself respects. Centralising it means every reader/writer of
// Claude config resolves the same directory (so a relocated config is handled consistently in
// production) and lets the test suite redirect all of them away from the developer's real profile
// at once. Resolved on each access so an override set after type load still takes effect.
internal static class ClaudeConfigPaths
{
    public static string Home
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            return !string.IsNullOrWhiteSpace(overridden)
                ? Path.GetFullPath(overridden)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        }
    }

    // settings.json lives inside the config dir.
    public static string Settings => Path.Combine(Home, "settings.json");

    // .credentials.json (Claude Code OAuth tokens) also lives inside the config dir.
    public static string CodeCredentials => Path.Combine(Home, ".credentials.json");

    // .claude.json historically sits at ~/.claude.json. When CLAUDE_CONFIG_DIR is set, Claude Code
    // keeps it alongside the rest of the config, so mirror that: inside the override when present,
    // next to the user profile otherwise (preserving the default production location exactly).
    public static string Metadata =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"))
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json")
            : Path.Combine(Home, ".claude.json");
}
