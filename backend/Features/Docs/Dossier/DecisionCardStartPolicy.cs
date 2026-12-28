using System.Text;

namespace AgentStudio.Docs;

/// <summary>What one saved answer did to one card.</summary>
public static class DecisionCardStartStatuses
{
    /// <summary>The answer moved the card to <c>2-ready</c>.</summary>
    public const string Started = "started";
    /// <summary>The card already waited in <c>2-ready</c>; it stays there.</summary>
    public const string AlreadyReady = "already-ready";
    /// <summary>The card is past <c>2-ready</c> or a run holds it; it stays where it is.</summary>
    public const string AlreadyRunning = "already-running";
    public const string AlreadyFinished = "already-finished";
    /// <summary>The card did not move; the reason says why.</summary>
    public const string Refused = "refused";
    /// <summary>The changed answer sent the card back to <c>1-preparation</c>.</summary>
    public const string Returned = "returned";
}

/// <summary>One card in the answer of the confirm route.</summary>
public sealed record DecisionCardStart(string Key, string? Title, string? Lane, string Status, string? Reason = null);

/// <summary>The cards of one changed answer, under the decision id the request used.</summary>
public sealed record DecisionAnswerStarts(string DecisionId, string Title, IReadOnlyList<string> OptionIds,
    IReadOnlyList<DecisionCardStart> Cards);

/// <summary>
/// The card part of saved answers (AGT-5556). <see cref="MovesAllowed"/> is
/// false when the person may not move cards in the project; the answers are
/// saved in every case and <see cref="Message"/> says what did not happen.
/// </summary>
public sealed record DecisionCardStarts(bool MovesAllowed, string? Message, IReadOnlyList<DecisionAnswerStarts> Answers);

internal enum DecisionCardStep { Skip, Start, Restate, Return, Settled }

/// <summary>
/// What the card's lane, lease and timeline say. <see cref="StartedBefore"/>:
/// this decision moved the card to Ready at some time. <see cref="OwnsReady"/>:
/// that was the card's last move to Ready. <see cref="Applied"/>: this very
/// request already moved the card.
/// </summary>
internal sealed record DecisionCardFacts(string? Lane, bool Live, bool StartedBefore = false, bool OwnsReady = false,
    bool Applied = false, bool NamedByOtherAnswer = false);

internal sealed record DecisionCardPlan(DecisionCardStep Step, string Status, string? Reason = null);

/// <summary>Chooses the step for one card. It reads only facts; the card service applies the step.</summary>
internal static class DecisionCardStartPolicy
{
    /// <summary>A card that the chosen option names.</summary>
    internal static DecisionCardPlan Chosen(DecisionCardFacts card) => card switch
    {
        { Lane: null } => new(DecisionCardStep.Settled, DecisionCardStartStatuses.Refused, "This project has no card with this key."),
        { Applied: true } => new(DecisionCardStep.Settled, DecisionCardStartStatuses.Started),
        { Lane: TaskStates.Backlog or TaskStates.Preparation } => new(DecisionCardStep.Start, DecisionCardStartStatuses.Started),
        { Lane: TaskStates.Ready, Live: false } => new(DecisionCardStep.Restate, DecisionCardStartStatuses.AlreadyReady),
        _ => Stays(card.Lane),
    };

    /// <summary>A card that only an option named which is no longer chosen.</summary>
    internal static DecisionCardPlan Former(DecisionCardFacts card) => card switch
    {
        { Lane: null } or { StartedBefore: false } => new(DecisionCardStep.Skip, ""),
        { Applied: true } => new(DecisionCardStep.Settled, DecisionCardStartStatuses.Returned),
        { Lane: TaskStates.Backlog or TaskStates.Preparation } => new(DecisionCardStep.Skip, ""),
        { Lane: TaskStates.Ready, Live: false, NamedByOtherAnswer: true } =>
            new(DecisionCardStep.Restate, DecisionCardStartStatuses.AlreadyReady, "Another answer of this document names it."),
        { Lane: TaskStates.Ready, Live: false, OwnsReady: false } =>
            new(DecisionCardStep.Restate, DecisionCardStartStatuses.AlreadyReady, "It was moved to Ready again after the earlier answer."),
        { Lane: TaskStates.Ready, Live: false } => new(DecisionCardStep.Return, DecisionCardStartStatuses.Returned),
        _ => Stays(card.Lane),
    };

    private static DecisionCardPlan Stays(string lane) => lane is TaskStates.Completed or TaskStates.Archive
        ? new(DecisionCardStep.Settled, DecisionCardStartStatuses.AlreadyFinished)
        : new(DecisionCardStep.Settled, DecisionCardStartStatuses.AlreadyRunning);
}

/// <summary>
/// The "## Owner decision" section of a card's brief. Its markers name the
/// document and the decision, so a card holds one section per decision and a
/// changed answer replaces it.
/// </summary>
internal static class OwnerDecisionSection
{
    internal const string Heading = "## Owner decision";

    internal static string Start(string documentId, string decisionId) =>
        $"<!-- agent-studio:owner-decision {documentId}/{decisionId} -->";

    internal static string End(string documentId, string decisionId) =>
        $"<!-- /agent-studio:owner-decision {documentId}/{decisionId} -->";

    internal static string Render(string documentId, string documentPath, string decisionId, string question,
        string? chosen, string? comment, string actor, DateTime atUtc, bool starts)
    {
        var text = new StringBuilder();
        text.Append(Start(documentId, decisionId)).Append('\n').Append(Heading).Append("\n\n");
        text.Append("- Question: ").Append(Line(question)).Append('\n');
        text.Append("- Chosen option: ").Append(chosen is null ? "none, the answer was withdrawn" : Line(chosen)).Append('\n');
        if (string.IsNullOrWhiteSpace(comment)) text.Append("- Comment: none\n");
        else
        {
            text.Append("- Comment:\n\n");
            foreach (var line in Safe(comment).Replace("\r\n", "\n").Trim().Split('\n'))
                text.Append("  > ").Append(line.TrimEnd()).Append('\n');
            text.Append('\n');
        }
        text.Append("- Decided by: ").Append(Line(actor)).Append(" at ").Append(atUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")).Append('\n');
        text.Append("- Document: `").Append(documentPath).Append("`, decision ").Append(Line(decisionId)).Append('\n');
        if (!starts) text.Append("\nThis answer does not name this card any more.\n");
        return text.Append(End(documentId, decisionId)).ToString();
    }

    /// <summary>The Owner's text cannot open or close a marker comment.</summary>
    private static string Safe(string text) => text.Replace("<!--", "&lt;!--").Replace("-->", "--&gt;");

    private static string Line(string text) =>
        string.Join(' ', Safe(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
