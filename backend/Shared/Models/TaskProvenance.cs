namespace AgentStudio.Shared;

/// <summary>
/// Append-only commit-provenance record for one task (ASS-1724).
/// Anchored on the per-task worktree branch <c>task/&lt;id&gt;</c> so the board can
/// answer "where does this work live" graph-based across the
/// worktree -&gt; develop -&gt; main path, instead of guessing from a wall-clock
/// window.
///
/// <para>
/// Persisted as the <c>"provenance"</c> object in <c>task.json</c>. Only the
/// recording-relevant facts are stored here: the <see cref="Branch"/>, the
/// <see cref="Base"/> merge-base the branch was cut from, the per-lane-transition
/// <see cref="Transitions"/> anchors, and the <see cref="Merge"/> block (written
/// by sibling slice ASS-1721, not this one). The derived <c>landedState</c> is
/// NOT stored: graph ancestry queries are cheap to run but can go stale the
/// moment develop/main move, so the read endpoint recomputes it live (see
/// <see cref="TaskProvenanceView"/>).
/// </para>
/// </summary>
public record TaskProvenance
{
    /// <summary>The task's worktree branch, <c>task/&lt;sanitized-id&gt;</c>.</summary>
    public string Branch { get; init; } = "";

    /// <summary>
    /// Merge-base SHA the branch was cut from (its fork point off the integration
    /// branch). Captured once, on the first recorded transition that can see the
    /// branch; null for sequential runs that never cut a <c>task/&lt;id&gt;</c>
    /// branch.
    /// </summary>
    public string? Base { get; init; }

    /// <summary>
    /// One anchor per lane transition (oldest -&gt; newest). Each entry pins the
    /// branch tip and the integration-branch head at the instant the task entered
    /// the lane, so the ladder can be reconstructed historically.
    /// </summary>
    public List<TaskProvenanceTransition> Transitions { get; init; } = [];

    /// <summary>
    /// The develop merge record. Written by the "Merge into Develop" post-step
    /// (sibling slice ASS-1721); this slice only defines the shape and reads it
    /// through. Null until that step runs.
    /// </summary>
    public TaskProvenanceMerge? Merge { get; init; }
}

/// <summary>
/// A single lane-transition anchor inside <see cref="TaskProvenance.Transitions"/>.
/// Written by the ONE recording hook in <c>TaskTransitionService.MoveAsync</c>;
/// no other code path appends transitions.
/// </summary>
public record TaskProvenanceTransition
{
    /// <summary>The lane the task moved into (a <see cref="TaskStates"/> value).</summary>
    public string Lane { get; init; } = "";

    /// <summary>Wall-clock UTC instant of the transition.</summary>
    public DateTime AtUtc { get; init; }

    /// <summary>
    /// Tip SHA of <c>task/&lt;id&gt;</c> at the transition, or null when the task has
    /// no worktree branch (sequential run in the shared checkout).
    /// </summary>
    public string? BranchTip { get; init; }

    /// <summary>
    /// Head SHA of the integration branch (develop) at the transition. Lets the
    /// reader see how far develop had advanced when the task crossed each lane.
    /// </summary>
    public string? WorkBranchHead { get; init; }
}

/// <summary>
/// AGT-5318: the lane anchor as the move request pinned it, before the Git work
/// that completes it runs after the answer. <see cref="BranchTipRead"/> and
/// <see cref="WorkBranchHeadRead"/> say whether the ref files settled that ref
/// at the instant of the move (a null SHA with the flag set means the ref did
/// not exist); an unread ref is asked of Git when the anchor is written.
/// <see cref="RepoRoot"/> is null when the request could not resolve it.
/// </summary>
public sealed record TaskProvenanceAnchor(
    string Lane,
    DateTime AtUtc,
    string? RepoRoot,
    string Branch,
    string IntegrationBranch,
    string? BranchTip = null,
    bool BranchTipRead = false,
    string? WorkBranchHead = null,
    bool WorkBranchHeadRead = false);

