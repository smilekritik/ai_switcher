using System.Net;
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
