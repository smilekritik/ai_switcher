using System.Runtime.CompilerServices;

namespace AgentSwitcher.Tests;

// Provider config paths for Claude resolve to the real user profile by default. Several tests
// exercise ApiConnectionService.ApplyAsync(..., ApiTarget.Claude), which writes Claude's
// settings.json and (when present) the Claude Desktop 3p config. Before this redirect, `dotnet
// test` therefore mutated the developer's OWN ~/.claude/settings.json — injecting a
// https://g2.example gateway and a testhost.exe apiKeyHelper, which broke real Claude launches.
//
// The module initializer runs once at assembly load, before any test body, and points the two
// env-var overrides (CLAUDE_CONFIG_DIR, honoured by ApiConnectionService; and
// AGENT_SWITCHER_CLAUDE_3P_ROOT, honoured by FindClaudeDesktopRoot) at a throwaway temp sandbox.
internal static class TestEnvironment
{
    [ModuleInitializer]
    internal static void RedirectProviderConfigDirsAwayFromRealProfile()
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "AgentSwitcherTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", Path.Combine(sandbox, ".claude"));
        Environment.SetEnvironmentVariable("AGENT_SWITCHER_CLAUDE_3P_ROOT", Path.Combine(sandbox, "claude-3p"));
    }
}