/// <summary>
/// The develop merge record. Populated by sibling slice ASS-1721; defined here so
/// the wire shape is stable and the read path can surface it once it lands.
/// </summary>
public record TaskProvenanceMerge
{
    /// <summary>The <c>--no-ff</c> merge commit SHA on develop, when present.</summary>
    public string? MergeCommit { get; init; }

    /// <summary>Develop head SHA immediately before the merge.</summary>
    public string? WorkBranchHeadBefore { get; init; }

    /// <summary>Develop head SHA immediately after the merge (== the merge commit).</summary>
    public string? WorkBranchHeadAfter { get; init; }

    /// <summary>Wall-clock UTC instant of the merge.</summary>
    public DateTime AtUtc { get; init; }
}

/// <summary>
/// Compact, always-on board-card merge signal (AGT-2046): does this task's work
/// live in the integration branch (develop) and/or the release branch (main)?
///
/// <para>
/// Computed batched + cached per repository by <c>BoardMergeStatusService</c>
/// (O(repos) git spawns, NOT per card) and folded onto the board payload via
/// <c>TaskInfo.MergeSignal</c>, so the kanban card can render a two-segment
/// <c>[develop|main]</c> indicator without the per-task graph query the detail
/// header pays (<see cref="TaskProvenanceView"/>). Uses the same
/// worktree -&gt; develop -&gt; main semantics as the detail landed-state
/// (ASS-1724): every attributed task commit must be reachable from a target
/// branch for that branch's segment to be true. Never persisted.
/// </para>
/// </summary>
public record TaskMergeSignal
{
    /// <summary>The task's worktree branch name, for the card's branch chip + tooltip.</summary>
    public string Branch { get; init; } = "";

    /// <summary>True when the task's work is folded into the integration branch (develop).</summary>
    public bool InIntegration { get; init; }

    /// <summary>True when the task's work has reached the release branch (main).</summary>
    public bool InRelease { get; init; }

    /// <summary>Integration branch name the signal was computed against (usually "develop").</summary>
    public string IntegrationBranch { get; init; } = "develop";

    /// <summary>Release branch name the signal was computed against (usually "main").</summary>
    public string ReleaseBranch { get; init; } = "main";

    /// <summary>
    /// Short attributed SHA that proves develop membership. Null when the full
    /// attributed set is not in develop.
    /// </summary>
    public string? IntegrationSha { get; init; }

    /// <summary>Short SHA of the task anchor that reached main. Null when not in main.</summary>
    public string? ReleaseSha { get; init; }
}

/// <summary>
/// String constants for the derived landed-state. Kept as constants (not an enum)
/// so the wire format stays a literal string, consistent with
/// <see cref="CommitAttributionKinds"/> and <see cref="TaskTypes"/>.
/// </summary>
public static class LandedStates
{
    /// <summary>Work exists only on <c>task/&lt;id&gt;</c>; not yet folded into develop.</summary>
    public const string OnBranchOnly = "on-branch-only";

    /// <summary>The branch tip is an ancestor of develop (folded into integration).</summary>
    public const string MergedToDevelop = "merged-to-develop";

    /// <summary>The branch tip is an ancestor of main (shipped on the release line).</summary>
    public const string ReleasedToMain = "released-to-main";

    public static readonly string[] All = [OnBranchOnly, MergedToDevelop, ReleasedToMain];

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return OnBranchOnly;
        var v = value.Trim();
        foreach (var s in All)
            if (string.Equals(s, v, StringComparison.OrdinalIgnoreCase)) return s;
        return OnBranchOnly;
    }
}

/// <summary>
/// Read-time projection returned by <c>GET /api/tasks/{id}/provenance</c>. Carries
/// the persisted <see cref="TaskProvenance"/> facts plus everything derived live
/// from the graph: the <see cref="LandedState"/>, the <see cref="Ladder"/>
/// (task -&gt; develop -&gt; main with "HEAD now" SHAs), and per-commit
/// <see cref="Commits"/> membership. Never persisted.
/// </summary>
public record TaskProvenanceView
{
    public string Branch { get; init; } = "";
    public string? Base { get; init; }
    public List<TaskProvenanceTransition> Transitions { get; init; } = [];
    public TaskProvenanceMerge? Merge { get; init; }

