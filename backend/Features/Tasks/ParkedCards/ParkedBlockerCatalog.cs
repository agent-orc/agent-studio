using AgentStudio.Runner;
using AgentStudio.Shared;

namespace AgentStudio.Tasks;

/// <summary>
/// Pure policy: which machine-readable condition a park of a given category
/// waits on. Called from the single lane-change choke point, so every park -
/// system escalation, remote review park, operator move - gets a condition
/// without touching the ~15 individual park call sites.
///
/// <para>The mapping is deliberately conservative. A category only leaves
/// <see cref="ParkedBlockerConditionKinds.Manual"/> when a probe can decide it
/// from facts the platform already owns. Claiming a checkable condition that no
/// probe can actually evaluate would produce exactly the failure this feature
/// exists to remove: a card that looks handled and is not.</para>
/// </summary>
public static class ParkedBlockerCatalog
{
    /// <summary>Blocker type for a park with no escalation category - an
    /// operator moved the card into the lane by hand.</summary>
    public const string OperatorDecision = "operator-decision";

    public const string ReviewSourceUnavailable = "review-source-unavailable";
    public const string ReviewBaselineUnavailable = "review-baseline-unavailable";
    public const string ReviewInfrastructureExhausted = "review-infrastructure-exhausted";

    /// <summary>The lanes a card is parked in while it waits for a person.</summary>
    public static readonly string[] ParkedLanes = [TaskStates.HumanReview, TaskStates.Escalated];

