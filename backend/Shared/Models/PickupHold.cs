namespace AgentStudio.Shared;

/// <summary>
/// AGT-2818 - the mechanism that holds a card in a pickup lane. A card in
/// <c>2-ready</c> that the pickup gate skips is not "queued", it is held, and
/// the board has to be able to say which of these is doing the holding.
/// </summary>
public static class PickupHoldMechanisms
{
    public const string ExecutionPlacement = "execution-placement";
    /// <summary>A <c>dependsOn</c> edge is unfulfilled, unsatisfiable, or cyclic.</summary>
    public const string DependencyGate = "dependency-gate";

    /// <summary>A remote runner refused the offered card and recorded why.</summary>
    public const string DispatchRejection = "dispatch-rejection";

    /// <summary>
    /// AGT-4692: the last claim skipped the card because quota admission for
    /// its provider answered Wait. The card keeps its queue position.
    /// </summary>
    public const string QuotaWait = "quota-wait";

    /// <summary>
    /// AGT-5481: the last claim skipped the Codex card because its host has no
    /// free, valid Codex sign-in. The card keeps its queue position.
    /// </summary>
    public const string SignInWait = "sign-in-wait";

    /// <summary>
    /// AGT-5225: the last claim skipped the card because its Claude sign-in
    /// carries the limit of heavy attempts. The card keeps its queue position.
    /// </summary>
    public const string ClaudeParallelCap = "claude-parallel-cap";

    /// <summary>A named model lacks a required verdict from this host.</summary>
    public const string HostCapabilityMissing = "host-capability-missing";

    /// <summary>The card crashed fast and is serving its exponential cooldown.</summary>
    public const string CrashBackoff = "crash-backoff";

    /// <summary>
    /// A pickup-policy rule refuses the card: it is assigned to a human, it is
    /// a fixture, it is a human-decision marker, or intake has not passed it.
    /// </summary>
    public const string PickupPolicy = "pickup-policy";

    /// <summary>AGT-4727: the brief check of the card has not finished.</summary>
    public const string BriefCheck = "brief-check";

    /// <summary>
    /// AGT-4782: an operator parked the card out of dispatch in its lane; it
    /// stays held until the operator unparks it.
    /// </summary>
    public const string OperatorPark = "operator-park";

    /// <summary>
    /// AGT-5281: the card's <c>goal.key</c> names an Outcome its owner paused;
    /// the card stays held until the goal is active again.
    /// </summary>
    public const string GoalPaused = "goal-paused";

    /// <summary>
    /// AGT-5675: live runners are assigned to the project, but the credential of
    /// none of them allows it; the card stays held until the Owner adds the project.
    /// </summary>
    public const string RunnerProjectBinding = "runner-project-binding";
}

/// <summary>
/// Machine-readable kinds for the ways out of a hold. The UI keys its
/// affordances off these rather than off prose, so a wording change never
/// silently disarms a button.
/// </summary>
public static class PickupHoldResolutionKinds
{
    public const string RouteToRemoteRunner = "route-to-remote-runner";
    public const string DropDependency = "drop-dependency";
    public const string RepointDependency = "repoint-dependency";
    public const string ArchiveWaitingCard = "archive-waiting-card";

    /// <summary>Drop one explicitly named edge that currently participates in a dependency cycle.</summary>
    public const string DropCycleEdge = "drop-cycle-edge";
    /// <summary>Grant the target's explicit release flag (<see cref="RemedyApiActions.ReleaseTask"/>).</summary>
    public const string ReleaseTarget = "release-target";

    /// <summary>Drop the <c>releaseGate</c> edge and re-plan the dependent.</summary>
    public const string DropReleaseGate = "drop-release-gate";

    /// <summary>Finish, or drop the edge to, a target that has not reached a terminal lane.</summary>
    public const string AwaitTarget = "await-target";

    /// <summary>Give the runner the missing capability, or route the card elsewhere.</summary>
    public const string RestoreRunnerCapability = "restore-runner-capability";

    /// <summary>Re-offer the card so a healthy runner can claim it.</summary>
    public const string RetryDispatch = "retry-dispatch";

    /// <summary>Wait out the cooldown, or start the run by hand.</summary>
    public const string WaitOutBackoff = "wait-out-backoff";