    /// <summary>Derived landed-state, one of <see cref="LandedStates"/>.</summary>
    public string LandedState { get; init; } = LandedStates.OnBranchOnly;

    public TaskLandedLadder Ladder { get; init; } = new();

    /// <summary>
    /// Per-commit branch membership for the persisted attributed commit set.
    /// Live branch-only WIP and remembered merge attempts are not included.
    /// </summary>
    public List<TaskCommitMembership> Commits { get; init; } = [];

    /// <summary>
    /// AGT-3318: null for the legacy live-Git read. Under derived source facts
    /// it is <c>ready</c>, <c>warming</c> (a fact is still being produced) or
    /// <c>unavailable</c> (the Task Server could not be read).
    /// </summary>
    public string? SourceFacts { get; init; }
}

/// <summary>
/// The landed-ladder rungs: <c>task/&lt;id&gt;</c> -&gt; develop @sha -&gt; main @sha,
/// each with the live "HEAD now" SHA and a boolean for whether the task's work has
/// reached that rung.
/// </summary>
public record TaskLandedLadder
{
    public string Branch { get; init; } = "";
    public string? BranchTip { get; init; }

    public string IntegrationBranch { get; init; } = "develop";
    public string? IntegrationHead { get; init; }
    public bool MergedToIntegration { get; init; }

    public string ReleaseBranch { get; init; } = "main";
    public string? ReleaseHead { get; init; }
    public bool ReleasedToRelease { get; init; }
}

/// <summary>
/// One commit in the task's merge-set with its branch membership: always on the
/// task branch, optionally also reachable from develop / main.
/// </summary>
public record TaskCommitMembership
{
    public string Sha { get; init; } = "";
    public string ShortSha { get; init; } = "";
    public string Message { get; init; } = "";
    public bool OnTaskBranch { get; init; } = true;
    public bool AlsoOnIntegration { get; init; }
    public bool AlsoOnRelease { get; init; }
}

/// <summary>
/// AGT-2202 - the honest, git-derived integration verdict for an <b>accepted</b>
/// card (5-human-review / 6-completed / 7-archive): is this task's work actually
/// folded into the integration branch (develop)?
///
/// <para>
/// Motivated by the 20.07. accept-run finding "Accept != Merge": accepted lane
/// state and remembered integration attempts did not prove that delivered code
/// reached the target branch. This field derives truth only from attributed
/// commit membership in the current integration-branch graph and collapses it
/// into a single accepted-card verdict. Out-of-band merges become visible on the
/// next read without fabricating an integration attempt.
/// </para>
///
/// <para>
/// Computed batched + cached per repository by
/// <c>TaskIntegrationStatusService</c> (O(repos) git spawns, never per card) and
/// folded onto the board payload; never persisted to <c>task.json</c>. Null on
/// cards that are not in an accepted lane.
/// </para>
/// </summary>
public record TaskIntegrationStatus
{
    /// <summary>One of <see cref="IntegrationStatuses"/>.</summary>
    public string Status { get; init; } = IntegrationStatuses.NoBranch;

    /// <summary>
    /// Actual delivery ref selected from durable card truth. Remote runner refs
    /// and local <c>task/&lt;slug&gt;</c> refs use the same field. Null only when
    /// the card has no evidenced delivery ref.
    /// </summary>
    public string? DeliveryRef { get; init; }

    /// <summary>
    /// Short attributed SHA that proves target-branch membership when
    /// <see cref="Status"/> is <see cref="IntegrationStatuses.Integrated"/>.
    /// Null for every non-integrated status.
    /// </summary>
    public string? Sha { get; init; }

    /// <summary>Integration branch the verdict was computed against (usually "develop").</summary>
    public string IntegrationBranch { get; init; } = "develop";
    /// <summary>Current published target-ref fingerprint for reachability cache and diagnostics.</summary>
    public string? TargetRefFingerprint { get; init; }

