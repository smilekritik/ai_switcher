using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AgentSwitcher.Core;

public enum ConversationContinuationCapability
{
    Unsupported,
    CliNotInstalled,
    ContextOnly,
    ResumeSupported,
    ResumeAndPromptSupported
}

public enum CrossAccountContinuationSupport
{
    Unknown,
    Supported,
    Unsupported
}

public enum ContinuationOutcome
{
    Unsupported,
    CliNotInstalled,
    NoActiveTool,
    NoActiveSupportedTool,
    NoReliableContext,
    AmbiguousContext,
    DirectoryNotFound,
    LaunchFailed,
    ResumeRequested,
    ContextReopenRequested
}

public sealed record ContinuationProcessInfo(
    int ProcessId,
    string ProcessName,
    string? ExecutablePath = null);

public interface IProcessEnumerator
{
    IReadOnlyList<ContinuationProcessInfo> EnumerateProcesses();
}

public sealed record ContinuationToolActivity(
    AccountProvider Provider,
    string ToolKind,
    bool IsRunning,
    int ProcessCount,
    string? ExecutablePath = null);

public interface IContinuationToolInspector
{
    ContinuationToolActivity InspectActivity(AccountProvider provider);
}

public sealed record ProviderContinuationDescriptor(
    AccountProvider Provider,
    ConversationContinuationCapability Capability,
    string DetailsEn,
    string DetailsRu,
    bool SupportsAutomaticPrompt,
    bool SupportsSessionIdResume,
    bool SupportsLastSessionResume,
    CrossAccountContinuationSupport CrossAccountSupport = CrossAccountContinuationSupport.Unknown)
{
    public string GetDetails(bool english = false) => english ? DetailsEn : DetailsRu;
}

public sealed record ConversationContinuationContext(
    AccountProvider Provider,
    string? WorkingDirectory,
    string? SessionId,
    string? SessionTitle,
    DateTimeOffset CapturedAt,
    bool IsReliableContext = true,
    string? ResumeToken = null);

public sealed record ContinuationResumeResult(
    bool Success,
    AccountProvider Provider,
    string? SessionId,
    bool PromptSubmitted,
    ContinuationOutcome Outcome,
    string Message);

public interface IConversationContinuationAdapter
{
    AccountProvider Provider { get; }
    ProviderContinuationDescriptor Descriptor { get; }
    Task<ProviderContinuationDescriptor> DetectCapabilityAsync(CancellationToken cancellationToken = default);
    Task<ConversationContinuationContext?> CaptureContextAsync(CancellationToken cancellationToken = default);
    Task<ContinuationResumeResult> ResumeConversationAsync(ConversationContinuationContext context, string? prompt = null, CancellationToken cancellationToken = default);
}

public interface IConversationContinuationService
{
    ProviderContinuationDescriptor GetDescriptor(AccountProvider provider);
    Task<ProviderContinuationDescriptor> DetectCapabilityAsync(AccountProvider provider, CancellationToken cancellationToken = default);
    Task<ConversationContinuationContext?> CaptureContextAsync(AccountProvider provider, CancellationToken cancellationToken = default);
    Task<ContinuationResumeResult> ResumeConversationAsync(ConversationContinuationContext context, string? prompt = null, CancellationToken cancellationToken = default);
}

public interface IContinuationProcessLauncher
{
    Task<bool> LaunchAsync(AccountProvider provider, string command, IReadOnlyList<string> arguments, string? workingDirectory, CancellationToken cancellationToken = default);
    Task<string?> QueryOutputAsync(string command, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default);
}
