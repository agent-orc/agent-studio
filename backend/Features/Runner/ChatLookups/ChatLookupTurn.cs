using AgentStudio.Cli;

namespace AgentStudio.Runner;

/// <summary>
/// Marks a streamed chat turn as a lookup (AGT-5519). The turn takes the normal dispatch path with
/// the member's context, but beside the conversation: it reads and writes no transcript, holds no
/// chat turn slot, and has no actions, notes, handover, question, artifacts or CLI session.
/// </summary>
internal sealed class ChatLookupTurn(string cardFolder, Func<OrchestratorChatTurnStream, Task> run)
{
    /// <summary>Waits for a slot, runs the turn and ends the stream.</summary>
    internal Func<OrchestratorChatTurnStream, Task> Run { get; } = run;

    /// <summary>Live evidence, place and earlier utterances, read right before the model is asked.</summary>
    internal string Brief { get; set; } = "";

    /// <summary>The sender's approved Codex sign-in, resolved by the rule of a chat turn; null uses the host's.</summary>
    internal string? CodexHome { get; set; }

    /// <summary>What a CLI started on this host for the lookup may read, and on whose sign-in.</summary>
    internal CliLookupPosture Posture => new(cardFolder, CodexHome);
}