    /// <summary>
    /// Membership evidence, or the reason a non-integrated card is pending,
    /// conflicted, or branch-less. Free-form, for tooltip and audit only.
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>Git reach could not be read, so pending is not a negative containment verdict.</summary>
    public bool ReachUnavailable { get; init; }

    /// <summary>
    /// Typed current failure projected from the durable integration pipeline
    /// step. Null unless <see cref="Status"/> is
    /// <see cref="IntegrationStatuses.ConflictSkipped"/>.
    /// </summary>
    public TaskIntegrationFailure? Failure { get; init; }

    /// <summary>
    /// Repository-scoped membership evidence. Every attributed repository has
    /// one entry, evaluated against its own registered checkout and branches.
    /// </summary>
    public List<TaskRepositoryIntegrationStatus> Repositories { get; init; } = [];

    /// <summary>
    /// AGT-2817 - the deployment half of the card's answer: is this delivery
    /// also contained in the released line? True only when every attributed
    /// repository reports full release membership. Null when the card has no
    /// repository evidence to roll up, which is "not yet checked", not "no".
    /// A verdict proven by the current result answers from that result's
    /// release membership instead (<see cref="CurrentResultReleased"/>).
    /// </summary>
    public bool? Released
        => CurrentResultReleased
           ?? (Repositories.Count == 0
               ? null
               : Repositories.All(repository => repository.OnReleaseBranch));

    /// <summary>
    /// AGT-3097 - release membership of the commit an integrated current-result
    /// verdict anchors on: the result SHA itself, or the mapped integration SHA
    /// of a curated mapping, whose source commit never reaches the release
    /// branch. The per-commit lines can miss another commit of the same attempt
    /// or the whole repository line, so the rollup alone would read "not
    /// released". Null on every other verdict. Not on the wire: it surfaces
    /// through <see cref="Released"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool? CurrentResultReleased { get; init; }

    /// <summary>Published equivalents of the current review result proven by mapping or net-change provenance.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyList<string> PublishedResultShas { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    internal string? ContainingPublishedTip { get; init; }

    /// <summary>Release branch the <see cref="Released"/> rollup was computed against.</summary>
    public string ReleaseBranch { get; init; } = "main";

    /// <summary>
    /// AGT-3002 - whether a gate passed on the tree that carries this
    /// delivery. Containment alone says the delivery is on the branch; this
    /// says whether anything verified the branch with it. Set only when
    /// <see cref="Status"/> is merged (<see cref="IntegrationStatuses.IsMerged"/>);
    /// merged cards without matching evidence project as unverified.
    /// </summary>
    public TaskIntegrationVerification? Verification { get; init; }

    /// <summary>
    /// AGT-5490: the newest green full check after the merge whose commit
    /// contains this delivery. Only a Human Review card in the published Git
    /// facts carries it; null means no such record, not a red check.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TaskFullCheck? FullCheck { get; init; }
}

/// <summary>One green full check of an integration-branch commit.</summary>
public sealed record TaskFullCheck(string RunId, string TipSha, DateTimeOffset FinishedAtUtc);

/// <summary>
/// AGT-3002 - the gate evidence behind a merged card. The state is one of
/// <see cref="IntegrationVerificationStates"/>.
/// </summary>
public sealed record TaskIntegrationVerification
{
    public string State { get; init; } = IntegrationVerificationStates.Unverified;

    /// <summary>Exact integration-branch SHA the verdict is about, when known.</summary>
    public string? Sha { get; init; }

    /// <summary>What proved (or failed to prove) the tree: a receipt, a record, a gate run.</summary>
    public string? Evidence { get; init; }

    /// <summary>Verdict of the gate that ran on that tree, when one ran.</summary>
    public string? GateVerdict { get; init; }

    /// <summary>
    /// A gate reached a product verdict on that tree and it failed, so the
    /// lane's single verification run is spent.
    /// </summary>
    public bool GateFailed { get; init; }