    /// <summary>
    /// Two direct comparisons rather than a LINQ scan over
    /// <see cref="ParkedLanes"/>: this runs once per card during
    /// <c>TaskScannerService</c> hydration, which is the hot path behind
    /// <c>GET /api/tasks/grouped</c>.
    /// </summary>
    public static bool IsParkedLane(string? state)
        => string.Equals(state, TaskStates.HumanReview, StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, TaskStates.Escalated, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Extracts the escalation category from a reason formatted by
    /// <c>HumanReviewEscalation.FormatReason</c> (<c>[category] sentence</c>).
    /// An unformatted reason is an operator park.
    /// </summary>
    public static string ReadBlockerType(string? reason)
    {
        var value = (reason ?? string.Empty).Trim();
        if (!value.StartsWith('[')) return OperatorDecision;
        var close = value.IndexOf(']');
        if (close <= 1) return OperatorDecision;
        var category = value[1..close].Trim();
        return category.Length == 0 ? OperatorDecision : category;
    }

    /// <summary>
    /// The condition a park of <paramref name="blockerType"/> waits on. Parameters
    /// are left empty on purpose: the probe resolves the repository root and
    /// branch names from the live task context, so a marker written weeks ago is
    /// evaluated against today's facts rather than against a snapshot that has
    /// since gone stale.
    /// </summary>
    public static ParkedBlockerCondition ConditionFor(string? blockerType) => blockerType switch
    {
        HumanReviewEscalationCategories.AutoReviewStranded => new ParkedBlockerCondition
        {
            Kind = ParkedBlockerConditionKinds.ReviewRetryAvailable,
            Description = "A completed immutable delivery is still current and can receive a fresh review attempt.",
        },
        // AGT-2220: a baseline-comparison review cannot materialize its subject
        // while the card branch predates the integration branch. The documented
        // fix is to merge the card branch fresh onto the integration branch, so
        // the condition clears exactly when that ancestry holds.
        HumanReviewEscalationCategories.ReviewSubjectUnmaterializable => new ParkedBlockerCondition
        {
            Kind = ParkedBlockerConditionKinds.GitAncestor,
            Description = "The card branch carries the current integration branch, so a review baseline can be materialized again.",
        },

        ReviewSourceUnavailable => new ParkedBlockerCondition
        {
            Description = "The review executor can read and verify the immutable result ref or source bundle.",
        },
        ReviewBaselineUnavailable => new ParkedBlockerCondition
        {
            Description = "The review baseline can be resolved and verified for the immutable delivery.",
        },
        ReviewInfrastructureExhausted => new ParkedBlockerCondition
        {
            Description = "The review infrastructure fault is repaired and the immutable delivery can be reviewed again.",
        },

        // Everything else is a human decision, a spent budget, or an infra fault
        // with no fact the platform can re-check. Say so rather than inventing a
        // condition nothing evaluates.
        _ => new ParkedBlockerCondition
        {
            Kind = ParkedBlockerConditionKinds.Manual,
            Description = IsMachineOwnedQuarantine(blockerType)
                ? "Machine-owned quarantine. The repair is linked in the reason; mandatory acceptance evidence remains unsatisfied."
                : "Only a person can clear this park; no automatic precondition is recorded.",
        },
    };

    /// <summary>
    /// Park types that exist because a PERSON has to choose, not because
    /// something failed. They are the parks the decision-card work (Dossier
    /// AGT-W54) owns: each one is a question with options, and where decision
    /// cards exist such a park creates or links one. The board separates them
    /// from failure escalations so an operator sees at a glance which cards wait
    /// for a person rather than for a fix.
    /// </summary>
    private static readonly HashSet<string> DecisionParks = new(StringComparer.OrdinalIgnoreCase)
    {
        OperatorDecision,
        HumanReviewEscalationCategories.AgentNeedsInput,
        HumanReviewEscalationCategories.NeedsHumanInput,
        HumanReviewEscalationCategories.HumanDecisionNeeded,
        HumanReviewEscalationCategories.SteerUnanswered,
    };

    /// <summary>A machine disposition preserves failed evidence without asking for a product decision.</summary>
    public static bool IsMachineOwnedQuarantine(string? blockerType)
        => blockerType == AgentStudio.OrchestrationDecisions.IntegrationBlockerPolicy.QuarantineCategory;

    public static bool IsMachineReviewPark(ParkedBlockerStatus? park)
        => park is { Cause: LaneChangeCauses.Escalated, NeedsInputFile: null }
            && (park.Decision is null || park.Decision is { Question.Length: 0, Options.Count: 0,
                Documents.Count: 0, DecisionCardKey: null })
            && (park.BlockerType is ReviewSourceUnavailable or ReviewBaselineUnavailable or ReviewInfrastructureExhausted
                || park.BlockerType == HumanReviewEscalationCategories.Environmental
                    && park.CauseDetail is HumanReviewEscalationCategories.AutoReviewStranded
                        or AgentStudio.TaskServer.Contracts.ReviewCheckoutReadPolicy.FailureClassification);

    /// <summary>True when this park waits for a person's choice.</summary>
    public static bool RequiresDecisionCard(string? blockerType)
        => !string.IsNullOrWhiteSpace(blockerType) && DecisionParks.Contains(blockerType.Trim());

    /// <summary>
    /// True when NOTHING has ever evaluated this blocker, so the board must say
    /// "never checked" instead of presenting a verdict it does not have.
    ///
    /// <para>Deliberately not an age threshold.
    /// <see cref="ParkedBlockerEvaluation.At"/> is when the CURRENT verdict was
    /// first observed, not when the sweep last ran: an unchanged verdict is never
    /// re-persisted, because re-writing the marker would bump the job folder's
    /// mtime and reset the card's activity age
    /// (<see cref="ParkedCardRecallPolicy.NeedsPersist"/>). An age rule over that
    /// instant would lie in both directions - old on a card the sweep re-checks
    /// every tick, fresh on a card the sweep has not visited since. The absence
    /// of a verdict is the only honest "nobody has checked" signal.</para>
    /// </summary>
    public static bool IsEvaluationStale(DateTime? lastEvaluatedAt) => lastEvaluatedAt is null;

    /// <summary>
    /// Builds the marker for a card that just entered <paramref name="lane"/>.
    /// Returns null when the lane is not a parked lane - the caller then clears
    /// any stale marker instead.
    ///
    /// <para>The decision half is seeded from the reason alone: at lane-change
    /// time the run's NeedsInput message may not be written yet, so the slug is
    /// recorded as the question ID and
    /// <see cref="NeedsInputArtifact.ReferenceFromParkedBlocker"/> fills in the
    /// question, options, and documents once the artifact exists.</para>
    /// </summary>
    /// <param name="transitionCause">
    /// Ledger cause id of the lane change (<see cref="LaneChangeCauses"/>). It is
    /// recorded as <see cref="ParkedBlockerRecord.Cause"/> and stands in as the
    /// reason when the caller supplied none.
    /// </param>
    /// <param name="transitionDetail">Short qualifier for <paramref name="transitionCause"/>, recorded and used the same way.</param>
    public static ParkedBlockerRecord? Build(
        string? lane,
        string? reason,
        DateTime parkedAt,
        string? transitionCause = null,
        string? transitionDetail = null)
    {
        if (!IsParkedLane(lane)) return null;
        var blockerType = ReadBlockerType(reason);
        var conditionType = blockerType == HumanReviewEscalationCategories.Environmental
            && transitionDetail == HumanReviewEscalationCategories.AutoReviewStranded
            ? HumanReviewEscalationCategories.AutoReviewStranded : blockerType;
        return new ParkedBlockerRecord
        {
            BlockerType = blockerType,
            Condition = ConditionFor(conditionType),
            Lane = lane!,
            ParkedAt = parkedAt,
            Reason = ResolveReason(reason, transitionCause, transitionDetail),
            Cause = string.IsNullOrWhiteSpace(transitionCause) ? null : transitionCause.Trim(),
            CauseDetail = string.IsNullOrWhiteSpace(transitionDetail) ? null : transitionDetail.Trim(),
            Decision = ParkedDecisionReader.Read(reason, message: null),
        };
    }

    /// <summary>
    /// A park must always carry a human-readable cause: an explicit operator or
    /// escalation-formatted reason wins, otherwise the lane transition's own
    /// cause taxonomy (<see cref="LaneChangeCauses"/> plus its qualifier) stands
    /// in, so <see cref="ParkedBlockerRecord.Reason"/> is never blank even when
    /// the caller forgot to pass prose (AGT-2838: a card parked with an empty
    /// reason reads as unexplained and unfinished).
    /// </summary>
    internal static string ResolveReason(string? reason, string? transitionCause, string? transitionDetail)
    {
        var explicitReason = (reason ?? string.Empty).Trim();
        if (explicitReason.Length > 0) return explicitReason;

        var cause = (transitionCause ?? string.Empty).Trim();
        var detail = (transitionDetail ?? string.Empty).Trim();
        if (cause == LaneChangeCauses.ReviewVerdict)
        {
            if (detail is "Merged" or "MergedAfterRebase" or "AlreadyMerged" or "AlreadyOnIntegrationBranch")
                return "Remote Review passed and delivery integration completed. Human Review is waiting for a decision; review the task and accept or requeue it.";
            return "Remote Review finished, but the delivery or review result needs a Human Review decision. Inspect the review and integration evidence, then accept, retry, or requeue the task.";
        }
        if (cause.Length > 0 && detail.Length > 0) return $"{cause}: {detail}";
        if (detail.Length > 0) return detail;
        if (cause.Length > 0) return cause;
        return "Parked with no recorded cause.";
    }
}
