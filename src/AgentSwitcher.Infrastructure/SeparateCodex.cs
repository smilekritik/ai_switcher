using System.Diagnostics;
using Microsoft.Win32;

namespace AgentSwitcher.Infrastructure;

public static class SeparateCodex
{
    public static string? FindDesktop()
    {
        using var packages = Registry.CurrentUser.OpenSubKey(
            @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
        if (packages is null) return null;
        foreach (var name in packages.GetSubKeyNames().Where(n =>
            n.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) &&
            n.EndsWith("__2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase)))
        {
            using var package = packages.OpenSubKey(name);
            if (package?.GetValue("PackageRootFolder") is not string root || !Path.IsPathFullyQualified(root)) continue;
            foreach (var executable in new[] { "ChatGPT.exe", "Codex.exe" })
            {
                var path = Path.Combine(root, "app", executable);
                if (File.Exists(path)) return path;
            }
        }
        return null;
    }

    public static ProcessStartInfo CreateStartInfo(string executable, string root, Guid profileId)
    {
        var folder = Path.Combine(root, "CodexProfiles", profileId.ToString("N"));
        var desktop = Path.Combine(folder, "desktop");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        start.Environment["CODEX_HOME"] = Path.Combine(folder, "home");
        start.Environment["CODEX_ELECTRON_USER_DATA_PATH"] = desktop;
        start.ArgumentList.Add("--user-data-dir=" + desktop);
        return start;
    }

    public static void Launch(ProcessStartInfo start)
    {
        Directory.CreateDirectory(start.Environment["CODEX_HOME"]!);
        Directory.CreateDirectory(start.Environment["CODEX_ELECTRON_USER_DATA_PATH"]!);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Codex did not start.");
    }
}