    /// <summary>Why the card is verified or unverified. Tooltip and audit only.</summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Published tip an owner can verify to clear a receipt refusal.
    /// </summary>
    public string? UncoveredPublication { get; init; }

    /// <summary>A running post-merge check on a published tree that covers this delivery.</summary>
    internal TaskServer.Contracts.PostMergeRunSummary? CoveringPostMergeRun { get; init; }

    /// <summary>Managed commits between this delivery and the receipt it inherits, newest first.</summary>
    public IReadOnlyList<string> GateNeutralCommits { get; init; } = [];
}

/// <summary>
/// AGT-3002 - the two answers to "did a gate pass on the tree this card claims
/// as integrated". The verified value is the same string as
/// <see cref="IntegrationRecordClasses.IntegratedVerified"/>, so an integration
/// record and the live projection name the fact identically.
/// </summary>
public static class IntegrationVerificationStates
{
    public const string Verified = IntegrationRecordClasses.IntegratedVerified;
    public const string Unverified = "integrated-unverified";

    /// <summary>
    /// True only when exact-tree verification permits completion. Missing
    /// evidence is unknown and cannot complete a merged card.
    /// </summary>
    public static bool PermitsCompletion(TaskIntegrationVerification? verification)
        => string.Equals(verification?.State, Verified, StringComparison.Ordinal)
           && verification.Sha?.Length == 40;
}

/// <summary>Integration and release membership for one attributed repository.</summary>
public sealed record TaskRepositoryIntegrationStatus
{
    public string Repository { get; init; } = "repository";
    public List<TaskRepositoryCommitMembership> Commits { get; init; } = [];
    public string IntegrationBranch { get; init; } = "develop";
    public string ReleaseBranch { get; init; } = "main";
    public bool OnIntegrationBranch { get; init; }
    public bool OnReleaseBranch { get; init; }
    public string Detail { get; init; } = "";
}

/// <summary>Per-commit evidence retained inside a repository delivery line.</summary>
public sealed record TaskRepositoryCommitMembership
{
    public string Sha { get; init; } = "";
    public string? Repository { get; init; }
    public int? DeliveryGeneration { get; init; }
    public string IntegrationRule { get; init; } = CommitIntegrationRules.Missing;
    public string? SupersededBySha { get; init; }
    public bool OnIntegrationBranch { get; init; }
    public bool OnReleaseBranch { get; init; }
}

/// <summary>
/// Card-visible classification of the latest accepted-integration failure.
/// </summary>
public sealed record TaskIntegrationFailure
{
    public string Code { get; init; } = "integration-error";
    public string Label { get; init; } = "Integration failed";
    public string Reason { get; init; } = "Integration failed without a diagnostic.";
    public string? Stage { get; init; }
    public string? EvidenceExcerpt { get; init; }
    public bool RebaseRecoveryAvailable { get; init; }

    /// <summary>
    /// AGT-3695: only the publication is missing; Retry integration replays the
    /// unchanged delivery SHA without a new review round.
    /// </summary>
    public bool ReplayAvailable { get; init; }

    /// <summary>
    /// AGT-2749: whether the shared taxonomy attributes this failure to the
    /// reviewed change, the host, or the provider account. The acceptance rail
    /// requeues Infrastructure and Quota instead of parking them.
    /// </summary>
    public AgentStudio.TaskServer.Contracts.RunFailureClass FailureClass { get; init; }
        = AgentStudio.TaskServer.Contracts.RunFailureClass.Unknown;

    /// <summary>Stable signature slug behind <see cref="FailureClass"/>.</summary>
    public string FailureSignature { get; init; }
        = AgentStudio.TaskServer.Contracts.RunFailureSignatures.Unclassified;

    /// <summary>Structured three-stage conflict evidence, when available.</summary>
    public IntegrationConflictReport? ConflictReport { get; init; }
}

