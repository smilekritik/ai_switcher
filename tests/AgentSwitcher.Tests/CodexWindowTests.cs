using System.Text.Json;
using AgentSwitcher.App;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;

namespace AgentSwitcher.Tests;

public class CodexWindowTests
{
    private static AccountProfile Profile(string name) =>
        new(Guid.NewGuid(), name, "", "", "", "fp", AccountStatus.Available, false, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);

    [Fact]
    public void OnlyEnabledCodexAccountsAreTargeted()
    {
        var active = Profile("A") with { IsActive = true };
        var other = Profile("B");
        var selected = CodexWindowService.Targets([other, active, Profile("C") with { IsPaused = true },
            Profile("D") with { Status = AccountStatus.Paused },
            Profile("E") with { Provider = AccountProvider.Claude },
            Profile("F") with { Provider = AccountProvider.Antigravity }]);
        Assert.Equal([active, other], selected);
    }

    [Fact]
    public void ConfirmedSelectionUsesIdsAndNeverExpandsAfterScan()
    {
        var a = Profile("Same name") with { IsActive = true };
        var b = Profile("Same name");
        var c = Profile("New");
        var luna = new WindowModel("gpt-6-luna", "Luna");
        WindowStep Row(AccountProfile p) => new(1, 2, p.Id, p.DisplayName,
            new(p.DisplayName, WindowOutcome.Scanned, [luna]));
        var selection = new WindowSelection();
        var rows = new[] { Row(a), Row(b) };
        selection.Set(a.Id, false);
        var request = Assert.IsType<WindowRequest>(selection.CreateRequest(rows, luna));
        selection.Set(a.Id, true);
        Assert.Equal([b], CodexWindowService.Targets([a, b, c], request));
        Assert.Empty(CodexWindowService.Targets([a, b with { IsPaused = true }, c], request));
        Assert.Empty(CodexWindowService.Targets([a, c], request));
        Assert.Empty(CodexWindowService.Targets([a, b], request with { ProfileIds = new HashSet<Guid>() }));
    }

    [Fact]
    public void ChangingModelKeepsExclusionsAndRequiresAtLeastOneSupportedAccount()
    {
        var luna = new WindowModel("gpt-6-luna", "Luna");
        var astra = new WindowModel("gpt-6-astra", "Astra");
        var a = new WindowStep(1, 3, Guid.NewGuid(), "A", new("A", WindowOutcome.Scanned, [luna, astra]));
        var b = new WindowStep(2, 3, Guid.NewGuid(), "B", new("B", WindowOutcome.Scanned, [astra]));
        var c = new WindowStep(3, 3, Guid.NewGuid(), "C", new("C", WindowOutcome.Login));
        var rows = new[] { a, b, c };
        var selection = new WindowSelection();
        Assert.Null(selection.CreateRequest(rows, null));
        Assert.Equal(2, selection.CreateRequest(rows, astra)!.ProfileIds.Count);
        Assert.Equal(a.Id, Assert.Single(selection.CreateRequest(rows, luna)!.ProfileIds));
        selection.Set(a.Id, false);
        Assert.Equal(b.Id, Assert.Single(selection.CreateRequest(rows, astra)!.ProfileIds));
        Assert.Null(selection.CreateRequest(rows, luna));
        selection.Set(b.Id, false);
        Assert.Null(selection.CreateRequest(rows, astra));
        selection.Set(a.Id, true);
        Assert.Equal(a.Id, Assert.Single(selection.CreateRequest(rows, luna)!.ProfileIds));
    }

    [Fact]
    public async Task ScanUsesVisibleModelsAcrossPagesAndDoesNotStartATurn()
    {
        var reader = new StringReader("""
            {"id":1,"result":{"data":[{"model":"m1","displayName":"Luna","hidden":false},{"model":"m2","hidden":true}],"nextCursor":"page2"}}
            {"id":2,"result":{"data":[{"model":"m3","displayName":"Astra"},{"model":"m1","displayName":"Luna"}]}}
            """);
        var writer = new StringWriter();
        var models = await new CodexWindowProtocol(reader, writer, "empty").ModelsAsync(default);
        Assert.Equal(["m1", "m3"], models.Select(x => x.Id));
        Assert.DoesNotContain("turn/start", writer.ToString());
        var choices = CodexWindowService.Choices([new("A", WindowOutcome.Scanned, models),
            new("B", WindowOutcome.Scanned, [models[0]]), new("C", WindowOutcome.Login)]);
        Assert.Equal([2, 1], choices.Select(x => x.Count));
    }

