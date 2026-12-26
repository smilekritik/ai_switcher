using System.Net;
using System.Text;
using System.Text.Json;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class ProfileIdentityServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "identity-service-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task CodexIdentity_IsCachedAndNotPolledAgainWithinOneDay()
    {
        var paths = Paths();
        var repository = new SqliteProfileRepository(paths);
        await repository.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var profile = Profile("Codex — current session");
        await repository.UpsertProfileAsync(profile);

        var token = Jwt(new { name = "Official User", picture = "https://lh3.googleusercontent.com/avatar" });
        await vault.SaveAsync(profile.Id, JsonSerializer.SerializeToUtf8Bytes(new { tokens = new { access_token = "access", account_id = "account", id_token = token } }));
        var handler = new AvatarHandler();
        var service = new ProfileIdentityService(repository, vault, paths, new HttpClient(handler));

        await service.RefreshAsync(profile.Id, force: true);
        var refreshed = Assert.IsType<AccountProfile>(await repository.GetProfileAsync(profile.Id));

        Assert.Equal("Official User", refreshed.DisplayName);
        Assert.Equal("Official User", refreshed.GetOfficialName());
        Assert.True(File.Exists(refreshed.GetAvatarPath()));
        Assert.NotNull(refreshed.GetIdentityCheckedAt());
        Assert.Equal(1, handler.RequestCount);

        await service.RefreshAsync(profile.Id);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public void ManualDisplayName_IsNeverOverwrittenByOfficialRefresh()
    {
        var profile = Profile("Old name")
            .WithManualDisplayName("My label")
            .WithOfficialIdentity("Official User", "", DateTimeOffset.UtcNow);

        Assert.Equal("My label", profile.DisplayName);
        Assert.Equal("Official User", profile.GetOfficialName());
        Assert.True(profile.HasManualDisplayName());
    }

    private AppPaths Paths()
    {
        var paths = new AppPaths(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
        paths.EnsureDirectories();
        return paths;
    }

    private static AccountProfile Profile(string name)
    {
        var now = DateTimeOffset.UtcNow;
        return new AccountProfile(Guid.NewGuid(), name, "user@example.com", "", "#4285F4", "fp", AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
    }

    private static string Jwt(object payload)
    {
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return Encode(Encoding.UTF8.GetBytes("{}")) + "." + Encode(JsonSerializer.SerializeToUtf8Bytes(payload)) + ".signature";
    }

    private sealed class AvatarHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47])
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            return Task.FromResult(response);
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}
