using System.Diagnostics;
using System.Runtime.InteropServices;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class CodexProcessService : ICodexProcessService
{
    private static readonly string[] ProcessNames = ["Codex", "ChatGPT"];
    private const string CodexAppId = "OpenAI.Codex_2p2nqsd0c76g0!App";

    public bool IsRunning()
    {
        var processes = ProcessNames.SelectMany(Process.GetProcessesByName).ToArray();
        try { return processes.Length > 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }
    public bool IsOpen()
    {
        var processes = ProcessNames.SelectMany(Process.GetProcessesByName).ToArray();
        try { return processes.Any(HasVisibleWindow); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        var processes = ProcessNames.SelectMany(Process.GetProcessesByName).DistinctBy(p => p.Id).ToArray();
        foreach (var process in processes)
        {
            try { process.CloseMainWindow(); } catch (InvalidOperationException) { }
        }
        var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
        while (processes.Any(p => !p.HasExited) && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(250, cancellationToken);
        foreach (var process in processes.Where(p => !p.HasExited))
        {
            try { process.Kill(true); await process.WaitForExitAsync(cancellationToken); } catch (InvalidOperationException) { }
        }
        foreach (var process in processes) process.Dispose();
    }

    public Task LaunchAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The codex: protocol can resolve to the Store download page even when the MSIX app is installed.
        // Launch the installed package by AUMID instead; Explorer activates the existing app without a console.
        Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{CodexAppId}")
        {
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
        return Task.CompletedTask;
    }

    public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => StartCodexLoginAsync(cancellationToken);

    private static Task StartCodexLoginAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var startInfo = new ProcessStartInfo("cmd.exe", "/c codex login")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(startInfo);
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{CodexAppId}")
                {
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Normal
                });
            }
            catch { }
        }
        return Task.CompletedTask;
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
