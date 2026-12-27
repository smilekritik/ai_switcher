using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace AgentSwitcher.App;

internal static class UpdateInstaller
{
    internal const string RestartFlag = "--after-update";
    internal static bool IsStandalone => Environment.ProcessPath is { } path &&
        Path.GetFileName(path).Equals("AgentSwitcher.exe", StringComparison.OrdinalIgnoreCase) &&
        !File.Exists(Path.ChangeExtension(path, ".dll"));

    internal static async Task InstallAsync(AvailableUpdate release, IProgress<int> progress, CancellationToken token)
    {
        if (!IsStandalone || release.Package is null || release.Version <= GitHubUpdates.Installed)
            throw new InvalidOperationException();

        var current = Environment.ProcessPath!;
        var staged = current + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var client = new HttpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            await Task.Run(() => StageAsync(client, release, staged, progress, timeout.Token), timeout.Token);
            token.ThrowIfCancellationRequested();
            ReplaceAndStart(current, staged, () =>
            {
                var start = new ProcessStartInfo(current) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
                start.ArgumentList.Add(RestartFlag);
                start.ArgumentList.Add(Environment.ProcessId.ToString());
                using var next = Process.Start(start) ?? throw new InvalidOperationException();
            });
        }
        finally
        {
            File.Delete(staged);
        }
    }

    internal static async Task StageAsync(HttpClient client, AvailableUpdate release, string staged,
        IProgress<int> progress, CancellationToken token)
    {
        var package = release.Package!;
        using var request = new HttpRequestMessage(HttpMethod.Get, package.Download);
        request.Headers.UserAgent.ParseAdd($"AgentSwitcher/{GitHubUpdates.Display(GitHubUpdates.Installed)}");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps ||
            response.Content.Headers.ContentLength is long length && length != package.Size)
            throw new InvalidDataException();

        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var zip = new FileStream(staged + ".zip", FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        var reported = -1;
        int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            if (zip.Position + count > package.Size) throw new InvalidDataException();
            hash.AppendData(buffer, 0, count);
            await zip.WriteAsync(buffer.AsMemory(0, count), token);
            var percent = (int)(100 * zip.Position / package.Size);
            if (percent != reported) progress.Report(reported = percent);
        }
        if (zip.Length != package.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();

        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        var entry = archive.GetEntry("AgentSwitcher.exe");
        if (entry is null || entry.Length is <= 0 or > 384 * 1024 * 1024) throw new InvalidDataException();
        await using (var source = entry.Open())
        await using (var destination = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
        {
            await source.CopyToAsync(destination, token);
            if (destination.Length != entry.Length) throw new InvalidDataException();
        }
        var info = FileVersionInfo.GetVersionInfo(staged);
        if (info.ProductName != "Agent Switcher" || !Version.TryParse(info.FileVersion, out var version) || version != release.Version)
            throw new InvalidDataException();
    }

    internal static void ReplaceAndStart(string current, string staged, Action start)
    {
        // Windows permits renaming a running executable. The pinned shortcut always points to the same path.
        var previous = current + ".previous";
        File.Move(current, previous, overwrite: true);
        try
        {
            File.Move(staged, current);
            start();
        }
        catch
        {
            File.Move(previous, current, overwrite: true);
            throw;
        }
    }
}
