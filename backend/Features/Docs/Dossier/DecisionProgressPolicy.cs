using System.Text.Json.Serialization;
using AgentStudio.Deploy;

namespace AgentStudio.Docs;

/// <summary>How far the cards of a confirmed answer are, in the order of the steps.</summary>
public static class DecisionProgressSteps
{
    public const string Decided = "decided";
    public const string InWork = "in-work";
    public const string Checked = "checked";
    public const string Live = "live";
}

public static class DecisionHoldReasons
{
    public const string Escalated = "escalated";
    public const string WaitsForPerson = "waits-for-person";
    public const string BriefRefused = "brief-refused";
}

/// <summary>
/// The progress of one confirmed answer (AGT-5557). <see cref="HeldBy"/> is always written, null when
/// nothing is held. <see cref="PlannedBy"/> names the responsible member of the document's goal, only
/// for an answer without cards.
/// </summary>
public sealed record DecisionProgress(string Step, IReadOnlyList<DecisionProgressCard> Cards,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DecisionProgressHold? HeldBy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PlannedBy = null);

/// <param name="Lane">Null, like <paramref name="Title"/>, for a key without a card.</param>
/// <param name="Live">True when production runs the card, false when it does not; null without a production
/// environment, while its state cannot be read, and for a card that has not started.</param>
public sealed record DecisionProgressCard(string Key, string? Title, string? Lane,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? Live);

/// <param name="Reason">One of <see cref="DecisionHoldReasons"/>.</param>
public sealed record DecisionProgressHold(string Key, string? Title, string Reason, string Sentence);

/// <summary>What the step needs to know about one card. A key without a card has only its key.</summary>
internal sealed record DecisionCardProgress(DecisionProgressCard Card, bool Started = false, bool Completed = false,
    DecisionProgressHold? Hold = null);

/// <summary>The step of an answer from the facts of its cards. Pure: no store, no clock.</summary>
internal static class DecisionProgressPolicy
{
    private const int FindingLimit = 160;

    internal static DecisionProgress Of(IReadOnlyList<DecisionCardProgress> cards, string? plannedBy = null) =>
        new(Step(cards), cards.Select(card => card.Card).ToArray(),
            cards.Select(card => card.Hold).FirstOrDefault(hold => hold is not null),
            cards.Count == 0 ? plannedBy : null);

    private static string Step(IReadOnlyList<DecisionCardProgress> cards) =>
        cards.Count == 0 ? DecisionProgressSteps.Decided
        : cards.All(card => card.Card.Live == true) ? DecisionProgressSteps.Live
        : cards.All(card => card.Completed) ? DecisionProgressSteps.Checked
        : cards.Any(card => card.Started || card.Completed) ? DecisionProgressSteps.InWork
        : DecisionProgressSteps.Decided;

    /// <summary>
    /// Whether every production environment runs the card now, by its <see cref="CardDeploymentProjection"/>
    /// badges. A card that no release contains has no view.
    /// </summary>
    internal static bool? Live(CardDeploymentView? view, bool hasProduction)
    {
        if (!hasProduction) return null;
        var production = view?.Environments.Where(badge => badge.Kind == EnvironmentKinds.Production).ToArray() ?? [];
        return production.Length > 0 && production.All(badge => badge.State == DeploymentStates.Succeeded);
    }

    /// <summary>A lane that a card only reaches through a run, or an earlier run that a lane move took back.</summary>
    internal static bool Started(TaskInfo card) =>
        card.State is TaskStates.FailedPickup or TaskStates.CodeNotComplete
        || Runner.OverlapComparisonSet.HasStartedCodingRun(card);

    /// <summary>Why a person must act before the card goes on; null for a card that goes on alone or is finished.</summary>
    internal static DecisionProgressHold? Hold(TaskInfo card)
    {
        if (card.State is TaskStates.Completed or TaskStates.Archive) return null;
        var (reason, sentence) = card switch
        {
            { State: TaskStates.Escalated } => (DecisionHoldReasons.Escalated,
                Reason(card.ParkedBlocker?.Reason) ?? "The card is escalated and needs a person."),
            { OperatorPark: { } park } => (DecisionHoldReasons.WaitsForPerson,
                Reason(park.Reason) ?? "A person parked the card."),
            { State: TaskStates.HumanReview } => (DecisionHoldReasons.WaitsForPerson, "The card waits until a person accepts the work."),
            { State: TaskStates.CodeNotComplete } => (DecisionHoldReasons.WaitsForPerson, "The run ended without a result. A person decides how it goes on."),
            { NeedsInput: not null } or { SteerPendingSince: not null } => (DecisionHoldReasons.WaitsForPerson,
                "The run asked a question and waits for the answer."),
            { Decision: { DecidedAt: null } } => (DecisionHoldReasons.WaitsForPerson, "The card asks a question that nobody has answered."),
            { BriefCheck: { Status: BriefCheckStatuses.Findings } check, State: TaskStates.Backlog or TaskStates.Preparation
                or TaskStates.OrchestratorPrep or TaskStates.Ready } => (DecisionHoldReasons.BriefRefused, Refusal(check)),
            _ => (null, null),
        };
        return reason is null ? null : new(card.Key ?? card.TaskKey, card.Title, reason, sentence!);
    }

    private static string? Reason(string? stored) =>
        Operator.PlainReason.Of(stored) is { } plain && plain != Operator.PlainReason.None ? OneSentence(plain) : null;

    private static string Refusal(BriefCheckRecord check) =>
        Operator.DecisionShortText.Sentence(check.Findings.FirstOrDefault()?.Proposal, FindingLimit) is { Length: > 0 } proposal
            ? OneSentence($"The brief check refused the brief: {proposal}") : "The brief check refused the brief.";

    private static string OneSentence(string text)
    {
        var sentence = Operator.DecisionShortText.Sentences(text, 1);
        return sentence.Length > 0 && ".!?…".Contains(sentence[^1]) ? sentence : sentence + ".";
    }
}
