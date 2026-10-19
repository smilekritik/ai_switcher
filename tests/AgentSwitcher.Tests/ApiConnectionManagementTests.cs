using System.Net;
using System.Text;
using System.Text.Json;
using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class ApiConnectionManagementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "api-mgmt-tests-" + Guid.NewGuid().ToString("N"));

    private (SqliteProfileRepository Repo, AppPaths Paths, DpapiCredentialVault Vault) CreateInfrastructure()
    {
        var paths = new AppPaths(_root, Path.Combine(_root, "app.db"), Path.Combine(_root, "vault"), Path.Combine(_root, "backups"), Path.Combine(_root, ".codex"));
        paths.EnsureDirectories();
        var vault = new DpapiCredentialVault(paths);
        var repo = new SqliteProfileRepository(paths);
        return (repo, paths, vault);
    }

    [Fact]
    public async Task Test01_ConnectedInference_NoBalanceEndpoint_YieldsConnectedUsageUnavailable()
    {
        var (_, paths, vault) = CreateInfrastructure();
        var handler = new MockHttpHandler(req =>
        {
            if (req.RequestUri?.AbsolutePath.Contains("models") == true)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new ApiConnectionService(paths, vault, new HttpClient(handler));
        await service.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var profile = new ApiConnectionProfile(
            Guid.NewGuid(), "InferenceOnly", "https://gateway.example/v1",
            ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex,
            false, false, now, now);

        await service.SaveAsync(profile, "sk-test-key");
        var result = await service.TestAsync(profile, "sk-test-key");

        Assert.True(result.Success);
        Assert.Equal(ApiConnectionStatus.Connected, result.ConnectionStatus);
        Assert.Equal(ApiUsageStatus.Unavailable, result.UsageStatus);

        var saved = await service.GetAsync(profile.Id);
        Assert.Equal(ApiConnectionStatus.Connected, saved!.ConnectionStatus);
        Assert.Equal(ApiUsageStatus.Unavailable, saved.UsageStatus);

        var vm = new ApiConnectionRowViewModel(saved, english: true);
        Assert.Equal("Connected · Usage unavailable", vm.ConnectionStatusText);
    }

    [Fact]
    public async Task Test02_OptionalBalanceEndpoint401_PreservesConnectedInferenceState()
    {
        var (_, paths, vault) = CreateInfrastructure();
        var handler = new MockHttpHandler(req =>
        {
            if (req.RequestUri?.AbsolutePath.Contains("models") == true)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json") };
            // Balance probe returns 401 Unauthorized
            return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"error\":\"unauthorized_usage\"}", Encoding.UTF8, "application/json") };
        });

        var service = new ApiConnectionService(paths, vault, new HttpClient(handler));
        await service.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var profile = new ApiConnectionProfile(
            Guid.NewGuid(), "OpenRouter", "https://openrouter.ai/api/v1",
            ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex,
            false, false, now, now);

        await service.SaveAsync(profile, "sk-or-valid-inference-key");
        var result = await service.TestAsync(profile, "sk-or-valid-inference-key");

        // Inference is valid -> connection must remain Connected
        Assert.True(result.Success);
        Assert.Equal(ApiConnectionStatus.Connected, result.ConnectionStatus);
        Assert.Equal(ApiUsageStatus.Unavailable, result.UsageStatus);

        var loaded = await service.GetAsync(profile.Id);
        Assert.NotNull(loaded);
        var vm = new ApiConnectionRowViewModel(loaded, english: true);
        Assert.Equal("Connected · Usage unavailable", vm.ConnectionStatusText);
    }

    [Fact]
    public async Task Test03_InvalidInferenceCredentials_YieldsInvalidCredentials()
    {
        var (_, paths, vault) = CreateInfrastructure();
        var handler = new MockHttpHandler(req =>
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"error\":{\"message\":\"Invalid API key\"}}", Encoding.UTF8, "application/json")
            };
        });

        var service = new ApiConnectionService(paths, vault, new HttpClient(handler));
        await service.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var profile = new ApiConnectionProfile(
            Guid.NewGuid(), "BadAuthGateway", "https://api.openai.com/v1",
            ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex,
            false, false, now, now);

        await service.SaveAsync(profile, "sk-invalid-key");
        var result = await service.TestAsync(profile, "sk-invalid-key");

        Assert.False(result.Success);
        Assert.Equal(ApiConnectionStatus.InvalidCredentials, result.ConnectionStatus);

        var saved = await service.GetAsync(profile.Id);
        Assert.Equal(ApiConnectionStatus.InvalidCredentials, saved!.ConnectionStatus);

        var vm = new ApiConnectionRowViewModel(saved, english: true);
        Assert.Equal("Invalid credentials", vm.ConnectionStatusText);
    }

    [Fact]
    public async Task Test04_UnreachableBaseUrl_YieldsUnreachable()
    {
        var (_, paths, vault) = CreateInfrastructure();
        var handler = new MockHttpHandler(_ => throw new HttpRequestException("No such host is known. (unreachable.gateway:443)"));

        var service = new ApiConnectionService(paths, vault, new HttpClient(handler));
        await service.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var profile = new ApiConnectionProfile(
            Guid.NewGuid(), "DeadHost", "https://unreachable.gateway/v1",
            ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex,
            false, false, now, now);

        await service.SaveAsync(profile, "sk-test-key");
        var result = await service.TestAsync(profile, "sk-test-key");

        Assert.False(result.Success);
        Assert.Equal(ApiConnectionStatus.Unreachable, result.ConnectionStatus);

        var saved = await service.GetAsync(profile.Id);
        Assert.Equal(ApiConnectionStatus.Unreachable, saved!.ConnectionStatus);

        var vm = new ApiConnectionRowViewModel(saved, english: true);
        Assert.Equal("Gateway unreachable", vm.ConnectionStatusText);
    }

    [Fact]
    public async Task Test05_CustomBalanceEndpoint_PreferredWhenConfigured()
    {
        var (_, paths, vault) = CreateInfrastructure();
        var customEndpointCalled = false;

        var handler = new MockHttpHandler(req =>
        {
            if (req.RequestUri?.ToString() == "https://custom.billing.internal/api/credits")
            {
                customEndpointCalled = true;
                var json = "{\"data\": {\"total_available\": 125.75, \"total_used\": 24.25, \"total_tokens\": 450000}}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (req.RequestUri?.AbsolutePath.Contains("models") == true)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new ApiConnectionService(paths, vault, new HttpClient(handler));
        await service.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var profile = new ApiConnectionProfile(
            Guid.NewGuid(), "CustomBillingGateway", "https://gateway.example/v1",
            ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex,
            false, false, now, now,
            CustomBalanceUrl: "https://custom.billing.internal/api/credits");

        await service.SaveAsync(profile, "sk-inference-key");
        var snapshot = await service.RefreshUsageAsync(profile.Id);

        Assert.True(customEndpointCalled);
        Assert.True(snapshot.Success);
        Assert.Equal(125.75m, snapshot.BalanceUsd);
        Assert.Equal(24.25m, snapshot.MonthlyCostUsd);
        Assert.Equal(450000L, snapshot.MonthlyTokensUsed);

        var saved = await service.GetAsync(profile.Id);
        Assert.Equal(125.75m, saved!.BalanceUsd);
        Assert.Equal("https://custom.billing.internal/api/credits", saved.CustomBalanceUrl);
        Assert.Equal(ApiUsageStatus.Available, saved.UsageStatus);
    }

    [Fact]
    public async Task Test06_UnsupportedCustomBalanceResponse_YieldsUsageUnsupportedNotConnectionFailure()
    {
        var (_, paths, vault) = CreateInfrastructure();
        var handler = new MockHttpHandler(req =>
        {
            if (req.RequestUri?.ToString().Contains("custom-usage") == true)
            {
                // Returns valid JSON, but none of the recognized balance/usage/tokens keys
                var json = "{\"status\": \"healthy\", \"server_time\": 1724730000, \"regions\": [\"us-east\", \"eu-west\"]}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (req.RequestUri?.AbsolutePath.Contains("models") == true)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new ApiConnectionService(paths, vault, new HttpClient(handler));
        await service.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var profile = new ApiConnectionProfile(
            Guid.NewGuid(), "UnsupportedBalanceFormat", "https://gateway.example/v1",
            ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex,
            false, false, now, now,
            CustomBalanceUrl: "https://gateway.example/custom-usage");

        await service.SaveAsync(profile, "sk-test-key");
        var result = await service.TestAsync(profile, "sk-test-key");

        // Inference is valid -> connection is Connected, usage is Unsupported
        Assert.True(result.Success);
        Assert.Equal(ApiConnectionStatus.Connected, result.ConnectionStatus);
        Assert.Equal(ApiUsageStatus.Unsupported, result.UsageStatus);

        var loaded = await service.GetAsync(profile.Id);
        Assert.NotNull(loaded);
        var vm = new ApiConnectionRowViewModel(loaded, english: true);
        Assert.Equal("Connected · Usage unsupported", vm.ConnectionStatusText);
    }

    [Fact]
    public async Task Test07_MultiTargetApply_AllSuccess()
    {
        var (_, paths, vault) = CreateInfrastructure();
        var service = new ApiConnectionService(paths, vault, new HttpClient());
        await service.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var profile = new ApiConnectionProfile(
            Guid.NewGuid(), "DualTargetGateway", "https://gateway.example/v1",
            ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex | ApiTarget.Claude,
            false, false, now, now);

        await service.SaveAsync(profile, "sk-dual-key");
        var applyResult = await service.ApplyAsync(profile.Id, ApiTarget.Codex | ApiTarget.Claude);

        Assert.True(applyResult.OverallSuccess);
        Assert.False(applyResult.PartialSuccess);
        Assert.Equal(2, applyResult.TargetResults.Count);
        Assert.All(applyResult.TargetResults, r => Assert.True(r.Success));

        var saved = await service.GetAsync(profile.Id);
        Assert.True(saved!.IsActiveCodex);
        Assert.True(saved.IsActiveClaude);

        var vm = new ApiConnectionRowViewModel(saved, english: true);
        Assert.Equal("Codex · Claude", vm.AppliedTargetsText);
        Assert.True(vm.IsApplied);
    }

    [Fact]
    public async Task Test08_PartialMultiTargetApply_ReportsAccurately()
    {
        var (_, paths, vault) = CreateInfrastructure();
        var service = new ApiConnectionService(paths, vault, new HttpClient());
        await service.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        // Profile configured with ApiKey (incompatible with Codex Bearer requirement)
        var profile = new ApiConnectionProfile(
            Guid.NewGuid(), "ApiKeyGateway", "https://gateway.example",
            ApiConnectionKind.Gateway, ApiAuthScheme.ApiKey, ApiTarget.Codex | ApiTarget.Claude,
            false, false, now, now);

        await service.SaveAsync(profile, "x-api-key-secret");
        var applyResult = await service.ApplyAsync(profile.Id, ApiTarget.Codex | ApiTarget.Claude);

        // Codex fails because of auth scheme incompatibility, Claude succeeds
        Assert.False(applyResult.OverallSuccess);
        Assert.True(applyResult.PartialSuccess);

        var codexResult = applyResult.TargetResults.First(r => r.Target == ApiTarget.Codex);
        var claudeResult = applyResult.TargetResults.First(r => r.Target == ApiTarget.Claude);

        Assert.False(codexResult.Success);
        Assert.True(claudeResult.Success);

        var saved = await service.GetAsync(profile.Id);
        Assert.False(saved!.IsActiveCodex);
        Assert.True(saved.IsActiveClaude);

        var vm = new ApiConnectionRowViewModel(saved, english: true);
        Assert.Equal("Claude", vm.AppliedTargetsText);
    }

    [Fact]
    public async Task Test09_ActiveTargetBadgesAndState_Persist()
    {
        var (_, paths, vault) = CreateInfrastructure();
        var service = new ApiConnectionService(paths, vault, new HttpClient());
        await service.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var p1 = new ApiConnectionProfile(Guid.NewGuid(), "Gateway A", "https://g1.example", ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex, false, false, now, now);
        var p2 = new ApiConnectionProfile(Guid.NewGuid(), "Gateway B", "https://g2.example", ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Claude, false, false, now, now);

        await service.SaveAsync(p1, "key1");
        await service.SaveAsync(p2, "key2");

        await service.ApplyAsync(p1.Id, ApiTarget.Codex);
        await service.ApplyAsync(p2.Id, ApiTarget.Claude);

        var loaded1 = await service.GetAsync(p1.Id);
        var loaded2 = await service.GetAsync(p2.Id);

        Assert.True(loaded1!.IsActiveCodex);
        Assert.False(loaded1.IsActiveClaude);
        Assert.False(loaded2!.IsActiveCodex);
        Assert.True(loaded2.IsActiveClaude);

        var vm1 = new ApiConnectionRowViewModel(loaded1, english: true);
        var vm2 = new ApiConnectionRowViewModel(loaded2, english: true);

        Assert.Equal("Codex", vm1.AppliedTargetsText);
        Assert.Equal("Claude", vm2.AppliedTargetsText);
    }

    [Fact]
    public async Task Test10_SecretsRemainOutsideSqlite()
    {
        var (_, paths, vault) = CreateInfrastructure();
        var service = new ApiConnectionService(paths, vault, new HttpClient());
        await service.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        const string inferenceSecret = "sk-super-secret-inference-token-xyz-123";
        const string usageSecret = "sk-admin-usage-secret-abc-789";

        var profile = new ApiConnectionProfile(
            Guid.NewGuid(), "SecureGateway", "https://secure.gateway.example",
            ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex,
            false, false, now, now);

        await service.SaveAsync(profile, inferenceSecret, usageSecret);

        // Read raw SQLite database file contents and table rows directly
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database }.ToString());
        await connection.OpenAsync();
        var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM api_connections WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", profile.Id.ToString());
        await using var reader = await cmd.ExecuteReaderAsync();

        Assert.True(await reader.ReadAsync());
        for (int i = 0; i < reader.FieldCount; i++)
        {
            var val = reader.GetValue(i)?.ToString() ?? "";
            Assert.DoesNotContain(inferenceSecret, val);
            Assert.DoesNotContain(usageSecret, val);
        }

        await reader.CloseAsync();
        await connection.CloseAsync();
        SqliteConnection.ClearAllPools();

        using var fs = new FileStream(paths.Database, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var ms = new MemoryStream();
        await fs.CopyToAsync(ms);
        var dbText = Encoding.UTF8.GetString(ms.ToArray());
        Assert.DoesNotContain(inferenceSecret, dbText);
        Assert.DoesNotContain(usageSecret, dbText);

        // Verify keys exist in DPAPI encrypted vault
        Assert.True(await vault.ExistsAsync(profile.Id));
        Assert.True(await vault.ExistsNamedAsync(profile.Id, "usage"));
    }

    [Fact]
    public async Task Test11_DeleteAction_DoesNotAffectUnrelatedGateway()
    {
        var (_, paths, vault) = CreateInfrastructure();
        var service = new ApiConnectionService(paths, vault, new HttpClient());
        await service.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var g1 = new ApiConnectionProfile(Guid.NewGuid(), "Gateway 1", "https://g1.example", ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex, false, false, now, now);
        var g2 = new ApiConnectionProfile(Guid.NewGuid(), "Gateway 2", "https://g2.example", ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex, false, false, now, now);

        await service.SaveAsync(g1, "key1");
        await service.SaveAsync(g2, "key2");

        await service.DeleteAsync(g1.Id);

        Assert.Null(await service.GetAsync(g1.Id));
        Assert.NotNull(await service.GetAsync(g2.Id));
        Assert.False(await vault.ExistsAsync(g1.Id));
        Assert.True(await vault.ExistsAsync(g2.Id));
    }

    [Fact]
    public async Task Test12_ExistingConfigRollbackAndDeactivate_RemainValid()
    {
        var (_, paths, vault) = CreateInfrastructure();
        var codexConfigFile = Path.Combine(paths.CodexHome, "config.toml");
        await File.WriteAllTextAsync(codexConfigFile, "model = \"gpt-4o\"\n[environment]\ntest = \"true\"\n");

        var service = new ApiConnectionService(paths, vault, new HttpClient());
        await service.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var profile = new ApiConnectionProfile(
            Guid.NewGuid(), "RollbackTestGateway", "https://rollback.gateway/v1",
            ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex,
            false, false, now, now);

        await service.SaveAsync(profile, "sk-rollback-key");
        await service.ApplyAsync(profile.Id, ApiTarget.Codex);

        // Verify configuration was modified
        var modified = await File.ReadAllTextAsync(codexConfigFile);
        Assert.Contains("model_provider = \"agent_switcher\"", modified);
        Assert.Contains("--credential-helper", modified);

        // Deactivate target
        await service.DeactivateAsync(ApiTarget.Codex);

        // Verify original config is restored
        var restored = await File.ReadAllTextAsync(codexConfigFile);
        Assert.Equal("model = \"gpt-4o\"\n[environment]\ntest = \"true\"\n", restored.Replace("\r\n", "\n"));

        var saved = await service.GetAsync(profile.Id);
        Assert.False(saved!.IsActiveCodex);
    }

    [Fact]
    public async Task Test13_SwitchingCodexGateway_ReplacesActiveProfileAndConfig()
    {
        var (_, paths, vault) = CreateInfrastructure();
        var service = new ApiConnectionService(paths, vault, new HttpClient());
        await service.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var first = new ApiConnectionProfile(Guid.NewGuid(), "Gateway A", "https://a.gateway.example/v1", ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex, false, false, now, now);
        var second = new ApiConnectionProfile(Guid.NewGuid(), "Gateway B", "https://b.gateway.example/v1", ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex, false, false, now, now);
        await service.SaveAsync(first, "key-a");
        await service.SaveAsync(second, "key-b");

        await service.ApplyAsync(first.Id, ApiTarget.Codex);
        await service.ApplyAsync(second.Id, ApiTarget.Codex);

        Assert.False((await service.GetAsync(first.Id))!.IsActiveCodex);
        Assert.True((await service.GetAsync(second.Id))!.IsActiveCodex);
        var config = await File.ReadAllTextAsync(Path.Combine(paths.CodexHome, "config.toml"));
        Assert.DoesNotContain("https://a.gateway.example/v1", config);
        Assert.Contains("https://b.gateway.example/v1", config);
        Assert.Contains(second.Id.ToString("D"), config);
    }

    [Fact]
    public void Test14_GatewayUsageMessage_IsLocalizedInEnglishMode()
    {
        var wasEnglish = L10n.IsEnglish;
        try
        {
            L10n.Apply("English");
            var translated = L10n.ApiMessage("Провайдер не отдаёт баланс/токены по стандартным endpoint-адресам.");
            Assert.Equal("Provider does not expose balance or token usage through standard endpoints.", translated);
        }
        finally
        {
            L10n.Apply(wasEnglish ? "English" : "Русский");
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch { }
    }

    private sealed class MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }
}
