using AgentStudio.DecisionRecords;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

/// <summary>
/// The typed events of the operator decision stream (operator agent level
/// Dossier, OA-D2 option B). Each one publishes a fact Studio already holds;
/// none of them adds a detection or transition rule.
/// </summary>
public static class OperatorDecisionTypes
{
    public const string EscalationOpened = "escalation.opened";
    public const string HumanReviewReady = "human-review.ready";
    public const string AcceptanceCandidateChanged = "acceptance-rail.candidate-changed";
    public const string DecisionCardOpened = "decision-card.opened";
    public const string BackendStalled = "backend.stalled";
    public const string BatchGateStuck = "batch-gate.stuck";
    public const string ProgressIdleWithReady = "progress.idle-with-ready";
    public const string BatchRed = "batch.red";
    public const string BatchIsolating = "batch.isolating";
    public const string BatchRunningWithoutGate = "batch.running-without-gate";
    public const string BatchRecordUnreadable = "batch.record-unreadable";
    public const string PushPendingOverdue = "push.pending-overdue";
    public const string PushBlocked = "push.blocked";
    public const string QuotaExhausted = "quota.exhausted";
    public const string QuotaFallbackActive = "quota.fallback-active";
    /// <summary>AGT-5246: a weekly window in its reset tail with points left; it triggers a distribution round.</summary>
    public const string QuotaResetHeadroom = AgentStudio.OrchestrationDecisions.QuotaDistributionRoundPolicy.ResetHeadroom;
    /// <summary>AGT-5246: a window near or at its limit before its reset; it triggers a distribution round.</summary>
    public const string QuotaNearLimit = AgentStudio.OrchestrationDecisions.QuotaDistributionRoundPolicy.NearLimit;
    public const string IntegrationConflictHold = "integration.conflict-hold";
    public const string GateHostUnreachable = "gate-host.unreachable";
    public const string OperatorApprovalPending = "operator-approval.pending";
    public const string ElevationRateEnded = "elevation.rate-ended";
    public const string AuditAlert = "audit.alert";
    public const string HostModelUnavailable = "host.model-unavailable";
    public const string HostDiskPressure = "host.disk-pressure";
    public const string ReviewHostDrift = "review-host.drift";
    public const string ReviewRetrySchedulerStalled = "review-retry.scheduler-stalled";
    public const string EnvironmentIncidentOpen = "environment.incident-open";
    public const string ServerCheckoutDamaged = "server-checkout.damaged";
    public const string ServerCheckoutBehind = "server-checkout.behind";
    /// <summary>AGT-3965: a fast or balanced project whose develop moved without a post-merge run.</summary>
    public const string PostMergeRunsMissing = "post-merge.missing";
    /// <summary>RT-1 (AGT-3988): a post-merge incident red for two hours waits for the owner's answer.</summary>
    public const string PostMergeRedIncident = "post-merge.red-incident";
    public const string CapacityUnderused = "capacity.underused";
    /// <summary>AGT-5229: an escalated or parked card has held a Ready card through a dependency for over 24 hours.</summary>
    public const string ChainHeadHolding = "chain-head.holding-ready";
    /// <summary>AGT-5389: a finished card whose missing explicit release holds back open cards.</summary>
    public const string ReleasePending = "release.pending";
    /// <summary>AGT-5466: the dated rights of a workspace's team end within three days.</summary>
    public const string TeamRightsEnding = "team-rights.ending";
    /// <summary>AGT-5391: members of a workspace's team stand still, because their permission ended or their sessions fail.</summary>
    public const string TeamStandstill = "team-standstill";
    /// <summary>AGT-5480: machines whose provider sign-in is invalid; only the Owner can sign in again.</summary>
    public const string ProviderSignInRequired = "provider.sign-in-required";
    public const string OverlapStarved = "dispatch.overlap-starved";
    public const string DeployCompleted = "deploy.completed";
    /// <summary>AGT-5639: a page of Studio went over its speed limit with a deploy.</summary>
    public const string PageTooSlow = "page-speed.over-limit";
    public const string WardenHandoff = "operations-warden.handoff";
    public const string WatcherHeartbeat = "watcher.heartbeat";