/// <summary>
/// String constants for <see cref="TaskIntegrationStatus.Status"/>. Kept as
/// constants (not an enum) so the JSON wire format is the literal string, matching
/// <see cref="LandedStates"/> / <see cref="TaskTypes"/>.
/// </summary>
public static class IntegrationStatuses
{
    public const string NotApplicable = "not-applicable";
    /// <summary>
    /// Every attributed commit the card shows is provably reachable from the
    /// PUBLISHED integration branch (<c>origin/&lt;branch&gt;</c>, or the local
    /// branch in a repository that has no origin mirror at all).
    /// </summary>
    public const string Integrated = "integrated";

    /// <summary>
    /// Every attributed commit is in the local integration-branch graph, but not
    /// (yet) reachable from the pushed remote branch (AGT-2849). A merge that
    /// only a local or worktree ref can see is not integrated: a restart, a
    /// rollback, or a blocked push can still take it away, and no other machine
    /// can see it. The card says so instead of claiming the delivery landed.
    /// </summary>
    public const string MergedLocally = "merged-locally";

    /// <summary>Some — but not all — of the attributed commits the card shows are in develop; the rest have not landed yet.</summary>
    public const string Partial = "partial";

    /// <summary>The task has integrable work that is not (yet) in develop.</summary>
    public const string Pending = "pending";

    /// <summary>
    /// The deferred merge-into-develop step recorded a conflict / error (the
    /// work was NOT merged), or the merge succeeded locally but the deferred
    /// push to origin did not (<c>AcceptedIntegrationFailureCodes.IntegrationPushBlocked</c>,
    /// AGT-2688) - either way the attributed commits are not reachable from
    /// origin/develop yet and this must not be read as plain <see cref="Pending"/>.
    /// </summary>
    public const string ConflictSkipped = "conflict-skipped";

    /// <summary>The card has no delivery ref and no attributed commit - nothing to integrate.</summary>
    public const string NoBranch = "no-branch";

    public static readonly string[] All =
        [Integrated, NotApplicable, MergedLocally, Partial, Pending, ConflictSkipped, NoBranch];

    /// <summary>
    /// Persisted recovery marker stamped while transactional acceptance is
    /// integrating or after integration returned the card to Human Review.
    /// Tag ids allow only
    /// <c>[a-z0-9-]</c>; the former call-site literal <c>integration:pending</c>
    /// was therefore normalized to this value by <c>SetJobTags</c>. Durable audit
    /// marker: audits list it and clear it once the computed target-branch status
    /// becomes integrated. It is not rendered as a status chip.
    /// </summary>
    public const string PendingTag = "integrationpending";

    /// <summary>
    /// Matches the persisted tag and the pre-normalization spelling that can
    /// still occur in hand-authored fixtures or legacy task JSON.
    /// </summary>
    public static bool IsPendingTag(string? tag)
        => string.Equals(tag, PendingTag, StringComparison.OrdinalIgnoreCase)
           || string.Equals(tag, "integration:pending", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the delivery is present in the integration branch graph, whether
    /// or not the push has published it yet. This is the merge-completion
    /// question: acceptance, the acceptance rail, and integration recovery ask it
    /// because the origin push is a separate, backstopped step and re-running the
    /// merge cannot advance it. Use <see cref="Integrated"/> itself wherever the
    /// claim is that the delivery has actually landed for everyone.
    /// </summary>
    public static bool IsMerged(string? status)
        => string.Equals(status, Integrated, StringComparison.Ordinal)
           || string.Equals(status, MergedLocally, StringComparison.Ordinal);

    /// <summary>
    /// True when the card carries integrable work that is not (fully) published
    /// on the integration branch: partial, pending, conflict, or merged only in
    /// the local graph.
    /// </summary>
    public static bool IsNotIntegrated(string? status)
        => string.Equals(status, Partial, StringComparison.Ordinal)
           || string.Equals(status, Pending, StringComparison.Ordinal)
           || string.Equals(status, MergedLocally, StringComparison.Ordinal)
           || string.Equals(status, ConflictSkipped, StringComparison.Ordinal);

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return NoBranch;
        var v = value.Trim();
        foreach (var s in All)
            if (string.Equals(s, v, StringComparison.OrdinalIgnoreCase)) return s;
        return NoBranch;
    }
}
