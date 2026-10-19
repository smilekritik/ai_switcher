using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class DefaultProcessEnumerator : IProcessEnumerator
{
    public IReadOnlyList<ContinuationProcessInfo> EnumerateProcesses()
    {
        var list = new List<ContinuationProcessInfo>();
        try
        {
            var processes = Process.GetProcesses();
            foreach (var p in processes)
            {
                try
                {
                    string? exePath = null;
                    try
                    {
                        exePath = p.MainModule?.FileName;
                    }
                    catch
                    {
                        // Access denied, 32/64-bit mismatch, or process exited during enumeration
                    }

                    list.Add(new ContinuationProcessInfo(p.Id, p.ProcessName, exePath));
                }
                catch
                {
                    // Ignore individual process read errors
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
            // System-wide process enumeration error: return collected
        }
        return list;
    }
}

public sealed class DefaultContinuationToolInspector(
    IProcessEnumerator? processEnumerator = null,
    AntigravityPaths? antigravityPaths = null) : IContinuationToolInspector
{
    private readonly IProcessEnumerator _processEnumerator = processEnumerator ?? new DefaultProcessEnumerator();
    private readonly AntigravityPaths _antigravityPaths = antigravityPaths ?? AntigravityPaths.Default;

    public ContinuationToolActivity InspectActivity(AccountProvider provider)
    {
        try
        {
            var allProcesses = _processEnumerator.EnumerateProcesses();

            switch (provider)
            {
                case AccountProvider.Codex:
                {
                    // Only genuine Codex CLI / client processes satisfy active interactive tool
                    // Unrelated ChatGPT desktop application is explicitly ignored as not continuation-capable
                    var codexCliProcesses = allProcesses
                        .Where(IsCodexCliProcess)
                        .DistinctBy(p => p.ProcessId)
                        .ToList();

                    var chatGptProcesses = allProcesses
                        .Where(IsChatGptDesktopApp)
                        .DistinctBy(p => p.ProcessId)
                        .ToList();

                    if (codexCliProcesses.Count > 0)
                    {
                        return new ContinuationToolActivity(
                            AccountProvider.Codex,
                            "CodexCli",
                            true,
                            codexCliProcesses.Count,
                            codexCliProcesses[0].ExecutablePath);
                    }

                    if (chatGptProcesses.Count > 0)
                    {
                        return new ContinuationToolActivity(
                            AccountProvider.Codex,
                            "ChatGPTDesktopOnly",
                            false,
                            chatGptProcesses.Count);
                    }

                    return new ContinuationToolActivity(AccountProvider.Codex, "Codex", false, 0);
                }

                case AccountProvider.Claude:
                {
                    // Positive Claude Code CLI vs Claude Desktop vs Unknown Claude Process classification
                    // Process-name casing alone is NEVER semantic evidence; ExecutablePath is required for positive CLI classification.
                    var claudeCodeProcesses = allProcesses
                        .Where(IsVerifiedClaudeCodeCliProcess)
                        .DistinctBy(p => p.ProcessId)
                        .ToList();

                    var claudeDesktopProcesses = allProcesses
                        .Where(IsClaudeDesktopProcess)
                        .DistinctBy(p => p.ProcessId)
                        .ToList();

                    var unknownClaudeProcesses = allProcesses
                        .Where(IsUnknownAmbiguousClaudeProcess)
                        .DistinctBy(p => p.ProcessId)
                        .ToList();

                    if (claudeCodeProcesses.Count > 0)
                    {
                        return new ContinuationToolActivity(
                            AccountProvider.Claude,
                            "ClaudeCode",
                            true,
                            claudeCodeProcesses.Count,
                            claudeCodeProcesses[0].ExecutablePath);
                    }

                    if (claudeDesktopProcesses.Count > 0)
                    {
                        return new ContinuationToolActivity(
                            AccountProvider.Claude,
                            "ClaudeDesktopOnly",
                            false,
                            claudeDesktopProcesses.Count);
                    }

                    if (unknownClaudeProcesses.Count > 0)
                    {
                        return new ContinuationToolActivity(
                            AccountProvider.Claude,
                            "UnknownClaudeProcess",
                            false,
                            unknownClaudeProcesses.Count);
                    }

                    return new ContinuationToolActivity(AccountProvider.Claude, "ClaudeCode", false, 0);
                }

                case AccountProvider.Antigravity:
                {
                    // Only count user-facing IDE processes; exclude helper processes like language_server
                    var ideProcesses = allProcesses
                        .Where(IsAntigravityIdeProcess)
                        .DistinctBy(p => p.ProcessId)
                        .ToList();

                    var count = ideProcesses.Count;
                    return new ContinuationToolActivity(
                        AccountProvider.Antigravity,
                        "AntigravityIDE",
                        count > 0,
                        count,
                        count > 0 ? ideProcesses[0].ExecutablePath : null);
                }

                default:
                    return new ContinuationToolActivity(provider, "Unknown", false, 0);
            }
        }
        catch
        {
            return new ContinuationToolActivity(provider, "Error", false, 0);
        }
    }

    /// <summary>
    /// Identifies Codex CLI processes. On Windows, OpenAI's official desktop application is distributed as
    /// "ChatGPT.exe" (process name "ChatGPT"), so an executable/process named "codex" unambiguously refers to the
    /// Codex CLI tool. If the executable path is unreadable (e.g. access denied), process name "codex" is safely
    /// recognized as Codex CLI under this non-overlapping naming guarantee.
    /// </summary>
    private static bool IsCodexCliProcess(ContinuationProcessInfo p)
    {
        var name = p.ProcessName;
        var path = p.ExecutablePath ?? "";

        // Reject generic ChatGPT
        if (name.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("ChatGPT", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Match codex process
        if (name.Equals("codex", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            var fileName = Path.GetFileName(path);
            if (fileName.Equals("codex.exe", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("codex", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsChatGptDesktopApp(ContinuationProcessInfo p)
    {
        var name = p.ProcessName;
        var path = p.ExecutablePath ?? "";
        return name.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("ChatGPT", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasClaudeDesktopPathEvidence(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return path.Contains("AnthropicClaude", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("Claude-3p", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("Claude_pzs8sxrjxfjjc", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"\Programs\claude-desktop\", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"/Programs/claude-desktop/", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"\claude-desktop\", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"/claude-desktop/", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"\Anthropic\Claude\", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasClaudeCodeCliPathEvidence(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (HasClaudeDesktopPathEvidence(path)) return false;

        var fileName = Path.GetFileName(path);
        var isCliFileName = fileName.Equals("claude.exe", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Equals("claude", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Equals("claude.cmd", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Equals("claude.ps1", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Equals("cli.exe", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Equals("cli.js", StringComparison.OrdinalIgnoreCase);

        // Require positive path location evidence for Claude Code CLI
        return path.Contains(@"@anthropic-ai\claude-code", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"@anthropic-ai/claude-code", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"\npm\node_modules\@anthropic-ai", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"/npm/node_modules/@anthropic-ai", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"\npm\claude", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"/npm/claude", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"\.claude\", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"/.claude/", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"\node_modules\.bin\claude", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"/node_modules/.bin/claude", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"claude-code", StringComparison.OrdinalIgnoreCase) ||
               (path.Contains(@"\fnm\current\bin\", StringComparison.OrdinalIgnoreCase) && isCliFileName) ||
               (path.Contains(@"\nvm\versions\", StringComparison.OrdinalIgnoreCase) && isCliFileName) ||
               path.Contains(@"\scoop\apps\claude", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"\pnpm\claude", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"\yarn\bin\claude", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsClaudeDesktopProcess(ContinuationProcessInfo p)
    {
        var path = p.ExecutablePath ?? "";
        return HasClaudeDesktopPathEvidence(path);
    }

    private static bool IsVerifiedClaudeCodeCliProcess(ContinuationProcessInfo p)
    {
        var path = p.ExecutablePath ?? "";

        // Check desktop path signatures first -> never CLI
        if (IsClaudeDesktopProcess(p))
        {
            return false;
        }

        // Must have positive CLI path evidence! Process name alone (regardless of casing) is NEVER sufficient!
        return HasClaudeCodeCliPathEvidence(path);
    }

    private static bool IsUnknownAmbiguousClaudeProcess(ContinuationProcessInfo p)
    {
        // If it's already verified as CLI or Desktop, it's not unknown
        if (IsVerifiedClaudeCodeCliProcess(p) || IsClaudeDesktopProcess(p))
        {
            return false;
        }

        var name = p.ProcessName;
        var path = p.ExecutablePath ?? "";

        // Matches Claude process name or path has "claude" but lacks distinguishing path evidence (e.g. ExecutablePath == null)
        return name.Equals("claude", StringComparison.OrdinalIgnoreCase) ||
               (!string.IsNullOrWhiteSpace(path) && path.Contains("claude", StringComparison.OrdinalIgnoreCase));
    }

    private bool IsAntigravityIdeProcess(ContinuationProcessInfo p)
    {
        var name = p.ProcessName;
        var path = p.ExecutablePath ?? "";

        // Filter out helper processes (e.g. language_server)
        if (name.Contains("language_server", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("language_server", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return _antigravityPaths.ProcessNames.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class DefaultContinuationProcessLauncher : IContinuationProcessLauncher
{
    public Task<bool> LaunchAsync(
        AccountProvider provider,
        string command,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var targetDir = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
                ? workingDirectory
                : "";

            var psi = new ProcessStartInfo
            {
                FileName = command,
                WorkingDirectory = targetDir,
                UseShellExecute = false
            };

            foreach (var arg in arguments)
            {
                psi.ArgumentList.Add(arg);
            }

            Process.Start(psi);
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    public async Task<string?> QueryOutputAsync(
        string command,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = command,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var arg in arguments)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null) return null;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3));

            var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
        }
        catch
        {
            return null;
        }
    }
}

public sealed class CodexContinuationAdapter(
    AppPaths paths,
    IContinuationProcessLauncher launcher,
    IContinuationToolInspector? toolInspector = null) : IConversationContinuationAdapter
{
    public static readonly TimeSpan ActiveSessionWindow = TimeSpan.FromMinutes(30);
    private readonly IContinuationToolInspector _toolInspector = toolInspector ?? new DefaultContinuationToolInspector();

    private ProviderContinuationDescriptor? _cachedDescriptor;
    private DateTimeOffset _descriptorCacheExpires = DateTimeOffset.MinValue;

    public AccountProvider Provider => AccountProvider.Codex;

    public ProviderContinuationDescriptor Descriptor => _cachedDescriptor ?? new(
        AccountProvider.Codex,
        ConversationContinuationCapability.ResumeAndPromptSupported,
        "Resume and prompt supported experimentally via `codex resume [SESSION_ID] [PROMPT]`.",
        "Поддерживается экспериментальное возобновление и отправка промпта через `codex resume`.",
        SupportsAutomaticPrompt: true,
        SupportsSessionIdResume: true,
        SupportsLastSessionResume: false,
        CrossAccountSupport: CrossAccountContinuationSupport.Unknown);

    public async Task<ProviderContinuationDescriptor> DetectCapabilityAsync(CancellationToken cancellationToken = default)
    {
        if (_cachedDescriptor is not null && DateTimeOffset.UtcNow < _descriptorCacheExpires)
            return _cachedDescriptor;

        var help = await launcher.QueryOutputAsync("codex", ["--help"], cancellationToken);
        if (help is null)
        {
            _cachedDescriptor = new ProviderContinuationDescriptor(
                AccountProvider.Codex,
                ConversationContinuationCapability.CliNotInstalled,
                "Codex CLI is not installed or not available in PATH.",
                "Codex CLI не установлен или не найден в PATH.",
                SupportsAutomaticPrompt: false,
                SupportsSessionIdResume: false,
                SupportsLastSessionResume: false,
                CrossAccountSupport: CrossAccountContinuationSupport.Unknown);
        }
        else if (!help.Contains("resume", StringComparison.OrdinalIgnoreCase))
        {
            _cachedDescriptor = new ProviderContinuationDescriptor(
                AccountProvider.Codex,
                ConversationContinuationCapability.Unsupported,
                "Installed Codex CLI version does not support the `resume` command.",
                "Установленная версия Codex CLI не поддерживает команду `resume`.",
                SupportsAutomaticPrompt: false,
                SupportsSessionIdResume: false,
                SupportsLastSessionResume: false,
                CrossAccountSupport: CrossAccountContinuationSupport.Unsupported);
        }
        else
        {
            _cachedDescriptor = new ProviderContinuationDescriptor(
                AccountProvider.Codex,
                ConversationContinuationCapability.ResumeAndPromptSupported,
                "Resume and prompt supported experimentally via `codex resume [SESSION_ID] [PROMPT]`.",
                "Поддерживается экспериментальное возобновление и отправка промпта через `codex resume`.",
                SupportsAutomaticPrompt: true,
                SupportsSessionIdResume: true,
                SupportsLastSessionResume: false,
                CrossAccountSupport: CrossAccountContinuationSupport.Unknown);
        }

        _descriptorCacheExpires = DateTimeOffset.UtcNow.AddMinutes(10);
        return _cachedDescriptor;
    }

    public async Task<ConversationContinuationContext?> CaptureContextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // 1. Tool activity check: must be active/running at capture time!
            var activity = _toolInspector.InspectActivity(AccountProvider.Codex);
            if (!activity.IsRunning)
            {
                // Codex is NOT running -> do not automatically reopen old sessions from index
                return null;
            }

            // 2. If multiple independent interactive processes are running without mapping -> Ambiguous
            if (activity.ProcessCount > 1)
            {
                return new ConversationContinuationContext(
                    AccountProvider.Codex,
                    null,
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    IsReliableContext: false);
            }

            // 3. Inspect session_index.jsonl within ActiveSessionWindow
            var indexPath = Path.Combine(paths.CodexHome, "session_index.jsonl");
            if (!File.Exists(indexPath))
                return null;

            using var fileStream = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fileStream);

            var recentSessions = new List<(string Id, string? Title, string? WorkingDir, DateTimeOffset UpdatedAt)>();
            string? line;

            while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var id = root.TryGetProperty("id", out var pId) ? pId.GetString() : null;
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    var title = root.TryGetProperty("thread_name", out var pName) ? pName.GetString() : null;
                    var dir = root.TryGetProperty("working_dir", out var pDir) ? pDir.GetString() : null;
                    DateTimeOffset updated = DateTimeOffset.UtcNow;
                    if (root.TryGetProperty("updated_at", out var pUpd) && pUpd.TryGetDateTimeOffset(out var dto))
                    {
                        updated = dto;
                    }

                    recentSessions.Add((id, title, dir, updated));
                }
                catch { }
            }

            if (recentSessions.Count == 0)
                return null;

            // Session-level uniqueness in active window:
            var threshold = DateTimeOffset.UtcNow - ActiveSessionWindow;
            var activeCandidates = recentSessions.Where(s => s.UpdatedAt >= threshold).ToList();

            if (activeCandidates.Count == 0)
            {
                return null;
            }

            var distinctSessionIds = activeCandidates
                .Select(s => s.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctSessionIds.Count > 1)
            {
                return new ConversationContinuationContext(
                    AccountProvider.Codex,
                    null,
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    IsReliableContext: false);
            }

            var selected = activeCandidates.Last();
            return new ConversationContinuationContext(
                AccountProvider.Codex,
                selected.WorkingDir,
                selected.Id,
                selected.Title,
                DateTimeOffset.UtcNow,
                IsReliableContext: true);
        }
        catch
        {
            return null;
        }
    }

    public async Task<ContinuationResumeResult> ResumeConversationAsync(
        ConversationContinuationContext context,
        string? prompt = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!context.IsReliableContext || string.IsNullOrWhiteSpace(context.SessionId))
        {
            return new ContinuationResumeResult(
                false,
                AccountProvider.Codex,
                null,
                false,
                ContinuationOutcome.AmbiguousContext,
                "Cannot resume: active conversation could not be identified reliably.");
        }

        if (!string.IsNullOrWhiteSpace(context.WorkingDirectory) && !Directory.Exists(context.WorkingDirectory))
        {
            return new ContinuationResumeResult(
                false,
                AccountProvider.Codex,
                context.SessionId,
                false,
                ContinuationOutcome.DirectoryNotFound,
                $"Project directory '{context.WorkingDirectory}' no longer exists.");
        }

        var hasPrompt = !string.IsNullOrWhiteSpace(prompt);
        var args = new List<string> { "resume", context.SessionId };
        if (hasPrompt)
        {
            args.Add(prompt!);
        }

        var success = await launcher.LaunchAsync(AccountProvider.Codex, "codex", args, context.WorkingDirectory, cancellationToken);
        var outcome = success ? ContinuationOutcome.ResumeRequested : ContinuationOutcome.LaunchFailed;
        var msg = success
            ? (hasPrompt ? "Codex session resume requested with continuation prompt." : "Codex session resume requested.")
            : "Failed to launch Codex resume process.";

        return new ContinuationResumeResult(success, AccountProvider.Codex, context.SessionId, hasPrompt && success, outcome, msg);
    }
}

public sealed class ClaudeContinuationAdapter(
    IContinuationProcessLauncher launcher,
    IContinuationToolInspector? toolInspector = null) : IConversationContinuationAdapter
{
    public static readonly TimeSpan ActiveSessionWindow = TimeSpan.FromMinutes(30);
    private readonly IContinuationToolInspector _toolInspector = toolInspector ?? new DefaultContinuationToolInspector();

    private ProviderContinuationDescriptor? _cachedDescriptor;
    private DateTimeOffset _descriptorCacheExpires = DateTimeOffset.MinValue;

    public AccountProvider Provider => AccountProvider.Claude;

    public ProviderContinuationDescriptor Descriptor => _cachedDescriptor ?? new(
        AccountProvider.Claude,
        ConversationContinuationCapability.ResumeAndPromptSupported,
        "Resume and prompt supported experimentally via `claude -r [SESSION_ID] [PROMPT]`.",
        "Поддерживается экспериментальное возобновление и отправка промпта через `claude -r`.",
        SupportsAutomaticPrompt: true,
        SupportsSessionIdResume: true,
        SupportsLastSessionResume: false,
        CrossAccountSupport: CrossAccountContinuationSupport.Unknown);

    public async Task<ProviderContinuationDescriptor> DetectCapabilityAsync(CancellationToken cancellationToken = default)
    {
        if (_cachedDescriptor is not null && DateTimeOffset.UtcNow < _descriptorCacheExpires)
            return _cachedDescriptor;

        var help = await launcher.QueryOutputAsync("claude", ["--help"], cancellationToken);
        if (help is null)
        {
            _cachedDescriptor = new ProviderContinuationDescriptor(
                AccountProvider.Claude,
                ConversationContinuationCapability.CliNotInstalled,
                "Claude CLI is not installed or not available in PATH.",
                "Claude CLI не установлен или не найден в PATH.",
                SupportsAutomaticPrompt: false,
                SupportsSessionIdResume: false,
                SupportsLastSessionResume: false,
                CrossAccountSupport: CrossAccountContinuationSupport.Unknown);
        }
        else if (!help.Contains("-r", StringComparison.OrdinalIgnoreCase) && !help.Contains("--resume", StringComparison.OrdinalIgnoreCase))
        {
            _cachedDescriptor = new ProviderContinuationDescriptor(
                AccountProvider.Claude,
                ConversationContinuationCapability.Unsupported,
                "Installed Claude CLI version does not support resume flags.",
                "Установленная версия Claude CLI не поддерживает параметры возобновления.",
                SupportsAutomaticPrompt: false,
                SupportsSessionIdResume: false,
                SupportsLastSessionResume: false,
                CrossAccountSupport: CrossAccountContinuationSupport.Unsupported);
        }
        else
        {
            _cachedDescriptor = new ProviderContinuationDescriptor(
                AccountProvider.Claude,
                ConversationContinuationCapability.ResumeAndPromptSupported,
                "Resume and prompt supported experimentally via `claude -r [SESSION_ID] [PROMPT]`.",
                "Поддерживается экспериментальное возобновление и отправка промпта через `claude -r`.",
                SupportsAutomaticPrompt: true,
                SupportsSessionIdResume: true,
                SupportsLastSessionResume: false,
                CrossAccountSupport: CrossAccountContinuationSupport.Unknown);
        }

        _descriptorCacheExpires = DateTimeOffset.UtcNow.AddMinutes(10);
        return _cachedDescriptor;
    }

    public async Task<ConversationContinuationContext?> CaptureContextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // 1. Tool activity check: Claude Code CLI must be actively running
            var activity = _toolInspector.InspectActivity(AccountProvider.Claude);
            if (!activity.IsRunning)
            {
                // Claude Code CLI is NOT running (e.g. only Desktop app is running or neither)
                return null;
            }

            if (activity.ProcessCount > 1)
            {
                return new ConversationContinuationContext(
                    AccountProvider.Claude,
                    null,
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    IsReliableContext: false);
            }

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var historyPath = Path.Combine(userProfile, ".claude", "history.jsonl");
            if (!File.Exists(historyPath))
                return null;

            using var fileStream = new FileStream(historyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fileStream);

            var recentSessions = new List<(string Id, string? WorkingDir, DateTimeOffset Timestamp)>();
            string? line;

            while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var id = root.TryGetProperty("sessionId", out var pId) ? pId.GetString() : null;
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    var cwd = root.TryGetProperty("cwd", out var pCwd) ? pCwd.GetString() : null;
                    DateTimeOffset timestamp = DateTimeOffset.UtcNow;
                    if (root.TryGetProperty("timestamp", out var pTs))
                    {
                        if (pTs.ValueKind == JsonValueKind.Number && pTs.TryGetInt64(out var epochMs))
                        {
                            timestamp = DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                        }
                    }

                    recentSessions.Add((id, cwd, timestamp));
                }
                catch { }
            }

            if (recentSessions.Count == 0)
                return null;

            var threshold = DateTimeOffset.UtcNow - ActiveSessionWindow;
            var activeCandidates = recentSessions.Where(s => s.Timestamp >= threshold).ToList();

            if (activeCandidates.Count == 0)
            {
                return null;
            }

            var distinctSessionIds = activeCandidates
                .Select(s => s.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctSessionIds.Count > 1)
            {
                return new ConversationContinuationContext(
                    AccountProvider.Claude,
                    null,
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    IsReliableContext: false);
            }

            var selected = activeCandidates.Last();
            return new ConversationContinuationContext(
                AccountProvider.Claude,
                selected.WorkingDir,
                selected.Id,
                null,
                DateTimeOffset.UtcNow,
                IsReliableContext: true);
        }
        catch
        {
            return null;
        }
    }

    public async Task<ContinuationResumeResult> ResumeConversationAsync(
        ConversationContinuationContext context,
        string? prompt = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!context.IsReliableContext || string.IsNullOrWhiteSpace(context.SessionId))
        {
            return new ContinuationResumeResult(
                false,
                AccountProvider.Claude,
                null,
                false,
                ContinuationOutcome.AmbiguousContext,
                "Cannot resume: active conversation could not be identified reliably.");
        }

        if (!string.IsNullOrWhiteSpace(context.WorkingDirectory) && !Directory.Exists(context.WorkingDirectory))
        {
            return new ContinuationResumeResult(
                false,
                AccountProvider.Claude,
                context.SessionId,
                false,
                ContinuationOutcome.DirectoryNotFound,
                $"Project directory '{context.WorkingDirectory}' no longer exists.");
        }

        var hasPrompt = !string.IsNullOrWhiteSpace(prompt);
        var args = new List<string> { "-r", context.SessionId };
        if (hasPrompt)
        {
            args.Add(prompt!);
        }

        var success = await launcher.LaunchAsync(AccountProvider.Claude, "claude", args, context.WorkingDirectory, cancellationToken);
        var outcome = success ? ContinuationOutcome.ResumeRequested : ContinuationOutcome.LaunchFailed;
        var msg = success
            ? (hasPrompt ? "Claude session resume requested with continuation prompt." : "Claude session resume requested.")
            : "Failed to launch Claude resume process.";

        return new ContinuationResumeResult(success, AccountProvider.Claude, context.SessionId, hasPrompt && success, outcome, msg);
    }
}

public sealed class AntigravityContinuationAdapter(
    AntigravityPaths paths,
    IContinuationProcessLauncher? launcher = null,
    IContinuationToolInspector? toolInspector = null) : IConversationContinuationAdapter
{
    public AccountProvider Provider => AccountProvider.Antigravity;
    private readonly IContinuationToolInspector _toolInspector = toolInspector ?? new DefaultContinuationToolInspector(null, paths);
    private readonly IContinuationProcessLauncher? _launcher = launcher;

    public ProviderContinuationDescriptor Descriptor => new(
        AccountProvider.Antigravity,
        ConversationContinuationCapability.Unsupported,
        "Conversation continuation not supported for Antigravity IDE.",
        "Возобновление диалогов не поддерживается для Antigravity IDE.",
        SupportsAutomaticPrompt: false,
        SupportsSessionIdResume: false,
        SupportsLastSessionResume: false,
        CrossAccountSupport: CrossAccountContinuationSupport.Unsupported);

    public Task<ProviderContinuationDescriptor> DetectCapabilityAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Descriptor);
    }

    public Task<ConversationContinuationContext?> CaptureContextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Option B: Antigravity IDE does not expose a reliable external workspace identification mechanism
        // without UI automation. Therefore no conversation continuation context is claimed or captured.
        return Task.FromResult<ConversationContinuationContext?>(null);
    }

    public Task<ContinuationResumeResult> ResumeConversationAsync(
        ConversationContinuationContext context,
        string? prompt = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ContinuationResumeResult(
            false,
            AccountProvider.Antigravity,
            null,
            PromptSubmitted: false,
            ContinuationOutcome.Unsupported,
            "Conversation continuation is not supported for Antigravity IDE."));
    }
}

public sealed class ConversationContinuationService : IConversationContinuationService
{
    private readonly Dictionary<AccountProvider, IConversationContinuationAdapter> _adapters;

    public ConversationContinuationService(
        AppPaths paths,
        AntigravityPaths antigravityPaths,
        IContinuationProcessLauncher launcher,
        IContinuationToolInspector? toolInspector = null)
    {
        var inspector = toolInspector ?? new DefaultContinuationToolInspector(null, antigravityPaths);
        _adapters = new Dictionary<AccountProvider, IConversationContinuationAdapter>
        {
            [AccountProvider.Codex] = new CodexContinuationAdapter(paths, launcher, inspector),
            [AccountProvider.Claude] = new ClaudeContinuationAdapter(launcher, inspector),
            [AccountProvider.Antigravity] = new AntigravityContinuationAdapter(antigravityPaths, launcher, inspector)
        };
    }

    public static ConversationContinuationService FromAdapters(IEnumerable<IConversationContinuationAdapter> adapters)
    {
        return new ConversationContinuationService(adapters);
    }

    private ConversationContinuationService(IEnumerable<IConversationContinuationAdapter> adapters)
    {
        _adapters = adapters.ToDictionary(a => a.Provider, a => a);
    }

    public ProviderContinuationDescriptor GetDescriptor(AccountProvider provider)
    {
        return _adapters.TryGetValue(provider, out var adapter)
            ? adapter.Descriptor
            : new ProviderContinuationDescriptor(
                provider,
                ConversationContinuationCapability.Unsupported,
                "Continuation is unsupported for this provider.",
                "Возобновление диалогов не поддерживается для этого провайдера.",
                false,
                false,
                false,
                CrossAccountContinuationSupport.Unsupported);
    }

    public async Task<ProviderContinuationDescriptor> DetectCapabilityAsync(AccountProvider provider, CancellationToken cancellationToken = default)
    {
        if (_adapters.TryGetValue(provider, out var adapter))
        {
            return await adapter.DetectCapabilityAsync(cancellationToken);
        }

        return GetDescriptor(provider);
    }

    public async Task<ConversationContinuationContext?> CaptureContextAsync(AccountProvider provider, CancellationToken cancellationToken = default)
    {
        if (_adapters.TryGetValue(provider, out var adapter))
        {
            return await adapter.CaptureContextAsync(cancellationToken);
        }
        return null;
    }

    public async Task<ContinuationResumeResult> ResumeConversationAsync(
        ConversationContinuationContext context,
        string? prompt = null,
        CancellationToken cancellationToken = default)
    {
        if (_adapters.TryGetValue(context.Provider, out var adapter))
        {
            return await adapter.ResumeConversationAsync(context, prompt, cancellationToken);
        }
        return new ContinuationResumeResult(false, context.Provider, context.SessionId, false, ContinuationOutcome.Unsupported, "No adapter registered for provider.");
    }
}