    public static readonly IReadOnlyList<string> All =
    [
        EscalationOpened, HumanReviewReady, AcceptanceCandidateChanged, DecisionCardOpened, BackendStalled, BatchGateStuck, ProgressIdleWithReady,
        BatchRed, BatchIsolating, BatchRecordUnreadable, BatchRunningWithoutGate, PushPendingOverdue, PushBlocked, QuotaExhausted, QuotaFallbackActive,
        QuotaResetHeadroom, QuotaNearLimit, IntegrationConflictHold, GateHostUnreachable, OperatorApprovalPending, ElevationRateEnded, AuditAlert, HostModelUnavailable, HostDiskPressure, ReviewHostDrift, ReviewRetrySchedulerStalled, EnvironmentIncidentOpen, PostMergeRunsMissing,
        PostMergeRedIncident, ServerCheckoutBehind, ServerCheckoutDamaged,
        CapacityUnderused, ChainHeadHolding, ReleasePending, ProviderSignInRequired, TeamRightsEnding, TeamStandstill, OverlapStarved, DeployCompleted, PageTooSlow, WardenHandoff, WatcherHeartbeat,
    ];

    /// <summary>The type a fact key names: every key starts with its type and a <c>|</c>.</summary>
    public static string OfKey(string factKey)
    {
        var separator = factKey.IndexOf('|', StringComparison.Ordinal);
        return separator < 0 ? factKey : factKey[..separator];
    }
}

/// <summary>
/// Names of the operator operations an event suggests. They are the
/// operation names of the operator surface (Dossier "Operator surface"); the
/// stream only names them, it never runs them.
/// </summary>
public static class OperatorOperations
{
    public const string RunAnyway = "dispatch.run-anyway";
    public const string CardInspect = "card.inspect";
    public const string CardContinue = "card.continue";
    public const string CardMove = "card.move";
    public const string CardAccept = "card.accept";
    public const string OwnerDecide = "owner.decide";
    public const string StallsInspect = "stalls.inspect";
    public const string CapacityRead = "capacity.read";
    public const string RoutingChange = "routing.change";
    public const string BatchTriage = "batch.triage";
    public const string BatchEject = "batch.eject";
    public const string PushInspect = "push.inspect";
    public const string WatcherStatus = "watcher.status";

    public static IReadOnlyList<string> For(string type) => type switch
    {
        OperatorDecisionTypes.EscalationOpened => [CardInspect, CardContinue, CardMove],
        OperatorDecisionTypes.HumanReviewReady => [CardInspect, CardContinue],
        OperatorDecisionTypes.AcceptanceCandidateChanged => [CardInspect],
        // Decision cards stay with the owner (OA-D5).
        OperatorDecisionTypes.DecisionCardOpened => [CardInspect, OwnerDecide],
        OperatorDecisionTypes.BackendStalled => [StallsInspect, CapacityRead],
        OperatorDecisionTypes.BatchGateStuck => [BatchTriage],
        OperatorDecisionTypes.ProgressIdleWithReady => [StallsInspect, CapacityRead],
        OperatorDecisionTypes.BatchRed => [BatchTriage, BatchEject],
        // Eject is the only member action while a batch isolates (Guardrails).
        OperatorDecisionTypes.BatchIsolating => [BatchTriage, BatchEject],
        OperatorDecisionTypes.BatchRunningWithoutGate => [BatchTriage],
        // The repair is a file restore by the operator; triage shows the quarantine.
        OperatorDecisionTypes.BatchRecordUnreadable => [BatchTriage],
        OperatorDecisionTypes.PushPendingOverdue => [PushInspect, BatchTriage],
        // The card's Retry integration replays the publication (AGT-3695).
        OperatorDecisionTypes.PushBlocked => [CardInspect, PushInspect],
        OperatorDecisionTypes.QuotaExhausted => [CapacityRead, RoutingChange],
        OperatorDecisionTypes.QuotaFallbackActive => [CapacityRead, RoutingChange],
        OperatorDecisionTypes.QuotaResetHeadroom or OperatorDecisionTypes.QuotaNearLimit => [CapacityRead, RoutingChange],
        // The repair is the gate host itself or the RemoteGate:SshHost setting (AGT-3792).
        OperatorDecisionTypes.IntegrationConflictHold => [CardInspect],
        OperatorDecisionTypes.GateHostUnreachable => [StallsInspect, BatchTriage],
        OperatorDecisionTypes.AuditAlert => [OwnerDecide],
        OperatorDecisionTypes.OperatorApprovalPending => [OwnerDecide],
        OperatorDecisionTypes.ProviderSignInRequired => [OwnerDecide],
        OperatorDecisionTypes.ElevationRateEnded => [OwnerDecide],
        OperatorDecisionTypes.TeamRightsEnding or OperatorDecisionTypes.TeamStandstill => [OwnerDecide],
        OperatorDecisionTypes.HostModelUnavailable => [CapacityRead, RoutingChange],
        OperatorDecisionTypes.HostDiskPressure or OperatorDecisionTypes.WardenHandoff => [StallsInspect],
        OperatorDecisionTypes.ReviewHostDrift => [StallsInspect],
        OperatorDecisionTypes.ReviewRetrySchedulerStalled => [StallsInspect, CardInspect],
        OperatorDecisionTypes.EnvironmentIncidentOpen => [CardInspect],
        OperatorDecisionTypes.ServerCheckoutDamaged => [OwnerDecide, PushInspect],
        OperatorDecisionTypes.ServerCheckoutBehind => [PushInspect],
        // The repair is the post-merge timers on a host, or the strategy, both the owner's (AGT-3965).
        OperatorDecisionTypes.PostMergeRunsMissing => [OwnerDecide],
        // Revert, fix forward or strict are the owner's answers; the repair card is the evidence (RT-1).
        OperatorDecisionTypes.PostMergeRedIncident => [OwnerDecide, CardInspect],
        // No operator operation repairs a slow page; the owner decides what follows (AGT-5639).
        OperatorDecisionTypes.PageTooSlow => [OwnerDecide],
        OperatorDecisionTypes.CapacityUnderused => [CapacityRead, CardInspect],
        // Studio does not act on the head (AGT-5229); the owner takes the step the head needs.
        OperatorDecisionTypes.ChainHeadHolding => [CardInspect, CapacityRead],
        // The release stays with a person who holds the release permission; no operator token has it (AGT-5389).
        OperatorDecisionTypes.ReleasePending => [CardInspect, OwnerDecide],
        OperatorDecisionTypes.OverlapStarved => [RunAnyway, CardInspect],
        OperatorDecisionTypes.DeployCompleted => [CardInspect],
        OperatorDecisionTypes.WatcherHeartbeat => [WatcherStatus],
        _ => [],
    };
}

