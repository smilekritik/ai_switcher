using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class AntigravityProcessController(AntigravityPaths? paths = null) : IAntigravityProcessController
{
    private readonly AntigravityPaths _paths = paths ?? AntigravityPaths.Default;

    public bool IsRunning()
    {
        foreach (var name in _paths.ProcessNames)
        {
            var processes = Process.GetProcessesByName(name);
            foreach (var p in processes) p.Dispose();
            if (processes.Length > 0) return true;
        }
        return false;
    }

    public bool IsOpen()
    {
        foreach (var name in _paths.ProcessNames)
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Any(HasVisibleWindow)) return true;
            }
            finally
            {
                foreach (var p in processes) p.Dispose();
            }
        }
        return false;
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_paths.ProcessNames.Count == 0 && _paths.OwnedProcessNames.Count == 0)
        {
            await WaitForExclusiveAccessAsync(_paths.IdeStateDb, TimeSpan.FromSeconds(15), ct);
            await WaitForExclusiveAccessAsync(_paths.IdeStateDbBackup, TimeSpan.FromSeconds(15), ct);
            return;
        }

        // Give the IDE a chance to persist freshly completed OAuth state before the
        // hard-stop fallback. This is especially important immediately after adding
        // a new account: killing Electron first can leave state.vscdb on the old user.
        var visible = _paths.ProcessNames.SelectMany(Process.GetProcessesByName).ToArray();
        try
        {
            foreach (var process in visible)
            {
                try
                {
                    if (process.MainWindowHandle != IntPtr.Zero)
                        process.CloseMainWindow();
                }
                catch { }
            }
        }
        finally
        {
            foreach (var process in visible) process.Dispose();
        }

        var gracefulDeadline = DateTimeOffset.UtcNow.AddSeconds(4);
        while (DateTimeOffset.UtcNow < gracefulDeadline && IsRunning())
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(200, ct);
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        var clearPasses = 0;
        var accessDenied = false;
        while (DateTimeOffset.UtcNow < deadline && clearPasses < 3)
        {
            ct.ThrowIfCancellationRequested();
            var running = _paths.OwnedProcessNames.SelectMany(Process.GetProcessesByName).ToArray();
            if (running.Length == 0)
            {
                clearPasses++;
                await Task.Delay(250, ct);
                continue;
            }

            clearPasses = 0;
            foreach (var process in running)
            {
                // Killing an elevated process from a non-elevated Agent Switcher fails with
                // "Access is denied" (Win32Exception 5). Remember it so we can give the user
                // an actionable message instead of a cryptic file-lock error.
                try { process.Kill(true); }
                catch (System.ComponentModel.Win32Exception) { accessDenied = true; }
                catch (Exception) { }
                finally { process.Dispose(); }
            }
            await Task.Delay(300, ct);
        }

        var remaining = _paths.OwnedProcessNames.SelectMany(Process.GetProcessesByName).ToArray();
        try
        {
            if (remaining.Length > 0)
                throw new InvalidOperationException(accessDenied
                    ? "Antigravity is running as administrator. Run Agent Switcher as administrator too (or restart Antigravity without elevation) to switch its session."
                    : "Antigravity processes did not terminate completely. Switch cancelled before modifying files.");
        }
        finally
        {
            foreach (var p in remaining) p.Dispose();
        }

        await WaitForExclusiveAccessAsync(_paths.IdeStateDb, TimeSpan.FromSeconds(15), ct);
        await WaitForExclusiveAccessAsync(_paths.IdeStateDbBackup, TimeSpan.FromSeconds(15), ct);
    }

    public Task LaunchAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_paths.ProcessNames.Count == 0) return Task.CompletedTask;

        var ideExe = @"C:\Programs\Antigravity IDE\Antigravity IDE.exe";
        var localIdeExe = Path.Combine(_paths.LocalApp, "Programs", "antigravity", "Antigravity.exe");
        var targetExe = File.Exists(ideExe) ? ideExe : (File.Exists(localIdeExe) ? localIdeExe : null);

        if (targetExe is not null)
        {
            Process.Start(new ProcessStartInfo(targetExe) { UseShellExecute = true });
        }
        return Task.CompletedTask;
    }

    private static async Task WaitForExclusiveAccessAsync(string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return;
        var deadline = DateTimeOffset.UtcNow + timeout;
        IOException? lastError = null;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                return;
            }
            catch (IOException ex)
            {
                lastError = ex;
                if (DateTimeOffset.UtcNow >= deadline) break;
                await Task.Delay(200, cancellationToken);
            }
        }
        while (true);

        throw new IOException(
            $"Antigravity closed, but '{path}' is still locked by another process. " +
            "If you launched Antigravity as administrator, run Agent Switcher as administrator too; " +
            "otherwise a background scanner (antivirus/search indexer) may be holding the file — retry in a moment.",
            lastError);
    }

    private static bool HasVisibleWindow(Process process)
    {
        try { return process.MainWindowHandle != IntPtr.Zero && IsWindowVisible(process.MainWindowHandle); }
        catch (InvalidOperationException) { return false; }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);
}
