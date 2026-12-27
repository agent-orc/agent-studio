using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.DecisionRecords;
using AgentStudio.Orchestrator;
using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

/// <summary>The position a member's answer takes, read from its <c>studio-verdict</c> block (AGT-5103).</summary>
public sealed record ChatVerdict(string Position, string Stance,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OptionId = null);

/// <summary>Links a turn to its second-opinion exchange. <see cref="Turns"/> is the member turn count it reached.</summary>
public sealed record ChatOpinionLink(string Role, string QuestionTurnId, string? DecisionId = null, int Turns = 0)
{
    public const string SecondOpinion = "second-opinion";
    public const string Dispute = "dispute";
    /// <summary>A Studio message about an exchange that started no turn.</summary>
    public const string Notice = "notice";
}

/// <summary>What a user message sent beside its text, so a second opinion receives the same context envelope.</summary>
public sealed record ChatSendContext(ChatNavigationContext? NavigationContext, OrchestratorContextEnvelope? ContextEnvelope)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal string Serialize() => JsonSerializer.Serialize(this, Json);

    internal static ChatSendContext? Parse(string? json)
    {
        if (json is null) return null;
        try { return JsonSerializer.Deserialize<ChatSendContext>(json, Json); }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// The exchange a streamed turn belongs to. The question is already in the transcript, so the
/// turn stores only its reply. An independent turn (giver or dispute decider) runs beside the
/// conversation: it sees no turn after the question, proposes nothing and drives no follow-up.
/// </summary>
internal sealed record ChatOpinionTurn(string Role, string DecisionId, OrchestratorChatTurn Question, int Turns, string? Brief = null)
{
    internal const string First = "first";
    internal bool Independent => Role != First;
    internal ChatOpinionLink? Link => Independent ? new(Role, Question.Id, DecisionId, Turns) : null;

    /// <summary>The conversation before the question, so an independent turn never reads another answer to it.</summary>
    internal IReadOnlyList<OrchestratorChatTurn> Before(IReadOnlyList<OrchestratorChatTurn> turns) =>
        turns.TakeWhile(turn => turn.Id != Question.Id).ToArray() is var before && before.Length < turns.Count ? before : [];
}

public sealed record PreviewChatOpinionRequest(string? TurnId = null, string? Text = null, ChatRecipientChoice? Recipient = null);
public sealed record StartChatOpinionRequest(string? TurnId = null, string? DecisionId = null);
public sealed record OverrideChatOpinionRequest(int ExpectedSteps, string? Choice, string? Reason);

/// <summary>Who would answer, how many member turns that starts and their estimated cost, before anything runs.</summary>
public sealed record ChatOpinionPreview(ChatRecipient? Member, ChatRecipient? Giver, ChatRecipient? DisputeDecider,
    int MinTurns, int MaxTurns, ChatOpinionCost? EstimatedCost, string? Unavailable = null);

public sealed record ChatOpinionCost(decimal Min, decimal Max, string Currency);

/// <summary>Accepted exchange. <see cref="Notice"/> says why no turn started; the chat shows the same text.</summary>
public sealed record ChatOpinionAccepted(string ContextKey, string? DecisionId, string? TurnId = null, string? Notice = null);

public sealed record ChatOpinionAnswer(string Role, string? TurnId, ChatRecipient? Member, string Text, string Status,
    bool Blind, ChatVerdict? Verdict);

/// <summary>One exchange as the chat shows it, projected from its decision record and its turns.</summary>
public sealed record ChatOpinionGroup(string DecisionId, string Kind, string QuestionTurnId, string AnswerTurnId,
    string Question, DateTime At, string State, IReadOnlyList<ChatOpinionAnswer> Opinions, string Outcome,
    ChatOpinionAnswer? Decision, string? Choice, IReadOnlyList<StudioDecisionOption> Options, int ExpectedSteps,
    int MinTurns, int MaxTurns)
{
    public const string AnswerKind = "answer";
    public const string ProposalKind = "proposal";
    public const string Running = "running";
    public const string Interrupted = "interrupted";
    public const string Done = "done";

    public bool CanOverride { get; init; }
    public string? Notice { get; init; }
    public ChatOpinionOverridden? Overridden { get; init; }
}

/// <summary>The Owner's own choice. <see cref="Replaces"/> is the outcome it replaced, or null when the members left it open.</summary>
public sealed record ChatOpinionOverridden(string Choice, string Reason, DateTime At, bool LessonRecorded, string? Replaces = null);

public sealed record ChatOpinionResult(int StatusCode, string? Code = null, string? Error = null,
    ChatOpinionAccepted? Accepted = null, ChatOpinionPreview? Preview = null);
