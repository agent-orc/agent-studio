namespace AgentStudio.OrchestrationDecisions;

public enum SteeringCardAction
{
    /// <summary>Open the one linked card for this condition through the ordinary task API.</summary>
    Create,

    /// <summary>Send new evidence to the linked card through the ordinary continuation path.</summary>
    Steer,

    /// <summary>The evidence is a repeat of what the linked card already received.</summary>
    Coalesce,

    /// <summary>Record the reason and leave the board unchanged.</summary>
    Hold,
}

/// <summary>
/// Facts of one Steering condition (GP-D8 B). The host derives them from the
/// mapped Fleet operator case or Reliability engineer report, its gate-stage and
/// verification receipts, the Steering ledger and the live scoped admission.
/// </summary>
/// <param name="Admitted">The live grant admits the operation for the current scope, paths, allowance and revision.</param>
/// <param name="IdentityComplete">Project, stage, attempt and revision are all known from receipts.</param>
/// <param name="RevertTargetKnown">A retained green verification receipt names the last known green revision.</param>
/// <param name="LinkedCardState">The lane of the condition's linked card, or null when it has none.</param>
/// <param name="EvidenceAlreadyApplied">The card was created with, or already received, this evidence digest.</param>
/// <param name="OtherExperimentActive">Another condition holds an open card in the same project area.</param>
public sealed record SteeringCardFacts(
    bool Admitted,
    bool IdentityComplete,
    bool RevertTargetKnown,
    string? LinkedCardState,
    bool EvidenceAlreadyApplied,
    bool OtherExperimentActive,
    int CardsUsed,
    int CardAllowance,
    int UpdatesUsed,
    int UpdateAllowance);

public sealed record SteeringCardDecision(SteeringCardAction Action, string Reason);

public static class SteeringCardReasons
{
    public const string AuthorizedCase = "authorized-case";
    public const string NewEvidence = "new-evidence";
    public const string EvidenceAlreadyApplied = "evidence-already-applied";
    public const string IdentityIncomplete = "identity-incomplete";
    public const string RevertTargetUnknown = "revert-target-unknown";
    public const string ExperimentActive = "experiment-active";
    public const string ExperimentClosed = "experiment-closed";
    public const string CardInDelivery = "card-in-delivery";
    public const string CardAllowanceExhausted = "card-allowance-exhausted";
    public const string UpdateAllowanceExhausted = "update-allowance-exhausted";
    public const string NotAdmitted = "not-admitted";
}

/// <summary>
/// Case-to-card rule of the Steering team member. One condition has at most one
/// linked card, repeats coalesce onto it, and a project area runs one
/// experiment at a time. The rule creates or continues cards only; the
/// Dispatcher, review, gates and integration keep every per-run decision.
/// </summary>
public static class SteeringCardPolicy
{
    public const string SourcePrefix = "steering-case:";

    /// <summary>Lanes in which a continuation is still an ordinary steering update and not a review or delivery decision.</summary>
    private static readonly IReadOnlySet<string> SteerableLanes = new HashSet<string>(StringComparer.Ordinal)
    {
        TaskStates.Backlog, TaskStates.Preparation, TaskStates.Ready, TaskStates.Progress,
        TaskStates.FailedPickup, TaskStates.CodeNotComplete,
    };

    public static bool IsSteering(string? creationSource)
        => creationSource?.StartsWith(SourcePrefix, StringComparison.Ordinal) == true;

    public static bool IsOpen(string state) => state is not (TaskStates.Completed or TaskStates.Archive);

    public static SteeringCardDecision Decide(SteeringCardFacts facts)
    {
        if (facts.LinkedCardState is { } lane)
        {
            if (facts.EvidenceAlreadyApplied) return new(SteeringCardAction.Coalesce, SteeringCardReasons.EvidenceAlreadyApplied);
            if (!IsOpen(lane)) return Hold(SteeringCardReasons.ExperimentClosed);
            if (!SteerableLanes.Contains(lane)) return Hold(SteeringCardReasons.CardInDelivery);
            if (!facts.IdentityComplete) return Hold(SteeringCardReasons.IdentityIncomplete);
            if (facts.UpdatesUsed >= facts.UpdateAllowance)
                return Hold(SteeringCardReasons.UpdateAllowanceExhausted);
            return facts.Admitted
                ? new(SteeringCardAction.Steer, SteeringCardReasons.NewEvidence)
                : Hold(SteeringCardReasons.NotAdmitted);
        }

        if (!facts.IdentityComplete) return Hold(SteeringCardReasons.IdentityIncomplete);
        if (!facts.RevertTargetKnown) return Hold(SteeringCardReasons.RevertTargetUnknown);
        if (facts.OtherExperimentActive) return Hold(SteeringCardReasons.ExperimentActive);
        if (facts.CardsUsed >= facts.CardAllowance)
            return Hold(SteeringCardReasons.CardAllowanceExhausted);
        return facts.Admitted
            ? new(SteeringCardAction.Create, SteeringCardReasons.AuthorizedCase)
            : Hold(SteeringCardReasons.NotAdmitted);
    }

    private static SteeringCardDecision Hold(string reason) => new(SteeringCardAction.Hold, reason);
}
