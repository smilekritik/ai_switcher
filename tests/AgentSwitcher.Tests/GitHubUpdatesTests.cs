using System.Net;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using AgentSwitcher.App;

namespace AgentSwitcher.Tests;

public sealed class GitHubUpdatesTests
{
    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"https://api.github.com/repos/{GitHubUpdates.Repository}/releases/latest", request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.NotEmpty(request.Headers.UserAgent);
            return Task.FromResult(respond());
        }
    }

    private static HttpResponseMessage Reply(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Theory]
    [InlineData("v1.10.0", true)]
    [InlineData("1.9.1", true)]
    [InlineData("V2.0", true)]
    [InlineData("1.9.0.1", true)]
    [InlineData("1.9", false)]
    [InlineData("v1.9.0.0", false)]
    [InlineData("1.8.99", false)]
    [InlineData("v2.0.0-beta.1", false)]
    [InlineData("latest", false)]
    [InlineData("v2.0.0/other", false)]
    public async Task OnlyNewerStableVersionsAreOffered(string tag, bool expected)
    {
        using var client = new HttpClient(new Handler(() => Reply(
            $$"""{"tag_name":"{{tag}}","draft":false,"prerelease":false,"html_url":"https://example.org/other"}""")));
        var update = await new GitHubUpdates(client).CheckAsync(new Version(1, 9, 0), default);
        Assert.Equal(expected, update is not null);
        if (expected)
            Assert.Equal($"https://github.com/{GitHubUpdates.Repository}/releases/tag/{tag}", update!.ReleasePage.AbsoluteUri);
    }

    [Theory]
    [InlineData("""{"tag_name":"v3.0","draft":true,"prerelease":false}""")]
    [InlineData("""{"tag_name":"v3.0","draft":false,"prerelease":true}""")]
    [InlineData("""{"tag_name":42}""")]
    [InlineData("invalid")]
    public async Task IgnoresPreviewsDraftsAndInvalidResponses(string body)
    {
        using var client = new HttpClient(new Handler(() => Reply(body)));
        Assert.Null(await new GitHubUpdates(client).CheckAsync(new Version(1, 0, 0), default));
    }

    [Theory]
    [InlineData("v1.2.3", "sha256", true)]
    [InlineData("v1.2.4", "sha256", false)]
    [InlineData("v1.2.3", "sha1", false)]
    public async Task ManualCheckReportsOlderReleaseAndOnlyAcceptsMatchingPackage(string fileVersion, string alg, bool valid)
    {
        var digest = new string('a', 64);
        using var client = new HttpClient(new Handler(() => Reply($$"""
            {"tag_name":"v1.2.3","draft":false,"prerelease":false,"assets":[
              {"name":"AgentSwitcher-{{fileVersion}}-win-x64.zip","size":42,"state":"uploaded",
               "digest":"{{alg}}:{{digest}}","browser_download_url":"https://example.org/file.zip"}]}
            """)));
        var updates = new GitHubUpdates(client);
        var installed = new Version(2, 0, 0);
        var release = await updates.LatestAsync(installed, default);
        Assert.Equal(new Version(1, 2, 3, 0), release!.Version);
        Assert.Null(await updates.CheckAsync(installed, default));
        Assert.Equal(valid, release.Package != null);
        if (valid)
            Assert.Equal($"https://github.com/{GitHubUpdates.Repository}/releases/download/v1.2.3/AgentSwitcher-v1.2.3-win-x64.zip",
                release.Package!.Download.AbsoluteUri);
    }

    private sealed class DownloadHandler(byte[] data) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(data) });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StagesOnlyVerifiedApplication(bool validDigest)
    {
        using var archive = new MemoryStream();
        var binary = typeof(GitHubUpdates).Assembly.Location;
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, true))
            zip.CreateEntryFromFile(binary, "AgentSwitcher.exe");
        var bytes = archive.ToArray();
        var hash = validDigest ? Convert.ToHexString(SHA256.HashData(bytes)) : new string('0', 64);
        using var client = new HttpClient(new DownloadHandler(bytes));
        var url = new Uri("https://github.com/example");
        var release = new AvailableUpdate(GitHubUpdates.Installed, url, new UpdatePackage(url, bytes.Length, hash));
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName, "stage.tmp");
            Task Stage() => UpdateInstaller.StageAsync(client, release, file, new Progress<int>(), default);
            if (validDigest)
            {
                await Stage();
                Assert.Equal(File.ReadAllBytes(binary), File.ReadAllBytes(file));
            }
            else
            {
                await Assert.ThrowsAsync<InvalidDataException>(Stage);
                Assert.False(File.Exists(file));
            }
            Assert.False(File.Exists(file + ".zip"));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void RestoresPinnedPathIfProcessCannotStart()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "AgentSwitcher.exe");
            File.WriteAllText(path, "original");
            File.WriteAllText(path + ".tmp", "new");
            Assert.Throws<IOException>(() => UpdateInstaller.ReplaceAndStart(path, path + ".tmp", () =>
            {
                Assert.Equal("new", File.ReadAllText(path));
                throw new IOException();
            }));
            Assert.Equal("original", File.ReadAllText(path));
        }
        finally { folder.Delete(true); }
    }

    private sealed class TestClock : TimeProvider, ITimer
    {
        public Action Tick { get; private set; } = null!;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromDays(7), dueTime);
            Assert.Equal(dueTime, period);
            Tick = () => callback(state);
            return this;
        }
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task OneRequestOnStartupThenOnePerWeekEvenAfterFailures()
    {
        var attempts = 0;
        var handler = new Handler(() => ++attempts switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.NotFound),
            2 => throw new HttpRequestException("offline"),
            3 => throw new TaskCanceledException("timeout"),
            _ => Reply("""{"tag_name":"v9000.2.0","draft":false,"prerelease":false}""")
        });
        using var client = new HttpClient(handler);
        using var stop = new CancellationTokenSource();
        var clock = new TestClock();
        var received = new TaskCompletionSource<AvailableUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new GitHubUpdates(client).MonitorAsync(u => received.SetResult(u), stop.Token, clock);
        Assert.Equal(1, handler.Calls);
        for (var i = 2; i <= 4; i++)
        {
            clock.Tick();
            for (var wait = 0; handler.Calls < i && wait < 100; wait++) await Task.Delay(10);
            Assert.Equal(i, handler.Calls);
        }
        var update = await received.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("9000.2.0", GitHubUpdates.Display(update.Version));
        stop.Cancel();
        await monitor.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(4, handler.Calls);
    }
}