public sealed record OperatorEvidenceLink(string Label, string Href);

/// <summary>
/// One existing fact as a fact source reads it. <see cref="Key"/> identifies
/// the occurrence: it starts with the type and includes the time the fact
/// began where the source records one, so a card that escalates again is a
/// new occurrence.
/// </summary>
public sealed record OperatorDecisionFact(
    string Type,
    string Key,
    string? Project,
    string? CardKey,
    string Reason,
    DateTime ObservedAtUtc,
    IReadOnlyList<OperatorEvidenceLink> Evidence,
    IReadOnlyList<string>? Cards = null,
    string? Title = null,
    IReadOnlyList<OperatorOwnerOption>? OwnerOptions = null)
{
    public string? BatchId { get; init; }
    /// <summary>AGT-5405: a text for the reader that does not come from <see cref="Reason"/>, such as the short version of a finished card.</summary>
    internal string? PlainReason { get; init; }
    internal string? DecisionId { get; init; }
    internal string? DecisionSource { get; init; }
    internal IReadOnlyList<StudioDecisionOption>? DecisionOptions { get; init; }
    internal bool RequiresPersonalApproval { get; init; }
    /// <summary>AGT-5592: when the answer comes too late, and what happens then. Set by a source that knows a date.</summary>
    internal DecisionDue? Due { get; init; }
    public AcceptanceCandidate? AcceptanceCandidate { get; init; }
    /// <summary>AGT-5229: the kind of step a held chain head needs (<see cref="ChainHeadStepCategories"/>).</summary>
    public string? StepCategory { get; init; }
    /// <summary>AGT-5389: the cards a pending release holds back.</summary>
    public PendingRelease? PendingRelease { get; init; }
    /// <summary>AGT-5391: which members of a team stand still, and why.</summary>
    public AgentStudio.TeamMembers.TeamStandstill? TeamStandstill { get; init; }
}

/// <summary>
/// One published event. <see cref="Cursor"/> is the decimal sequence of the
/// event in the installation's decision log; a client resumes with the last
/// cursor it processed. <see cref="Project"/> is null for an installation-wide
/// fact.
/// </summary>
public sealed record OperatorDecisionEvent(
    string Id,
    string Cursor,
    string Type,
    DateTime Time,
    string? Project,
    string? CardKey,
    IReadOnlyList<string> Cards,
    string Reason,
    IReadOnlyList<string> SuggestedOperations,
    IReadOnlyList<OperatorEvidenceLink> Evidence,
    string Fact,
    DateTime ObservedAt)
{
    public AcceptanceCandidate? AcceptanceCandidate { get; init; }
    public string? DecisionId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public long Sequence => long.TryParse(Cursor, System.Globalization.NumberStyles.None,
        System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
}

/// <summary>Answer of <c>GET /api/operator/decisions</c>.</summary>
public sealed record OperatorDecisionsResponse(
    IReadOnlyList<OperatorDecisionEvent> Events,
    string Cursor,
    string HeadCursor,
    string? OldestCursor,
    bool HasMore,
    bool Gap,
    int RetentionHours);

/// <summary>A policy-provided owner choice for attention-list presentation.</summary>
public sealed record OperatorOwnerOption(string Id, string Label, bool Recommended);
