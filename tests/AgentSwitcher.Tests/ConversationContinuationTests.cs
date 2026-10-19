using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class ConversationContinuationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "as-continuation-tests-" + Guid.NewGuid().ToString("N"));

    private AppPaths Paths() => new(
        _root,
        Path.Combine(_root, "app.db"),
        Path.Combine(_root, "vault"),
        Path.Combine(_root, "backups"),
        Path.Combine(_root, ".codex"));

    private AntigravityPaths AntiPaths() => AntigravityPaths.FromRoot(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private static byte[] AuthJson(string accountId, string email, string token = "test-token")
    {
        var json = JsonSerializer.Serialize(new
        {
            account_id = accountId,
            tokens = new
            {
                access_token = token,
                id_token = "eyJhbGciOiJIUzI1NiJ9." + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{{\"email\":\"{email}\"}}")) + ".sig"
            }
        });
        return Encoding.UTF8.GetBytes(json);
    }

    [Fact]
    public async Task CapabilityDetection_WhenResumeMissingInHelp_DowngradesCapability()
    {
        var launcherCodexNoResume = new FakeLauncher(outputMap: new Dictionary<string, string>
        {
            ["codex"] = "Codex CLI v0.1.0\nUsage: codex [command]\nCommands: login, logout, version"
        });
        var codexAdapter = new CodexContinuationAdapter(Paths(), launcherCodexNoResume, new FakeToolInspector());
        var codexCap = await codexAdapter.DetectCapabilityAsync();
        Assert.Equal(ConversationContinuationCapability.Unsupported, codexCap.Capability);
        Assert.False(codexCap.SupportsSessionIdResume);
        Assert.False(codexCap.SupportsAutomaticPrompt);

        var launcherClaudeNoResume = new FakeLauncher(outputMap: new Dictionary<string, string>
        {
            ["claude"] = "Claude Code v1.0.0\nUsage: claude [options]\nOptions: -p, --prompt, -v, --version"
        });
        var claudeAdapter = new ClaudeContinuationAdapter(launcherClaudeNoResume, new FakeToolInspector());
        var claudeCap = await claudeAdapter.DetectCapabilityAsync();
        Assert.Equal(ConversationContinuationCapability.Unsupported, claudeCap.Capability);
        Assert.False(claudeCap.SupportsSessionIdResume);
    }

    [Fact]
    public async Task CapabilityDetection_WhenCliMissing_ReturnsCliNotInstalled()
    {
        var launcherMissing = new FakeLauncher(outputMap: new Dictionary<string, string>());
        var codexAdapter = new CodexContinuationAdapter(Paths(), launcherMissing, new FakeToolInspector());
        var codexCap = await codexAdapter.DetectCapabilityAsync();
        Assert.Equal(ConversationContinuationCapability.CliNotInstalled, codexCap.Capability);

        var claudeAdapter = new ClaudeContinuationAdapter(launcherMissing, new FakeToolInspector());
        var claudeCap = await claudeAdapter.DetectCapabilityAsync();
        Assert.Equal(ConversationContinuationCapability.CliNotInstalled, claudeCap.Capability);
    }

    [Fact]
    public async Task CapabilityDetection_Antigravity_ReturnsUnsupportedWithTruthfulWording()
    {
        var launcher = new FakeLauncher();
        var adapter = new AntigravityContinuationAdapter(AntiPaths(), launcher, new FakeToolInspector());
        var cap = await adapter.DetectCapabilityAsync();

        Assert.Equal(ConversationContinuationCapability.Unsupported, cap.Capability);
        Assert.Equal("Conversation continuation not supported for Antigravity IDE.", cap.DetailsEn);
        Assert.Equal("Возобновление диалогов не поддерживается для Antigravity IDE.", cap.DetailsRu);
        Assert.False(cap.SupportsAutomaticPrompt);
        Assert.False(cap.SupportsSessionIdResume);
        Assert.False(cap.SupportsLastSessionResume);
        Assert.Equal(CrossAccountContinuationSupport.Unsupported, cap.CrossAccountSupport);
    }

    [Fact]
    public async Task Codex_ChatGptProcessOnly_DoesNotSatisfyCodexCliActivity()
    {
        var paths = Paths(); paths.EnsureDirectories();
        Directory.CreateDirectory(paths.CodexHome);

        var sessionIndexFile = Path.Combine(paths.CodexHome, "session_index.jsonl");
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllLinesAsync(sessionIndexFile, [
            $"{{\"id\":\"019cec79-0002\",\"thread_name\":\"Active task\",\"working_dir\":\"C:\\\\project\",\"updated_at\":\"{now.AddMinutes(-2):O}\"}}"
        ]);

        // Only generic ChatGPT app is running
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(1001, "ChatGPT", @"C:\Program Files\WindowsApps\OpenAI.ChatGPT_1.0.0.0\ChatGPT.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);

        var activity = inspector.InspectActivity(AccountProvider.Codex);
        Assert.False(activity.IsRunning);
        Assert.Equal("ChatGPTDesktopOnly", activity.ToolKind);

        var launcher = new FakeLauncher();
        var adapter = new CodexContinuationAdapter(paths, launcher, inspector);

        var context = await adapter.CaptureContextAsync();
        // Must NOT resume when only ChatGPT is running
        Assert.Null(context);
    }

    [Fact]
    public async Task Codex_VerifiedCliRunning_SelectsReliableContext()
    {
        var paths = Paths(); paths.EnsureDirectories();
        Directory.CreateDirectory(paths.CodexHome);

        var projectDir = Path.Combine(_root, "project-a");
        Directory.CreateDirectory(projectDir);

        var sessionIndexFile = Path.Combine(paths.CodexHome, "session_index.jsonl");
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllLinesAsync(sessionIndexFile, [
            $"{{\"id\":\"019cec79-0001\",\"thread_name\":\"Old task\",\"working_dir\":\"{projectDir.Replace("\\", "\\\\")}\",\"updated_at\":\"{now.AddHours(-2):O}\"}}",
            $"{{\"id\":\"019cec79-0002\",\"thread_name\":\"Active task\",\"working_dir\":\"{projectDir.Replace("\\", "\\\\")}\",\"updated_at\":\"{now.AddMinutes(-3):O}\"}}"
        ]);

        // Real Codex CLI process
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(2001, "codex", @"C:\Users\User\AppData\Roaming\npm\node_modules\@openai\codex\bin\codex.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);

        var activity = inspector.InspectActivity(AccountProvider.Codex);
        Assert.True(activity.IsRunning);
        Assert.Equal("CodexCli", activity.ToolKind);
        Assert.Equal(1, activity.ProcessCount);

        var launcher = new FakeLauncher();
        var adapter = new CodexContinuationAdapter(paths, launcher, inspector);

        var context = await adapter.CaptureContextAsync();
        Assert.NotNull(context);
        Assert.True(context.IsReliableContext);
        Assert.Equal("019cec79-0002", context.SessionId);

        var res = await adapter.ResumeConversationAsync(context, "Continue from where we left off.");
        Assert.True(res.Success);
        Assert.Equal(ContinuationOutcome.ResumeRequested, res.Outcome);
    }

    [Fact]
    public void Codex_ChatGptPlusCodexCli_IgnoresChatGptAndIdentifiesSingleCli()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(1001, "ChatGPT", @"C:\Program Files\WindowsApps\OpenAI.ChatGPT\ChatGPT.exe"),
            new ContinuationProcessInfo(2001, "codex", @"C:\Users\User\AppData\Roaming\npm\codex.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);

        var activity = inspector.InspectActivity(AccountProvider.Codex);
        Assert.True(activity.IsRunning);
        Assert.Equal("CodexCli", activity.ToolKind);
        Assert.Equal(1, activity.ProcessCount);
    }

    [Fact]
    public async Task Codex_MultipleCliInstances_ReturnsAmbiguousContext()
    {
        var paths = Paths(); paths.EnsureDirectories();
        Directory.CreateDirectory(paths.CodexHome);

        var sessionIndexFile = Path.Combine(paths.CodexHome, "session_index.jsonl");
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllLinesAsync(sessionIndexFile, [
            $"{{\"id\":\"019cec79-0002\",\"thread_name\":\"Active task\",\"working_dir\":\"C:\\\\project\",\"updated_at\":\"{now.AddMinutes(-2):O}\"}}"
        ]);

        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(2001, "codex", @"C:\npm\codex.exe"),
            new ContinuationProcessInfo(2002, "codex", @"C:\npm\codex.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);

        var activity = inspector.InspectActivity(AccountProvider.Codex);
        Assert.True(activity.IsRunning);
        Assert.Equal(2, activity.ProcessCount);

        var launcher = new FakeLauncher();
        var adapter = new CodexContinuationAdapter(paths, launcher, inspector);

        var context = await adapter.CaptureContextAsync();
        Assert.NotNull(context);
        Assert.False(context.IsReliableContext);
    }

    [Fact]
    public void Codex_ProcessInspection_AccessDeniedOrNullPath_SafelyRecognizesCodexCli()
    {
        // Unambiguous 'codex' process name is recognized even when path is null (no overlapping desktop app exists)
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(2001, "codex", null)
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);

        var activity = inspector.InspectActivity(AccountProvider.Codex);
        Assert.True(activity.IsRunning);
        Assert.Equal("CodexCli", activity.ToolKind);
        Assert.Equal(1, activity.ProcessCount);
    }

    [Fact]
    public void Requirement1_ClaudeDesktopPath_TitleCase_DesktopOnly()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(3001, "Claude", @"C:\Users\User\AppData\Local\AnthropicClaude\Claude.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);
        var act = inspector.InspectActivity(AccountProvider.Claude);
        Assert.False(act.IsRunning);
        Assert.Equal("ClaudeDesktopOnly", act.ToolKind);
    }

    [Fact]
    public void Requirement2_ClaudeDesktopPath_LowerCase_DesktopOnly()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(3002, "claude", @"C:\Users\User\AppData\Local\AnthropicClaude\Claude.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);
        var act = inspector.InspectActivity(AccountProvider.Claude);
        Assert.False(act.IsRunning);
        Assert.Equal("ClaudeDesktopOnly", act.ToolKind);
    }

    [Fact]
    public void Requirement3_VerifiedClaudeCodePath_TitleCase_ClaudeCode()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(4001, "Claude", @"C:\Users\User\AppData\Roaming\npm\node_modules\@anthropic-ai\claude-code\cli.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);
        var act = inspector.InspectActivity(AccountProvider.Claude);
        Assert.True(act.IsRunning);
        Assert.Equal("ClaudeCode", act.ToolKind);
        Assert.Equal(1, act.ProcessCount);
    }

    [Fact]
    public void Requirement4_VerifiedClaudeCodePath_LowerCase_ClaudeCode()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(4002, "claude", @"C:\Users\User\AppData\Roaming\npm\claude.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);
        var act = inspector.InspectActivity(AccountProvider.Claude);
        Assert.True(act.IsRunning);
        Assert.Equal("ClaudeCode", act.ToolKind);
        Assert.Equal(1, act.ProcessCount);
    }

    [Fact]
    public void Requirement5_NullPath_TitleCase_NotClaudeCode()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(5001, "Claude", null)
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);
        var act = inspector.InspectActivity(AccountProvider.Claude);
        Assert.False(act.IsRunning);
        Assert.Equal("UnknownClaudeProcess", act.ToolKind);
        Assert.Equal(1, act.ProcessCount);
    }

    [Fact]
    public void Requirement6_NullPath_LowerCase_NotClaudeCode()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(5002, "claude", null)
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);
        var act = inspector.InspectActivity(AccountProvider.Claude);
        Assert.False(act.IsRunning);
        Assert.Equal("UnknownClaudeProcess", act.ToolKind);
        Assert.Equal(1, act.ProcessCount);
    }

    [Fact]
    public async Task Requirement7_UnknownPath_AmbiguousName_NoAutoResume()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(5004, "claude", @"C:\SomeUnknownApp\claude.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);
        var act = inspector.InspectActivity(AccountProvider.Claude);
        Assert.False(act.IsRunning);
        Assert.Equal("UnknownClaudeProcess", act.ToolKind);

        var launcher = new FakeLauncher();
        var adapter = new ClaudeContinuationAdapter(launcher, inspector);
        var context = await adapter.CaptureContextAsync();
        Assert.Null(context);
    }

    [Fact]
    public void Requirement8_DesktopPlusVerifiedCli_OnlyCliCounts()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(3001, "Claude", @"C:\Users\User\AppData\Local\AnthropicClaude\Claude.exe"),
            new ContinuationProcessInfo(4001, "claude", @"C:\Users\User\AppData\Roaming\npm\claude.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);
        var act = inspector.InspectActivity(AccountProvider.Claude);
        Assert.True(act.IsRunning);
        Assert.Equal("ClaudeCode", act.ToolKind);
        Assert.Equal(1, act.ProcessCount);
    }

    [Fact]
    public void Requirement9_TwoVerifiedCliProcesses_Ambiguity()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(4001, "claude", @"C:\Users\User\AppData\Roaming\npm\claude.exe"),
            new ContinuationProcessInfo(4002, "claude", @"C:\Users\User\AppData\Roaming\npm\claude.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);
        var act = inspector.InspectActivity(AccountProvider.Claude);
        Assert.True(act.IsRunning);
        Assert.Equal(2, act.ProcessCount);
    }

    [Fact]
    public void Requirement10_ChatGptOnly_NotCodex()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(1001, "ChatGPT", @"C:\Program Files\WindowsApps\OpenAI.ChatGPT_1.0.0.0\ChatGPT.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);
        var act = inspector.InspectActivity(AccountProvider.Codex);
        Assert.False(act.IsRunning);
        Assert.Equal("ChatGPTDesktopOnly", act.ToolKind);
    }

    [Fact]
    public void Requirement11_ChatGptPlusCodexCli_OnlyCodexCounts()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(1001, "ChatGPT", @"C:\Program Files\WindowsApps\OpenAI.ChatGPT\ChatGPT.exe"),
            new ContinuationProcessInfo(2001, "codex", @"C:\Users\User\AppData\Roaming\npm\codex.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);
        var act = inspector.InspectActivity(AccountProvider.Codex);
        Assert.True(act.IsRunning);
        Assert.Equal("CodexCli", act.ToolKind);
        Assert.Equal(1, act.ProcessCount);
    }

    [Fact]
    public void Requirement12_InaccessibleNullExecutablePath_DoesNotThrow()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(5001, "SystemProcess", null)
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);
        var actCodex = inspector.InspectActivity(AccountProvider.Codex);
        Assert.False(actCodex.IsRunning);
        var actClaude = inspector.InspectActivity(AccountProvider.Claude);
        Assert.False(actClaude.IsRunning);
        var actAnti = inspector.InspectActivity(AccountProvider.Antigravity);
        Assert.False(actAnti.IsRunning);
    }

    [Fact]
    public void Claude_DesktopExecutableOnly_DoesNotSatisfyClaudeCodeActivity_RegardlessOfCasing()
    {
        // 1. Title case "Claude" + desktop path
        var procEnumTitle = new FakeProcessEnumerator([
            new ContinuationProcessInfo(3001, "Claude", @"C:\Users\User\AppData\Local\AnthropicClaude\Claude.exe")
        ]);
        var inspectorTitle = new DefaultContinuationToolInspector(procEnumTitle);
        var actTitle = inspectorTitle.InspectActivity(AccountProvider.Claude);
        Assert.False(actTitle.IsRunning);
        Assert.Equal("ClaudeDesktopOnly", actTitle.ToolKind);

        // 2. Lowercase "claude" + desktop path
        var procEnumLower = new FakeProcessEnumerator([
            new ContinuationProcessInfo(3002, "claude", @"C:\Users\User\AppData\Local\AnthropicClaude\Claude.exe")
        ]);
        var inspectorLower = new DefaultContinuationToolInspector(procEnumLower);
        var actLower = inspectorLower.InspectActivity(AccountProvider.Claude);
        Assert.False(actLower.IsRunning);
        Assert.Equal("ClaudeDesktopOnly", actLower.ToolKind);

        // 3. Uppercase "CLAUDE" + desktop path
        var procEnumUpper = new FakeProcessEnumerator([
            new ContinuationProcessInfo(3003, "CLAUDE", @"C:\Users\User\AppData\Local\AnthropicClaude\Claude.exe")
        ]);
        var inspectorUpper = new DefaultContinuationToolInspector(procEnumUpper);
        var actUpper = inspectorUpper.InspectActivity(AccountProvider.Claude);
        Assert.False(actUpper.IsRunning);
        Assert.Equal("ClaudeDesktopOnly", actUpper.ToolKind);
    }

    [Fact]
    public void Claude_CodeCliExecutable_SatisfiesClaudeCodeActivity_RegardlessOfCasing()
    {
        // 1. Title case "Claude" + verified npm CLI path
        var procEnumTitle = new FakeProcessEnumerator([
            new ContinuationProcessInfo(4001, "Claude", @"C:\Users\User\AppData\Roaming\npm\node_modules\@anthropic-ai\claude-code\cli.exe")
        ]);
        var inspectorTitle = new DefaultContinuationToolInspector(procEnumTitle);
        var actTitle = inspectorTitle.InspectActivity(AccountProvider.Claude);
        Assert.True(actTitle.IsRunning);
        Assert.Equal("ClaudeCode", actTitle.ToolKind);
        Assert.Equal(1, actTitle.ProcessCount);

        // 2. Lowercase "claude" + verified npm CLI path
        var procEnumLower = new FakeProcessEnumerator([
            new ContinuationProcessInfo(4002, "claude", @"C:\Users\User\AppData\Roaming\npm\claude.exe")
        ]);
        var inspectorLower = new DefaultContinuationToolInspector(procEnumLower);
        var actLower = inspectorLower.InspectActivity(AccountProvider.Claude);
        Assert.True(actLower.IsRunning);
        Assert.Equal("ClaudeCode", actLower.ToolKind);
        Assert.Equal(1, actLower.ProcessCount);

        // 3. Uppercase "CLAUDE" + verified npm CLI path
        var procEnumUpper = new FakeProcessEnumerator([
            new ContinuationProcessInfo(4003, "CLAUDE", @"C:\Users\User\AppData\Roaming\npm\claude.exe")
        ]);
        var inspectorUpper = new DefaultContinuationToolInspector(procEnumUpper);
        var actUpper = inspectorUpper.InspectActivity(AccountProvider.Claude);
        Assert.True(actUpper.IsRunning);
        Assert.Equal("ClaudeCode", actUpper.ToolKind);
        Assert.Equal(1, actUpper.ProcessCount);
    }

    [Fact]
    public async Task Claude_MissingExecutablePath_ConservativeClassification_NotClaudeCode_RegardlessOfCasing()
    {
        // 4. ExecutablePath = null, process name "Claude" => UnknownClaudeProcess, NOT ClaudeCode
        var procEnumTitle = new FakeProcessEnumerator([
            new ContinuationProcessInfo(5001, "Claude", null)
        ]);
        var inspectorTitle = new DefaultContinuationToolInspector(procEnumTitle);
        var actTitle = inspectorTitle.InspectActivity(AccountProvider.Claude);
        Assert.False(actTitle.IsRunning);
        Assert.Equal("UnknownClaudeProcess", actTitle.ToolKind);
        Assert.Equal(1, actTitle.ProcessCount);

        // 5. ExecutablePath = null, process name "claude" => UnknownClaudeProcess, NOT ClaudeCode
        var procEnumLower = new FakeProcessEnumerator([
            new ContinuationProcessInfo(5002, "claude", null)
        ]);
        var inspectorLower = new DefaultContinuationToolInspector(procEnumLower);
        var actLower = inspectorLower.InspectActivity(AccountProvider.Claude);
        Assert.False(actLower.IsRunning);
        Assert.Equal("UnknownClaudeProcess", actLower.ToolKind);
        Assert.Equal(1, actLower.ProcessCount);

        // Uppercase "CLAUDE" with null path
        var procEnumUpper = new FakeProcessEnumerator([
            new ContinuationProcessInfo(5003, "CLAUDE", null)
        ]);
        var inspectorUpper = new DefaultContinuationToolInspector(procEnumUpper);
        var actUpper = inspectorUpper.InspectActivity(AccountProvider.Claude);
        Assert.False(actUpper.IsRunning);
        Assert.Equal("UnknownClaudeProcess", actUpper.ToolKind);

        // Verify CaptureContextAsync returns null when path is missing (no false CLI continuation)
        var launcher = new FakeLauncher();
        var adapter = new ClaudeContinuationAdapter(launcher, inspectorTitle);
        var context = await adapter.CaptureContextAsync();
        Assert.Null(context);
    }

    [Fact]
    public async Task Claude_UnknownExecutablePath_AmbiguousName_DoesNotPermitAutoResume()
    {
        // Process name "claude" but with an unverified path that lacks CLI installation evidence
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(5004, "claude", @"C:\SomeUnknownApp\claude.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);

        var activity = inspector.InspectActivity(AccountProvider.Claude);
        Assert.False(activity.IsRunning);
        Assert.Equal("UnknownClaudeProcess", activity.ToolKind);

        var launcher = new FakeLauncher();
        var adapter = new ClaudeContinuationAdapter(launcher, inspector);
        var context = await adapter.CaptureContextAsync();
        Assert.Null(context);
    }

    [Fact]
    public void Claude_DesktopPlusCodeCli_IgnoresDesktopAndSelectsSingleCli()
    {
        // 7. Desktop + verified CLI => only CLI counted as continuation-capable
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(3001, "Claude", @"C:\Users\User\AppData\Local\AnthropicClaude\Claude.exe"),
            new ContinuationProcessInfo(4001, "claude", @"C:\Users\User\AppData\Roaming\npm\claude.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);

        var activity = inspector.InspectActivity(AccountProvider.Claude);
        Assert.True(activity.IsRunning);
        Assert.Equal("ClaudeCode", activity.ToolKind);
        Assert.Equal(1, activity.ProcessCount);
    }

    [Fact]
    public void Claude_TwoCodeCliInstances_ReturnsAmbiguousContext()
    {
        // 8. Two verified CLI processes => AmbiguousContext
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(4001, "claude", @"C:\Users\User\AppData\Roaming\npm\claude.exe"),
            new ContinuationProcessInfo(4002, "claude", @"C:\Users\User\AppData\Roaming\npm\claude.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);

        var activity = inspector.InspectActivity(AccountProvider.Claude);
        Assert.True(activity.IsRunning);
        Assert.Equal(2, activity.ProcessCount);
    }

    [Fact]
    public async Task Claude_VerifiedCliRunning_SelectsReliableContextAndResumes()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var claudeDir = Path.Combine(userProfile, ".claude");
        Directory.CreateDirectory(claudeDir);
        var historyFile = Path.Combine(claudeDir, "history.jsonl");

        var projectDir = Path.Combine(_root, "project-claude");
        Directory.CreateDirectory(projectDir);

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await File.WriteAllLinesAsync(historyFile, [
            $"{{\"sessionId\":\"claude-sess-1\",\"cwd\":\"{projectDir.Replace("\\", "\\\\")}\",\"timestamp\":{nowMs}}}"
        ]);

        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(4001, "claude", @"C:\Users\User\AppData\Roaming\npm\claude.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);

        var launcher = new FakeLauncher();
        var adapter = new ClaudeContinuationAdapter(launcher, inspector);

        var context = await adapter.CaptureContextAsync();
        Assert.NotNull(context);
        Assert.True(context.IsReliableContext);
        Assert.Equal("claude-sess-1", context.SessionId);

        var res = await adapter.ResumeConversationAsync(context, "Keep going.");
        Assert.True(res.Success);
        Assert.Equal(ContinuationOutcome.ResumeRequested, res.Outcome);
        Assert.True(res.PromptSubmitted);
    }

    [Fact]
    public void ProcessInspection_AccessDeniedOrNullPath_HandlesGracefullyWithoutThrowing()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(5001, "SystemProcess", null)
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum);

        var actCodex = inspector.InspectActivity(AccountProvider.Codex);
        Assert.False(actCodex.IsRunning);

        var actClaude = inspector.InspectActivity(AccountProvider.Claude);
        Assert.False(actClaude.IsRunning);

        var actAnti = inspector.InspectActivity(AccountProvider.Antigravity);
        Assert.False(actAnti.IsRunning);
    }

    [Fact]
    public async Task Antigravity_WhenIdeNotRunning_ReturnsNullContext()
    {
        var procEnum = new FakeProcessEnumerator([]);
        var inspector = new DefaultContinuationToolInspector(procEnum, AntiPaths());

        var launcher = new FakeLauncher();
        var adapter = new AntigravityContinuationAdapter(AntiPaths(), launcher, inspector);

        var context = await adapter.CaptureContextAsync();
        Assert.Null(context);
    }

    [Fact]
    public async Task Antigravity_WhenIdeRunning_OptionB_ReturnsNullContextAndDoesNotProduceContinuation()
    {
        // Under Option B, Antigravity has no reliable workspace capture without UI automation;
        // capability is Unsupported and context capture returns null.
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(6001, "Antigravity", @"C:\Programs\Antigravity IDE\Antigravity IDE.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum, AntiPaths());

        var launcher = new FakeLauncher();
        var adapter = new AntigravityContinuationAdapter(AntiPaths(), launcher, inspector);

        var context = await adapter.CaptureContextAsync();
        Assert.Null(context);

        var dummyContext = new ConversationContinuationContext(AccountProvider.Antigravity, null, null, null, DateTimeOffset.UtcNow);
        var resumeResult = await adapter.ResumeConversationAsync(dummyContext);
        Assert.False(resumeResult.Success);
        Assert.Equal(ContinuationOutcome.Unsupported, resumeResult.Outcome);
    }

    [Fact]
    public void Antigravity_LanguageServerHelperProcess_IsNotCountedAsSeparateIdeWindow()
    {
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(6001, "Antigravity", @"C:\Programs\Antigravity IDE\Antigravity.exe"),
            new ContinuationProcessInfo(6002, "language_server_windows_x64", @"C:\Programs\Antigravity IDE\language_server_windows_x64.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum, AntiPaths());

        var activity = inspector.InspectActivity(AccountProvider.Antigravity);
        Assert.True(activity.IsRunning);
        Assert.Equal(1, activity.ProcessCount); // Helper is NOT counted!
    }

    [Fact]
    public async Task AutoFailover_TruthfulHistoryWording_RequestedNotRestored()
    {
        var paths = Paths(); paths.EnsureDirectories();
        Directory.CreateDirectory(paths.CodexHome);
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();
        var backups = new EncryptedBackupService(paths);

        var now = DateTimeOffset.UtcNow;
        var b1 = AuthJson("acc1", "p1@test.com");
        var b2 = AuthJson("acc2", "p2@test.com");

        var p1 = new AccountProfile(Guid.NewGuid(), "p1", "p1@test.com", "plan=plus", "#176BCE", inspector.Inspect(b1).Fingerprint, AccountStatus.Active, true, now, null, now, AccountProvider.Codex);
        var p2 = new AccountProfile(Guid.NewGuid(), "p2", "p2@test.com", "plan=plus", "#176BCE", inspector.Inspect(b2).Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        await repo.UpsertProfileAsync(p1);
        await repo.UpsertProfileAsync(p2);
        await vault.SaveAsync(p1.Id, b1);
        await vault.SaveAsync(p2.Id, b2);
        await liveStore.ReplaceAtomicAsync(b1);

        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("5 hour", 18000, 0, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [new QuotaWindow("5 hour", 18000, 80, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"));

        await repo.SaveSettingsAsync(new AppSettings(
            paths.CodexHome,
            "Dark",
            true,
            AutoFailoverEnabled: true,
            AutoFailoverCodex: true,
            ContinueConversationAfterFailover: true,
            ContinueConversationCodex: true,
            ContinueConversationPrompt: "Continue from where we left off."));

        var sessionIndexFile = Path.Combine(paths.CodexHome, "session_index.jsonl");
        await File.WriteAllLinesAsync(sessionIndexFile, [
            $"{{\"id\":\"019cec79-safe-id\",\"thread_name\":\"Task 1\",\"updated_at\":\"{now:O}\"}}"
        ]);

        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(2001, "codex", @"C:\npm\codex.exe")
        ]);
        var toolInspector = new DefaultContinuationToolInspector(procEnum);

        var launcher = new FakeLauncher();
        var continuationService = new ConversationContinuationService(paths, AntiPaths(), launcher, toolInspector);
        var switchService = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeProcesses(), backups);
        var failover = new AutoFailoverService(repo, vault, switchService, new FakeClaudeSessionService(), new FakeAntigravitySessionService(), new FakeNotificationDispatcher(), continuationService);
        failover.GracePeriodSeconds = 0;

        var result = await failover.EvaluateAndFailoverAsync(AccountProvider.Codex);
        Assert.NotNull(result);
        Assert.True(result.Triggered);

        var history = await repo.GetHistoryAsync(50);
        var contHistory = history.FirstOrDefault(h => h.EventType == "conversation_continuation");
        Assert.NotNull(contHistory);
        Assert.Equal("Conversation continuation requested", contHistory.Message);
        Assert.DoesNotContain("restored", contHistory.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AutoFailover_Antigravity_OptionB_NormalSwitchSucceeds_NoContinuationHistoryEventProduced()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();
        var backups = new EncryptedBackupService(paths);

        var now = DateTimeOffset.UtcNow;
        var b1 = AuthJson("acc1", "a1@test.com");
        var b2 = AuthJson("acc2", "a2@test.com");

        var p1 = new AccountProfile(Guid.NewGuid(), "ag1", "a1@test.com", "", "#176BCE", inspector.Inspect(b1).Fingerprint, AccountStatus.Active, true, now, null, now, AccountProvider.Antigravity);
        var p2 = new AccountProfile(Guid.NewGuid(), "ag2", "a2@test.com", "", "#176BCE", inspector.Inspect(b2).Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Antigravity);
        await repo.UpsertProfileAsync(p1);
        await repo.UpsertProfileAsync(p2);
        await vault.SaveAsync(p1.Id, b1);
        await vault.SaveAsync(p2.Id, b2);

        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("5 hour", 18000, 0, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [new QuotaWindow("5 hour", 18000, 80, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"));

        await repo.SaveSettingsAsync(new AppSettings(
            paths.CodexHome,
            "Dark",
            true,
            AutoFailoverEnabled: true,
            AutoFailoverAntigravity: true,
            ContinueConversationAfterFailover: true,
            ContinueConversationAntigravity: true));

        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(6001, "Antigravity", @"C:\Programs\Antigravity IDE\Antigravity.exe")
        ]);
        var toolInspector = new DefaultContinuationToolInspector(procEnum, AntiPaths());

        var launcher = new FakeLauncher();
        var continuationService = new ConversationContinuationService(paths, AntiPaths(), launcher, toolInspector);
        var switchService = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeProcesses(), backups);
        var failover = new AutoFailoverService(repo, vault, switchService, new FakeClaudeSessionService(), new FakeAntigravitySessionService(), new FakeNotificationDispatcher(), continuationService);
        failover.GracePeriodSeconds = 0;

        var result = await failover.EvaluateAndFailoverAsync(AccountProvider.Antigravity);
        Assert.NotNull(result);
        Assert.True(result.Triggered);

        // AutoFailover must succeed
        var history = await repo.GetHistoryAsync(50);
        var failoverHistory = history.FirstOrDefault(h => h.EventType == "auto_failover");
        Assert.NotNull(failoverHistory);

        // Under Option B, NO conversation_continuation history event is produced for plain IDE relaunch!
        var contHistory = history.FirstOrDefault(h => h.EventType == "conversation_continuation");
        Assert.Null(contHistory);
        Assert.Null(launcher.LastCommand);
    }

    [Fact]
    public async Task OptionB_AntigravityContinuation_FullLifecycleInvariants()
    {
        // 1. Antigravity capability reports Unsupported with truthful description
        var launcher = new FakeLauncher();
        var adapter = new AntigravityContinuationAdapter(AntiPaths(), launcher, new FakeToolInspector());
        var cap = await adapter.DetectCapabilityAsync();
        Assert.Equal(ConversationContinuationCapability.Unsupported, cap.Capability);
        Assert.Equal("Conversation continuation not supported for Antigravity IDE.", cap.DetailsEn);
        Assert.Equal("Возобновление диалогов не поддерживается для Antigravity IDE.", cap.DetailsRu);
        Assert.False(cap.SupportsAutomaticPrompt);
        Assert.False(cap.SupportsSessionIdResume);
        Assert.False(cap.SupportsLastSessionResume);
        Assert.Equal(CrossAccountContinuationSupport.Unsupported, cap.CrossAccountSupport);

        // 2. IDE running does not create continuation context (returns null)
        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(6001, "Antigravity", @"C:\Programs\Antigravity IDE\Antigravity IDE.exe")
        ]);
        var inspector = new DefaultContinuationToolInspector(procEnum, AntiPaths());
        var activeAdapter = new AntigravityContinuationAdapter(AntiPaths(), launcher, inspector);
        var context = await activeAdapter.CaptureContextAsync();
        Assert.Null(context);

        // 3. Direct resume attempt returns Unsupported outcome and does not launch processes
        var dummyContext = new ConversationContinuationContext(AccountProvider.Antigravity, @"C:\project", "dummy-sess", "title", DateTimeOffset.UtcNow);
        var result = await activeAdapter.ResumeConversationAsync(dummyContext, "test prompt");
        Assert.False(result.Success);
        Assert.Equal(ContinuationOutcome.Unsupported, result.Outcome);
        Assert.False(result.PromptSubmitted);
        Assert.Null(launcher.LastCommand);
    }

    [Fact]
    public async Task Persisted_True_ContinueConversationAntigravity_NeverEnablesEffectiveContinuation()
    {
        var paths = Paths(); paths.EnsureDirectories();
        var repo = new SqliteProfileRepository(paths);
        await repo.InitializeAsync();
        var vault = new DpapiCredentialVault(paths);
        var liveStore = new LiveAuthFileStore(paths);
        var inspector = new JsonAuthSessionInspector();
        var backups = new EncryptedBackupService(paths);

        var now = DateTimeOffset.UtcNow;
        var b1 = AuthJson("acc1", "a1@test.com");
        var b2 = AuthJson("acc2", "a2@test.com");

        var p1 = new AccountProfile(Guid.NewGuid(), "ag1", "a1@test.com", "", "#176BCE", inspector.Inspect(b1).Fingerprint, AccountStatus.Active, true, now, null, now, AccountProvider.Antigravity);
        var p2 = new AccountProfile(Guid.NewGuid(), "ag2", "a2@test.com", "", "#176BCE", inspector.Inspect(b2).Fingerprint, AccountStatus.Available, false, now, null, now, AccountProvider.Antigravity);
        await repo.UpsertProfileAsync(p1);
        await repo.UpsertProfileAsync(p2);
        await vault.SaveAsync(p1.Id, b1);
        await vault.SaveAsync(p2.Id, b2);

        await repo.SaveUsageAsync(new UsageSnapshot(p1.Id, [new QuotaWindow("5 hour", 18000, 0, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"));
        await repo.SaveUsageAsync(new UsageSnapshot(p2.Id, [new QuotaWindow("5 hour", 18000, 80, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK"));

        // Persist setting with ContinueConversationAntigravity: true explicitly
        await repo.SaveSettingsAsync(new AppSettings(
            paths.CodexHome,
            "Dark",
            true,
            AutoFailoverEnabled: true,
            AutoFailoverAntigravity: true,
            ContinueConversationAfterFailover: true,
            ContinueConversationAntigravity: true));

        var procEnum = new FakeProcessEnumerator([
            new ContinuationProcessInfo(6001, "Antigravity", @"C:\Programs\Antigravity IDE\Antigravity.exe")
        ]);
        var toolInspector = new DefaultContinuationToolInspector(procEnum, AntiPaths());

        var launcher = new FakeLauncher();
        var continuationService = new ConversationContinuationService(paths, AntiPaths(), launcher, toolInspector);
        var switchService = new AccountSwitchService(repo, vault, inspector, liveStore, new FakeProcesses(), backups);
        var failover = new AutoFailoverService(repo, vault, switchService, new FakeClaudeSessionService(), new FakeAntigravitySessionService(), new FakeNotificationDispatcher(), continuationService);
        failover.GracePeriodSeconds = 0;

        var result = await failover.EvaluateAndFailoverAsync(AccountProvider.Antigravity);
        Assert.NotNull(result);
        Assert.True(result.Triggered);

        // AutoFailover must succeed
        var history = await repo.GetHistoryAsync(50);
        var failoverHistory = history.FirstOrDefault(h => h.EventType == "auto_failover");
        Assert.NotNull(failoverHistory);

        // No continuation history event and no process launch
        var contHistory = history.FirstOrDefault(h => h.EventType == "conversation_continuation");
        Assert.Null(contHistory);
        Assert.Null(launcher.LastCommand);
    }

    [Fact]
    public void DefaultSettings_HasContinuationDisabled()
    {
        var settings = new AppSettings(@"C:\codex", "Dark", true);
        Assert.False(settings.ContinueConversationAfterFailover);
        Assert.Equal("Continue from where we left off.", settings.ContinueConversationPrompt);
    }

    private sealed class FakeProcessEnumerator(IReadOnlyList<ContinuationProcessInfo> processes) : IProcessEnumerator
    {
        public IReadOnlyList<ContinuationProcessInfo> EnumerateProcesses() => processes;
    }

    private sealed class FakeToolInspector : IContinuationToolInspector
    {
        private readonly Dictionary<AccountProvider, ContinuationToolActivity> _activities = new()
        {
            [AccountProvider.Codex] = new ContinuationToolActivity(AccountProvider.Codex, "CodexCli", true, 1),
            [AccountProvider.Claude] = new ContinuationToolActivity(AccountProvider.Claude, "ClaudeCode", true, 1),
            [AccountProvider.Antigravity] = new ContinuationToolActivity(AccountProvider.Antigravity, "AntigravityIDE", true, 1)
        };

        public ContinuationToolActivity InspectActivity(AccountProvider provider) =>
            _activities.TryGetValue(provider, out var act)
                ? act
                : new ContinuationToolActivity(provider, "None", false, 0);
    }

    private sealed class FakeLauncher(
        bool shouldSucceed = true,
        IReadOnlyDictionary<string, string>? outputMap = null) : IContinuationProcessLauncher
    {
        public string? LastCommand { get; private set; }
        public IReadOnlyList<string>? LastArguments { get; private set; }
        public string? LastWorkingDir { get; private set; }

        public Task<bool> LaunchAsync(
            AccountProvider provider,
            string command,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            CancellationToken cancellationToken = default)
        {
            LastCommand = command;
            LastArguments = arguments;
            LastWorkingDir = workingDirectory;
            return Task.FromResult(shouldSucceed);
        }

        public Task<string?> QueryOutputAsync(
            string command,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            if (outputMap is not null && outputMap.TryGetValue(command, out var output))
            {
                return Task.FromResult<string?>(output);
            }
            return Task.FromResult<string?>(null);
        }
    }

    private sealed class FakeClaudeSessionService : IClaudeSessionService
    {
        public bool IsOpen() => false;
        public bool IsRunning() => false;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ClaudeSessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult<ClaudeSessionDescriptor?>(null);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string note = "", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(true, null, targetProfileId, null, ""));
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(true, null, targetProfileId, null, ""));
        public Task<bool> RefreshTokenIfExpiredAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class FakeAntigravitySessionService : IAntigravitySessionService
    {
        public bool IsOpen() => false;
        public bool IsRunning() => false;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AntigravitySessionDescriptor?> InspectCurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult<AntigravitySessionDescriptor?>(null);
        public Task<AccountProfile?> GetLiveProfileAsync(CancellationToken cancellationToken = default) => Task.FromResult<AccountProfile?>(null);
        public Task<AccountProfile> CaptureCurrentAsync(string displayName, string email = "", string note = "", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(true, null, targetProfileId, null, ""));
        public Task<SwitchResult> SwitchAsync(Guid targetProfileId, bool relaunch, IProgress<SwitchProgress>? progress, CancellationToken cancellationToken = default) => Task.FromResult(new SwitchResult(true, null, targetProfileId, null, ""));
    }

    private sealed class FakeNotificationDispatcher : INotificationDispatcher
    {
        public Task DispatchAsync(IEnumerable<NotificationEvent> notifications, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RetryPendingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<NotificationDeliveryResult> TestAsync(NotificationChannelKind channel, NotificationChannelSettings settings, string? newSecret, CancellationToken cancellationToken = default) => Task.FromResult(new NotificationDeliveryResult(true, "OK"));
        public Task SendPeriodicStatusIfNeededAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeProcesses : ICodexProcessService
    {
        public bool IsRunning() => false;
        public bool IsOpen() => false;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LaunchLoginAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