    [Fact]
    public async Task SendsOneLiteralPromptAndWaitsForItsOwnCompletion()
    {
        var reader = new StringReader("""
            {"id":1,"result":{"model":"luna","modelProvider":"openai","thread":{"id":"a"}}}
            {"method":"thread/started","params":{}}
            {"id":2,"result":{"turn":{"id":"b","status":"inProgress"}}}
            {"method":"turn/completed","params":{"threadId":"unrelated","turn":{"id":"b","status":"failed"}}}
            {"method":"turn/completed","params":{"threadId":"a","turn":{"id":"b","status":"completed"}}}
            """);
        var writer = new StringWriter();
        await new CodexWindowProtocol(reader, writer, "empty").SendOneAsync("luna", default);
        var lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        var thread = JsonSerializer.Deserialize<JsonElement>(lines[0]).GetProperty("params");
        Assert.True(thread.GetProperty("ephemeral").GetBoolean());
        Assert.False(thread.GetProperty("allowProviderModelFallback").GetBoolean());
        Assert.Equal("read-only", thread.GetProperty("sandbox").GetString());
        var turn = JsonSerializer.Deserialize<JsonElement>(lines[1]);
        Assert.Equal("turn/start", turn.GetProperty("method").GetString());
        var args = turn.GetProperty("params");
        Assert.Equal("luna", args.GetProperty("model").GetString());
        Assert.Equal("1", Assert.Single(args.GetProperty("input").EnumerateArray()).GetProperty("text").GetString());
    }

    [Fact]
    public void CompletedTurnDoesNotImplyANewFiveHourWindow()
    {
        var reset = DateTimeOffset.UtcNow.AddHours(3);
        var result = new WindowResult("A", WindowOutcome.Sent, ResetAt: reset, PreviousReset: reset);
        Assert.True(result.SameWindow);
        Assert.True((result with { ResetAt = reset.AddMinutes(1) }).SameWindow);
        Assert.False((result with { ResetAt = reset.AddHours(5) }).SameWindow);
        Assert.False((result with { ResetAt = null }).SameWindow);
    }

    [Fact]
    public async Task DifferentModelCannotReceiveThePrompt()
    {
        var reader = new StringReader("""{"id":1,"result":{"model":"gpt-5.6-luna","modelProvider":"openai","thread":{"id":"a"}}}""");
        var writer = new StringWriter();
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            new CodexWindowProtocol(reader, writer, "empty").SendOneAsync("gpt-6-luna", default));
        Assert.DoesNotContain("turn/start", writer.ToString());
    }

    [Fact]
    public void IsolatedCodexHomeIsRemovedEvenWithReadOnlyFiles()
    {
        var home = Directory.CreateTempSubdirectory("AgentSwitcher-test-");
        var git = home.CreateSubdirectory(".tmp/plugins/.git");
        git.Attributes |= FileAttributes.Hidden;
        var pack = new FileInfo(Path.Combine(git.FullName, "objects.pack"));
        File.WriteAllText(pack.FullName, "test");
        pack.IsReadOnly = true;
        CodexWindowClient.Cleanup(home.FullName);
        Assert.False(Directory.Exists(home.FullName));
    }

    [Fact]
    public void DefaultModelPersistsInLocalSettings()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var paths = new AppPaths(temp.FullName, "", "", "", "");
            CodexWindowService Create() => new(paths, null!, null!, null!, null!, null!);
            var first = Create();
            first.Save(new WindowModel("luna", "Luna"));
            var next = Create();
            next.Load();
            Assert.Equal(first.Selected, next.Selected);
            Assert.Single(temp.GetFiles());
        }
        finally { temp.Delete(true); }
    }
}
