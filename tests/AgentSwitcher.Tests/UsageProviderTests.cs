using System.Net;
using System.Text;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.Tests;

public sealed class UsageProviderTests
{
    [Theory]
    [InlineData("plus", "2000-01-01", "2000-01-01", null)]
    [InlineData("plus", "2000-01-01", "2099-04-01", "2099-04-01")]
    [InlineData("team", "2099-05-01", "2099-04-01", "2099-05-01")]
    [InlineData("free", "2099-05-01", "2099-04-01", null)]
    public async Task SubscriptionReportsOnlyCurrentDates(string plan, string reported, string session, string? expected)
    {
        static string Token(string date) => "test." + Convert.ToBase64String(Encoding.UTF8.GetBytes(
            $$"""{"chatgpt_subscription_active_until":"{{date}}T12:00:00Z"}""")) + ".test";
        var auth = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            account_id = "demo", id_token = Token("2000-01-01"), access_token = Token(session)
        });
        var response = $$"""
            {"plan_type":"{{plan}}","subscription_active_until":"{{reported}}T12:00:00Z",
            "rate_limit":{"primary_window":{"used_percent":100,"limit_window_seconds":18000} } }
            """;
        using var client = new HttpClient(new StubHandler(response));
        var result = await new CodexUsageProvider(client, new JsonAuthSessionInspector()).FetchAsync(Guid.NewGuid(), auth);
        Assert.True(result.Success);
        Assert.Equal(plan, result.PlanType);
        Assert.Equal(expected, result.SubscriptionUntil?.UtcDateTime.ToString("yyyy-MM-dd"));
    }

    [Fact]
    public async Task ParsesPrimaryAndSecondaryWindows()
    {
        const string response = """{"rate_limit":{"primary_window":{"used_percent":36,"limit_window_seconds":18000,"reset_at":1893456000},"secondary_window":{"remaining_percent":31,"limit_window_seconds":604800,"reset_at":1893542400}}}""";
        using var client = new HttpClient(new StubHandler(response));
        var provider = new CodexUsageProvider(client, new JsonAuthSessionInspector());
        var result = await provider.FetchAsync(Guid.NewGuid(), AuthAndVaultTests.Auth("account", "token"));
        Assert.True(result.Success);
        Assert.Equal(64, result.Windows.Single(x => x.WindowSeconds == 18000).PercentLeft);
        Assert.Equal(31, result.Windows.Single(x => x.Kind == "weekly").PercentLeft);
        Assert.NotNull(result.Windows.Single(x => x.WindowSeconds == 18000).ResetAt);
    }

    [Fact]
    public async Task ClassifiesASevenDayPrimaryWindowAsWeekly()
    {
        const string response = """{"rate_limit":{"primary_window":{"used_percent":7,"limit_window_seconds":604800,"reset_at":1893456000},"secondary_window":null}}""";
        using var client = new HttpClient(new StubHandler(response));
        var provider = new CodexUsageProvider(client, new JsonAuthSessionInspector());
        var result = await provider.FetchAsync(Guid.NewGuid(), AuthAndVaultTests.Auth("account", "token"));
        Assert.True(result.Success);
        Assert.Single(result.Windows);
        Assert.Equal(93, result.Windows.Single().PercentLeft);
        Assert.Equal("weekly", result.Windows.Single().Kind);
    }

    [Fact]
    public async Task PreservesFutureMonthlyAndUnknownWindows()
    {
        const string response = """{"rate_limit":{"a":{"remaining_percent":70,"limit_window_seconds":2592000},"b":{"remaining_percent":42,"limit_window_seconds":900000}}}""";
        using var client = new HttpClient(new StubHandler(response));
        var result = await new CodexUsageProvider(client, new JsonAuthSessionInspector()).FetchAsync(Guid.NewGuid(), AuthAndVaultTests.Auth("account", "token"));
        Assert.Contains(result.Windows, x => x.Kind == "monthly");
        Assert.Contains(result.Windows, x => x.Kind == "limit");
    }

    [Fact]
    public void NormalizesResetAtToNearestMinute()
    {
        var rawWith59Sec = new DateTimeOffset(2026, 8, 26, 14, 59, 59, 999, TimeSpan.FromHours(2));
        var rawExact = new DateTimeOffset(2026, 8, 26, 15, 0, 0, 0, TimeSpan.FromHours(2));
        var rawWith1Sec = new DateTimeOffset(2026, 8, 26, 15, 0, 1, 100, TimeSpan.FromHours(2));

        Assert.Equal(rawExact, rawWith59Sec.RoundToNearestMinute());
        Assert.Equal(rawExact, rawExact.RoundToNearestMinute());
        Assert.Equal(rawExact, rawWith1Sec.RoundToNearestMinute());

        var window = new QuotaWindow("claude_weekly", 604800, 79, rawWith59Sec, QuotaSource.Automatic);
        Assert.Equal(rawExact, window.ResetAt);
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
