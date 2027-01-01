using AgentStudio.Orchestrator;

namespace AgentStudio.Runner;

/// <summary>Trusted host-side facts for a provider-terms and sign-in ownership decision.</summary>
public sealed record ChatSessionAdmission(
    string CliType, string Runtime, string Model, string StudioProfile,
    string? ClientId, string? AuthenticatedUserId);

/// <summary>
/// A sign-in approved for the exact admission request. The binding id must be unique
/// to the sender and credential, and must change if the home is reassigned.
/// The home must contain only that sign-in's Codex configuration and credentials.
/// </summary>
public sealed record ChatSessionSignIn(string BindingId, string CodexHome);

/// <summary>
/// The provider-terms allow-list supplies this service once the owner records the
/// decision. A missing service or a null decision leaves execution on one-shot.
/// Client attribution alone is insufficient to establish sign-in ownership.
/// </summary>
public interface IChatSessionAdmission
{
    ChatSessionSignIn? Resolve(ChatSessionAdmission request);
}

public sealed record ChatSessionSender(string? ClientId, string? AuthenticatedUserId, bool IsOwner = false);

/// <summary>Server-resolved member context for a chat turn.</summary>
public sealed record ChatSessionMember(string InstanceId, string Instructions);

internal sealed record ChatRuntimeTurn(
    string CliType, string Model, string? ThinkingLevel, string WorkingDirectory,
    string Project, string WatchPath, string ContextKey, string Prompt, string Preamble,
    string Grounds, string Continuity, string UserText,
    IReadOnlyList<OrchestratorChatAttachment>? Attachments = null,
    OrchestratorChatTurnStream? Stream = null, ChatSessionMember? Member = null,
    // AGT-5437: the prompt with the Artifact switch hint, for a CLI that supports a scratch folder.
    string? HintedPrompt = null, IReadOnlyList<ChatArtifactNote>? ArtifactNotes = null);

internal interface IChatTurnRuntime
{
    Task<OrchestratorDecisionResult> RunAsync(ChatRuntimeTurn turn, CancellationToken ct);
}

/// <summary>Live input to a running chat turn that runs in a CLI session.</summary>
internal interface IChatTurnControl
{
    /// <summary>True when the session can feed a message into its running turn.</summary>
    bool CanSteer { get; }

    /// <summary>
    /// Hand a follow-up to the running turn. Null when the turn no longer takes
    /// input, so the caller queues the message for the next turn instead.
    /// </summary>
    Task<ChatFollowUpReport?> SteerAsync(string id, string text, CancellationToken ct);
}

internal sealed class OneShotChatTurnRuntime(OrchestratorRunner runner) : IChatTurnRuntime
{
    public Task<OrchestratorDecisionResult> RunAsync(ChatRuntimeTurn turn, CancellationToken ct)
    {
        if (!string.Equals(turn.CliType, CliTypes.Codex, StringComparison.OrdinalIgnoreCase))
            return runner.DecideWithCliAsync(turn.CliType, turn.Prompt, turn.Model, turn.ThinkingLevel,
                turn.WorkingDirectory, ct);
        // CH-11: composer images reach Codex as `--image` files.
        var images = OrchestratorChatService.LoadAttachmentImages(turn.WatchPath, turn.Attachments);
        return images is null
            ? runner.DecideCodexAsync(turn.Prompt, turn.Model, turn.ThinkingLevel, turn.WorkingDirectory,
                ct, turn.Project, turn.WatchPath)
            : runner.DecideCodexWithImagesAsync(turn.Prompt, turn.Model, turn.ThinkingLevel, turn.WorkingDirectory,
                images, ct, turn.Project, turn.WatchPath);
    }
}