    /// <summary>Assign the card to a CLI agent instead of a human.</summary>
    public const string AssignAgent = "assign-agent";

    /// <summary>Let intake pass the card, or disable intake for the project.</summary>
    public const string PassIntake = "pass-intake";

    /// <summary>Route the human decision through the escalated lane.</summary>
    public const string DecideEscalation = "decide-escalation";

    /// <summary>Add the project to the runner's allowed projects; only the Owner can.</summary>
    public const string AllowRunnerProject = "allow-runner-project";
}

/// <summary>
/// One way an operator can clear a hold. Offered, never taken: releasing a
/// validation gate is a decision about whether the validation still has to
/// happen, and nothing in this projection is allowed to make it.
/// </summary>
/// <param name="Kind">One of <see cref="PickupHoldResolutionKinds"/>.</param>
/// <param name="Label">Short imperative label for a button or list row.</param>
/// <param name="Detail">One sentence naming what the operator is deciding.</param>
/// <param name="TargetKey">The stable target key the resolution acts on, when it has one.</param>
/// <param name="SourceKey">The stable source key for an edge decision; null means the waiting card.</param>
/// <param name="Action">
/// AGT-3580 - the typed action the UI renders as a button or a link. Every kind
/// carries one; <paramref name="Detail"/> stays prose and never holds a command.
/// </param>
public sealed record PickupHoldResolution(
    string Kind,
    string Label,
    string Detail,
    string? TargetKey = null,
    string? SourceKey = null,
    RemedyAction? Action = null);

/// <summary>
/// AGT-2818 - read-time projection of the queued-but-unpickable state of a card
/// sitting in a pickup lane. Never persisted to <c>task.json</c>.
///
/// <para>The reported incident: two cards sat in <c>2-ready</c> for weeks while
/// the pickup gate skipped them on every tick, and in both cases the reason was
/// already recorded in the product and simply not shown. The board read the lane
/// as "the system is standing". This record is the sentence the card was
/// missing: the mechanism, the specific reason, when it started, how long it has
/// been true, and what would clear it.</para>
///
/// <para>Derived by <c>PickupHoldPolicy</c> from the same facts the
/// runner admission gate consults, in the runner's own check order, so the board
/// and the admission decision can never disagree.</para>
/// </summary>
public sealed record PickupHoldStatus
{
    public DateTime? ExpiresAtUtc { get; init; }
    /// <summary>Dependency liveness class: satisfiable-soon, stalled, or unsatisfiable.</summary>
    public string Classification { get; init; } = PickupHoldClassifications.SatisfiableSoon;
    /// <summary>One of <see cref="PickupHoldMechanisms"/>.</summary>
    public string Mechanism { get; init; } = "";

    /// <summary>The specific reason, in one operator-facing sentence.</summary>
    public string Reason { get; init; } = "";

    /// <summary>
    /// When this hold started: the rejection instant for a refused dispatch, the
    /// cooldown start for a crash backoff, otherwise the card's lane entry.
    /// </summary>
    public DateTime SinceUtc { get; init; }

    /// <summary>Age of the hold at read time, so the card can say "held for 34 days".</summary>
    public long HeldForSeconds { get; init; }

    /// <summary>
    /// True when nothing the system does on its own will ever clear this hold -
    /// an archived release gate or a dependsOn cycle. A configuration error, not
    /// a wait.
    /// </summary>
    public bool Unsatisfiable { get; init; }

    /// <summary>The ways out, in the order they should be offered. Never applied automatically.</summary>
    public List<PickupHoldResolution> Resolutions { get; init; } = [];

    /// <summary>The prerequisite key represented by one deduplicated attention item.</summary>
    public string? AttentionTargetKey { get; init; }

    /// <summary>The prerequisite's own blocker summary, rather than a waiting card's copy.</summary>
    public string? AttentionReason { get; init; }

    /// <summary>When the prerequisite itself entered the stalled condition.</summary>
    public DateTime? AttentionSinceUtc { get; init; }
}

public static class PickupHoldClassifications
{
    public const string SatisfiableSoon = "satisfiable-soon";
    public const string Stalled = "stalled";
    public const string Unsatisfiable = "unsatisfiable";
}
