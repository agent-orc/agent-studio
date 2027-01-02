using AgentStudio.CliHosting.RuntimeAssets;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using AgentStudio.Pipeline;
using ProjectPreparationPaths = AgentStudio.TaskServer.Contracts.ProjectPreparationPaths;
using ProjectTestSelectionPolicy = AgentStudio.TaskServer.Contracts.ProjectTestSelectionPolicy;
using ProjectDefinitionReader = AgentStudio.TaskServer.Contracts.ProjectDefinitionReader;

namespace AgentStudio.Git;

public record GitFileChange(string Status, string Path, int Added, int Removed);

public record GitStatusResult(
    bool IsRepo,
    string? Branch,
    int FilesChanged,
    int TotalAdded,
    int TotalRemoved,
    List<GitFileChange> Files,
    string? Error,
    bool IsWorktree = false);

public record GitCommitResult(bool Success, string? Sha, string? Error, CommitGateResult? Gate = null);
public record GitPushResult(bool Success, string Sha, string Status, string? Error)
{
    public string? RuntimeCompatibilityReceipt { get; init; }
    public string? RuntimeCompatibilityDetail { get; init; }
}
public record GitDiffLookupResult(bool Success, string Diff, string? Error);
public record GitWorkerCommitCleanupResult(bool Success, string Status, string? Error);

/// <summary>BD-2: one commit of a revision range with its tree and full message.</summary>
public sealed record RevisionDetail(string Sha, string Tree, string Message);

public enum IntegrationBranchSyncOutcome
{
    UpToDate,
    FastForwarded,
    RemoteAhead,
    LocalAhead,
    NoRemote,
    Diverged,
    Error,
}

/// <summary>
/// Outcome of an integration branch sync. <paramref name="LaneCommits"/> lists
/// the classified unpublished lane commits when the lane diverged from origin:
/// the dropped ones after a restart, the blocking ones on a stall (AGT-3215).
/// </summary>
public record IntegrationBranchSyncResult(
    IntegrationBranchSyncOutcome Outcome,
    string? Error = null,
    IReadOnlyList<LaneCommitClassification>? LaneCommits = null)
{
    internal bool GitTimedOut { get; init; }

    public bool Success => Outcome is not (
        IntegrationBranchSyncOutcome.Diverged
        or IntegrationBranchSyncOutcome.Error);
}

public enum PublishedDeliveryContainment { Contained, Missing, Unavailable }

/// <summary>
/// Result of <see cref="GitService.ReleaseIntegrationBranchToCheckout"/>: what
/// happened to the developer checkout's local branch, with the SHAs the
/// decision was made on.
/// </summary>
public sealed record DeveloperCheckoutRelease(
    DeveloperCheckoutReleaseAction? Action,
    string? LocalTip,
    string? OriginTip,
    string? Error)
{
    public bool Success => Error is null;

    public static DeveloperCheckoutRelease Failed(string error) => new(null, null, null, error);
}

/// <summary>Read-only checkout state and the result of an explicit sync request.</summary>
public sealed record DeveloperCheckoutSyncResult(
    string Status,
    string Checkout,
    string Branch,
    string? LocalSha,
    string? PublishedSha,
    int Behind,
    IReadOnlyList<string> DirtyFiles,
    string? LockFile,
    string? Reason)
{
    public bool Synced => Status is "up-to-date" or "fast-forwarded";
}

/// <summary>
/// Result of a single-file content lookup that backs the git-pane's
/// rendered md/html preview (AGT-2008). <paramref name="Content"/> is the
/// UTF-8 text of the file at the requested ref (working tree or commit);
/// <paramref name="IsBinary"/> flags a NUL-containing blob so the UI can
/// decline to render it as text instead of splattering control bytes.
/// </summary>
public record GitFileContentResult(bool Success, string Content, bool IsBinary, string? Error);

/// <summary>
/// File contents read at one revision, keyed by the requested path. A
/// <c>null</c> content is a path the revision does not contain.
/// <see cref="Failure"/> is set when the read failed as a whole.
/// </summary>
public sealed record RevisionFiles(
    IReadOnlyDictionary<string, string?> Files,
    string? Failure = null)
{
    public static RevisionFiles Failed(string reason)
        => new(new Dictionary<string, string?>(StringComparer.Ordinal), reason);
}

/// <summary>
/// ADR-0052: result of a worktree / integration primitive
/// (<see cref="GitService.WorktreeAdd"/>, <see cref="GitService.WorktreeRemove"/>,
/// <see cref="GitService.RebaseOnto"/>, <see cref="GitService.ContinueRebase"/>,
/// <see cref="GitService.MergeFastForward"/>).
/// <paramref name="Path"/> is the worktree path for add; null otherwise.
/// </summary>
public record GitWorktreeResult(
    bool Success,
    string? Path,
    string? Error,
    IReadOnlyList<string>? ConflictedFiles = null);

/// <summary>
/// Outcome of the deferred, operator-triggered merge of a task branch into the
/// integration branch (<see cref="GitService.MergeBranchIntoIntegration"/>),
/// behind the "Merge into Develop" post-step. Distinguishes the cases the
/// runner has to surface honestly in the pipeline view.
/// </summary>
public enum MergeIntoIntegrationOutcome
{
    /// <summary>A real merge commit was just created on the integration branch.</summary>
    Merged,
    /// <summary>
    /// The delivery was behind the current integration tip, replayed cleanly in
    /// an isolated worktree, and then merged. No content resolution was authored.
    /// </summary>
    MergedAfterRebase,
    /// <summary>The task branch was already contained in the integration branch; no-op.</summary>
    AlreadyMerged,
    /// <summary>
    /// No delivery branch exists, but every attributed commit for this
    /// repository is already reachable from the target branch.
    /// </summary>
    AlreadyOnIntegrationBranch,
    /// <summary>No <c>task/&lt;id&gt;</c> branch exists (e.g. a sequential run); nothing to merge.</summary>
    NoTaskBranch,
    /// <summary>The configured pull-request strategy deliberately left the delivery ref for external review.</summary>
    PushedForReview,
    /// <summary>The merge hit a conflict. It was aborted (tree left clean) and the conflicted files are reported, not swallowed.</summary>
    Conflict,
    /// <summary>
    /// The merge itself succeeded but the pre-develop build gate found the MERGE
    /// RESULT red, so the integration branch was rolled back to its exact
    /// pre-merge tip and nothing was pushed. The delivery is not integrated and
    /// needs a steer round - never silently "delivered".
    /// </summary>
    GateFailed,
    /// <summary>
    /// The merge itself succeeded but the pre-develop build gate failed before
    /// verification could reach test discovery (a bundler/toolchain crash, e.g.
    /// vite's case-insensitive-FS probe on a poisoned dependency cache). The
    /// integration branch was rolled back the same as <see cref="GateFailed"/>,
    /// but this is never a product failure: it must not surface as a card
    /// conflict and must not spend a rebase-recovery steer round (CAC-18).
    /// </summary>
    GateEnvironmentFailure,
    /// <summary>A precondition failed (dirty tree, missing branch, checkout failure) or git errored.</summary>
    Error,
    /// <summary>
    /// Direct and mechanical merge paths could not preserve an unambiguous
    /// delivery, and the fallback rebase could not produce a one-to-one commit
    /// mapping. The caller must start a bounded agent steer round instead of
    /// leaving this as a terminal integration refusal.
    /// </summary>
    AgentRoundRequired,
    /// <summary>An active quarantine holds the delivery; queue again without a repair round.</summary>
    BlockedFailingArea,
    RuntimeCatalogWaiting,
    RuntimeCatalogTimedOut,
}

public static class MergeIntoIntegrationOutcomePolicy
{
    public static bool IsFreshMerge(this MergeIntoIntegrationOutcome outcome)
        => outcome is MergeIntoIntegrationOutcome.Merged
            or MergeIntoIntegrationOutcome.MergedAfterRebase;

    public static bool IsSuccessfulIntegration(this MergeIntoIntegrationOutcome outcome)
        => outcome.IsFreshMerge() || outcome.IsAlreadyContained();

    /// <summary>
    /// The branch already carried the delivery; this call created no merge. The
    /// runner completes such an outcome only on gate evidence for the exact
    /// tree (AGT-3002, <see cref="IntegrationVerificationPolicy"/>).
    /// </summary>
    public static bool IsAlreadyContained(this MergeIntoIntegrationOutcome outcome)
        => outcome is MergeIntoIntegrationOutcome.AlreadyMerged
            or MergeIntoIntegrationOutcome.AlreadyOnIntegrationBranch;
}

/// <summary>
/// One commit object rewritten by a conflict-free mechanical rebase. The old
/// SHA remains historical attribution and points to the replacement SHA.
/// </summary>
public sealed record RebasedCommitReplacement(string OriginalSha, string RebasedSha);

/// <summary>
/// Conflict-free replay in a disposable detached worktree without moving a
/// canonical ref. <see cref="Route"/> says how the member reached the candidate;
/// <see cref="Failure"/> classifies a member that did not.
/// </summary>
public sealed record BatchReplayResult(
    bool Success, string? TipSha, IReadOnlyList<RebasedCommitReplacement> Replacements,
    IReadOnlyList<string> ConflictedFiles, string? Error,
    BatchReplayRoute Route = BatchReplayRoute.Identity,
    BatchReplayFailure Failure = BatchReplayFailure.None)
{
    public static BatchReplayResult Unattributable(
        string error, BatchReplayRoute route = BatchReplayRoute.Identity)
        => new(false, null, [], [], error, route, BatchReplayFailure.Unattributable);

    public static BatchReplayResult Infrastructure(string error)
        => new(false, null, [], [], error, Failure: BatchReplayFailure.Infrastructure);

    public static BatchReplayResult Conflict(IReadOnlyList<string> files, string error, BatchReplayRoute route)
        => new(false, null, [], files, error, route, BatchReplayFailure.Conflict);

    /// <summary>
    /// AGT-3968: add/add hunks the merge route resolved by keeping both sides.
    /// Empty for an ordinary replay.
    /// </summary>
    public IReadOnlyList<UnionResolvedHunk> UnionResolvedHunks { get; init; } = [];
}
public sealed record BatchCandidateRefResult(bool Success, string? Error);

/// <summary>
/// Result of <see cref="GitService.MergeBranchIntoIntegration"/>. On
/// <see cref="MergeIntoIntegrationOutcome.Conflict"/> the working tree is left
/// clean (the merge is aborted) and <see cref="ConflictedFiles"/> names the
/// files so the conflict is visible rather than silent.
/// </summary>
public record MergeIntoIntegrationResult(
    MergeIntoIntegrationOutcome Outcome,
    string? MergedSha,
    string? Error,
    IReadOnlyList<string> ConflictedFiles,
    IReadOnlyList<RebasedCommitReplacement> RebasedCommits,
    string? PreviousIntegrationSha)
{
    public IReadOnlyList<string> EvidenceShas { get; init; } = [];
    public bool ConflictsResolved { get; init; }
    public IntegrationConflictReport? ConflictReport { get; init; }
    public string? AutomaticRecoveryDetail { get; init; }
    public int? AutomaticRecoveryBudgetUsed { get; init; }
    public int? AutomaticRecoveryBudgetLimit { get; init; }

    /// <summary>
    /// A required post-integration step that could not complete, named with
    /// its cause (for example the concept Dossier placement). The Human Review
    /// park reason shows this instead of the bare integration outcome.
    /// </summary>
    public string? PostStepParkReason { get; init; }

    /// <summary>
    /// AGT-3103: the integration-branch SHA that proved the delivery already
    /// contained. Set only for a no-op integration, which the lane completes
    /// without a gate run and without a push.
    /// </summary>
    public string? ContainmentSha { get; init; }

    /// <summary>
    /// AGT-3103: a no-op integration completed, but no gate evidence names a
    /// tree that carries the delivery (integrated-unverified). Acceptance must
    /// not complete the card on this result alone.
    /// </summary>
    public bool VerificationPending { get; init; }

    /// <summary>AGT-3434: the merge gate ran its suite on this merge result.</summary>
    public bool GateExecuted { get; init; }

    /// <summary>
    /// AGT-3811: why no merge gate ran on this fresh merge, in owner wording.
    /// Null when a gate ran or the merge was not the lane's own.
    /// </summary>
    public string? GateSkipReason { get; init; }

    /// <summary>
    /// AGT-3434: the merge gate stood on the per-task batch fallback verdict for
    /// the same tree on the same integration tip and ran no suite.
    /// </summary>
    public bool GateVerdictReused { get; init; }

    /// <summary>
    /// Typed cause of an <see cref="MergeIntoIntegrationOutcome.Error"/> result
    /// (<see cref="AcceptedIntegrationFailureCodes"/>). Every Error names one, so
    /// the log line, the pipeline step, and the card projection agree on why the
    /// delivery was not integrated instead of reading "Error" (AGT-2995).
    /// </summary>
    public string? FailureCode { get; init; }

    public static MergeIntoIntegrationResult Of(MergeIntoIntegrationOutcome outcome, string? mergedSha = null, string? error = null)
        => new(
            outcome,
            mergedSha,
            error,
            Array.Empty<string>(),
            Array.Empty<RebasedCommitReplacement>(),
            null);

    /// <summary>An <see cref="MergeIntoIntegrationOutcome.Error"/> that names its typed failure code.</summary>
    public static MergeIntoIntegrationResult Failed(string failureCode, string? error, string? mergedSha = null)
        => Of(MergeIntoIntegrationOutcome.Error, mergedSha, error) with { FailureCode = failureCode };

    public static MergeIntoIntegrationResult Conflicted(IReadOnlyList<string> conflictedFiles, string? error)
        => new(
            MergeIntoIntegrationOutcome.Conflict,
            null,
            error,
            conflictedFiles,
            Array.Empty<RebasedCommitReplacement>(),
            null);

    public static MergeIntoIntegrationResult MergedAfterRebase(
        string mergedSha,
        string previousIntegrationSha,
        IReadOnlyList<RebasedCommitReplacement> replacements)
        => new(
            MergeIntoIntegrationOutcome.MergedAfterRebase,
            mergedSha,
            null,
            Array.Empty<string>(),
            replacements,
            previousIntegrationSha);

    public static MergeIntoIntegrationResult RequiresAgentRound(
        IReadOnlyList<string> conflictedFiles,
        string error,
        IntegrationConflictReport? conflictReport = null)
        => new(
            MergeIntoIntegrationOutcome.AgentRoundRequired,
            null,
            error,
            conflictedFiles,
            Array.Empty<RebasedCommitReplacement>(),
            null)
        {
            ConflictReport = conflictReport,
        };
}

/// <summary>
/// One commit in a per-run commit lookup. The numbers are derived from
/// <c>git log --shortstat</c> so we never have to re-run a diff to render
/// "12 files, +200 / -50". Returned by
/// <see cref="GitService.GetCommitsBetween"/>.
/// </summary>
public record GitCommitInfo(
    string Sha,
    string ShortSha,
    DateTime AuthorDateUtc,
    string Author,
    string Subject,
    int FilesChanged,
    int Added,
    int Removed,
    string? Body = null,
    bool IsMerge = false)
{
    public IReadOnlyList<string> ParentShas { get; init; } = [];
}

public sealed record RemoteDeliveryCommitRange(
    bool Success,
    string? IntegrationBranch,
    string? MergeBaseSha,
    string? TipSha,
    IReadOnlyList<GitCommitInfo> Commits,
    string? Warning,
    /// <summary>
    /// AGT-2220: why the inspection failed, so callers can separate "the
    /// repository contradicts this delivery" (never stamp) from "we could not
    /// look" (record honestly, do not upgrade to proof).
    /// </summary>
    DeliveryVerificationStatus Verification = DeliveryVerificationStatus.NotVerifiable)
{
    /// <summary>True when the repository actively contradicts the claimed delivery.</summary>
    public bool IsDisproved =>
        Verification is DeliveryVerificationStatus.ShaMismatch
            or DeliveryVerificationStatus.BaseNotAncestor
            or DeliveryVerificationStatus.RefMissing
            or DeliveryVerificationStatus.CommitMissing;
}

/// <summary>
/// A curated <c>merge(KEY)</c> / <c>merge-recut(KEY)</c> integration commit.
/// The committer timestamp lets evidence consumers reject a merge that predates
/// the card's current attributed commit.
/// </summary>
public record GitIntegrationMerge(string Sha, DateTime CommittedAtUtc);

public record GenerateMessageResult(string? Message, string? Error, string? SuspiciousReason = null);

/// <summary>
/// The most-recent commit that touched a single file under a directory walk.
/// Backs the wiki dashboard's "recent edits" list (page / author / when),
/// derived from git history rather than any app-internal edit log so the
/// author + timestamp are ground truth. Returned by
/// <see cref="GitService.GetRecentEditsUnderPath"/>, newest first, one entry
/// per distinct path.
/// </summary>
public record GitRecentFileEdit(
    string RepoRelPath,
    string Sha,
    string ShortSha,
    DateTime AuthorDateUtc,
    string Author,
    string Subject);

/// <summary>
/// The per-doc git provenance the wiki history panel renders, folded into one
/// record so a single HEAD-keyed cache entry covers both reads (see
/// <see cref="GitService.GetWikiDocGitInfoCached"/>): the file's commit history
/// (newest first) and the model name that last touched it (from the latest
/// commit's <c>Co-authored-by</c> trailer, or null for a hand-authored commit).
/// </summary>
public record WikiDocGitInfo(List<GitCommitInfo> Commits, string? Model);

/// <summary>A cached, read-only materialization of docs/ at one git ref.</summary>
public record WikiBranchSnapshot(string Ref, string Sha, string ShortSha, string RootPath, string? Error)
{
    public bool Success => Error == null;
}

/// <summary>
/// Per-commit enrichment for the deterministic commit-attribution step: the
/// full commit body (<c>%B</c>, scanned for <c>Co-Authored-By:</c> trailers
/// so an agent co-author is detected even when the operator is the author),
/// whether the commit is a merge (&gt;1 parent), and its author timestamp.
/// </summary>
public record CommitMeta(string Body, bool IsMerge, DateTime AuthorDateUtc);

public record GitProjectSummary(
    string ProjectName,
    string RootPath,
    string? RepositoryPath,
    bool IsRepo,
    string? Branch,
    int FilesChanged,
    int TotalAdded,
    int TotalRemoved);

/// <summary>
/// One checkout of the project repository as reported by
/// <c>git worktree list --porcelain</c>. The primary checkout
/// (<see cref="IsPrimary"/>) is the repository root itself; additional
/// entries are the ADR-0052 per-task worktrees living on disk. Backs the
/// Project Hub Git View "where each checkout lives" surface, so the
/// concrete on-disk <see cref="Path"/> is always included.
/// </summary>
public record GitWorktreeEntry(
    string Path,
    string? Branch,
    string? HeadSha,
    string? HeadShortSha,
    bool IsPrimary,
    bool IsDetached,
    bool IsBare,
    GitTaskBadge? Task = null);

/// <summary>
/// One logical branch in the Project Hub Git View inventory. It folds matching
/// local and <c>origin/*</c> refs into one row while retaining their individual
/// presence flags. <see cref="Category"/>
/// is a coarse classification (<c>main</c> / <c>develop</c> / <c>feature</c> /
/// <c>task</c> / <c>runner</c> / <c>other</c>) the frontend groups the branch
/// tree by, so the operator can see at a glance what is integration, feature,
/// task, or runner state. <see cref="WorktreePath"/> is non-null when the branch
/// is currently checked out in one of the <see cref="GitWorktreeEntry"/> folders.
/// </summary>
public record GitBranchEntry(
    string Name,
    string Category,
    string? TipSha,
    string? TipShortSha,
    bool IsCurrent,
    string? Upstream,
    int Ahead,
    int Behind,
    string? LastCommitSubject,
    DateTime? LastCommitAtUtc,
    string? WorktreePath,
    bool IsLocal = true,
    bool HasRemote = false,
    string? RemoteTipSha = null,
    IReadOnlyList<GitTaskBadge>? Tasks = null);

/// <summary>A task card associated with a branch, worktree, or commit.</summary>
public sealed record GitTaskBadge(
    string TaskKey,
    string Key,
    string Title,
    string Lane,
    string? RunId = null);

/// <summary>A ref decoration attached to one commit in the graph.</summary>
public sealed record GitCommitRef(string Name, string Kind, bool IsRemote);

/// <summary>
/// The shared develop/main commit-presence verdict projected onto a graph row.
/// </summary>
public sealed record GitCommitPresence(
    bool InIntegration,
    bool InRelease,
    string IntegrationBranch,
    string ReleaseBranch);

/// <summary>A running application surface whose immutable build SHA is known.</summary>
public sealed record GitDeploymentMarker(string Target, string Sha, string ShortSha);

/// <summary>
/// One topologically ordered commit row. Parents are included so the frontend
/// can draw graph lanes without another git call.
/// </summary>
public sealed record GitGraphCommit
{
    public string Sha { get; init; } = "";
    public string ShortSha { get; init; } = "";
    public IReadOnlyList<string> ParentShas { get; init; } = [];
    public DateTime AuthorDateUtc { get; init; }
    public string Author { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Body { get; init; } = "";
    public string Committer { get; init; } = "";
    public DateTime CommitterDateUtc { get; init; }
    public int FilesChanged { get; init; }
    public int Added { get; init; }
    public int Removed { get; init; }
    public IReadOnlyList<GitCommitRef> Refs { get; init; } = [];
    public IReadOnlyList<GitTaskBadge> Tasks { get; init; } = [];
    public GitCommitPresence? Presence { get; init; }
    public IReadOnlyList<GitDeploymentMarker> Deployments { get; init; } = [];
}

/// <summary>A bounded page of the all-ref commit graph.</summary>
public sealed record GitHistoryPage(
    int Offset,
    int PageSize,
    int? NextOffset,
    bool HasMore,
    IReadOnlyList<GitGraphCommit> Commits);

/// <summary>
/// One currently owned task checkout. Remote leases may not have a path visible
/// to Studio, so <see cref="WorktreePath"/> is optional.
/// </summary>
public sealed record GitActiveCheckout(
    GitTaskBadge Task,
    string? Branch,
    string? HeadSha,
    string Location,
    string Runner,
    string? WorktreePath,
    DateTime? ActiveSince);

/// <summary>
/// Per-ref result of a batched remote delete push
/// (<see cref="GitService.DeleteRemoteBranchesAtTip"/>).
/// </summary>
public record GitRemoteRefDeleteOutcome(string Branch, bool Deleted, string? Error);

/// <summary>
/// One ref as emitted by <c>git for-each-ref</c>, used by the Git-Management
/// cleanup analysis (<see cref="GitCleanupService"/>) to enumerate local
/// <c>task/*</c> heads, <c>origin/task/*</c> remote-tracking refs, and the
/// operational <c>refs/backups/*</c> safety net. <see cref="FullName"/> is the
/// fully-qualified ref (e.g. <c>refs/backups/2026-07-09</c>) used for deletion
/// via <c>update-ref -d</c>; <see cref="ShortName"/> is git's abbreviated form
/// (e.g. <c>task/42</c>, <c>origin/task/42</c>) used for merge-base checks.
/// </summary>
public record GitRefLine(
    string FullName,
    string ShortName,
    string Sha,
    string ShortSha,
    DateTimeOffset? CommittedAtUtc = null);

/// <summary>
/// A curated publisher commit found on the integration line. The task key is
/// parsed from the canonical <c>merge(KEY): ...</c> or
/// <c>merge-recut(KEY): ...</c> subject.
/// </summary>
public record GitIntegrationMergeCommit(
    string TaskKey,
    string Sha,
    string ShortSha,
    DateTime CommittedAtUtc,
    string Publisher,
    string Subject);

/// <summary>
/// Read-only branch + worktree + first graph-page inventory for a single
/// project, returned by <see cref="GitService.GetProjectInventory"/> and
/// surfaced on the Project Hub Git View. Deliberately project-scoped: it
/// answers "what branches and checkouts does THIS project's repository have,
/// and how are its refs connected", never a global git-client view. Carries an
/// <see cref="Error"/> (with <see cref="IsRepo"/> false) when the project has
/// no configured repository or the folder is not a git working tree, so the
/// frontend can render a clean empty/error state.
/// </summary>
public record GitProjectInventory(
    string ProjectName,
    string? RepositoryPath,
    bool IsRepo,
    string? CurrentBranch,
    List<GitWorktreeEntry> Worktrees,
    List<GitBranchEntry> Branches,
    List<GitCommitInfo> RecentCommits,
    string? Error,
    GitHistoryPage? History = null,
    IReadOnlyList<GitActiveCheckout>? ActiveCheckouts = null,
    IReadOnlyList<GitDeploymentMarker>? Deployments = null,
    DateTimeOffset? ComputedAt = null,
    /// <summary>
    /// True while this snapshot has never been computed, or a background
    /// refresh is currently queued or in flight for it (AGT-2726). The
    /// request path never waits on this - it is surfaced so the frontend can
    /// show "updating" next to the <see cref="ComputedAt"/> stamp.
    /// </summary>
    bool Stale = false);

/// <summary>The branch names of <c>GET /api/git/inventory?view=branches</c>, for a branch picker (AGT-5641).</summary>
public sealed record GitBranchNamesResponse(IReadOnlyList<GitBranchName> Branches)
{
    public static GitBranchNamesResponse From(GitProjectInventory inventory)
        => new(inventory.Branches.Select(branch => new GitBranchName(branch.Name, branch.Upstream)).ToArray());
}

public sealed record GitBranchName(string Name, string? Upstream);

/// <summary>
/// Repository hygiene snapshot used by the project header badge and the
/// review/completed job-detail strip. Answers: is the working tree dirty,
/// how many files are staged / unstaged / untracked, what is the current
/// branch and upstream, how far ahead/behind are we, and what was the last
/// recorded commit. When called with a job context, also reports whether
/// the job carries a platform-owned commit stamp and whether accepted task
/// work appears uncommitted ("dirty after accept").
/// <para>
/// Cached server-side per project for ~3 seconds: the fields are deliberately
/// cheap to recompute, but a polling UI should still avoid forking N git
/// processes per render.
/// </para>
/// </summary>
public record GitHygieneStatus
{
    public string ProjectName { get; init; } = "";
    public string? RepoRoot { get; init; }
    public bool IsRepo { get; init; }
    public string? Branch { get; init; }
    public string? Upstream { get; init; }
    public int Ahead { get; init; }
    public int Behind { get; init; }
    public bool HasUpstream { get; init; }
    public bool IsDirty { get; init; }
    public int StagedCount { get; init; }
    public int UnstagedCount { get; init; }
    public int UntrackedCount { get; init; }
    public string? LastCommitSha { get; init; }
    public string? LastCommitShortSha { get; init; }
    public string? LastCommitSubject { get; init; }
    public DateTime? LastCommitAtUtc { get; init; }
    /// <summary>
    /// Job context, populated only when <see cref="GitService.GetJobHygiene"/>
    /// is the entry point. Null for project-only queries.
    /// </summary>
    public TaskHygieneContext? Job { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// Read-only repository identity for a Project URL preview. Unlike project
/// hygiene, this snapshot is resolved from the preview command's effective
/// working directory, so a URL configured for a nested or separate checkout
/// reports the branch and HEAD that its process actually uses.
/// </summary>
public record PreviewRepositoryContext
{
    public string ProjectName { get; init; } = "";
    public string? RepositoryName { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? RepoRoot { get; init; }
    public bool IsRepo { get; init; }
    public string? Branch { get; init; }
    public string? HeadSha { get; init; }
    public string? HeadShortSha { get; init; }
    public string? ComparisonRef { get; init; }
    public string? ComparisonKind { get; init; }
    public int Ahead { get; init; }
    public int Behind { get; init; }
    public bool IsDirty { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// Per-job hygiene overlay. Scope is intentionally narrow: it answers
/// task-scoped questions only - did the platform stamp a commit on
/// this job (<see cref="TaskInfoCommitPresent"/>), and does this task
/// (only when active) look like its accepted work was left
/// uncommitted (<see cref="AcceptedTaskUncommitted"/>)? Repo-level
/// signals (ahead of upstream, push pending, branch behind, untracked
/// files in the repo root) live on the project-level
/// <see cref="GitHygieneStatus"/> fields and are surfaced on a
/// project-scoped UI surface, never on a per-task detail page.
/// </summary>
public record TaskHygieneContext(
    string JobId,
    string State,
    bool TaskInfoCommitPresent,
    string? StampedCommitSha,
    bool AcceptedTaskUncommitted);

/// <summary>
/// Thin wrapper around git CLI for the per-task Git view. Operates on the
/// project's configured repository path, not on the job folder.
/// </summary>
public partial class GitService : IApiBudgetedCache
{
    private readonly ILogger<GitService> _logger;
    private readonly TaskScannerService _scanner;
    private readonly IConfiguration _config;
    private readonly RuntimePromptService _prompts;
    private readonly AdHocUsageRecorder? _usage;
    private readonly CliOneShotRegistry? _oneShotRegistry;
    private readonly ProjectRegistry _registry;
    private readonly CommitCandidateGate _commitGate;
    private readonly ProjectSettingsService? _projectSettings;
    private readonly GitRefLockJanitor? _lockJanitor;
    private readonly StudioCommitIdentity _studioCommitIdentity;
    private readonly GitCommandRunner _commands;

    /// <summary>
    /// Runs one attempt of an integration fetch. The catch-up retry, ref-lock
    /// retry and remote gate stay in <see cref="FetchWithCatchUpBudget"/>; this
    /// delegate only replaces the attempt and defaults to the command runner.
    /// </summary>
    internal Func<ProcessStartInfo, TimeSpan, CancellationToken, GitProcessResult> IntegrationFetchForTesting { get; set; }
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> IntegrationRemoteGates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _checkoutLagStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _fastForwardedCheckouts = new(StringComparer.OrdinalIgnoreCase);

    public GitService(
        ILogger<GitService> logger,
        TaskScannerService scanner,
        IConfiguration config,
        RuntimePromptService? prompts = null,
        AdHocUsageRecorder? usage = null,
        ProjectRegistry? registry = null,
        IEnumerable<ICommitCandidateScanner>? commitCandidateScanners = null,
        ProjectSettingsService? projectSettings = null,
        GitRefLockJanitor? lockJanitor = null,
        CliOneShotRegistry? oneShotRegistry = null, AgentStudio.Dispatch.DispatchStore? dispatchStore = null,
        RuntimeAssetPublication? runtimeAssetPublication = null,
        TimeProvider? timeProvider = null)
        : this(GitProcessBoundaryTransport.Instance, logger, scanner, config, prompts, usage, registry,
            commitCandidateScanners, projectSettings, lockJanitor, oneShotRegistry, dispatchStore,
            runtimeAssetPublication, timeProvider)
    {
    }

    /// <summary>
    /// Builds the service on an explicit Git command transport. Tests pass a
    /// scripted transport (GitServiceTestBuilder); production uses
    /// <see cref="GitProcessBoundaryTransport"/>. <paramref name="timeProvider"/>
    /// is the clock of the read caches and the checkout check; tests pass a fake
    /// clock to expire them.
    /// </summary>
    internal GitService(
        IGitCommandTransport commandTransport,
        ILogger<GitService> logger,
        TaskScannerService scanner,
        IConfiguration config,
        RuntimePromptService? prompts = null,
        AdHocUsageRecorder? usage = null,
        ProjectRegistry? registry = null,
        IEnumerable<ICommitCandidateScanner>? commitCandidateScanners = null,
        ProjectSettingsService? projectSettings = null,
        GitRefLockJanitor? lockJanitor = null,
        CliOneShotRegistry? oneShotRegistry = null, AgentStudio.Dispatch.DispatchStore? dispatchStore = null,
        RuntimeAssetPublication? runtimeAssetPublication = null,
        TimeProvider? timeProvider = null)
    {
        // Reads run on their own runner. Every command of the facade itself
        // passes InvalidateReadsAfterWrite, so a write through GitService drops
        // the short-lived reads it may have changed (AGT-4853 slice git-read).
        _integrityClock = timeProvider ?? TimeProvider.System;
        _readCache = new GitReadCache(ApiCacheBudgets.From(config), _integrityClock);
        _commands = new GitCommandRunner(config, commandTransport, InvalidateReadsAfterWrite);
        IntegrationFetchForTesting = (start, timeout, ct) => _commands.Run(start, stdin: null, timeout, ct);
        _logger = logger;
        _scanner = scanner;
        _config = config;
        _dispatchConflicts = dispatchStore ?? new AgentStudio.Dispatch.DispatchStore(config);
        _prompts = prompts ?? new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        _usage = usage;
        _oneShotRegistry = oneShotRegistry;
        _registry = registry ?? new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        _commitGate = new CommitCandidateGate(logger, commitCandidateScanners);
        _projectSettings = projectSettings;
        _lockJanitor = lockJanitor;
        _studioCommitIdentity = StudioCommitIdentity.From(config);
        _reader = new GitRepositoryReader(
            new GitCommandRunner(config, commandTransport), _readCache, scanner, _registry, projectSettings, logger);
        _runtimeAssetPublication = runtimeAssetPublication ?? new RuntimeAssetPublication(null, string.Empty,
            _ => throw new InvalidDataException("The deployed reader cohort is unavailable."), typeof(GitService).Assembly);
        // Give the ambient git-spawn telemetry a logger for out-of-scope
        // slow-spawn warnings (the per-request rollup uses its own logger).
        GitProcessTelemetry.Logger ??= logger;
    }

    public string? RepositoryWriteLockReason(string repoRoot, string branch)
    {
        foreach (var relative in new[] { "index.lock", $"refs/heads/{branch}.lock" })
        {
            var (raw, error, code) = RunGitArgs(repoRoot, "rev-parse", "--git-path", relative);
            if (code != 0) return $"Repository lock status could not be read: {error.Trim()}";
            var path = Path.GetFullPath(raw.Trim(), repoRoot);
            if (File.Exists(path)) return $"Repository lock exists: {path}";
        }
        return null;
    }

    /// <summary>
    /// Commits the working tree with a fixed <c>crash-recovery</c> author tag.
    /// Used by <see cref="AgentStudio.Runner.CrashRecoveryService"/>
    /// to rescue uncommitted work that survived a backend crash; the distinctive
    /// author makes the commit easy to find in <c>git log</c> later (ADR-0020).
    /// Returns a clean <c>"Nothing to commit"</c> result when the tree is empty;
    /// callers treat that as success-with-info.
    /// </summary>
    public GitCommitResult CrashRecoveryCommit(
        string projectName,
        string repoRoot,
        string message,
        IReadOnlyCollection<string>? pathspecs = null,
        string? taskId = null,
        string? runnerId = null)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitCommitResult(false, null, $"Repo root missing: {repoRoot}");
        var gate = InspectCommitCandidates(
            "crash-recovery", projectName, repoRoot, taskId, runnerId, pathspecs,
            requireTaskWorktree: false, expectedBranch: null, explicitlyReviewed: true,
            requireExplicitPaths: pathspecs is not { Count: > 0 });
        return CommitBoundManifest(repoRoot, message, gate,
            author: "Crash Recovery <crash-recovery@agent-taskboard>");
    }

    /// <summary>
    /// Platform-owned landing commit for a per-task worktree run. Same add-all +
    /// fixed-body mechanics as <see cref="CrashRecoveryCommit"/>, but it does NOT
    /// stamp the <c>Crash Recovery</c> author: the regular completion path must
    /// land under the configured git identity so a normal landing is
    /// distinguishable from a genuine boot-time orphan rescue.
    ///
    /// <para>
    /// Reusing <see cref="CrashRecoveryCommit"/> here was the root cause of every
    /// landing showing <c>author='Crash Recovery'</c> once Always-Worktree routed
    /// all runs through <c>ProjectRunner.IntegrateWorktreeRunAsync</c>: the
    /// recovery author is the exception net's marker and must never appear on a
    /// regular landing. The <see cref="WorktreeRunCommitTrailer"/> still lives in
    /// the body, so the per-task history reconstruction (ASS-1712) is unaffected.
    /// </para>
    /// Returns a clean <c>"Nothing to commit"</c> result when the tree is empty;
    /// callers treat that as success-with-info.
    /// </summary>
    public GitCommitResult WorktreeRunCommit(
        string projectName,
        string repoRoot,
        string message,
        string? taskId = null,
        string? runnerId = null,
        string? expectedBranch = null)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitCommitResult(false, null, $"Repo root missing: {repoRoot}");
        var gate = InspectCommitCandidates(
            "worktree-run", projectName, repoRoot, taskId ?? projectName, runnerId, null,
            requireTaskWorktree: true, expectedBranch, explicitlyReviewed: false);
        return CommitBoundManifest(repoRoot, message, gate);
    }

    public GitCommitResult Commit(string jobId, string? watchPath, string message,
        IReadOnlyCollection<string>? pathspecs = null)
    {
        if (string.IsNullOrWhiteSpace(message))
            return new GitCommitResult(false, null, "Commit message is required.");

        var configured = ResolveRepoRoot(jobId, watchPath);
        if (configured == null) return new GitCommitResult(false, null, "Could not resolve repo root.");
        var root = ResolveGitToplevel(configured);
        if (root == null) return new GitCommitResult(false, null, $"Not a git repository: {configured}");

        var task = _scanner.FindJob(jobId, watchPath);
        var gate = InspectCommitCandidates(
            "manual-or-auto", task?.ProjectName ?? jobId, root, jobId,
            task?.Runner?.RunnerId, pathspecs, requireTaskWorktree: false,
            expectedBranch: null, explicitlyReviewed: false,
            requireExplicitPaths: pathspecs is not { Count: > 0 });
        return CommitBoundManifest(root, message, gate);
    }

    /// <summary>
    /// AGT-2828 operator action: commit the candidates the commit candidate gate
    /// previously withheld, after a person reviewed them on the card.
    ///
    /// <para>Boundary validation (task, run location, a recorded withheld set),
    /// then a fresh inspection carrying <c>explicitlyReviewed</c>, then the same
    /// manifest-bound commit every other path uses. Explicit review clears the
    /// unresolved WARNINGS that withheld the files; it never clears a block, so
    /// secret material and an escaping path stay refused no matter who asks.</para>
    /// </summary>
    public GitCommitResult CommitWithheldCandidates(
        string jobId,
        string? watchPath,
        string? message = null,
        IReadOnlyCollection<string>? paths = null)
    {
        var task = _scanner.FindJob(jobId, watchPath);
        if (task == null) return new GitCommitResult(false, null, $"Job '{jobId}' not found.");

        var recorded = WithheldCommitCandidateStore.TryRead(task.FolderPath, _logger);
        var expected = paths is { Count: > 0 }
            ? paths
            : recorded?.Candidates.Select(candidate => candidate.Path).ToArray();
        if (expected is not { Count: > 0 })
            return new GitCommitResult(false, null, "No withheld commit candidates are recorded for this task.");

        // The gate ran in the task's own worktree, so the review must commit
        // there too; the shared main checkout holds a sibling run's tree.
        var location = ResolveRunLocation(jobId, watchPath);
        if (location == null)
            return new GitCommitResult(false, null, "Job not found or project has no RootPath configured.");
        if (location.Root == null)
            return new GitCommitResult(false, null, $"Not a git repository: {location.Configured}");

        var gate = InspectCommitCandidates(
            "operator-withheld-review",
            string.IsNullOrWhiteSpace(task.ProjectName) ? jobId : task.ProjectName,
            location.Root, jobId,
            task.Runner?.RunnerId, expected, requireTaskWorktree: false,
            expectedBranch: null, explicitlyReviewed: true);

        var text = string.IsNullOrWhiteSpace(message)
            ? $"chore(evidence): commit {expected.Count} candidate(s) withheld by the commit gate"
                + $"\n\n{WorktreeRunCommitTrailer(jobId)}"
            : message!;
        var result = CommitBoundManifest(location.Root, text, gate);

        // Keep the marker honest: a full commit clears it, a reviewed subset
        // leaves exactly what is still waiting, a refusal leaves it untouched.
        WithheldCommitCandidateStore.Persist(
            task.FolderPath,
            result.Success
                ? WithheldCommitCandidatePolicy.Remaining(recorded, result.Gate?.IncludedPaths)
                : recorded,
            _logger);
        return result;
    }

    private CommitGateResult InspectCommitCandidates(
        string operation,
        string projectId,
        string repoRoot,
        string? taskId,
        string? runnerId,
        IReadOnlyCollection<string>? expectedPaths,
        bool requireTaskWorktree,
        string? expectedBranch,
        bool explicitlyReviewed,
        bool requireExplicitPaths = false)
    {
        string? evidenceDirectory = null;
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            try
            {
                var task = _scanner.FindJob(taskId);
                if (!string.IsNullOrWhiteSpace(task?.FolderPath))
                    evidenceDirectory = Path.Combine(task.FolderPath, "results");
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Commit gate could not resolve evidence folder for {TaskId}", taskId);
            }
        }

        var gate = _commitGate.Inspect(new CommitGateRequest(
            operation, projectId, repoRoot, taskId, runnerId, expectedPaths,
            requireTaskWorktree, expectedBranch, explicitlyReviewed, evidenceDirectory,
            requireExplicitPaths, ResolveEvidenceAssetPaths(projectId)));
        _logger.LogInformation(
            "Commit candidate gate {Decision} for {Operation} project={Project} task={TaskId} runner={RunnerId} candidates={Candidates} included={Included} findings={Findings} evidence={Evidence}",
            gate.Decision, operation, projectId, taskId ?? "<none>", runnerId ?? "<none>",
            gate.Candidates.Count, gate.IncludedPaths.Count, gate.Findings.Count,
            gate.EvidencePath ?? "<unavailable>");
        return gate;
    }

    /// <summary>
    /// AGT-2828: the project's declared evidence-asset paths, or an empty set
    /// when the project declared none. Fails closed on purpose - a project that
    /// declares nothing admits no binary without review, exactly as before.
    /// </summary>
    private IReadOnlyCollection<string> ResolveEvidenceAssetPaths(string projectId)
    {
        if (_projectSettings is null || string.IsNullOrWhiteSpace(projectId)) return [];
        try
        {
            return EvidenceAssetPolicy.NormalizeDeclaredPaths(_projectSettings.Get(projectId).EvidenceAssetPaths);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Commit gate could not resolve evidence-asset paths for {Project}", projectId);
            return [];
        }
    }

    private GitCommitResult CommitBoundManifest(
        string repoRoot,
        string message,
        CommitGateResult gate,
        string? author = null)
    {
        if (gate.Candidates.Count == 0)
            return new GitCommitResult(false, null, "Nothing to commit. Working tree is clean.", gate);
        if (!gate.CanCommit)
        {
            var codes = string.Join(", ", gate.Findings.Select(f => f.Code).Distinct(StringComparer.Ordinal));
            return new GitCommitResult(false, null,
                $"Commit candidate gate {gate.Decision}: {codes}.", gate);
        }
        if (!_commitGate.TryPrepareBoundIndex(gate, out var boundIndex, out var stageError)
            || boundIndex == null)
            return new GitCommitResult(false, null, stageError, gate);

        using (boundIndex)
        {
            var environment = new Dictionary<string, string?>
            {
                ["GIT_INDEX_FILE"] = boundIndex.FilePath
            };
            if (!string.IsNullOrWhiteSpace(author))
            {
                var match = Regex.Match(author, @"^(?<name>.+?)\s*<(?<email>[^<>]+)>$");
                if (!match.Success)
                    return new GitCommitResult(false, null, "Invalid platform commit author.", gate);
                environment["GIT_AUTHOR_NAME"] = match.Groups["name"].Value.Trim();
                environment["GIT_AUTHOR_EMAIL"] = match.Groups["email"].Value.Trim();
            }

            var (parent, parentErr, parentCode) = RunGitArgs(repoRoot, "rev-parse", "HEAD");
            if (parentCode != 0)
                return new GitCommitResult(false, null, parentErr.Trim(), gate);

            var (tree, treeErr, treeCode) = RunGitArgs(
                repoRoot, ["write-tree"], stdin: null, environment: environment);
            if (treeCode != 0)
                return new GitCommitResult(false, null, treeErr.Trim(), gate);

            var boundMessage = WithCommitCoAuthor(repoRoot, AppendCommitGateProvenance(message, gate),
                environment.GetValueOrDefault("GIT_AUTHOR_EMAIL"), environment);
            var (sha, commitErr, commitCode) = RunGitArgs(
                repoRoot, ["commit-tree", tree.Trim(), "-p", parent.Trim(), "-F", "-"],
                stdin: boundMessage, environment: environment);
            if (commitCode != 0)
                return new GitCommitResult(false, null, commitErr.Trim(), gate);

            // Compare-and-swap the branch tip so a concurrent commit cannot be
            // overwritten after candidate inspection.
            var (_, updateErr, updateCode) = RunGitArgs(
                repoRoot, "update-ref", "HEAD", sha.Trim(), parent.Trim());
            if (updateCode != 0)
                return new GitCommitResult(false, null,
                    $"Branch changed after candidate inspection: {updateErr.Trim()}", gate);

            // Keep the user's real index coherent with the new HEAD for only
            // the committed paths. Concurrent working-tree edits remain dirty,
            // and unrelated staged entries remain untouched.
            var resetArgs = new List<string> { "reset", "-q", "HEAD", "--" };
            resetArgs.AddRange(gate.IncludedPaths);
            RunGitArgs(repoRoot, resetArgs.ToArray());

            return new GitCommitResult(true, sha.Trim(), null, gate);
        }
    }

    private static string AppendCommitGateProvenance(string message, CommitGateResult gate)
    {
        var sb = new StringBuilder(message.TrimEnd());
        sb.AppendLine().AppendLine();
        if (!string.IsNullOrWhiteSpace(gate.Provenance.TaskId))
            sb.Append("Task-Id: ").AppendLine(gate.Provenance.TaskId);
        if (!string.IsNullOrWhiteSpace(gate.Provenance.RunnerId))
            sb.Append("Runner-Id: ").AppendLine(gate.Provenance.RunnerId);
        sb.Append("Commit-Gate: ").Append(gate.Decision)
            .Append(" (candidates=").Append(gate.Candidates.Count)
            .Append(", included=").Append(gate.IncludedPaths.Count).AppendLine(")");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Sends the inspected candidate manifest and working-tree diff summary to
    /// Codex gpt-5.4-mini for additive semantic review and commit-message text.
    /// <para>
    /// Beyond the diff, the prompt is anchored on the task's stated intent so
    /// the resulting subject line reflects *why* the change is being recorded,
    /// not just *what* the diff touches: we pass the task title, the first
    /// paragraph of <c>prompt.md</c>, and the most recent extension prompt
    /// (<c>prompt-N.md</c>, written by Extend mode). When any of those are
    /// unavailable we pass an empty string and let the template fall through
    /// to a diff-only summary so legacy jobs without titles or extensions
    /// still produce a useful message.
    /// </para>
    /// </summary>
    public async Task<GenerateMessageResult> GenerateCommitMessageAsync(
        string jobId, string? watchPath, CancellationToken ct = default,
        IReadOnlyCollection<string>? pathspecs = null,
        CommitGateResult? gate = null)
    {
        var configured = ResolveRepoRoot(jobId, watchPath);
        if (configured == null) return new GenerateMessageResult(null, "Could not resolve repo root.");
        var root = ResolveGitToplevel(configured);
        if (root == null) return new GenerateMessageResult(null, $"Not a git repository: {configured}");

        // Scope the diff to the task's own paths when the caller supplies them
        // (scoped auto-commit) so the generated subject describes only this
        // task's work, never foreign dirty changes sharing the checkout.
        var (diff, _, code) = pathspecs is { Count: > 0 }
            ? RunGitArgs(root, new[] { "diff", "HEAD", "--" }.Concat(pathspecs).ToArray())
            : RunGit(root, "diff HEAD");
        if (code != 0 || string.IsNullOrWhiteSpace(diff))
            return new GenerateMessageResult(null, "No diff against HEAD. Nothing to summarise.");

        // Bound the prompt size. Codex handles plenty but huge diffs
        // just waste latency for a commit message.
        if (diff.Length > 60_000) diff = diff[..60_000] + "\n[truncated]";

        var intent = ReadTaskIntent(jobId, watchPath);
        const string model = PipelineStepModelDefaults.SupportModel;
        const string thinking = PipelineStepModelDefaults.SupportThinkingLevel;
        var prompt = _prompts.Render(RuntimePromptService.CommitMessage,
            new Dictionary<string, string?>
            {
                ["diff"] = diff,
                ["diff_summary"] = BuildDiffSummary(root, pathspecs),
                ["candidate_manifest"] = gate == null
                    ? "Candidate manifest unavailable. Deterministic enforcement still runs before staging."
                    : JsonSerializer.Serialize(gate.Candidates.Select(c => new
                    {
                        c.Path, c.Status, c.Size, c.Sha256, c.Binary, c.Included, c.ExclusionReason
                    })),
                ["task_title"] = intent.Title,
                ["task_prompt_first_paragraph"] = intent.PromptFirstParagraph,
                ["last_user_continue"] = intent.LastUserContinue
            },
            new PromptCallContext(Step: "commit-message", Model: model));

        if (!SecurityProfiles.IsLocal(_config))
        {
            var oneShot = _oneShotRegistry?.Get(CliTypes.Codex);
            if (oneShot is null)
                return new GenerateMessageResult(null, "Remote commit-message reviewer is unavailable.");
            var result = await oneShot.RunAsync(new CliOneShotRequest(CliTypes.Codex, model, prompt)
            {
                Timeout = TimeSpan.FromSeconds(60),
                Source = AdHocUsageSources.CommitMessage,
                ThinkingLevel = thinking,
                StepId = "commit-message",
                JobId = jobId,
            }, ct);
            if (!result.Ok) return new GenerateMessageResult(null, result.Error);
            var (message, concern) = ParseCommitReview(result.ParsedText);
            if (!string.IsNullOrWhiteSpace(concern))
                return new GenerateMessageResult(null,
                    "Codex semantic reviewer reported a suspicious or unrelated candidate.", concern);
            return string.IsNullOrWhiteSpace(message)
                ? new GenerateMessageResult(null, "codex returned an empty message or omitted the required sentinel.")
                : new GenerateMessageResult(message, null);
        }
        var codexPath = _config["CodexCli:Path"] ?? "codex";

        var psi = new ProcessStartInfo
        {
            FileName = GenericCliExecutionService.ResolveExecutable(codexPath),
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = System.Text.Encoding.UTF8,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        foreach (var arg in new[] { "exec", "--experimental-json", "--sandbox", "read-only", "-m", model, "-c", $"model_reasoning_effort=\"{thinking}\"", "-" })
            psi.ArgumentList.Add(arg);

        var sw = Stopwatch.StartNew();
        try
        {
            using var p = HostCliSpawnGuard.Start(psi, !SecurityProfiles.IsLocal(_config), CliTypes.Codex)!;
            await p.StandardInput.WriteAsync(prompt.AsMemory(), ct);
            p.StandardInput.Close();
            var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = p.StandardError.ReadToEndAsync(ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            await p.WaitForExitAsync(cts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            sw.Stop();
            if (p.ExitCode != 0)
            {
                AdHocClaudeInvoker.Record(_usage, AdHocUsageSources.CommitMessage, model, null, sw.ElapsedMilliseconds, ok: false, cliType: CliTypes.Codex, jobId: jobId, thinkingLevel: thinking);
                return new GenerateMessageResult(null, $"codex exited {p.ExitCode}: {stderr.Trim()}");
            }

            var text = ParseCodexAgentMessage(stdout);
            AdHocClaudeInvoker.Record(_usage, AdHocUsageSources.CommitMessage, model, null, sw.ElapsedMilliseconds, ok: true, cliType: CliTypes.Codex, jobId: jobId, thinkingLevel: thinking);

            var (msg, suspicious) = ParseCommitReview(text);
            if (!string.IsNullOrWhiteSpace(suspicious))
                return new GenerateMessageResult(null, "Codex semantic reviewer reported a suspicious or unrelated candidate.", suspicious);
            if (string.IsNullOrWhiteSpace(msg))
                return new GenerateMessageResult(null, "codex returned an empty message or omitted the required sentinel.");
            return new GenerateMessageResult(msg, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to invoke Codex for commit message review");
            return new GenerateMessageResult(null, ex.Message);
        }
    }

    private string BuildDiffSummary(string root, IReadOnlyCollection<string>? pathspecs)
    {
        var args = new List<string> { "diff", "HEAD", "--stat", "--summary", "--" };
        if (pathspecs is { Count: > 0 }) args.AddRange(pathspecs);
        var (summary, _, code) = RunGitArgs(root, args.ToArray());
        return code == 0 ? summary.Trim() : "Diff summary unavailable.";
    }

    internal static string ParseCodexAgentMessage(string stdout)
    {
        string? finalReply = null;
        foreach (var line in stdout.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.TryGetProperty("type", out var type) && type.GetString() == "item.completed"
                    && root.TryGetProperty("item", out var item)
                    && item.TryGetProperty("type", out var itemType) && itemType.GetString() == "agent_message"
                    && item.TryGetProperty("text", out var text) && !string.IsNullOrWhiteSpace(text.GetString()))
                    finalReply = text.GetString();
            }
            catch (JsonException ex)
            {
                // Non-JSON diagnostics are ignored; exit status remains authoritative.
                SilentCatch.Note(ex, "Commit-message Codex output contained a non-JSON diagnostic line.");
            }
        }
        // Codex may emit progress agent_message items before its final answer.
        // Only the final agent message owns the strict COMMIT_REVIEW sentinel;
        // concatenating progress text in front of it makes a valid review look
        // malformed and silently drops the additive semantic gate.
        return finalReply ?? "";
    }

    private static (string? Message, string? SuspiciousReason) ParseCommitReview(string raw)
    {
        var clean = SanitizeCommitMessage(raw);
        var lines = clean.Split('\n');
        if (lines.Length == 0) return (null, null);
        if (string.Equals(lines[0].Trim(), "COMMIT_REVIEW: ALLOW", StringComparison.Ordinal))
            return (string.Join("\n", lines.Skip(1)).Trim(), null);
        const string suspiciousPrefix = "COMMIT_REVIEW: SUSPICIOUS ";
        if (lines[0].StartsWith(suspiciousPrefix, StringComparison.Ordinal))
            return (null, lines[0][suspiciousPrefix.Length..].Trim());
        return (null, null);
    }

    /// <summary>
    /// Convenience used by the auto-commit hook on the progress→review move:
    /// generates a Conventional Commit message via Haiku and commits in one
    /// go. Returns the commit result and the message that was used so the
    /// caller can persist it on the job.
    /// </summary>
    public async Task<(GitCommitResult Result, string Message)> AutoCommitAsync(
        string jobId, string? watchPath, CancellationToken ct = default,
        IReadOnlyCollection<string>? pathspecs = null)
    {
        var statusBefore = GetStatus(jobId, watchPath);
        if (!statusBefore.IsRepo)
            return (new GitCommitResult(false, null, statusBefore.Error ?? "Not a git repo"), "");
        if (statusBefore.FilesChanged == 0)
            return (new GitCommitResult(false, null, "Nothing to commit. Working tree is clean."), "");

        var root = ResolveRepoRootForWatchPath(watchPath);
        if (root == null)
            return (new GitCommitResult(false, null, "Could not resolve repo root."), "");
        var task = _scanner.FindJob(jobId, watchPath);
        var gate = InspectCommitCandidates(
            "auto-commit", task?.ProjectName ?? jobId, root, jobId,
            task?.Runner?.RunnerId, pathspecs, requireTaskWorktree: false,
            expectedBranch: null, explicitlyReviewed: false,
            requireExplicitPaths: pathspecs is not { Count: > 0 });
        if (!gate.CanCommit)
            return (new GitCommitResult(false, null,
                $"Commit candidate gate {gate.Decision}: {string.Join(", ", gate.Findings.Select(f => f.Code).Distinct())}.", gate), "");

        // The deterministic fallback count reflects the manifest that can
        // actually commit, never the larger dirty tree.
        var fileCount = gate.IncludedPaths.Count;

        var msg = await GenerateCommitMessageAsync(jobId, watchPath, ct, gate.IncludedPaths, gate);
        if (!string.IsNullOrWhiteSpace(msg.SuspiciousReason))
        {
            gate = AddSemanticGateFinding(gate, msg.SuspiciousReason);
            return (new GitCommitResult(false, null,
                "Commit semantic review reported a suspicious or unrelated candidate; review the gate evidence.", gate), "");
        }
        var message = msg.Message;
        if (string.IsNullOrWhiteSpace(message))
        {
            // Fall back to a deterministic message so an LLM hiccup does not block the auto-commit.
            message = $"chore: snapshot for review ({fileCount} file{(fileCount == 1 ? "" : "s")} changed)";
        }
        var result = CommitBoundManifest(root, message, gate);
        return (result, message);
    }

    private static CommitGateResult AddSemanticGateFinding(CommitGateResult gate, string reason)
    {
        // The reason is model-authored metadata only. The prompt forbids secret
        // bodies and the deterministic gate never supplies detected values.
        var reasonBytes = Encoding.UTF8.GetBytes(reason);
        var containsSecret = new BuiltInCommitCandidateScanner()
            .Scan("", ".", reasonBytes, binary: false).Count > 0;
        var safeReason = containsSecret
            ? "Codex reported a possible secret; the model explanation was redacted."
            : reason.Length > 500 ? reason[..500] : reason;
        var findings = gate.Findings.Concat([
            new CommitGateFinding("semantic-suspicious", CommitGateSeverities.Warning, ".",
                safeReason, "codex-gpt-5.4-mini")
        ]).ToArray();
        var updated = gate with { Decision = CommitGateDecisions.Warn, CanCommit = false, Findings = findings };
        if (!string.IsNullOrWhiteSpace(updated.EvidencePath))
        {
            try
            {
                File.WriteAllText(updated.EvidencePath,
                    JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true }));
                var evidenceDirectory = Path.GetDirectoryName(updated.EvidencePath)!;
                var operation = Regex.Replace(updated.Provenance.Operation, "[^A-Za-z0-9_.-]", "-");
                var historyPath = Path.Combine(evidenceDirectory,
                    $"commit-candidate-gate-{updated.Provenance.InspectedAtUtc:yyyyMMddTHHmmssfffZ}-{operation}.json");
                File.WriteAllText(historyPath,
                    JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                // Commit remains blocked even when best-effort evidence refresh fails.
                SilentCatch.Note(ex, "Commit semantic-review evidence refresh failed.");
            }
        }
        return updated;
    }

    public Task<GitPushResult> PushShaAsync(string sha, string? watchPath, CancellationToken ct = default, string targetBranch = "main")
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult(new GitPushResult(false, sha, "cancelled", "Push cancelled."));

        if (!IsLikelyShaOrRef(sha))
            return Task.FromResult(new GitPushResult(false, sha, "invalid-sha", "Invalid SHA."));

        if (!IsLikelyBranchName(targetBranch))
            return Task.FromResult(new GitPushResult(false, sha, "invalid-branch", $"Invalid target branch '{targetBranch}'."));

        var root = ResolveRepoRootForWatchPath(watchPath);
        if (root == null)
            return Task.FromResult(new GitPushResult(false, sha, "repo-missing", "Could not resolve repo root."));

        var (_, existsErr, existsCode) = RunGit(root, $"cat-file -e {sha}^{{commit}}");
        if (existsCode != 0)
            return Task.FromResult(new GitPushResult(false, sha, "missing-sha", existsErr.Trim()));

        var (_, fetchErr, fetchCode) = RunGitArgs(root, ct, "fetch", "origin", targetBranch);
        if (fetchCode != 0 && ct.IsCancellationRequested)
            return Task.FromResult(new GitPushResult(false, sha, "cancelled", fetchErr.Trim()));

        var (_, remoteErr, remoteCode) = RunGitArgs(root, "rev-parse", "--verify", $"origin/{targetBranch}");
        if (remoteCode == 0)
        {
            var (_, ancestorErr, ancestorCode) = RunGitArgs(root, "merge-base", "--is-ancestor", sha, $"origin/{targetBranch}");
            if (ancestorCode == 0)
                return Task.FromResult(new GitPushResult(true, sha, "already-remote", null));
            if (ancestorCode != 1)
                _logger.LogInformation("Auto-push ancestor check for {Sha} against {Branch} returned {Code}: {Error}", sha, targetBranch, ancestorCode, ancestorErr.Trim());
        }
        else
        {
            _logger.LogInformation("Auto-push did not find origin/{Branch} before pushing {Sha}: {Error}", targetBranch, sha, remoteErr.Trim());
        }

        if (targetBranch is ("develop" or "main") && PlatformPublicationRepository(root) is not null)
            return Task.FromResult(new GitPushResult(false, sha, "platform-push-required",
                "Protected branches require gated platform publication."));

        var lineageFailure = ValidateDirectMainAdvance(root, sha, targetBranch, ct);
        if (lineageFailure is not null)
            return Task.FromResult(lineageFailure);

        var (pushOut, pushErr, pushCode) = RunGitArgs(
            root, ct, "push", "origin", $"{sha}:refs/heads/{targetBranch}");
        if (pushCode == 0)
            return Task.FromResult(new GitPushResult(true, sha, "pushed", null));
        if (ct.IsCancellationRequested)
            return Task.FromResult(new GitPushResult(false, sha, "cancelled", pushErr.Trim()));

        var err = string.IsNullOrWhiteSpace(pushErr) ? pushOut.Trim() : pushErr.Trim();
        var status = err.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase)
            || err.Contains("fetch first", StringComparison.OrdinalIgnoreCase)
            || err.Contains("rejected", StringComparison.OrdinalIgnoreCase)
                ? "remote-rejected"
                : "failed";
        return Task.FromResult(new GitPushResult(false, sha, status, err));
    }

    private GitPushResult? ValidateDirectMainAdvance(
        string repoRoot,
        string sha,
        string targetBranch,
        CancellationToken ct)
    {
        if (!string.Equals(targetBranch, "main", StringComparison.OrdinalIgnoreCase))
            return null;

        var (_, localDevelopError, localDevelopCode) = RunGitArgs(
            repoRoot,
            "rev-parse",
            "--verify",
            "refs/heads/develop");
        if (localDevelopCode is not 0 and not 1 and not 128)
        {
            return new GitPushResult(
                false,
                sha,
                "lineage-check-failed",
                $"Could not inspect the local develop line: {localDevelopError.Trim()}");
        }

        var (remoteDevelop, remoteDevelopError, remoteDevelopCode) = RunGitArgs(
            repoRoot,
            ct,
            "ls-remote",
            "--exit-code",
            "--heads",
            "origin",
            "refs/heads/develop");
        if (ct.IsCancellationRequested)
            return new GitPushResult(false, sha, "cancelled", "Push cancelled.");
        if (remoteDevelopCode is not 0 and not 2)
        {
            return new GitPushResult(
                false,
                sha,
                "lineage-check-failed",
                $"Could not inspect origin/develop before advancing main: {remoteDevelopError.Trim()}");
        }

        var localDevelopAvailable = localDevelopCode == 0;
        var publishedDevelopTip = remoteDevelopCode == 0
            ? remoteDevelop.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
            : null;
        var (candidateTip, candidateError, candidateCode) = RunGitArgs(
            repoRoot,
            "rev-parse",
            $"{sha}^{{commit}}");
        if (candidateCode != 0)
        {
            return new GitPushResult(
                false,
                sha,
                "lineage-check-failed",
                $"Could not resolve the candidate before advancing main: {candidateError.Trim()}");
        }

        var decision = ImmediateIntegrationLineagePolicy.DecideDirectMainAdvance(
            targetBranch,
            developAvailable: localDevelopAvailable || publishedDevelopTip is not null,
            candidateIsPublishedDevelopTip: publishedDevelopTip is not null
                && string.Equals(candidateTip.Trim(), publishedDevelopTip, StringComparison.OrdinalIgnoreCase));
        return decision.Mode == ImmediateMainAdvanceMode.Allowed
            ? null
            : new GitPushResult(false, sha, "lineage-blocked", decision.Reason);
    }

    public async Task<GitPushResult> PushShaWithRetryAsync(
        string sha,
        string? watchPath,
        CancellationToken ct = default,
        string targetBranch = "main",
        int attempts = 3,
        TimeSpan? retryDelay = null)
    {
        attempts = Math.Max(1, attempts);
        var delay = retryDelay ?? TimeSpan.FromSeconds(1);
        GitPushResult? last = null;

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            if (ct.IsCancellationRequested)
                return new GitPushResult(false, sha, "cancelled", "Push cancelled.");

            last = await PushShaAsync(sha, watchPath, ct, targetBranch);
            if (last.Success || !IsRetryablePushStatus(last.Status) || attempt == attempts
                || LacksOrigin(watchPath))
                return last;

            _logger.LogWarning(
                "Push of {Sha} to origin/{Branch} failed with {Status}; retrying attempt {Attempt}/{Attempts}: {Error}",
                sha,
                targetBranch,
                last.Status,
                attempt + 1,
                attempts,
                last.Error ?? "<no error>");
            if (delay > TimeSpan.Zero)
            {
                try { await Task.Delay(delay, ct); }
                catch (TaskCanceledException)
                {
                    return new GitPushResult(false, sha, "cancelled", "Push cancelled.");
                }
            }
        }

        return last ?? new GitPushResult(false, sha, "failed", "Push did not run.");
    }

    /// <summary>
    /// Pushes the integration branch itself (e.g. <c>develop</c>) to
    /// <c>origin</c> so an accepted merge lands on the remote, not only in the
    /// local checkout (AGT-1999). Companion to <see cref="PushShaAsync"/> - that
    /// one pushes a completed task's commit SHA to a target branch; this one
    /// pushes the local integration branch ref by name after
    /// <see cref="MergeBranchIntoIntegration"/> has folded the task branch into
    /// it. Only verified fast-forwards are eligible for the exact-target lease.
    /// A diverged remote returns <c>remote-rejected</c>. Status values mirror <see cref="PushShaAsync"/>:
    /// <c>pushed</c> / <c>already-remote</c> / <c>remote-rejected</c> /
    /// <c>failed</c>, plus <c>no-remote</c> (no <c>origin</c> configured -
    /// a local-only project, treated as a benign skip, not a failure) and
    /// <c>missing-branch</c> (the integration branch does not exist locally).
    /// <para>
    /// <paramref name="approvedSha"/> pins the exact object that is pushed. The
    /// caller passes the merge result its gate approved, so a merge that landed
    /// on the branch after the approval can never ride along to origin; the
    /// branch tip is only used by legacy callers without an approval SHA; the
    /// durable restart backstop supplies the recorded approval. An approved SHA
    /// that is missing or not contained in the integration line is a fail-closed <c>missing-sha</c> / <c>sha-not-on-branch</c>.
    /// </para>
    /// <para>
    /// The integration line is the Studio lane (<see cref="IntegrationLaneRef"/>)
    /// once one exists, so the push publishes what the gate approved without the
    /// local branch ever having carried it (AGT-2996). A repository that has not
    /// integrated on a lane yet pushes from its local branch as before.
    /// </para>
    /// </summary>
    public Task<GitPushResult> PushIntegrationBranchAsync(
        string repoRoot,
        string branch,
        CancellationToken ct = default,
        string? approvedSha = null,
        string? expectedOrigin = null,
        string? candidateParent = null,
        string? deliveryTaskKey = null,
        string? deliveryWatchPath = null,
        string? deliveryAttempt = null)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult(new GitPushResult(false, string.Empty, "cancelled", "Push cancelled."));

        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return Task.FromResult(new GitPushResult(false, string.Empty, "repo-missing", "Could not resolve repo root."));

        if (!IsLikelyBranchName(branch))
            return Task.FromResult(new GitPushResult(false, string.Empty, "invalid-branch", $"Invalid integration branch '{branch}'."));

        // Resolve the integration line tip for reporting / the ancestor short-circuit.
        var line = IntegrationLineRef(repoRoot, branch);
        var lineRef = string.Equals(line, branch, StringComparison.Ordinal) ? $"refs/heads/{branch}" : line;
        var (headRaw, headErr, headCode) = RunGitArgs(repoRoot, "rev-parse", "--verify", lineRef);
        if (headCode != 0)
            return Task.FromResult(new GitPushResult(false, string.Empty, "missing-branch", headErr.Trim()));
        var sha = headRaw.Trim();

        // The pushed object is the exact SHA the gate approved, not whatever the
        // branch points at when this deferred push finally runs: the gate window
        // is minutes long, and a later, not-yet-gated merge can have moved the tip
        // on in the meantime. Pushing the tip would carry that ungated merge
        // result to origin under the approval of a different card.
        if (!string.IsNullOrWhiteSpace(approvedSha))
        {
            var candidate = approvedSha!.Trim();
            if (!IsLikelyShaOrRef(candidate))
                return Task.FromResult(new GitPushResult(false, string.Empty, "invalid-sha", $"Invalid approved SHA '{candidate}'."));
            var (approvedRaw, approvedErr, approvedCode) =
                RunGitArgs(repoRoot, "rev-parse", "--verify", $"{candidate}^{{commit}}");
            if (approvedCode != 0)
                return Task.FromResult(new GitPushResult(false, string.Empty, "missing-sha", approvedErr.Trim()));
            var approved = approvedRaw.Trim();
            // Fail closed rather than push an object the line does not contain:
            // that would advance origin/<branch> to something the integration
            // line never carried (e.g. after a gate rollback).
            var detachedCandidate = candidateParent is not null
                && string.Equals(sha, candidateParent, StringComparison.OrdinalIgnoreCase)
                && string.Equals(GetFirstParent(repoRoot, approved), candidateParent, StringComparison.OrdinalIgnoreCase);
            if (candidateParent is not null && !detachedCandidate)
                return Task.FromResult(new GitPushResult(false, approved, "candidate-base-moved",
                    "The local integration lane no longer matches the stacked candidate's first parent."));
            var (_, _, containedCode) = detachedCandidate
                ? (string.Empty, string.Empty, 0)
                : RunGitArgs(repoRoot, "merge-base", "--is-ancestor", approved, lineRef);
            // AGT-3695: a lane that stayed on the merge its document-key amend
            // replaced follows the approved amend instead of refusing it.
            if (containedCode != 0 && AdoptDocumentKeyAmend(repoRoot, branch, approved))
                containedCode = 0;
            if (containedCode != 0)
            {
                return Task.FromResult(new GitPushResult(
                    false,
                    approved,
                    "sha-not-on-branch",
                    $"The approved merge result {approved} is not contained in local {branch}; refusing to push it."));
            }
            sha = approved;
        }

        // A project without an origin remote is a local-only checkout; there is
        // nothing to push. Treat as a benign skip so the step is not flagged as
        // a failure.
        if (!HasRemote(repoRoot, "origin"))
            return Task.FromResult(new GitPushResult(true, sha, "no-remote", null));

        using var remoteGate = EnterIntegrationRemoteGate(repoRoot, ct);
        var fetchRef = expectedOrigin is null ? branch : $"+refs/heads/{branch}:refs/remotes/origin/{branch}";
        var (_, fetchErr, fetchCode) = RunGitArgs(repoRoot, ct, "fetch", "origin", fetchRef);
        if (fetchCode != 0 && ct.IsCancellationRequested)
            return Task.FromResult(new GitPushResult(false, sha, "cancelled", fetchErr.Trim()));
        if (fetchCode != 0 && (expectedOrigin is not null || candidateParent is not null))
            return Task.FromResult(new GitPushResult(false, sha, "failed", fetchErr.Trim()));

        var refName = $"refs/heads/{branch}";
        var (remote, lookupError, lookupCode) = RunGitArgs(repoRoot, ct, "ls-remote", "--heads", "origin", refName);
        if (lookupCode != 0)
            return Task.FromResult(new GitPushResult(false, sha, ct.IsCancellationRequested ? "cancelled" : "failed",
                lookupError.Trim()));
        var target = string.IsNullOrWhiteSpace(remote) ? null : remote.Split('\t')[0].Trim();
        if (target is not null && IsAncestor(repoRoot, sha, target))
            return ConfirmPublication("already-remote");
        if (expectedOrigin is not null
            && !string.Equals(target, expectedOrigin, StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(new GitPushResult(false, sha, "remote-rejected",
                "The integration branch changed on origin after the gate was dispatched."));

        if (candidateParent is not null
            && !string.Equals(target, candidateParent, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new GitPushResult(false, sha, "candidate-base-moved",
                "The published branch no longer matches the stacked candidate's first parent."));
        }

        if (target is not null && !IsAncestor(repoRoot, target, sha))
            return Task.FromResult(new GitPushResult(false, sha, "remote-rejected",
                "The candidate does not descend from the remote integration tip."));

        var compatibility = VerifyRuntimeAssetPublicationAsync(repoRoot, branch, target, sha, ct)
            .GetAwaiter().GetResult();
        if (!compatibility.Allowed)
            return Task.FromResult(new GitPushResult(false, sha, compatibility.Status, compatibility.Detail)
            {
                RuntimeCompatibilityDetail = compatibility.Detail,
            });

        // An explicit lease is a compare-and-swap on the target used by the receipt.
        // An ancestry check above ensures this remains a fast-forward.
        var (pushOut, pushErr, pushCode) = PushGatedIntegration(
            repoRoot, branch, target, sha, ct, !string.IsNullOrWhiteSpace(approvedSha), () => deliveryTaskKey is null
                ? []
                : [new GatedDeliveryRange(sha, deliveryTaskKey, deliveryWatchPath, deliveryAttempt)]);
        if (pushCode == 0)
        {
            // A push by object ID does not advance origin/<branch> in every Git
            // configuration (notably when origin uses url.insteadOf). The
            // integration verdict reads that ref, so publish the exact SHA
            // locally before the caller resumes the card.
            if (!RecordPushedIntegrationTip(repoRoot, branch, sha))
            {
                // The remote already accepted this commit. Refresh on this write
                // path once before deciding whether the push can be recorded as
                // complete; a stale tracking ref would misreport integration.
                var (_, fetchAfterPushError, fetchAfterPushCode) =
                    RunGitArgs(repoRoot, ct, "fetch", "origin", branch);
                if (fetchAfterPushCode != 0 || !RecordPushedIntegrationTip(repoRoot, branch, sha))
                {
                    return Task.FromResult(new GitPushResult(false, sha, "failed",
                        $"Origin accepted the integration push, but origin/{branch} could not be refreshed: {fetchAfterPushError.Trim()}"));
                }
            }
            return ConfirmPublication("pushed", compatibility.Receipt);
        }
        if (ct.IsCancellationRequested)
            return Task.FromResult(new GitPushResult(false, sha, "cancelled", pushErr.Trim()));

        var err = string.IsNullOrWhiteSpace(pushErr) ? pushOut.Trim() : pushErr.Trim();
        var status = pushCode switch
        {
            42 => "ci-review-required",
            43 => "platform-push-required",
            _ => err.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase)
                || err.Contains("stale info", StringComparison.OrdinalIgnoreCase)
                || err.Contains("fetch first", StringComparison.OrdinalIgnoreCase)
                || err.Contains("rejected", StringComparison.OrdinalIgnoreCase)
                ? "remote-rejected"
                : "failed",
        };
        if (candidateParent is not null && status == "remote-rejected")
        {
            var (_, _, refreshed) = RunGitArgs(repoRoot, ct, "fetch", "origin", branch);
            var updated = refreshed == 0 ? GetBranchTip(repoRoot, $"refs/remotes/origin/{branch}") : null;
            if (updated is not null && !string.Equals(updated, candidateParent, StringComparison.OrdinalIgnoreCase))
            {
                if (IsAncestor(repoRoot, sha, updated))
                    return ConfirmPublication("already-remote");
                status = "candidate-base-moved";
            }
        }
        return Task.FromResult(new GitPushResult(false, sha, status, err));

        Task<GitPushResult> ConfirmPublication(string pushStatus,
            string? receipt = null)
        {
            // Origin is authoritative if this best-effort lane update is
            // interrupted. Normal lane synchronization advances it on replay.
            if (candidateParent is not null)
                UpdateLaneRef(repoRoot, branch, sha, candidateParent);
            return Task.FromResult(new GitPushResult(true, sha, pushStatus, null)
            {
                RuntimeCompatibilityReceipt = receipt,
            });
        }
    }

    /// <summary>
    /// Lets the developer checkout's local <paramref name="branch"/> follow a
    /// gated integration result once it is published (AGT-2996). Called by the
    /// integration push worker after <c>status=pushed</c> (or
    /// <c>already-remote</c>), never earlier: until then the
    /// result lives only on the integration lane. The branch only ever
    /// fast-forwards. When someone committed on it, so it is ahead of
    /// <c>origin/&lt;branch&gt;</c>, it is left exactly where it is and a warning
    /// names both SHAs. A checkout that holds the branch is fast-forwarded with
    /// it the same way an integration always did (<see cref="AdvanceIntegrationBranch"/>).
    /// </summary>
    public DeveloperCheckoutRelease ReleaseIntegrationBranchToCheckout(
        string repoRoot,
        string branch,
        string publishedSha)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return DeveloperCheckoutRelease.Failed("Repo root does not exist.");
        if (!IsLikelyBranchName(branch))
            return DeveloperCheckoutRelease.Failed($"Invalid integration branch '{branch}'.");
        if (!IsLikelyShaOrRef(publishedSha))
            return DeveloperCheckoutRelease.Failed($"Invalid published commit '{publishedSha}'.");

        // A Dossier writer holds this gate through its exact-path commit.
        // Integration already holds the ref lease, so it must never wait here.
        var gate = ManagedRepositoryMutationService.RepositoryGate(repoRoot);
        if (!Monitor.TryEnter(gate))
            return DeveloperCheckoutRelease.Failed("A managed repository write is in progress.");
        try { return ReleasePublishedCheckout(repoRoot, branch, publishedSha); }
        finally { Monitor.Exit(gate); }
    }

    private DeveloperCheckoutRelease ReleasePublishedCheckout(string repoRoot, string branch, string publishedSha)
    {
        var localTip = GetBranchTip(repoRoot, $"refs/heads/{branch}");
        var originTip = HasRemote(repoRoot, "origin")
            ? GetBranchTip(repoRoot, $"refs/remotes/origin/{branch}")
            : null;
        var action = IntegrationLanePolicy.DecideRelease(new DeveloperCheckoutReleaseState(
            localTip,
            originTip,
            LocalContainsPublished: localTip is not null && IsAncestor(repoRoot, publishedSha, localTip),
            PublishedContainsLocal: localTip is not null && IsAncestor(repoRoot, localTip, publishedSha),
            OriginContainsLocal: localTip is not null && originTip is not null && IsAncestor(repoRoot, localTip, originTip)));

        switch (action)
        {
            case DeveloperCheckoutReleaseAction.FastForward:
                if (AdvanceIntegrationBranch(repoRoot, branch, publishedSha, localTip) is { } error)
                    return new DeveloperCheckoutRelease(action, localTip, originTip, error);
                _logger.LogInformation(
                    "Developer checkout {Path}: {Branch} follows the published integration result {From} -> {Sha}",
                    repoRoot, branch, AbbreviateSha(localTip!), AbbreviateSha(publishedSha));
                break;
            case DeveloperCheckoutReleaseAction.LocalAhead:
                _logger.LogWarning(
                    "Developer checkout {Path}: local {Branch} ({LocalSha}) is ahead of origin/{Branch} ({OriginSha}); " +
                    "it keeps its commits and is not moved to the published integration result {PublishedSha}",
                    repoRoot, branch, localTip, branch, originTip ?? "none", publishedSha);
                break;
            case DeveloperCheckoutReleaseAction.NotFastForward:
                _logger.LogInformation(
                    "Developer checkout {Path}: local {Branch} ({LocalSha}) is not a fast-forward of the published integration result {PublishedSha}; left unchanged",
                    repoRoot, branch, localTip, publishedSha);
                break;
        }
        return new DeveloperCheckoutRelease(action, localTip, originTip, null);
    }

    public GitWorktreeResult DeleteRemoteBranch(
        string repoRoot,
        string branch,
        string remote = "origin",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitWorktreeResult(false, null, "Repo root does not exist.");
        if (!IsLikelyBranchName(branch))
            return new GitWorktreeResult(false, null, $"Invalid branch name '{branch}'.");
        if (string.IsNullOrWhiteSpace(remote) || !IsLikelyBranchName(remote))
            return new GitWorktreeResult(false, null, $"Invalid remote name '{remote}'.");

        if (!HasRemote(repoRoot, remote))
            return new GitWorktreeResult(true, repoRoot, null);

        var (lsOut, lsErr, lsCode) = RunGitArgs(
            repoRoot, cancellationToken, "ls-remote", "--exit-code", "--heads", remote, branch);
        if (lsCode == 2)
            return new GitWorktreeResult(true, repoRoot, null);
        if (lsCode != 0)
        {
            var lsError = string.IsNullOrWhiteSpace(lsErr) ? $"Could not inspect {remote}/{branch}." : lsErr.Trim();
            _logger.LogWarning("Remote branch lookup failed for {Remote}/{Branch} at {Path}: {Error}", remote, branch, repoRoot, lsError);
            return new GitWorktreeResult(false, repoRoot, lsError);
        }
        if (string.IsNullOrWhiteSpace(lsOut))
            return new GitWorktreeResult(true, repoRoot, null);

        var (pushOut, pushErr, pushCode) = RunGitArgs(
            repoRoot, cancellationToken, "push", remote, "--delete", branch);
        if (pushCode == 0)
        {
            _logger.LogInformation("Deleted remote branch {Remote}/{Branch} at {Path}", remote, branch, repoRoot);
            return new GitWorktreeResult(true, repoRoot, null);
        }

        var err = string.IsNullOrWhiteSpace(pushErr) ? pushOut.Trim() : pushErr.Trim();
        if (err.Contains("remote ref does not exist", StringComparison.OrdinalIgnoreCase)
            || err.Contains("unable to delete", StringComparison.OrdinalIgnoreCase) && err.Contains("not found", StringComparison.OrdinalIgnoreCase))
            return new GitWorktreeResult(true, repoRoot, null);

        _logger.LogWarning("Remote branch delete failed for {Remote}/{Branch} at {Path}: {Error}", remote, branch, repoRoot, err);
        return new GitWorktreeResult(false, repoRoot, err);
    }

    /// <summary>
    /// Deletes a remote branch only while it still points at the exact commit
    /// inspected by the caller. The force-with-lease delete closes the race
    /// between retention classification and mutation: a branch that receives a
    /// newer commit is retained instead of having that unseen commit removed.
    /// </summary>
    public GitWorktreeResult DeleteRemoteBranchAtTip(
        string repoRoot,
        string branch,
        string expectedSha,
        string remote = "origin",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitWorktreeResult(false, null, "Repo root does not exist.");
        if (!IsLikelyBranchName(branch))
            return new GitWorktreeResult(false, null, $"Invalid branch name '{branch}'.");
        if (!IsLikelyShaOrRef(expectedSha))
            return new GitWorktreeResult(false, null, "Expected branch tip is invalid.");
        if (string.IsNullOrWhiteSpace(remote) || !IsLikelyBranchName(remote))
            return new GitWorktreeResult(false, null, $"Invalid remote name '{remote}'.");
        if (!HasRemote(repoRoot, remote))
            return new GitWorktreeResult(true, repoRoot, null);

        var lease = $"--force-with-lease=refs/heads/{branch}:{expectedSha}";
        var refspec = $":refs/heads/{branch}";
        var (pushOut, pushErr, pushCode) = RunGitArgs(
            repoRoot, cancellationToken, "push", lease, remote, refspec);
        if (pushCode == 0)
        {
            _logger.LogInformation(
                "Deleted remote branch {Remote}/{Branch} at expected tip {Sha} in {Path}",
                remote, branch, expectedSha, repoRoot);
            return new GitWorktreeResult(true, repoRoot, null);
        }

        var error = string.IsNullOrWhiteSpace(pushErr) ? pushOut.Trim() : pushErr.Trim();
        _logger.LogWarning(
            "Expected-tip remote branch delete failed for {Remote}/{Branch} at {Path}: {Error}",
            remote, branch, repoRoot, error);
        return new GitWorktreeResult(false, repoRoot, error);
    }

    /// <summary>
    /// Expected-tip delete of several remote branches in <b>one</b> push. Same
    /// lease semantics as <see cref="DeleteRemoteBranchAtTip"/> per ref, but
    /// the stale-branch sweep (AGT-2794) reclaims thousands of refs, and one
    /// push per ref costs one network round trip each. Callers chunk their work
    /// to <see cref="MaxRefsPerDeletePush"/>; anything larger is split here too,
    /// so an oversized request cannot produce an oversized command line.
    /// Per-ref outcomes are read from <c>git push --porcelain</c>, so one
    /// rejected ref does not hide the refs that were deleted next to it.
    /// </summary>
    public IReadOnlyList<GitRemoteRefDeleteOutcome> DeleteRemoteBranchesAtTip(
        string repoRoot,
        IReadOnlyList<(string Branch, string ExpectedSha)> refs,
        string remote = "origin",
        CancellationToken cancellationToken = default)
    {
        if (refs.Count == 0) return [];
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return Rejected(refs, "Repo root does not exist.");
        if (string.IsNullOrWhiteSpace(remote) || !IsLikelyBranchName(remote))
            return Rejected(refs, $"Invalid remote name '{remote}'.");
        if (!HasRemote(repoRoot, remote))
            return refs.Select(r => new GitRemoteRefDeleteOutcome(r.Branch, true, null)).ToList();

        var outcomes = new List<GitRemoteRefDeleteOutcome>(refs.Count);
        foreach (var chunk in refs.Chunk(MaxRefsPerDeletePush))
        {
            cancellationToken.ThrowIfCancellationRequested();
            outcomes.AddRange(DeleteRemoteRefChunk(repoRoot, chunk, remote, cancellationToken));
        }
        return outcomes;
    }

    /// <summary>Upper bound on refs handed to a single delete push.</summary>
    public const int MaxRefsPerDeletePush = 100;

    private IReadOnlyList<GitRemoteRefDeleteOutcome> DeleteRemoteRefChunk(
        string repoRoot,
        IReadOnlyList<(string Branch, string ExpectedSha)> chunk,
        string remote,
        CancellationToken cancellationToken)
    {
        var accepted = new List<(string Branch, string ExpectedSha)>();
        var outcomes = new List<GitRemoteRefDeleteOutcome>(chunk.Count);
        foreach (var (branch, expectedSha) in chunk)
        {
            if (!IsLikelyBranchName(branch))
                outcomes.Add(new GitRemoteRefDeleteOutcome(branch, false, $"Invalid branch name '{branch}'."));
            else if (!IsLikelyShaOrRef(expectedSha))
                outcomes.Add(new GitRemoteRefDeleteOutcome(branch, false, "Expected branch tip is invalid."));
            else
                accepted.Add((branch, expectedSha));
        }
        if (accepted.Count == 0) return outcomes;

        var args = new List<string> { "push", "--porcelain" };
        foreach (var (branch, expectedSha) in accepted)
            args.Add($"--force-with-lease=refs/heads/{branch}:{expectedSha}");
        args.Add(remote);
        foreach (var (branch, _) in accepted)
            args.Add($":refs/heads/{branch}");

        var (pushOut, pushErr, pushCode) = RunGitArgs(repoRoot, cancellationToken, [.. args]);
        var statuses = ParsePorcelainPushStatuses(pushOut);
        var fallback = string.IsNullOrWhiteSpace(pushErr) ? pushOut.Trim() : pushErr.Trim();
        foreach (var (branch, _) in accepted)
        {
            if (statuses.TryGetValue($"refs/heads/{branch}", out var status))
            {
                outcomes.Add(new GitRemoteRefDeleteOutcome(branch, status.Ok, status.Ok ? null : status.Detail));
                continue;
            }
            // No per-ref line: trust the overall exit code for this ref.
            outcomes.Add(pushCode == 0
                ? new GitRemoteRefDeleteOutcome(branch, true, null)
                : new GitRemoteRefDeleteOutcome(branch, false, fallback.Length == 0 ? "Delete push failed." : fallback));
        }

        var deleted = outcomes.Count(o => o.Deleted);
        _logger.LogInformation(
            "git-batch-remote-delete remote={Remote} requested={Requested} deleted={Deleted} path={Path}",
            remote, accepted.Count, deleted, repoRoot);
        return outcomes;
    }

    private static List<GitRemoteRefDeleteOutcome> Rejected(
        IReadOnlyList<(string Branch, string ExpectedSha)> refs, string reason)
        => refs.Select(r => new GitRemoteRefDeleteOutcome(r.Branch, false, reason)).ToList();

    /// <summary>
    /// Parses <c>git push --porcelain</c> status lines into destination ref ->
    /// outcome. Each line is <c>&lt;flag&gt;\t&lt;from&gt;:&lt;to&gt;\t&lt;summary&gt;</c>;
    /// <c>!</c> is a rejection, every other flag is an accepted update.
    /// </summary>
    internal static Dictionary<string, (bool Ok, string Detail)> ParsePorcelainPushStatuses(string output)
    {
        var map = new Dictionary<string, (bool, string)>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(output)) return map;
        foreach (var raw in output.Replace("\r\n", "\n").Split('\n'))
        {
            var parts = raw.Split('\t');
            if (parts.Length < 2) continue;
            var flag = parts[0];
            if (flag.Length != 1 || flag == "=") continue;
            var refPair = parts[1];
            var separator = refPair.LastIndexOf(':');
            if (separator < 0) continue;
            var destination = refPair[(separator + 1)..].Trim();
            if (destination.Length == 0) continue;
            var summary = parts.Length > 2 ? parts[2].Trim() : string.Empty;
            // A later success at another push URL cannot clear an earlier rejection.
            if (flag == "!" || !map.ContainsKey(destination))
                map[destination] = (flag != "!", summary.Length == 0 ? "Delete rejected by remote." : summary);
        }
        return map;
    }

    // ADR-0052/ADR-0057 worktree + integration primitives. These are low-level
    // git plumbing for the worktree-per-coding-task model on task/<id> branches
    // off the integration branch. They take an explicit repo or worktree root
    // so the orchestrator can drive them directly and so they are unit-testable
    // against a temp repo. Coding runs use them at every slot count;
    // maxParallelism controls admission capacity only.

    /// <summary>
    /// Creates a new worktree at <paramref name="worktreePath"/> with a fresh
    /// branch <paramref name="branch"/> based on <paramref name="fromRef"/>
    /// (<c>git worktree add -b &lt;branch&gt; &lt;path&gt; &lt;fromRef&gt;</c>).
    /// The shared <c>.git</c> is reused, so this is cheap compared to a clone.
    /// Fails if the branch already exists or the path is occupied.
    /// </summary>
    public GitWorktreeResult WorktreeAdd(string repoRoot, string worktreePath, string branch, string fromRef)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitWorktreeResult(false, null, "Repo root does not exist.");
        if (string.IsNullOrWhiteSpace(worktreePath))
            return new GitWorktreeResult(false, null, "Worktree path is required.");
        if (!IsLikelyBranchName(branch))
            return new GitWorktreeResult(false, null, $"Invalid branch name '{branch}'.");
        if (!IsLikelyBranchName(fromRef))
            return new GitWorktreeResult(false, null, $"Invalid base ref '{fromRef}'.");

        var (_, err, code) = RunGitArgs(repoRoot, "worktree", "add", "-b", branch, worktreePath, fromRef);
        if (code != 0)
        {
            _logger.LogWarning("Worktree add failed for branch {Branch} at {Path}: {Error}", branch, worktreePath, err.Trim());
            return new GitWorktreeResult(false, null, err.Trim());
        }
        _logger.LogInformation("Worktree added: branch {Branch} from {FromRef} at {Path}", branch, fromRef, worktreePath);
        return new GitWorktreeResult(true, worktreePath, null);
    }

    /// <summary>
    /// Removes the worktree at <paramref name="worktreePath"/>
    /// (<c>git worktree remove --force</c>). Force is used so a worktree with
    /// a dirty or locked working tree is still torn down at the end of a task;
    /// the task branch ref survives the removal and is integrated separately.
    /// </summary>
    public GitWorktreeResult WorktreeRemove(string repoRoot, string worktreePath)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitWorktreeResult(false, null, "Repo root does not exist.");
        if (string.IsNullOrWhiteSpace(worktreePath))
            return new GitWorktreeResult(false, null, "Worktree path is required.");

        var (_, err, code) = RunGitArgs(repoRoot, "worktree", "remove", "--force", worktreePath);
        if (code != 0)
        {
            _logger.LogWarning("Worktree remove failed for {Path}: {Error}", worktreePath, err.Trim());
            return new GitWorktreeResult(false, worktreePath, err.Trim());
        }
        _logger.LogInformation("Worktree removed: {Path}", worktreePath);
        return new GitWorktreeResult(true, worktreePath, null);
    }

    /// <summary>
    /// Rebases the branch currently checked out at <paramref name="worktreePath"/>
    /// onto <paramref name="ontoRef"/> (<c>git rebase &lt;ontoRef&gt;</c>),
    /// replaying the task commits on top of the latest integration tip. By
    /// default, conflicts are aborted so the worktree is left clean. The
    /// parallel integration pipeline can pass <paramref name="abortOnConflict"/>
    /// as <c>false</c> so a managed conflict-resolution step gets the actual
    /// conflicted index and conflict markers to resolve.
    /// </summary>
    public GitWorktreeResult RebaseOnto(string worktreePath, string ontoRef, bool abortOnConflict = true)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath))
            return new GitWorktreeResult(false, null, "Worktree path does not exist.");
        if (!IsLikelyBranchName(ontoRef))
            return new GitWorktreeResult(false, null, $"Invalid onto ref '{ontoRef}'.");

        var (_, err, code) = RunGitArgs(worktreePath, "rebase", ontoRef);
        if (code != 0)
        {
            var conflictedFiles = ListUnmergedFiles(worktreePath);
            TryCaptureIntegrationConflict(worktreePath, conflictedFiles);
            if (abortOnConflict)
            {
                RunGitArgs(worktreePath, "rebase", "--abort");
                _logger.LogWarning("Rebase onto {OntoRef} failed at {Path}, aborted: {Error}", ontoRef, worktreePath, err.Trim());
            }
            else
            {
                _logger.LogWarning("Rebase onto {OntoRef} failed at {Path}, preserving conflict state: {Error}", ontoRef, worktreePath, err.Trim());
            }
            return new GitWorktreeResult(false, worktreePath, err.Trim(), conflictedFiles);
        }
        _logger.LogInformation("Rebased worktree {Path} onto {OntoRef}", worktreePath, ontoRef);
        return new GitWorktreeResult(true, worktreePath, null);
    }

    /// <summary>
    /// Returns true when a rebase is active in <paramref name="worktreePath"/>.
    /// Used by the conflict-resolution pipeline step after the resolver has
    /// edited conflict files but before the harness attempts the final
    /// fast-forward merge.
    /// </summary>
    public bool IsRebaseInProgress(string worktreePath)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath))
            return false;
        var gitDir = GitRefFiles.GitDirectory(worktreePath);
        if (gitDir is null)
        {
            var (gitDirRaw, _, code) = RunGitArgs(worktreePath, "rev-parse", "--git-dir");
            if (code != 0 || string.IsNullOrWhiteSpace(gitDirRaw))
                return false;

            gitDir = gitDirRaw.Trim();
            if (!Path.IsPathRooted(gitDir))
                gitDir = Path.GetFullPath(Path.Combine(worktreePath, gitDir));
        }

        return Directory.Exists(Path.Combine(gitDir, "rebase-merge"))
            || Directory.Exists(Path.Combine(gitDir, "rebase-apply"));
    }

    /// <summary>
    /// Continues an active rebase after conflict files have been resolved and
    /// staged. The editor is disabled so git reuses the original commit message
    /// in headless runner contexts.
    /// </summary>
    public GitWorktreeResult ContinueRebase(string worktreePath)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath))
            return new GitWorktreeResult(false, null, "Worktree path does not exist.");

        var conflictedFiles = ListUnmergedFiles(worktreePath);
        TryCaptureIntegrationConflict(worktreePath, conflictedFiles);
        if (conflictedFiles.Count > 0)
            return new GitWorktreeResult(false, worktreePath, "Unmerged files remain; cannot continue rebase.", conflictedFiles);

        var (_, err, code) = RunGitArgs(worktreePath, "-c", "core.editor=true", "rebase", "--continue");
        if (code != 0)
        {
            var stillConflicted = ListUnmergedFiles(worktreePath);
            TryCaptureIntegrationConflict(worktreePath, stillConflicted);
            _logger.LogWarning("Rebase --continue failed at {Path}: {Error}", worktreePath, err.Trim());
            return new GitWorktreeResult(false, worktreePath, err.Trim(), stillConflicted);
        }
        _logger.LogInformation("Continued rebase at {Path}", worktreePath);
        return new GitWorktreeResult(true, worktreePath, null);
    }

    /// <summary>
    /// Lists currently unmerged files in a worktree (<c>git diff --name-only --diff-filter=U</c>).
    /// Callers that abort a rebase must read this before the abort clears the index.
    /// </summary>
    public IReadOnlyList<string> ListUnmergedFiles(string worktreePath)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath)) return [];
        var (output, _, code) = RunGitArgs(worktreePath, "diff", "--name-only", "--diff-filter=U", "-z");
        if (code != 0 || string.IsNullOrEmpty(output)) return [];
        var files = output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).ToArray();
        return files;
    }

    /// <summary>
    /// Changed paths of a delivery relative to its merge base with the target
    /// (<c>git diff --name-only --no-renames target...source</c>). Both paths
    /// of a rename count so moving code into docs still changes a code path.
    /// Returns null when the
    /// diff could not be computed (unknown refs, no merge base, git failure) -
    /// callers must then take their conservative path and never assume a
    /// docs-only delivery.
    /// </summary>
    public IReadOnlyList<string>? ChangedPathsAgainstMergeBase(string repoRoot, string targetRef, string sourceRef)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return null;
        if (!IsLikelyBranchName(targetRef) || !IsLikelyBranchName(sourceRef)) return null;

        var (output, _, code) = RunGitArgs(
            repoRoot, "diff", "--name-only", "--no-renames", "-z", $"{targetRef}...{sourceRef}", RevisionsOnly);
        if (code != 0) return null;

        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    internal string? DiffDirectoryAgainstMergeBase(string repoRoot, string targetRef, string sourceRef, string directory)
    {
        if (!Directory.Exists(repoRoot) || !IsLikelyBranchName(targetRef) || !IsLikelyBranchName(sourceRef)) return null;
        var (output, _, code) = RunGitArgs(repoRoot, "diff", "--no-ext-diff", "--no-textconv", "--no-renames",
            $"{targetRef}...{sourceRef}", "--", directory);
        return code == 0 ? output : null;
    }

    /// <summary>Exact added and removed text lines for a delivery against its merge base.</summary>
    public int? ChangedLinesAgainstMergeBase(string repoRoot, string targetRef, string sourceRef)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)
            || !IsLikelyBranchName(targetRef) || !IsLikelyBranchName(sourceRef)) return null;
        var (output, _, code) = RunGitArgs(
            repoRoot, "diff", "--numstat", $"{targetRef}...{sourceRef}", RevisionsOnly);
        if (code != 0) return null;
        var total = 0L;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 3) continue;
            if (int.TryParse(parts[0], out var added)) total += added;
            if (int.TryParse(parts[1], out var removed)) total += removed;
            if (total > int.MaxValue) return int.MaxValue;
        }
        return (int)total;
    }

    /// <summary>Path cap of one <see cref="ReadFilesAtRevision"/> call.</summary>
    internal const int MaxRevisionFileReadPaths = 512;

    /// <summary>Byte cap of one <see cref="ReadFilesAtRevision"/> call, headers included.</summary>
    internal const long MaxRevisionFileReadBytes = 16L * 1024 * 1024;

    /// <summary>
    /// Reads <paramref name="paths"/> at <paramref name="revision"/> with one
    /// bounded <c>git cat-file --batch</c> process: no worktree, no checkout, no
    /// fetch. A path the revision does not contain maps to <c>null</c> (a
    /// deletion when the path is a delivery's changed path). Any other problem
    /// (a cap, a timeout, a non-blob entry, malformed output) sets
    /// <see cref="RevisionFiles.Failure"/> and returns no contents, so the
    /// caller takes its conservative path.
    /// </summary>
    public RevisionFiles ReadFilesAtRevision(
        string repoRoot,
        string revision,
        IReadOnlyList<string> paths)
    {
        return ReadTextFilesAtRevision(repoRoot, revision, paths);
    }

    internal static RevisionFiles ReadTextFilesAtRevision(string repoRoot, string revision, IReadOnlyList<string> paths)
        => ReadFilesAtRevision(repoRoot, revision, paths, DecodeRevisionText);

    internal RevisionFiles ReadFileBytesAtRevision(string repoRoot, string revision, IReadOnlyList<string> paths,
        long maxOutputBytes = MaxRevisionFileReadBytes)
        => ReadFilesAtRevision(repoRoot, revision, paths, bytes => Convert.ToBase64String(bytes), maxOutputBytes);

    internal RevisionFiles ReadFileDigestsAtRevision(string repoRoot, string revision, IReadOnlyList<string> paths)
        => ReadFilesAtRevision(repoRoot, revision, paths,
            bytes => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));

    private delegate string RevisionBlobProjection(ReadOnlySpan<byte> bytes);

    private static RevisionFiles ReadFilesAtRevision(string repoRoot, string revision, IReadOnlyList<string> paths,
        RevisionBlobProjection project, long maxOutputBytes = MaxRevisionFileReadBytes)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return RevisionFiles.Failed("repository path is missing");
        if (!ReviewSubjectStore.IsValidResultSha(revision))
            return RevisionFiles.Failed("revision is not a commit SHA");
        if (paths.Count == 0) return new RevisionFiles(new Dictionary<string, string?>(StringComparer.Ordinal));
        if (paths.Count > MaxRevisionFileReadPaths)
            return RevisionFiles.Failed($"{paths.Count} paths exceed the cap of {MaxRevisionFileReadPaths}");
        if (paths.Any(path => string.IsNullOrWhiteSpace(path) || path.IndexOfAny(['\n', '\r']) >= 0))
            return RevisionFiles.Failed("a path contains a line break");

        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = repoRoot,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("cat-file");
        psi.ArgumentList.Add("--batch");
        psi.EnvironmentVariables["GIT_OPTIONAL_LOCKS"] = "0";
        var stdin = string.Concat(paths.Select(path => $"{revision}:{path}\n"));

        var result = GitProcessBoundary.RunBinary(
            psi, stdin, maxOutputBytes, GitNetworkProcessRunner.DefaultTimeout);

        if (!result.Success)
            return RevisionFiles.Failed(string.IsNullOrWhiteSpace(result.StandardError)
                ? $"git cat-file exited with {result.ExitCode}"
                : result.StandardError.Trim());
        if (result.OutputTruncated)
            return RevisionFiles.Failed($"output exceeds the cap of {maxOutputBytes} bytes");
        return ParseCatFileBatch(result.StandardOutput, paths, project);
    }

    /// <summary>
    /// Parses <c>git cat-file --batch</c> output by the byte size in each
    /// header (<c>&lt;oid&gt; &lt;type&gt; &lt;size&gt;</c>, then exactly that many content
    /// bytes and a newline) rather than from a decoded string.
    /// </summary>
    private static RevisionFiles ParseCatFileBatch(byte[] output, IReadOnlyList<string> paths,
        RevisionBlobProjection project)
    {
        var files = new Dictionary<string, string?>(StringComparer.Ordinal);
        var offset = 0;
        foreach (var path in paths)
        {
            var lineEnd = Array.IndexOf(output, (byte)'\n', offset);
            if (lineEnd < 0) return RevisionFiles.Failed($"cat-file output ended before {path}");
            var header = Encoding.UTF8.GetString(output, offset, lineEnd - offset);
            offset = lineEnd + 1;
            if (header.EndsWith(" missing", StringComparison.Ordinal))
            {
                files[path] = null;
                continue;
            }
            var parts = header.Split(' ');
            if (parts.Length != 3 || !long.TryParse(parts[2], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var size))
                return RevisionFiles.Failed($"unexpected cat-file header for {path}: {header}");
            if (parts[1] != "blob")
                return RevisionFiles.Failed($"{path} is a {parts[1]}, not a file");
            if (size > output.Length - offset - 1 || output[offset + (int)size] != (byte)'\n')
                return RevisionFiles.Failed($"cat-file output for {path} is shorter than its header");
            files[path] = project(output.AsSpan(offset, (int)size));
            offset += (int)size + 1;
        }
        return new RevisionFiles(files);
    }

    private static string DecodeRevisionText(ReadOnlySpan<byte> bytes)
        => Encoding.UTF8.GetString(bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? bytes[3..] : bytes);

    /// <summary>
    /// Find the merge that first brought a contained delivery onto the target's
    /// first-parent line, then diff the delivery against that merge's old tip.
    /// A later docs-only tip must not hide code in the delivered commit range.
    /// Null means the range cannot be established (for example a fast-forward).
    /// </summary>
    public IReadOnlyList<string>? ChangedPathsForContainedDelivery(
        string repoRoot, string targetSha, string deliverySha)
    {
        if (!ReviewSubjectStore.IsValidResultSha(targetSha)
            || !ReviewSubjectStore.IsValidResultSha(deliverySha)
            || !IsAncestor(repoRoot, deliverySha, targetSha)) return null;

        var (merges, _, code) = RunGitArgs(
            repoRoot, "rev-list", "--first-parent", "--merges", "-n", "256", targetSha, RevisionsOnly);
        if (code != 0) return null;
        foreach (var merge in merges.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var (line, _, parentsCode) = RunGitArgs(repoRoot, "rev-list", "--parents", "-n", "1", merge, RevisionsOnly);
            if (parentsCode != 0) return null;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 3 || IsAncestor(repoRoot, deliverySha, parts[1])) continue;
            if (!parts.Skip(2).Any(parent => IsAncestor(repoRoot, deliverySha, parent))) continue;
            return ChangedPathsAgainstMergeBase(repoRoot, parts[1], deliverySha);
        }
        return null;
    }

    /// <summary>
    /// Fast-forwards the branch <b>checked out</b> at <paramref name="repoRoot"/>
    /// to <paramref name="sourceRef"/> (<c>git merge --ff-only &lt;sourceRef&gt;</c>),
    /// updating that working tree with it. Fails (without creating a merge commit)
    /// when the source is not a fast-forward.
    ///
    /// <para>Integration does not use this: it must not depend on what a checkout
    /// has open and must not touch a tree Studio does not own. Use
    /// <see cref="FastForwardIntegrationBranch"/>, which advances the named branch
    /// by reference (AGT-2832).</para>
    /// </summary>
    public GitWorktreeResult MergeFastForward(string repoRoot, string sourceRef)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitWorktreeResult(false, null, "Repo root does not exist.");
        if (!IsLikelyBranchName(sourceRef))
            return new GitWorktreeResult(false, null, $"Invalid source ref '{sourceRef}'.");

        var (_, err, code) = RunGitArgs(repoRoot, "merge", "--ff-only", sourceRef);
        if (code != 0)
        {
            _logger.LogWarning("Fast-forward merge of {SourceRef} failed at {Path}: {Error}", sourceRef, repoRoot, err.Trim());
            return new GitWorktreeResult(false, repoRoot, err.Trim());
        }
        _logger.LogInformation("Fast-forwarded {Path} to {SourceRef}", repoRoot, sourceRef);
        return new GitWorktreeResult(true, repoRoot, null);
    }

    /// <summary>
    /// Advances an explicit target branch to an exact, already-tested source
    /// revision using a fast-forward only. The expected SHAs close the gap
    /// between a pre-main test run and the ref mutation: if either branch moved
    /// while the suite was running, no merge is attempted.
    /// </summary>
    public MergeIntoIntegrationResult MergeBranchFastForward(
        string repoRoot,
        string sourceBranch,
        string targetBranch,
        string expectedSourceSha,
        string expectedTargetSha)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error, error: "Repo root does not exist.");
        if (!IsLikelyBranchName(sourceBranch) || !IsLikelyBranchName(targetBranch))
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error, error: "Invalid source or target branch.");

        var sourceLine = IntegrationLineAt(repoRoot, sourceBranch);
        var targetLine = IntegrationLineAt(repoRoot, targetBranch);
        var sourceSha = GetBranchTip(repoRoot, sourceLine);
        var targetSha = GetBranchTip(repoRoot, targetLine);
        if (!string.Equals(sourceSha, expectedSourceSha, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(targetSha, expectedTargetSha, StringComparison.OrdinalIgnoreCase))
        {
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: "Source or target branch moved after the pre-main test run; release merge was not attempted.");
        }

        if (IsAncestor(repoRoot, sourceLine, targetLine))
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.AlreadyMerged);
        if (!IsAncestor(repoRoot, targetLine, sourceLine))
        {
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: $"Release source '{sourceBranch}' is not a fast-forward of '{targetBranch}'.");
        }
        if (DirtyTreeRefusal(
                repoRoot,
                "Integration working tree has uncommitted changes; refusing to merge.") is { } dirtyRefusal)
        {
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: dirtyRefusal);
        }

        if (EnterIntegrationHead(repoRoot, targetBranch) is { } headError)
        {
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: $"Could not check out '{targetBranch}': {headError}");
        }

        // Merge the immutable revision that passed the suite, not the movable
        // branch name. The branch-tip checks above reject movement already
        // observed after the gate; this also closes the smaller race between
        // those checks and the ref mutation itself.
        var (_, mergeError, mergeCode) = RunGitArgs(
            repoRoot, "merge", "--ff-only", expectedSourceSha);
        if (mergeCode != 0)
        {
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: $"Fast-forward release merge failed: {mergeError.Trim()}");
        }

        var mergedSha = ReadHeadShaAt(repoRoot);
        if (!string.Equals(mergedSha, expectedSourceSha, StringComparison.OrdinalIgnoreCase))
        {
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: "Fast-forward release merge did not land on the tested source SHA.");
        }

        // The merge above ran on the detached integration head, so the target
        // branch still points where it did when expectedTargetSha was asserted
        // against its tip: that is the previous value the compare-and-swap
        // needs, not the merged commit.
        if (PublishIntegrationHead(repoRoot, targetBranch, expectedTargetSha) is { } publishError)
        {
            ResetHard(repoRoot, expectedTargetSha);
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: publishError);
        }

        _logger.LogInformation(
            "Fast-forwarded release target {TargetBranch} to tested source {SourceBranch} at {Sha}",
            targetBranch, sourceBranch, mergedSha);
        return MergeIntoIntegrationResult.Of(
            MergeIntoIntegrationOutcome.Merged, mergedSha: mergedSha);
    }

    /// <summary>
    /// Deletes the local branch <paramref name="branch"/> from
    /// <paramref name="repoRoot"/>. ADR-0052 worktree teardown: after a task
    /// branch has been folded back into the integration branch its ref is dead
    /// weight, so the cleanup post-step drops it. <paramref name="force"/>
    /// chooses <c>git branch -D</c> (drop even when not fully merged - used when
    /// the work was abandoned) over the default safe <c>git branch -d</c> (which
    /// refuses to delete an unmerged branch, so a successful merge can be
    /// asserted by the delete succeeding). A branch that is still checked out in
    /// a live worktree cannot be deleted; remove the worktree first.
    /// </summary>
    public GitWorktreeResult DeleteBranch(string repoRoot, string branch, bool force = false)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitWorktreeResult(false, null, "Repo root does not exist.");
        if (!IsLikelyBranchName(branch))
            return new GitWorktreeResult(false, null, $"Invalid branch name '{branch}'.");

        var (_, err, code) = RunGitArgs(repoRoot, "branch", force ? "-D" : "-d", branch);
        if (code != 0)
        {
            _logger.LogWarning("Delete branch {Branch} failed at {Path}: {Error}", branch, repoRoot, err.Trim());
            return new GitWorktreeResult(false, null, err.Trim());
        }
        _logger.LogInformation("Deleted branch {Branch} at {Path}", branch, repoRoot);
        return new GitWorktreeResult(true, null, null);
    }

    /// <summary>
    /// Deletes a local branch only when its tip still matches the commit the
    /// caller classified. <c>git branch -D</c> retains Git's checked-out branch
    /// protection; the expected-tip comparison prevents retention from deleting
    /// a branch that advanced after the plan was built.
    /// </summary>
    public GitWorktreeResult DeleteBranchAtTip(string repoRoot, string branch, string expectedSha)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitWorktreeResult(false, null, "Repo root does not exist.");
        if (!IsLikelyBranchName(branch))
            return new GitWorktreeResult(false, null, $"Invalid branch name '{branch}'.");
        if (!IsLikelyShaOrRef(expectedSha))
            return new GitWorktreeResult(false, null, "Expected branch tip is invalid.");

        var (tip, _, tipCode) = RunGitArgs(
            repoRoot, "rev-parse", "--verify", $"refs/heads/{branch}");
        if (tipCode != 0)
            return new GitWorktreeResult(true, null, null);
        if (!string.Equals(tip.Trim(), expectedSha, StringComparison.OrdinalIgnoreCase))
            return new GitWorktreeResult(false, null, "Branch tip changed after retention classification; kept.");

        return DeleteBranch(repoRoot, branch, force: true);
    }

    /// <summary>
    /// Attaches an <b>existing</b> local branch into a fresh worktree
    /// (<c>git worktree add &lt;path&gt; &lt;branch&gt;</c>, no <c>-b</c>). The
    /// reuse counterpart to <see cref="WorktreeAdd"/>: a task that already owns a
    /// <c>task/&lt;id&gt;</c> branch from a prior run gets that branch (with all
    /// its commits) checked back out so resume/reissue continues where it left
    /// off, instead of failing with "branch already exists".
    /// </summary>
    public GitWorktreeResult WorktreeAddExisting(string repoRoot, string worktreePath, string branch)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitWorktreeResult(false, null, "Repo root does not exist.");
        if (string.IsNullOrWhiteSpace(worktreePath))
            return new GitWorktreeResult(false, null, "Worktree path is required.");
        if (!IsLikelyBranchName(branch))
            return new GitWorktreeResult(false, null, $"Invalid branch name '{branch}'.");

        var (_, err, code) = RunGitArgs(repoRoot, "worktree", "add", worktreePath, branch);
        if (code != 0)
        {
            _logger.LogWarning("Worktree attach failed for existing branch {Branch} at {Path}: {Error}", branch, worktreePath, err.Trim());
            return new GitWorktreeResult(false, null, err.Trim());
        }
        _logger.LogInformation("Worktree attached: existing branch {Branch} at {Path}", branch, worktreePath);
        return new GitWorktreeResult(true, worktreePath, null);
    }

    /// <summary>
    /// True when <paramref name="ancestor"/> is an ancestor of
    /// <paramref name="descendant"/> (<c>git merge-base --is-ancestor</c>) - i.e.
    /// the descendant already contains the ancestor's commit. ADR-0052 terminal
    /// teardown uses this to confirm a task branch is fully folded into the work
    /// branch before dropping it, so unmerged conflict work is never discarded.
    /// </summary>
    public bool IsAncestor(string repoRoot, string ancestor, string descendant)
        => TryIsAncestor(repoRoot, ancestor, descendant) == true;

    /// <summary>
    /// The merge-base (fork point) SHA of two refs, or null when either ref is
    /// missing / they share no history. ASS-1724 uses this to capture a task
    /// branch's <c>base</c> - the commit <c>task/&lt;id&gt;</c> was cut from off the
    /// integration branch - so the graph merge-set (<c>base..branch</c>) is exact.
    /// </summary>
    public string? GetMergeBase(string repoRoot, string refA, string refB)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return null;
        if (!IsLikelyBranchName(refA) || !IsLikelyBranchName(refB)) return null;
        var (output, _, code) = RunGitArgs(repoRoot, "merge-base", refA, refB);
        if (code != 0) return null;
        var sha = output.Trim();
        return string.IsNullOrWhiteSpace(sha) ? null : sha;
    }

    /// <summary>The sole root reachable from a commit, when its repository history has one.</summary>
    public string? GetRootCommit(string repoRoot, string commitSha)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)
            || !AgentStudio.Review.ReviewSubjectStore.IsValidResultSha(commitSha)) return null;
        var (output, _, code) = RunGitArgs(repoRoot, "rev-list", "--max-parents=0", commitSha);
        if (code != 0) return null;
        var roots = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return roots.Length == 1 && AgentStudio.Review.ReviewSubjectStore.IsValidResultSha(roots[0]) ? roots[0] : null;
    }

    /// <summary>
    /// Tip SHA of a local or remote-tracking ref (<c>rev-parse --verify</c>), or
    /// null when the ref does not exist. ASS-1724 reads the <c>task/&lt;id&gt;</c>
    /// tip and the develop/main heads to anchor each lane transition and to build
    /// the landed ladder's "HEAD now" rungs.
    /// </summary>
    public string? GetBranchTip(string repoRoot, string branch)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return null;
        if (!IsLikelyBranchName(branch)) return null;
        // AGT-3567: the ref files answer when they settle it.
        switch (GitRefFiles.TryResolve(repoRoot, branch, out var fromFiles))
        {
            case GitRefFileAnswer.Found: return fromFiles;
            case GitRefFileAnswer.Absent: return null;
        }
        var (output, _, code) = RunGitArgs(repoRoot, "rev-parse", "--verify", "--quiet", branch);
        if (code != 0) return null;
        var sha = output.Trim();
        return string.IsNullOrWhiteSpace(sha) ? null : sha;
    }

    /// <summary>Resolves the exact tracked tree for integration-gate identity.</summary>
    public string? GetCommitTree(string repoRoot, string commit)
    {
        if (!ReviewSubjectStore.IsValidResultSha(commit)) return null;
        var (output, _, code) = RunGitArgs(repoRoot, "rev-parse", "--verify", "--quiet", $"{commit}^{{tree}}");
        var tree = output.Trim();
        return code == 0 && ReviewSubjectStore.IsValidResultSha(tree) ? tree : null;
    }

    /// <summary>Exact tree and ordered parent identity, independent of merge timestamp.</summary>
    internal bool HaveSameMergeInputs(string repoRoot, string left, string right)
    {
        if (!ReviewSubjectStore.IsValidResultSha(left) || !ReviewSubjectStore.IsValidResultSha(right)) return false;
        var (output, _, code) = RunGitArgs(repoRoot, "show", "-s", "--format=%T %P", left, right, "--");
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return code == 0 && lines.Length == 2 && lines[0] == lines[1];
    }

    /// <summary>
    /// Returns the first parent of a commit. A newly created integration merge
    /// uses this as its exact rollback anchor when the configured branch had to
    /// be recreated from <c>origin/&lt;branch&gt;</c> during the merge and therefore
    /// had no local tip before the merge primitive ran.
    /// </summary>
    public string? GetFirstParent(string repoRoot, string commit)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return null;
        if (!ReviewSubjectStore.IsValidResultSha(commit)) return null;
        var (output, _, code) = RunGitArgs(
            repoRoot,
            "rev-parse",
            "--verify",
            "--quiet",
            $"{commit}^1");
        if (code != 0) return null;
        var sha = output.Trim();
        return ReviewSubjectStore.IsValidResultSha(sha) ? sha : null;
    }

    /// <summary>One bounded first-parent range for acceptance publication checks, newest first.</summary>
    public IReadOnlyList<IntegrationPublicationGatePolicy.FirstParentCommit>? GetFirstParentRange(
        string repoRoot, string verifiedSha, string tipSha)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)
            || !ReviewSubjectStore.IsValidResultSha(verifiedSha)
            || !ReviewSubjectStore.IsValidResultSha(tipSha)) return null;
        var (output, _, code) = RunGitArgs(repoRoot, "rev-list", "--first-parent", "--parents",
            $"--max-count={IntegrationPublicationGatePolicy.MaxFirstParentSteps + 1}",
            $"{verifiedSha}..{tipSha}");
        if (code != 0) return null;
        var commits = new List<IntegrationPublicationGatePolicy.FirstParentCommit>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2 || !ReviewSubjectStore.IsValidResultSha(fields[0])
                || !ReviewSubjectStore.IsValidResultSha(fields[1])) return null;
            commits.Add(new(fields[0], fields[1]));
        }
        return commits;
    }

    /// <summary>The subject line of one commit, or null when it cannot be read.</summary>
    public string? GetCommitSubject(string repoRoot, string sha)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)
            || !ReviewSubjectStore.IsValidResultSha(sha)) return null;
        var (output, _, code) = RunGitArgs(repoRoot, "show", "-s", "--format=%s", sha);
        var subject = output.Trim();
        return code == 0 && subject.Length > 0 ? subject : null;
    }

    /// <summary>The author name of one commit, for an uncovered publication refusal.</summary>
    public string? GetCommitAuthor(string repoRoot, string sha)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)
            || !ReviewSubjectStore.IsValidResultSha(sha)) return null;
        var (output, _, code) = RunGitArgs(repoRoot, "show", "-s", "--format=%an", sha);
        var author = output.Trim();
        return code == 0 && author.Length > 0 ? author : null;
    }

    /// <summary>
    /// Recognizes a server document-key mutation only after checking
    /// every changed blob against its first parent. Formatting may change when
    /// the server rewrites JSON, but no descriptor value other than key may change.
    /// </summary>
    public bool IsManagedDocumentKeyCommit(string repoRoot, string sha, string parentSha)
    {
        var paths = ManagedDescriptorCommitPaths(repoRoot, sha, parentSha,
            subject => subject == "chore(workbench): assign document keys",
            ManagedRepositoryMutationService.DocumentKeyCommitTrailer);
        if (paths is null) return false;
        foreach (var path in paths)
        {
            var before = GetFileAtCommit(repoRoot, parentSha, path);
            var after = GetFileAtCommit(repoRoot, sha, path);
            if (before is null || after is null) return false;
            try
            {
                if (JsonNode.Parse(before) is not JsonObject oldDescriptor
                    || JsonNode.Parse(after) is not JsonObject newDescriptor
                    || (oldDescriptor.TryGetPropertyValue("key", out var oldKey) && oldKey is not null)
                    || newDescriptor["key"] is not JsonValue key
                    || !key.TryGetValue<string>(out var value)
                    || string.IsNullOrWhiteSpace(value)) return false;
                newDescriptor.Remove("key");
                if (!JsonNode.DeepEquals(oldDescriptor, newDescriptor)) return false;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Descriptor members a server Dossier decision write may change: the
    /// receipt itself and its lifecycle bookkeeping (AGT-3703).
    /// </summary>
    private static readonly string[] DecisionReceiptMembers =
        ["decision", "relatedTaskKeys", "lifecycleState", "lifecycleHistory",
         "editedBy", "editedAt", "status", "updatedAt"];

    /// <summary>
    /// Recognizes a server Dossier decision-receipt mutation with the same
    /// per-blob check as <see cref="IsManagedDocumentKeyCommit"/>: exactly one
    /// descriptor changes, it gains a receipt object, history only grows, and
    /// no other descriptor value changes. The Dossier HTML, code, and tests
    /// stay byte-identical, so the commit cannot change what a gate tested.
    /// </summary>
    public bool IsManagedDecisionReceiptCommit(string repoRoot, string sha, string parentSha)
    {
        var paths = ManagedDescriptorCommitPaths(repoRoot, sha, parentSha,
            subject => subject.StartsWith("chore(workbench): request revision for ", StringComparison.Ordinal)
                || subject.StartsWith("chore(workbench): record decision for ", StringComparison.Ordinal)
                || subject.StartsWith("chore(workbench): archive ", StringComparison.Ordinal),
            ManagedRepositoryMutationService.DecisionReceiptCommitTrailer);
        if (paths is not [var path]) return false;
        var before = GetFileAtCommit(repoRoot, parentSha, path);
        var after = GetFileAtCommit(repoRoot, sha, path);
        if (before is null || after is null) return false;
        try
        {
            if (JsonNode.Parse(before) is not JsonObject oldDescriptor
                || JsonNode.Parse(after) is not JsonObject newDescriptor
                || newDescriptor["decision"] is not JsonObject receipt
                || receipt["outcome"] is not JsonValue outcome
                || !outcome.TryGetValue<string>(out var outcomeValue)
                || outcomeValue is not ("rework" or "feature-spawn" or "archive")) return false;
            if (!GrowsOnly(oldDescriptor["lifecycleHistory"], newDescriptor["lifecycleHistory"])
                || !GrowsOnly(oldDescriptor["relatedTaskKeys"], newDescriptor["relatedTaskKeys"])) return false;
            foreach (var member in DecisionReceiptMembers)
            {
                oldDescriptor.Remove(member);
                newDescriptor.Remove(member);
            }
            return JsonNode.DeepEquals(oldDescriptor, newDescriptor);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    internal bool IsVerificationNeutralCommit(string root, string sha, string parent)
    {
        if (IsManagedDocumentKeyCommit(root, sha, parent) || IsManagedDecisionReceiptCommit(root, sha, parent))
            return true;
        var paths = ManagedDescriptorCommitPaths(root, sha, parent,
            subject => subject.StartsWith("chore(dossier): accept concept ", StringComparison.Ordinal),
            ManagedRepositoryMutationService.ConceptAcceptanceTrailer);
        if (paths is [var descriptor] && IsConceptAcceptance(root, sha, parent, descriptor)) return true;

        var yaml = GetFileAtCommit(root, parent, ProjectPreparationPaths.Definition);
        if (yaml is null || ProjectDefinitionReader.Parse(yaml).Definition is not { VerificationNeutralPaths.Count: > 0 } definition)
            return false;
        if (!IsManagedCommit(root, sha, parent, _ => true, null)) return false;
        var (output, _, code) = RunGitArgs(root, "diff-tree", "-r", "--no-renames", "--name-only", "-z", parent, sha);
        var changed = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return code == 0 && changed.Length > 0 && changed.All(path =>
            !ProjectTestSelectionPolicy.IsGlobalInput(path)
            && !definition.TestSelection.Concat(definition.IntegrationBuild)
                .Any(area => area.Paths.Any(input => ProjectTestSelectionPolicy.Matches(path, input)))
            && definition.VerificationNeutralPaths.Any(prefix =>
                prefix.EndsWith('/') ? path.StartsWith(prefix, StringComparison.Ordinal) : path == prefix));
    }

    private bool IsConceptAcceptance(string root, string sha, string parent, string path)
    {
        try
        {
            if (JsonNode.Parse(GetFileAtCommit(root, parent, path) ?? "null") is not JsonObject before
                || JsonNode.Parse(GetFileAtCommit(root, sha, path) ?? "null") is not JsonObject after) return false;
            var modern = (before["schemaVersion"]?.GetValue<int>() ?? 1) >= 2;
            var state = modern ? "lifecycleState" : "status";
            if (after[state]?.GetValue<string>() != "decided" || before[state]?.GetValue<string>() == "decided"
                || !GrowsOnly(before["lifecycleHistory"], after["lifecycleHistory"])) return false;
            foreach (var member in modern ? new[] { state, "editedBy", "editedAt", "lifecycleHistory" }
                         : new[] { state, "editedBy", "updatedAt" })
            {
                before.Remove(member);
                after.Remove(member);
            }
            return JsonNode.DeepEquals(before, after);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The new array keeps every old element in order and only appends.</summary>
    private static bool GrowsOnly(JsonNode? before, JsonNode? after)
    {
        if (before is null) return after is null or JsonArray;
        if (before is not JsonArray oldItems || after is not JsonArray newItems
            || newItems.Count < oldItems.Count) return false;
        for (var i = 0; i < oldItems.Count; i++)
            if (!JsonNode.DeepEquals(oldItems[i], newItems[i])) return false;
        return true;
    }

    private bool IsManagedCommit(string repoRoot, string sha, string parentSha, Func<string, bool> subjectMatches, string? trailer)
    {
        if (!ReviewSubjectStore.IsValidResultSha(sha)
            || !ReviewSubjectStore.IsValidResultSha(parentSha)) return false;
        var (metadata, _, metadataCode) = RunGitArgs(repoRoot, "show", "-s",
            "--format=%P%x1f%s%x1f%ae%x1f%ce%x1f%B", sha);
        if (metadataCode != 0) return false;
        var fields = metadata.Trim().Split('\x1f');
        const string serverEmail = "agent-studio@users.noreply.github.com";
        if (fields.Length != 5 || !string.Equals(fields[0], parentSha, StringComparison.OrdinalIgnoreCase)
            || !subjectMatches(fields[1])) return false;
        if (fields[2] == serverEmail && fields[3] == serverEmail) return true;
        var lines = fields[4].Split('\n', StringSplitOptions.TrimEntries);
        return trailer is not null ? lines.Contains(trailer, StringComparer.Ordinal)
            : lines.Any(line => line is ManagedRepositoryMutationService.ManagedWriteTrailer
                or ManagedRepositoryMutationService.ConceptAcceptanceTrailer
                or ManagedRepositoryMutationService.DocumentKeyCommitTrailer
                or ManagedRepositoryMutationService.DecisionReceiptCommitTrailer);
    }

    /// <summary>
    /// The shared metadata check of the managed descriptor rules: one parent,
    /// the expected subject, the server identity or the operation trailer, and
    /// only in-place modifications of <c>docs/**/workbench.json</c>. Returns the
    /// changed descriptor paths, or null when the commit is not such a commit.
    /// </summary>
    private IReadOnlyList<string>? ManagedDescriptorCommitPaths(
        string repoRoot, string sha, string parentSha, Func<string, bool> subjectMatches, string trailer)
    {
        if (!IsManagedCommit(repoRoot, sha, parentSha, subjectMatches, trailer)) return null;
        var (changes, _, changeCode) = RunGitArgs(repoRoot, "diff-tree", "--name-status",
            "-r", "-z", parentSha, sha);
        if (changeCode != 0) return null;
        var (summary, _, summaryCode) = RunGitArgs(repoRoot, "diff-tree", "--summary",
            "-r", parentSha, sha);
        if (summaryCode != 0 || !string.IsNullOrWhiteSpace(summary)) return null;
        var entries = changes.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (entries.Length == 0 || entries.Length % 2 != 0) return null;
        var paths = new List<string>();
        for (var i = 0; i < entries.Length; i += 2)
        {
            var path = entries[i + 1];
            if (entries[i] != "M" || !path.StartsWith("docs/", StringComparison.Ordinal)
                || !path.EndsWith("/workbench.json", StringComparison.Ordinal)) return null;
            paths.Add(path);
        }
        return paths;
    }

    /// <summary>
    /// Commits reachable from <paramref name="toRef"/> but not
    /// <paramref name="fromRef"/> (<c>git log fromRef..toRef --no-merges</c>),
    /// newest first. This is the graph merge-set ASS-1724 displays: with
    /// <c>fromRef = base</c> and <c>toRef = task/&lt;id&gt;</c> it is exactly the
    /// commits the task branch is ahead of its fork point - no wall-clock window,
    /// no boundary slack. Returns an empty list when either ref is missing.
    /// </summary>
    public List<GitCommitInfo> GetCommitsInRangeAtRoot(string repoRoot, string fromRef, string toRef,
        string? excludeRef = null)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return [];
        if (!IsLikelyBranchName(fromRef) || !IsLikelyBranchName(toRef)
            || excludeRef is not null && !IsLikelyBranchName(excludeRef)) return [];
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;

        const char US = '\x1f';
        var fmt = "%H%x1f%h%x1f%aI%x1f%aN%x1f%s";
        var args = $"log --no-merges --shortstat --pretty=format:\"{fmt}\" {fromRef}..{toRef}"
            + (excludeRef is null ? "" : $" --not {excludeRef}") + $" {RevisionsOnly}";
        var (output, _, code) = RunGit(root, args);
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return [];

        var list = new List<GitCommitInfo>();
        var raw = output.Replace("\r\n", "\n");
        foreach (var block in raw.Split("\n\n", StringSplitOptions.None))
        {
            if (string.IsNullOrWhiteSpace(block)) continue;
            string? recordLine = null;
            string? shortstatLine = null;
            foreach (var l in block.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(l)) continue;
                if (recordLine == null) recordLine = l;
                else { shortstatLine = l.Trim(); break; }
            }
            if (recordLine == null) continue;
            var parts = recordLine.Split(US);
            if (parts.Length < 5) continue;
            if (!DateTime.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var ts))
                continue;
            var (files, added, removed) = ParseShortstat(shortstatLine);
            list.Add(new GitCommitInfo(
                Sha: parts[0],
                ShortSha: parts[1],
                AuthorDateUtc: DateTime.SpecifyKind(ts, DateTimeKind.Utc),
                Author: parts[3],
                Subject: parts[4],
                FilesChanged: files,
                Added: added,
                Removed: removed));
        }
        return list;
    }

    // A merge's imported second-parent commits are excluded by the revision
    // set. The merge object itself belongs to the delivery even when Git made
    // it cleanly: merge-only conflict-recovery rounds need current-generation
    // attribution. Its file count is limited to the remerge diff, so imported
    // integration changes are never presented as changes made by the task.
    private List<GitCommitInfo> GetDeliveryCommitsAtRoot(string repoRoot, string baseRef,
        string tipRef, string? excludeRef)
    {
        var commits = GetCommitsInRangeAtRoot(repoRoot, baseRef, tipRef, excludeRef);
        var revisions = $"{baseRef}..{tipRef}";
        var exclusion = excludeRef is null ? Array.Empty<string>() : new[] { "--not", excludeRef };
        string[] mergeArgs = ["rev-list", "--merges", revisions, .. exclusion, RevisionsOnly];
        var (merges, _, mergeCode) = RunGitArgs(repoRoot, mergeArgs);
        if (mergeCode != 0) return commits;
        foreach (var sha in merges.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                     .Select(line => line.Trim()))
        {
            var (paths, _, pathsCode) = RunGitArgs(repoRoot, "show", "--remerge-diff",
                "--format=", "--name-only", sha, RevisionsOnly);
            var changed = pathsCode == 0
                ? paths.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(path => path.Trim()).Where(path => path.Length > 0).Distinct().ToArray()
                : [];
            var (metadata, _, metadataCode) = RunGitArgs(repoRoot, "show", "-s",
                "--format=%H%x1f%h%x1f%aI%x1f%aN%x1f%s%x1f%P", sha);
            if (metadataCode != 0) continue;
            var parts = metadata.Trim().Split('\x1f');
            if (parts.Length < 6 || !DateTime.TryParse(parts[2],
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal
                    | System.Globalization.DateTimeStyles.AdjustToUniversal, out var at)) continue;
            commits.Add(new GitCommitInfo(parts[0], parts[1],
                DateTime.SpecifyKind(at, DateTimeKind.Utc), parts[3], parts[4],
                changed.Length, 0, 0, IsMerge: true)
            {
                ParentShas = parts[5].Split(' ', StringSplitOptions.RemoveEmptyEntries),
            });
        }
        if (commits.Count == 0) return commits;
        string[] orderArgs = ["rev-list", revisions, .. exclusion, RevisionsOnly];
        var (order, _, orderCode) = RunGitArgs(repoRoot, orderArgs);
        if (orderCode != 0) return commits;
        var bySha = commits.ToDictionary(commit => commit.Sha, StringComparer.OrdinalIgnoreCase);
        return order.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(sha => bySha.GetValueOrDefault(sha.Trim()))
            .Where(commit => commit is not null).Select(commit => commit!).ToList();
    }

    private string? DeliveryIntegrationExclusion(string repoRoot, string baseRef,
        string deliveryRef, string integrationRef)
    {
        if (!IsAncestor(repoRoot, deliveryRef, integrationRef)) return integrationRef;
        // A release may fast-forward the result onto the integration line
        // before completion. Excluding the live line would hide the result
        // itself; the latest merged integration parent is its historical tip.
        var (merges, _, code) = RunGitArgs(repoRoot, "rev-list", "--first-parent",
            "--merges", $"{baseRef}..{deliveryRef}", RevisionsOnly);
        if (code != 0) return null;
        foreach (var merge in merges.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var (parents, _, parentsCode) = RunGitArgs(repoRoot, "rev-list", "--parents",
                "-n", "1", merge.Trim(), RevisionsOnly);
            if (parentsCode != 0) continue;
            var parts = parents.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3 && IsAncestor(repoRoot, baseRef, parts[2])
                && IsAncestor(repoRoot, parts[2], integrationRef)) return parts[2];
        }
        return null;
    }

    /// <summary>
    /// Fetches the pushed runner branch, verifies its fenced tip, and returns
    /// the exact merge-base..tip commit range in chronological order.
    /// </summary>
    public RemoteDeliveryCommitRange InspectRemoteDeliveryCommitRange(
        string repoRoot,
        string deliveryBranch,
        string expectedResultSha,
        string? recordedIntegrationBranch,
        CancellationToken cancellationToken = default)
        => InspectRemoteDeliveryCommitRange(
            repoRoot,
            deliveryBranch,
            expectedResultSha,
            recordedIntegrationBranch,
            expectedBaseSha: null,
            cancellationToken);

    /// <summary>
    /// Fetches and verifies a remote delivery, then attributes the exact
    /// pickup-base..result range. The explicit base is authoritative for a
    /// fenced result envelope: the integration branch may already contain the
    /// result by completion time, in which case a live merge-base would collapse
    /// the delivery range to zero commits.
    /// </summary>
    public RemoteDeliveryCommitRange InspectRemoteDeliveryCommitRange(
        string repoRoot,
        string deliveryBranch,
        string expectedResultSha,
        string? recordedIntegrationBranch,
        string? expectedBaseSha,
        CancellationToken cancellationToken = default,
        string? taskKey = null,
        string? fallbackIntegrationBaseSha = null)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return Failed("Repository root does not exist.");
        var branch = TaskIntegrationBranch.Name(deliveryBranch, fallback: "");
        if (!IsLikelyBranchName(branch))
            return Failed($"Invalid delivery branch '{deliveryBranch}'.");
        if (!ReviewSubjectStore.IsValidResultSha(expectedResultSha))
            return Failed("Remote delivery has no valid fenced result SHA.");
        if (!HasRemote(repoRoot, "origin"))
            return Failed("Remote delivery cannot be inspected because origin is not configured.");

        var deliveryRef = $"refs/remotes/origin/{branch}";
        var fetchDelivery = $"+refs/heads/{branch}:{deliveryRef}";
        var (deliveryCode, _, deliveryError, _) = FetchWithCatchUpBudget(
            repoRoot, cancellationToken, "fetch", "--no-tags", "origin", fetchDelivery);
        if (deliveryCode != 0)
            return Failed(
                $"Delivery branch '{branch}' could not be fetched from origin: {deliveryError.Trim()}",
                DeliveryVerificationStatus.RefMissing);

        var (tipOutput, tipError, tipCode) = RunGitArgs(
            repoRoot, "rev-parse", "--verify", $"{deliveryRef}^{{commit}}");
        if (tipCode != 0)
            return Failed(
                $"Fetched delivery branch '{branch}' is not a commit: {tipError.Trim()}",
                DeliveryVerificationStatus.RefMissing);
        var tip = tipOutput.Trim();
        if (!string.Equals(tip, expectedResultSha, StringComparison.OrdinalIgnoreCase))
        {
            return Failed(
                $"Fenced delivery mismatch for '{branch}': completion expects {AbbreviateSha(expectedResultSha)}, origin has {AbbreviateSha(tip)}.",
                DeliveryVerificationStatus.ShaMismatch);
        }

        string? missingBaseWarning = null;
        if (!string.IsNullOrWhiteSpace(expectedBaseSha))
        {
            var baseSha = expectedBaseSha.Trim();
            if (!ReviewSubjectStore.IsValidResultSha(baseSha))
                return Failed("Remote delivery has no valid fenced base SHA.");
            var (_, baseError, baseCode) = RunGitArgs(
                repoRoot, "rev-parse", "--verify", $"{baseSha}^{{commit}}");
            if (baseCode == 0)
            {
                var (_, ancestorError, ancestorCode) = RunGitArgs(
                    repoRoot, "merge-base", "--is-ancestor", baseSha, deliveryRef);
                if (ancestorCode == 0)
                {
                    var integrationBranch = TaskIntegrationBranch.NormalizeRef(recordedIntegrationBranch)
                        ?? TaskIntegrationBranch.NormalizeRef("main");
                    var integrationName = TaskIntegrationBranch.Name(integrationBranch);
                    var integrationRef = $"refs/remotes/origin/{integrationName}";
                    var (integrationFetchCode, _, _, _) = FetchWithCatchUpBudget(repoRoot,
                        cancellationToken, "fetch", "--no-tags", "origin",
                        $"+refs/heads/{integrationName}:{integrationRef}");
                    if (integrationFetchCode != 0)
                        return Failed($"Integration branch '{integrationName}' could not be fetched for delivery attribution.");
                    // A task may publish its own result before completion. Its
                    // immutable fenced base remains authoritative in that case.
                    var exclusion = DeliveryIntegrationExclusion(repoRoot, baseSha,
                        deliveryRef, integrationRef);
                    var exactCommits = WithMessagesAtRoot(repoRoot,
                        GetDeliveryCommitsAtRoot(repoRoot, baseSha, deliveryRef, exclusion));
                    exactCommits.Reverse();
                    return new RemoteDeliveryCommitRange(true, integrationBranch, baseSha, tip,
                        exactCommits, null, DeliveryVerificationStatus.Verified);
                }
                return Failed(
                    $"Fenced delivery base {AbbreviateSha(baseSha)} is not an ancestor of result {AbbreviateSha(tip)}: {ancestorError.Trim()}",
                    DeliveryVerificationStatus.BaseNotAncestor);
            }
            else
                missingBaseWarning = $"Fenced delivery base {AbbreviateSha(baseSha)} is not a commit: {baseError.Trim()}";
            if (string.IsNullOrWhiteSpace(taskKey))
                return Failed(missingBaseWarning, DeliveryVerificationStatus.BaseNotAncestor);
        }

        var candidates = string.IsNullOrWhiteSpace(recordedIntegrationBranch)
            ? new[] { "main", "develop" }
            : new[] { TaskIntegrationBranch.Name(recordedIntegrationBranch, fallback: "") };
        var resolved = new List<(string Branch, string Ref, string Base, int Distance)>();
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!IsLikelyBranchName(candidate)) continue;
            var integrationRef = $"refs/remotes/origin/{candidate}";
            var fetchIntegration = $"+refs/heads/{candidate}:{integrationRef}";
            var (_, _, fetchCode) = RunGitArgs(
                repoRoot, cancellationToken, "fetch", "--no-tags", "origin", fetchIntegration);
            if (fetchCode != 0) continue;
            var baseRef = integrationRef;
            if (missingBaseWarning is not null && !string.IsNullOrWhiteSpace(fallbackIntegrationBaseSha))
            {
                var (baseOutput, _, baseCode) = RunGitArgs(repoRoot, "rev-parse", "--verify",
                    $"{fallbackIntegrationBaseSha}^{{commit}}");
                if (baseCode != 0) continue;
                baseRef = baseOutput.Trim();
            }
            var mergeBase = GetMergeBase(repoRoot, baseRef, deliveryRef);
            if (string.IsNullOrWhiteSpace(mergeBase)) continue;
            var (distanceText, _, distanceCode) = RunGitArgs(
                repoRoot, "rev-list", "--count", $"{mergeBase}..{deliveryRef}", RevisionsOnly);
            if (distanceCode != 0 || !int.TryParse(distanceText.Trim(), out var distance)) continue;
            resolved.Add((candidate, integrationRef, mergeBase, distance));
        }

        var selected = resolved
            .OrderBy(candidate => candidate.Distance)
            .ThenBy(candidate => string.Equals(candidate.Branch, "main", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(selected.Branch))
            return Failed(missingBaseWarning is null
                ? "No recorded main/develop base line shares history with the remote delivery."
                : missingBaseWarning + " No integration merge-base is available for task-owned fallback.");

        var commits = WithMessagesAtRoot(repoRoot,
            GetDeliveryCommitsAtRoot(repoRoot, selected.Base, deliveryRef,
                DeliveryIntegrationExclusion(repoRoot, selected.Base, deliveryRef, selected.Ref)));
        commits.Reverse();
        if (missingBaseWarning is not null)
        {
            commits = commits.Where(commit =>
                RemoteCommitAttributionGuard.IsOwnedFallbackCommit(commit, taskKey!)).ToList();
            if (commits.Count == 0)
                return Failed(missingBaseWarning + " Integration merge-base fallback found no commits with this task's Agent-Studio-Task trailer.");
        }
        return new RemoteDeliveryCommitRange(
            true,
            TaskIntegrationBranch.NormalizeRef(selected.Branch),
            selected.Base,
            tip,
            commits,
            missingBaseWarning is null ? null : missingBaseWarning
                + $" Used task-owned commits after integration merge-base {AbbreviateSha(selected.Base)}.",
            DeliveryVerificationStatus.Verified);

        RemoteDeliveryCommitRange Failed(
            string warning,
            DeliveryVerificationStatus verification = DeliveryVerificationStatus.NotVerifiable) =>
            new(false, null, null, null, [], warning, verification);
    }

    private List<GitCommitInfo> WithMessagesAtRoot(string repoRoot, List<GitCommitInfo> commits)
    {
        if (commits.Count == 0) return commits;
        const char us = '\x1f';
        const char rs = '\x1e';
        var args = "show -s --no-patch --pretty=format:\"%H%x1f%B%x1e\" "
            + string.Join(' ', commits.Select(commit => commit.Sha));
        var (output, _, code) = RunGit(repoRoot, args);
        if (code != 0) return commits;

        var messages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in output.Split(rs, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = record.Trim('\r', '\n', ' ');
            var separator = trimmed.IndexOf(us);
            if (separator > 0)
                messages[trimmed[..separator]] = trimmed[(separator + 1)..].TrimEnd('\r', '\n');
        }
        return commits.Select(commit => messages.TryGetValue(commit.Sha, out var body)
            ? commit with { Body = body }
            : commit).ToList();
    }

    /// <summary>
    /// AGT-2220 - does this commit actually exist in this repository? The local
    /// counterpart of <see cref="VerifyDeliveredCommit"/>, used by paths whose
    /// target repository IS the local checkout (crash-recovery attribution).
    /// Fails closed: an unresolvable repo or SHA is "no".
    /// </summary>
    public bool CommitExistsInRepo(string? repoRoot, string? sha)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return false;
        if (string.IsNullOrWhiteSpace(sha)) return false;
        var candidate = sha!.Trim();
        if (candidate.Length < 7 || !candidate.All(Uri.IsHexDigit)) return false;
        var (_, _, code) = RunGitArgs(repoRoot, "cat-file", "-e", $"{candidate}^{{commit}}");
        return code == 0;
    }

    /// <summary>
    /// AGT-2220 - the single primitive behind the invariant "an out-of-band /
    /// external completion stamp only with commits that provably exist in the
    /// target repository".
    ///
    /// <para>Verifies one claimed commit against <c>origin</c> of
    /// <paramref name="repoRoot"/>. When <paramref name="gitRef"/> is given the
    /// ref is fetched and compared to <paramref name="commitSha"/>; a commit
    /// that is not the tip but is contained in the ref's history counts as
    /// <see cref="DeliveryVerificationStatus.VerifiedContained"/> (the delivery
    /// is real, the branch just moved on). Without a ref the remote ref list is
    /// scanned for the SHA.</para>
    ///
    /// <para>Fails <em>closed</em>: anything that cannot be checked returns
    /// <see cref="DeliveryVerificationStatus.NotVerifiable"/>, which callers
    /// must never treat as proof.</para>
    /// </summary>
    public DeliveryVerificationResult VerifyDeliveredCommit(
        string? repoRoot,
        string? gitRef,
        string? commitSha)
    {
        if (!ReviewSubjectStore.IsValidResultSha(commitSha))
            return DeliveryVerificationResult.NotVerifiable(
                "No full 40-character commit SHA was claimed.", commitSha, gitRef);
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return DeliveryVerificationResult.NotVerifiable(
                "Repository root does not exist.", commitSha, gitRef);
        if (!HasRemote(repoRoot, "origin"))
            return DeliveryVerificationResult.NotVerifiable(
                "Target repository has no origin remote.", commitSha, gitRef);

        var sha = commitSha!.Trim();
        var branch = TaskIntegrationBranch.Name(gitRef, fallback: "");

        if (!string.IsNullOrWhiteSpace(branch) && IsLikelyBranchName(branch))
        {
            var verifyRef = $"refs/remotes/origin/{branch}";
            var (_, fetchError, fetchCode) = RunGitArgs(
                repoRoot, "fetch", "--no-tags", "origin", $"+refs/heads/{branch}:{verifyRef}");
            if (fetchCode != 0)
                return new DeliveryVerificationResult(
                    DeliveryVerificationStatus.RefMissing,
                    $"Ref '{branch}' could not be fetched from the target repository: {fetchError.Trim()}",
                    sha, branch, null);

            var (tipOut, _, tipCode) = RunGitArgs(
                repoRoot, "rev-parse", "--verify", $"{verifyRef}^{{commit}}");
            if (tipCode != 0)
                return new DeliveryVerificationResult(
                    DeliveryVerificationStatus.RefMissing,
                    $"Ref '{branch}' does not resolve to a commit in the target repository.",
                    sha, branch, null);

            var tip = tipOut.Trim();
            if (string.Equals(tip, sha, StringComparison.OrdinalIgnoreCase))
                return new DeliveryVerificationResult(
                    DeliveryVerificationStatus.Verified, null, sha, branch, tip);

            // The tip moved on. The claim is still true when the commit exists
            // locally after the fetch AND is an ancestor of the fetched ref.
            var (_, _, existsCode) = RunGitArgs(repoRoot, "cat-file", "-e", $"{sha}^{{commit}}");
            if (existsCode == 0)
            {
                var (_, _, ancestorCode) = RunGitArgs(
                    repoRoot, "merge-base", "--is-ancestor", sha, verifyRef);
                if (ancestorCode == 0)
                    return new DeliveryVerificationResult(
                        DeliveryVerificationStatus.VerifiedContained, null, sha, branch, tip);
            }

            return new DeliveryVerificationResult(
                DeliveryVerificationStatus.ShaMismatch,
                $"Ref '{branch}' resolves to {AbbreviateSha(tip)}, but {AbbreviateSha(sha)} was claimed "
                + "and is not contained in that history.",
                sha, branch, tip);
        }

        // No usable ref: the commit must show up among the remote's ref tips.
        var (refsOut, refsError, refsCode) = RunGitArgs(repoRoot, "ls-remote", "origin");
        if (refsCode != 0)
            return DeliveryVerificationResult.NotVerifiable(
                $"Target repository could not be listed: {refsError.Trim()}", sha, gitRef);

        foreach (var line in refsOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t');
            var candidate = (tab < 0 ? line : line[..tab]).Trim();
            if (string.Equals(candidate, sha, StringComparison.OrdinalIgnoreCase))
                return new DeliveryVerificationResult(
                    DeliveryVerificationStatus.Verified,
                    null, sha, (tab < 0 ? null : line[(tab + 1)..].Trim()), sha);
        }

        return new DeliveryVerificationResult(
            DeliveryVerificationStatus.CommitMissing,
            $"Commit {AbbreviateSha(sha)} is not present on any ref of the target repository.",
            sha, gitRef, null);
    }

    /// <summary>
    /// Merges <paramref name="taskBranch"/> (e.g. <c>task/&lt;id&gt;</c>) into
    /// <paramref name="integrationBranch"/> (e.g. <c>develop</c>) with an explicit
    /// merge commit (<c>git merge --no-ff --no-edit</c>) so an accepted task lands
    /// on the integration branch as a single, revertable delivery. This is the
    /// engine behind the deferred, operator-triggered "Merge into Develop"
    /// post-step (<c>PipelineCatalogue.MergeIntoDevelopStepId</c>); it is NOT the
    /// automatic in-run integration (<see cref="RebaseOnto"/> +
    /// <see cref="FastForwardIntegrationBranch"/>) used to keep parallel worktrees
    /// in sync.
    ///
    /// <para>Contract:
    /// <list type="bullet">
    /// <item>No task branch -&gt; <see cref="MergeIntoIntegrationOutcome.NoTaskBranch"/> (benign skip, e.g. a sequential run with no worktree branch).</item>
    /// <item>Already contained -&gt; <see cref="MergeIntoIntegrationOutcome.AlreadyMerged"/> (idempotent no-op, so a re-trigger is safe).</item>
    /// <item>Dirty integration tree / missing integration branch / checkout failure -&gt; <see cref="MergeIntoIntegrationOutcome.Error"/> (never merge into a dirty tree).</item>
    /// <item>Behind target -&gt; direct merge first, preserving every delivery SHA when Git can merge the histories normally.</item>
    /// <item>Direct conflict -&gt; one mechanical three-way merge with recorded <c>rerere</c> resolution before any history rewrite.</item>
    /// <item>Remaining conflict -&gt; one isolated rebase only when it retains a one-to-one old/new SHA mapping; success returns <see cref="MergeIntoIntegrationOutcome.MergedAfterRebase"/>.</item>
    /// <item>Ambiguous replay -&gt; <see cref="MergeIntoIntegrationOutcome.AgentRoundRequired"/> so the caller can start a bounded steer round instead of parking a refusal in Review.</item>
    /// <item>Otherwise -&gt; <see cref="MergeIntoIntegrationOutcome.Merged"/> with the new integration HEAD sha.</item>
    /// </list>
    /// The merge runs in the working tree at <paramref name="repoRoot"/>; the
    /// integration branch is checked out there first when it is not already HEAD
    /// (only when the tree is clean).</para>
    /// </summary>
    public MergeIntoIntegrationResult MergeBranchIntoIntegration(
        string repoRoot,
        string taskBranch,
        string integrationBranch,
        CancellationToken cancellationToken = default,
        string? mergeSubject = null)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: "Repo root does not exist.");
        if (!IsLikelyBranchName(taskBranch))
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: $"Invalid task branch '{taskBranch}'.");
        if (!IsLikelyBranchName(integrationBranch))
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: $"Invalid integration branch '{integrationBranch}'.");

        if (!BranchExists(repoRoot, taskBranch))
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.NoTaskBranch, error: $"Task branch '{taskBranch}' does not exist.");
        var synchronized = SynchronizeIntegrationBranch(repoRoot, integrationBranch, cancellationToken);
        if (!synchronized.Success)
            return MergeIntoIntegrationResult.Failed(
                AcceptedIntegrationFailureCodes.ForBranchSync(synchronized),
                synchronized.Error);
        return MergeRefIntoIntegration(repoRoot, taskBranch, integrationBranch, mergeSubject, cancellationToken);
    }

    /// <summary>
    /// Fetches <c>origin/&lt;integrationBranch&gt;</c> and compares it with the
    /// local integration branch without moving either branch. The transactional
    /// accept path uses the refreshed remote-tracking ref as its ancestry truth,
    /// so it does not wait behind a long-running merge gate or mutate the shared
    /// checkout. Fetch failures and genuine divergence fail visibly.
    /// </summary>
    public IntegrationBranchSyncResult RefreshIntegrationBranch(
        string repoRoot,
        string integrationBranch,
        CancellationToken cancellationToken = default)
    {
        if (RepairCheckoutIntegrity(repoRoot, cancellationToken) is { } damage)
            return new(IntegrationBranchSyncOutcome.Error, damage);
        var fetched = FetchIntegrationBranch(repoRoot, integrationBranch, cancellationToken);
        if (!fetched.Success) return fetched;
        if (fetched.Outcome == IntegrationBranchSyncOutcome.NoRemote)
            return fetched;

        var remoteIntegrationRef = $"refs/remotes/origin/{integrationBranch}";
        if (!BranchExists(repoRoot, integrationBranch))
            return new(IntegrationBranchSyncOutcome.RemoteAhead);

        var localTip = GetBranchTip(repoRoot, integrationBranch);
        var remoteTip = GetBranchTip(repoRoot, remoteIntegrationRef);
        if (string.IsNullOrWhiteSpace(localTip) || string.IsNullOrWhiteSpace(remoteTip))
            return new(
                IntegrationBranchSyncOutcome.Error,
                $"Could not resolve local and origin tips for integration branch '{integrationBranch}'.");
        if (string.Equals(localTip, remoteTip, StringComparison.OrdinalIgnoreCase))
            return new(IntegrationBranchSyncOutcome.UpToDate);
        var localContainsRemote = TryIsAncestor(repoRoot, remoteIntegrationRef, integrationBranch);
        var remoteContainsLocal = TryIsAncestor(repoRoot, integrationBranch, remoteIntegrationRef);
        if (localContainsRemote is null || remoteContainsLocal is null)
            return new(IntegrationBranchSyncOutcome.Error,
                $"{CheckoutDamagePrefix} at {repoRoot}: could not compare {localTip} and {remoteTip}.");
        if (localContainsRemote == true)
            return new(IntegrationBranchSyncOutcome.LocalAhead);
        if (remoteContainsLocal == true)
            return new(IntegrationBranchSyncOutcome.RemoteAhead);

        var detail =
            $"Integration branch '{integrationBranch}' diverged from origin - heal or recreate it via project settings before accepting deliveries.";
        _logger.LogWarning(
            "Integration branch {Integration} at {Path} diverged from origin; refusing to overwrite either tip",
            integrationBranch,
            repoRoot);
        return new(IntegrationBranchSyncOutcome.Diverged, detail);
    }

    /// <summary>
    /// Refreshes the remote-tracking ref and fast-forwards the local integration
    /// branch before a delivery merge. A local-only repository remains valid,
    /// and a local branch that is ahead of origin remains untouched.
    ///
    /// <para>The local task-branch merge used to skip this entirely - only the
    /// remote-delivery path synchronized - so a locally diverged integration
    /// branch silently absorbed delivery after delivery on a stale tip, and every
    /// later merge attempt reported success while origin never saw the work. The
    /// synchronization is now symmetric; genuine divergence is surfaced by
    /// <see cref="MergeRefIntoIntegration"/> as an explicit error instead.</para>
    /// </summary>
    public IntegrationBranchSyncResult SynchronizeIntegrationBranch(
        string repoRoot,
        string integrationBranch,
        CancellationToken cancellationToken = default,
        IIntegrationLaneDeliveryLineage? lineage = null)
    {
        if (IsLinkedWorktree(repoRoot))
            return SynchronizeIntegrationLane(repoRoot, integrationBranch, cancellationToken, lineage);

        var refreshed = RefreshIntegrationBranch(repoRoot, integrationBranch, cancellationToken);
        if (!refreshed.Success
            || refreshed.Outcome != IntegrationBranchSyncOutcome.RemoteAhead)
            return refreshed;

        var remoteIntegrationRef = $"refs/remotes/origin/{integrationBranch}";
        if (!BranchExists(repoRoot, integrationBranch))
        {
            var (_, createError, createCode) = RunGitArgs(
                repoRoot, "branch", integrationBranch, remoteIntegrationRef);
            if (createCode != 0)
                return new(
                    IntegrationBranchSyncOutcome.Error,
                    $"Could not create local integration branch '{integrationBranch}' from origin: {createError.Trim()}");
            return new(IntegrationBranchSyncOutcome.FastForwarded);
        }

        var localTip = GetBranchTip(repoRoot, integrationBranch)!;
        var remoteTip = GetBranchTip(repoRoot, remoteIntegrationRef)!;
        if (DirtyTreeRefusal(
                repoRoot,
                "Integration working tree has uncommitted changes; refusing to fast-forward it from origin.") is { } dirtyRefusal)
            return new(
                IntegrationBranchSyncOutcome.Error,
                dirtyRefusal);

        if (EnterIntegrationHead(repoRoot, integrationBranch) is { } headError)
            return new(
                IntegrationBranchSyncOutcome.Error,
                $"Could not check out '{integrationBranch}' for origin synchronization: {headError}");

        var (_, mergeError, mergeCode) = RunGitArgs(
            repoRoot, "merge", "--ff-only", remoteIntegrationRef);
        if (mergeCode != 0)
        {
            _logger.LogWarning(
                "Integration branch {Integration} at {Path} could not fast-forward to origin: {Error}",
                integrationBranch,
                repoRoot,
                mergeError.Trim());
            return new(
                IntegrationBranchSyncOutcome.Error,
                $"Integration branch '{integrationBranch}' could not fast-forward to origin: {mergeError.Trim()}");
        }

        if (PublishIntegrationHead(repoRoot, integrationBranch, localTip) is { } publishError)
            return new(IntegrationBranchSyncOutcome.Error, publishError);

        _logger.LogInformation(
            "Integration branch {Integration} at {Path} fast-forwarded from {Before} to {After}",
            integrationBranch,
            repoRoot,
            AbbreviateSha(localTip),
            AbbreviateSha(remoteTip));
        return new(IntegrationBranchSyncOutcome.FastForwarded);
    }

    /// <summary>
    /// Brings the integration lane (<see cref="IntegrationLaneRef"/>) up to the
    /// published branch before a merge in the Studio-owned worktree (AGT-2996).
    /// The published branch is <c>origin/&lt;branch&gt;</c>; a repository without
    /// an origin publishes nothing but its local branch. Gated merges the push
    /// worker has not published yet stay on the lane, so the next delivery builds
    /// on them. Commits someone made on the developer checkout's local branch are
    /// deliberately not part of the lane: only published history is. A diverged
    /// lane is resolved by <see cref="ResolveLaneDivergence"/>.
    /// </summary>
    private IntegrationBranchSyncResult SynchronizeIntegrationLane(
        string repoRoot,
        string integrationBranch,
        CancellationToken cancellationToken,
        IIntegrationLaneDeliveryLineage? lineage)
    {
        if (RepairCheckoutIntegrity(repoRoot, cancellationToken) is { } damage)
            return new(IntegrationBranchSyncOutcome.Error, damage);
        var fetched = FetchIntegrationBranch(repoRoot, integrationBranch, cancellationToken);
        if (!fetched.Success) return fetched;

        var publishedRef = fetched.Outcome == IntegrationBranchSyncOutcome.NoRemote
            ? $"refs/heads/{integrationBranch}"
            : $"refs/remotes/origin/{integrationBranch}";
        var lane = IntegrationLaneRef(integrationBranch);
        var laneTip = GetBranchTip(repoRoot, lane);
        var publishedTip = GetBranchTip(repoRoot, publishedRef);
        var bothKnown = laneTip is not null && publishedTip is not null;
        var laneContainsPublished = bothKnown ? TryIsAncestor(repoRoot, publishedTip!, laneTip!) : false;
        var publishedContainsLane = bothKnown ? TryIsAncestor(repoRoot, laneTip!, publishedTip!) : false;
        if (laneContainsPublished is null || publishedContainsLane is null)
            return new(IntegrationBranchSyncOutcome.Error,
                $"{CheckoutDamagePrefix} at {repoRoot}: could not compare {laneTip} and {publishedTip}.");
        var action = IntegrationLanePolicy.DecideSync(new IntegrationLaneSyncState(
            laneTip,
            publishedTip,
            LaneContainsPublished: laneContainsPublished == true,
            PublishedContainsLane: publishedContainsLane == true));

        switch (action)
        {
            case IntegrationLaneSyncAction.Seed:
            case IntegrationLaneSyncAction.FastForward:
                if (UpdateLaneRef(repoRoot, integrationBranch, publishedTip!, laneTip) is { } moveError)
                    return new(IntegrationBranchSyncOutcome.Error, moveError);
                _logger.LogInformation(
                    "Integration lane {Lane} at {Path} {Action} to {Published} {Sha}",
                    lane,
                    repoRoot,
                    action == IntegrationLaneSyncAction.Seed ? "seeded" : "fast-forwarded",
                    publishedRef,
                    AbbreviateSha(publishedTip!));
                return new(IntegrationBranchSyncOutcome.FastForwarded);
            case IntegrationLaneSyncAction.KeepPending:
                return new(IntegrationBranchSyncOutcome.LocalAhead);
            case IntegrationLaneSyncAction.Diverged:
                return ResolveLaneDivergence(
                    repoRoot, integrationBranch, publishedRef, laneTip!, publishedTip!, lineage);
            default:
                return new(fetched.Outcome == IntegrationBranchSyncOutcome.NoRemote
                    ? IntegrationBranchSyncOutcome.NoRemote
                    : IntegrationBranchSyncOutcome.UpToDate);
        }
    }

    /// <summary>Checks ancestry or full-tree containment at a known published tip.</summary>
    public bool IsDeliveryPublished(string repoRoot, string deliverySha, string publishedTip)
        => TryIsDeliveryPublished(repoRoot, deliverySha, publishedTip) == true;

    private bool? TryIsDeliveryPublished(string repoRoot, string deliverySha, string publishedTip)
    {
        if (!ReviewSubjectStore.IsValidResultSha(deliverySha)
            || !ReviewSubjectStore.IsValidResultSha(publishedTip)) return null;
        if (TryIsAncestor(repoRoot, deliverySha, publishedTip) == true) return true;
        return TryMergeDeliveryTree(repoRoot, deliverySha, publishedTip, () => ReadPublicationTree(repoRoot, publishedTip));
    }

    private string? ReadPublicationTree(string root, string tip)
    {
        var (tree, _, code) = RunGitArgs(root, "rev-parse", $"{tip}^{{tree}}");
        return code == 0 ? tree.Trim() : null;
    }

    private bool? TryMergeDeliveryTree(string root, string delivery, string tip, Func<string?> readTree)
    {
        // git cherry omits merge commits, including changes made while resolving
        // conflicts. A clean virtual merge contains the delivery's full tree.
        // It is published only when that merge adds nothing to the published tree.
        var (mergedTree, _, mergeCode) = RunGitArgs(
            root, "merge-tree", "--write-tree", tip, delivery);
        if (mergeCode != 0) return mergeCode == 1 ? false : null;
        return readTree() is { } tree
            ? string.Equals(mergedTree.Trim(), tree, StringComparison.Ordinal) : null;
    }

    internal IntegrationBranchSyncResult FetchIntegrationBranch(
        string repoRoot,
        string integrationBranch,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new(
                IntegrationBranchSyncOutcome.Error,
                "Could not resolve repository root for the integration branch sync.");
        if (!IsLikelyBranchName(integrationBranch))
            return new(
                IntegrationBranchSyncOutcome.Error,
                $"Invalid integration branch '{integrationBranch}'.");
        if (!HasRemote(repoRoot, "origin"))
            return new(IntegrationBranchSyncOutcome.NoRemote);

        var remoteIntegrationRef = $"refs/remotes/origin/{integrationBranch}";
        var fetchTarget = $"+refs/heads/{integrationBranch}:{remoteIntegrationRef}";
        var (fetchCode, _, fetchError, fetchFailure) = FetchWithCatchUpBudget(
            repoRoot, cancellationToken, "fetch", "--no-tags", "origin", fetchTarget);
        if (fetchCode != 0)
        {
            var detail =
                $"Integration branch '{integrationBranch}' could not be fetched from origin: {fetchError.Trim()}";
            _logger.LogWarning(
                "Integration branch sync failed for origin/{Integration} at {Path}: {Error}",
                integrationBranch,
                repoRoot,
                fetchError.Trim());
            return new(IntegrationBranchSyncOutcome.Error, detail)
            {
                GitTimedOut = fetchFailure == GitProcessFailureKind.TimedOut,
            };
        }
        return new(IntegrationBranchSyncOutcome.UpToDate);
    }

    /// <summary>Checks a delivery against freshly fetched publication; exactCommit requires commit ancestry.</summary>
    public PublishedDeliveryContainment CheckPublishedDelivery(
        string repoRoot, string branch, string deliverySha, CancellationToken cancellationToken = default,
        bool exactCommit = false)
    {
        if (!ReviewSubjectStore.IsValidResultSha(deliverySha)) return PublishedDeliveryContainment.Unavailable;
        var published = FetchPublishedIntegrationTip(repoRoot, branch, cancellationToken);
        if (published is null) return PublishedDeliveryContainment.Unavailable;
        return (exactCommit
            ? TryIsAncestor(repoRoot, deliverySha, published)
            : TryIsDeliveryPublished(repoRoot, deliverySha, published)) switch
        {
            true => PublishedDeliveryContainment.Contained,
            false => PublishedDeliveryContainment.Missing,
            null => PublishedDeliveryContainment.Unavailable,
        };
    }

    /// <summary>
    /// Fetches and verifies the exact fenced result produced by a remote runner,
    /// then merges that immutable commit into the configured integration branch.
    /// The delivery branch name and SHA come from <c>review-subject.json</c>.
    /// Acceptance must never guess <c>task/&lt;slug&gt;</c> for a remote run or
    /// silently merge a branch head that advanced after review.
    /// </summary>
    public MergeIntoIntegrationResult MergeRemoteDeliveryIntoIntegration(
        string repoRoot,
        string deliveryBranch,
        string expectedResultSha,
        string integrationBranch,
        CancellationToken cancellationToken = default,
        string? mergeSubject = null)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: "Repo root does not exist.");
        if (!IsLikelyBranchName(deliveryBranch))
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: $"Invalid delivery branch '{deliveryBranch}'.");
        if (!ReviewSubjectStore.IsValidResultSha(expectedResultSha))
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: "Remote delivery has no valid fenced result SHA.");
        if (!IsLikelyBranchName(integrationBranch))
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: $"Invalid integration branch '{integrationBranch}'.");
        if (!HasRemote(repoRoot, "origin"))
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: "Remote delivery cannot be fetched because origin is not configured.");

        var synchronized = SynchronizeIntegrationBranch(repoRoot, integrationBranch, cancellationToken);
        if (!synchronized.Success)
            return MergeIntoIntegrationResult.Failed(
                AcceptedIntegrationFailureCodes.ForBranchSync(synchronized),
                synchronized.Error);

        var fetched = FetchFencedDelivery(repoRoot, deliveryBranch, expectedResultSha, cancellationToken);
        if (fetched is not null) return fetched;

        return MergeRefIntoIntegration(
            repoRoot,
            expectedResultSha,
            integrationBranch,
            mergeSubject,
            cancellationToken,
            deliveryBranch.StartsWith(DossierDeliveryBranchPrefix, StringComparison.Ordinal)
                ? _studioCommitIdentity.GitEnvironment() : null);
    }

    /// <summary>
    /// Fetches a fenced Remote delivery branch into <c>refs/remotes/origin/</c>
    /// and proves that its tip is the reviewed result SHA, without touching any
    /// integration ref. A pre-merge inspection (the concept Dossier placement
    /// check) reads the delivery's objects through this; the merge itself runs
    /// the same fetch again. Returns null on success, else the git error.
    /// </summary>
    public string? FetchFencedDeliveryForInspection(
        string repoRoot,
        string deliveryBranch,
        string expectedResultSha,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return "Repo root does not exist.";
        if (!IsLikelyBranchName(deliveryBranch))
            return $"Invalid delivery branch '{deliveryBranch}'.";
        if (!ReviewSubjectStore.IsValidResultSha(expectedResultSha))
            return "Remote delivery has no valid fenced result SHA.";
        if (!HasRemote(repoRoot, "origin"))
            return "Remote delivery cannot be fetched because origin is not configured.";
        return FetchFencedDelivery(repoRoot, deliveryBranch, expectedResultSha, cancellationToken)?.Error;
    }

    private MergeIntoIntegrationResult? FetchFencedDelivery(
        string repoRoot,
        string deliveryBranch,
        string expectedResultSha,
        CancellationToken cancellationToken)
    {
        var remoteRef = $"refs/remotes/origin/{deliveryBranch}";
        var fetchSource = $"refs/heads/{deliveryBranch}";
        var fetchTarget = $"+{fetchSource}:{remoteRef}";
        var (fetchCode, _, fetchError, fetchFailure) = FetchWithCatchUpBudget(
            repoRoot, cancellationToken, "fetch", "--no-tags", "origin", fetchTarget);
        if (fetchCode != 0)
        {
            var reason = $"Delivery branch '{deliveryBranch}' could not be fetched from origin: {fetchError.Trim()}";
            return fetchFailure == GitProcessFailureKind.TimedOut
                ? MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.GitCommandTimeout, reason)
                : MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.NoTaskBranch, error: reason);
        }

        var (fetchedSha, verifyError, verifyCode) = RunGitArgs(
            repoRoot, "rev-parse", "--verify", $"{remoteRef}^{{commit}}");
        if (verifyCode != 0)
        {
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: $"Fetched delivery branch '{deliveryBranch}' is not a commit: {verifyError.Trim()}");
        }

        var actualResultSha = fetchedSha.Trim();
        if (!string.Equals(actualResultSha, expectedResultSha, StringComparison.OrdinalIgnoreCase))
        {
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: $"Fenced delivery mismatch for '{deliveryBranch}': review expects {AbbreviateSha(expectedResultSha)}, origin has {AbbreviateSha(actualResultSha)}.");
        }
        return null;
    }

    private static string AbbreviateSha(string sha)
        => sha[..Math.Min(8, sha.Length)];

    private string? DirtyTreeRefusal(string repoRoot, string refusal)
    {
        var (isRepo, changed) = ReadChangedPathsAtRoot(repoRoot);
        if (!isRepo || changed.Count == 0) return null;
        return $"{refusal} Dirty files: {string.Join(", ", changed)}.";
    }

    /// <summary>
    /// True when the working tree at <paramref name="root"/> is a linked git
    /// worktree rather than the repository's primary checkout. Checking a branch
    /// out in a linked worktree takes that branch away from every other checkout
    /// of the same repository, so the Studio-owned integration worktree works on
    /// a detached HEAD instead (see <see cref="EnterIntegrationHead"/>).
    /// </summary>
    private bool IsLinkedWorktree(string root)
    {
        // The repository files answer it for a work tree root; otherwise one
        // process answers both, one line each (AGT-3567: the merge path asks
        // several times per integration).
        if (GitRefFiles.IsLinkedWorktree(root) is { } linked) return linked;
        var (output, _, code) = RunGitArgs(root, "rev-parse", "--git-dir", "--git-common-dir");
        if (code != 0) return false;
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 2 && !string.Equals(lines[0], lines[1], StringComparison.OrdinalIgnoreCase);
    }

    private bool IsIntegrationHeadAttached(string root, string integrationBranch)
    {
        switch (GitRefFiles.TryReadAbbreviatedHead(root, out var fromFiles))
        {
            case GitRefFileAnswer.Found: return string.Equals(fromFiles, integrationBranch, StringComparison.Ordinal);
            case GitRefFileAnswer.Absent: return false;
        }
        var (currentRaw, _, headCode) = RunGitArgs(root, "rev-parse", "--abbrev-ref", "HEAD");
        return headCode == 0
            && string.Equals(currentRaw.Trim(), integrationBranch, StringComparison.Ordinal);
    }

    /// <summary>
    /// The ref Studio's integration lane keeps for <paramref name="branch"/>
    /// (AGT-2996). Merges, build gates, and rollbacks in the integration worktree
    /// move this ref and never <c>refs/heads/&lt;branch&gt;</c>: a linked worktree
    /// shares its branches with the developer checkout, so moving the branch
    /// itself handed every un-gated merge to anyone who pushed from there. The
    /// local branch follows only after the integration push worker published the
    /// gated result (<see cref="ReleaseIntegrationBranchToCheckout"/>).
    /// </summary>
    public static string IntegrationLaneRef(string branch) => $"refs/agent-studio/integration/{branch}";

    /// <summary>
    /// The ref that carries the integration line of <paramref name="branch"/>:
    /// the lane ref once an integration created it, otherwise the branch itself
    /// (a repository that has not integrated since AGT-2996, or a task branch
    /// passed through a lane primitive).
    /// </summary>
    public string IntegrationLineRef(string repoRoot, string branch)
    {
        if (!IsLikelyBranchName(branch)) return branch;
        var lane = IntegrationLaneRef(branch);
        return GetBranchTip(repoRoot, lane) is null ? branch : lane;
    }

    /// <summary>The merge and gate anchor before a lane exists. A lagging local
    /// checkout branch is never used as the base when origin has published a
    /// newer tip. Pending gated merges still take precedence on the lane.</summary>
    public string IntegrationBaseRef(string repoRoot, string branch)
    {
        var lane = IntegrationLaneRef(branch);
        if (GetBranchTip(repoRoot, lane) is not null) return lane;
        return PublishedIntegrationRef(repoRoot, branch);
    }

    /// <summary>Base for local task worktrees. The integration lane can contain
    /// gated merges not yet published, so local tasks use the published ref.</summary>
    public string PublishedIntegrationRef(string repoRoot, string branch)
    {
        var published = $"refs/remotes/origin/{branch}";
        // A configured origin with no tracking ref must fail resolution. Falling
        // back to the held local branch could seed a merge from a stale checkout.
        return HasRemote(repoRoot, "origin") ? published : $"refs/heads/{branch}";
    }

    /// <summary>Base for local task worktrees: the published ref when it
    /// resolves, else the local branch. Every Studio push that can leave a
    /// holder lagging also writes the tracking ref, so the fallback only
    /// applies to a branch origin has never carried for this checkout.</summary>
    public string TaskWorktreeBaseRef(string repoRoot, string branch)
    {
        var published = PublishedIntegrationRef(repoRoot, branch);
        return GetBranchTip(repoRoot, published) is not null ? published : $"refs/heads/{branch}";
    }

    /// <summary>
    /// The integration line a merge primitive reads and moves at
    /// <paramref name="repoRoot"/>. Only the detached, Studio-owned integration
    /// worktree integrates on the lane; a primary checkout that runs a merge
    /// itself holds the branch and moves it directly.
    /// </summary>
    private string IntegrationLineAt(string repoRoot, string branch)
        => IsLinkedWorktree(repoRoot) ? IntegrationLineRef(repoRoot, branch) : branch;

    /// <summary>
    /// Puts the working tree at <paramref name="repoRoot"/> onto the commit of
    /// <paramref name="integrationBranch"/> so a merge can run there. A checkout
    /// that already carries the branch keeps it and git advances the ref itself;
    /// the Studio-owned integration worktree is detached at the tip of the
    /// integration lane, and <see cref="PublishIntegrationHead"/> moves the lane
    /// afterwards. Returns the git error, or null on success.
    /// </summary>
    private string? EnterIntegrationHead(string repoRoot, string integrationBranch)
    {
        if (IsIntegrationHeadAttached(repoRoot, integrationBranch)) return null;

        var (_, error, code) = IsLinkedWorktree(repoRoot)
            ? RunGitArgs(repoRoot, "checkout", "--detach", IntegrationLineRef(repoRoot, integrationBranch))
            : RunGitArgs(repoRoot, "checkout", integrationBranch);
        if (code == 0) return null;

        _logger.LogWarning(
            "Integration head could not be placed on {Branch} at {Path}: {Error}",
            integrationBranch, repoRoot, error.Trim());
        return error.Trim();
    }

    /// <summary>
    /// Moves the integration lane of <paramref name="integrationBranch"/> onto
    /// the commit the detached integration worktree just produced,
    /// compare-and-swapped against <paramref name="expectedPreviousTip"/> so a
    /// concurrent mutation is never overwritten. The local branch, and with it
    /// the developer checkout, is left alone until the gated result is published
    /// (AGT-2996). Returns the failure reason, or null on success.
    /// </summary>
    private string? PublishIntegrationHead(
        string repoRoot,
        string integrationBranch,
        string? expectedPreviousTip)
    {
        if (IsIntegrationHeadAttached(repoRoot, integrationBranch)) return null;

        var head = ReadHeadShaAt(repoRoot);
        if (string.IsNullOrWhiteSpace(head))
            return "Could not read the integration worktree HEAD after the merge.";

        var lane = IntegrationLaneRef(integrationBranch);
        var laneTip = GetBranchTip(repoRoot, lane);
        if (string.Equals(laneTip, head, StringComparison.OrdinalIgnoreCase))
            return null;

        return UpdateLaneRef(repoRoot, integrationBranch, head!, laneTip is null ? null : expectedPreviousTip);
    }

    /// <summary>
    /// Compare-and-swap on the integration lane. A null
    /// <paramref name="expectedPreviousTip"/> creates the lane and fails when it
    /// already exists, so two writers can never both seed it.
    /// </summary>
    private string? UpdateLaneRef(
        string repoRoot,
        string integrationBranch,
        string newSha,
        string? expectedPreviousTip,
        bool retryOnTimeout = false)
    {
        if (!IsLikelyBranchName(integrationBranch)) return $"Invalid integration branch '{integrationBranch}'.";
        if (!IsLikelyShaOrRef(newSha)) return $"Invalid integration commit '{newSha}'.";

        var lane = IntegrationLaneRef(integrationBranch);
        var args = new[] { "update-ref", lane, newSha, expectedPreviousTip ?? string.Empty };
        var (_, updateError, updateCode) = retryOnTimeout
            ? RollbackGitArgs(repoRoot, args)
            : RunGitArgs(repoRoot, args);
        if (updateCode == 0
            || (retryOnTimeout && string.Equals(GetBranchTip(repoRoot, lane), newSha, StringComparison.OrdinalIgnoreCase)))
            return null;

        _logger.LogWarning(
            "Integration lane {Lane} at {Path} could not be moved to {Sha}: {Error}",
            lane, repoRoot, AbbreviateSha(newSha), updateError.Trim());
        return $"Integration lane of '{integrationBranch}' could not be moved to {AbbreviateSha(newSha)}: {updateError.Trim()}";
    }

    /// <summary>
    /// Moves the local branch after publication. A holder checkout must move
    /// its index and working tree with HEAD, so a failed merge leaves its ref
    /// untouched. The Studio integration lane remains the merge base.
    /// </summary>
    private string? AdvanceIntegrationBranch(
        string repoRoot,
        string integrationBranch,
        string newSha,
        string? expectedPreviousTip)
    {
        if (WorktreeHolding(repoRoot, integrationBranch) is { } holder)
        {
            var (_, forwardError, forwardCode) = RunGitArgs(holder, "merge", "--ff-only", newSha);
            if (forwardCode == 0)
            {
                _logger.LogInformation(
                    "Checkout {Path} was fast-forwarded with {Branch} to {Sha}",
                    holder, integrationBranch, AbbreviateSha(newSha));
                _checkoutLagStates.TryRemove(LagKey(holder, integrationBranch), out _);
                _fastForwardedCheckouts[LagKey(holder, integrationBranch)] = newSha;
                return null;
            }
            RecordCheckoutLag(holder, integrationBranch, newSha, forwardError.Trim());
            return $"{holder} is behind {integrationBranch}; checkout fast-forward failed: {forwardError.Trim()}";
        }

        return UpdateBranchRef(repoRoot, integrationBranch, newSha, expectedPreviousTip);
    }

    private static string LagKey(string checkout, string branch) => $"{Path.GetFullPath(checkout)}|{branch}";

    private void RecordCheckoutLag(string checkout, string branch, string publishedSha, string reason)
    {
        var localSha = GetBranchTip(checkout, $"refs/heads/{branch}");
        var (countRaw, _, countCode) = RunGitArgs(checkout, "rev-list", "--count", $"{localSha}..{publishedSha}");
        var count = countCode == 0 && int.TryParse(countRaw.Trim(), out var n) ? n : 0;
        var state = $"{localSha}|{publishedSha}|{reason}";
        var key = LagKey(checkout, branch);
        if (_checkoutLagStates.TryGetValue(key, out var previous) && previous == state) return;
        _checkoutLagStates[key] = state;
        _logger.LogWarning(
            "{Checkout} is {Behind} commits behind {Branch}; reason: {Reason}",
            checkout, count, branch, reason);
    }

    /// <summary>Reports whether a checked-out integration branch follows its
    /// published remote ref. No fetch or mutation occurs on this read path.</summary>
    public DeveloperCheckoutSyncResult GetDeveloperCheckoutStatus(string repoRoot, string branch)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot) || !IsLikelyBranchName(branch))
            return new("invalid", repoRoot, branch, null, null, 0, [], null, "Repository or branch is invalid.");
        var holder = WorktreeHolding(repoRoot, branch);
        if (holder is null)
        {
            var (rootDirtyRaw, rootDirtyError, rootDirtyCode) = RunGitReadonly(repoRoot, "status --porcelain=v1 --untracked-files=all");
            if (rootDirtyCode != 0)
                return new("error", repoRoot, branch, null, null, 0, [], null, rootDirtyError.Trim());
            var rootDirty = rootDirtyCode == 0
                ? rootDirtyRaw.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.Length > 3 ? line[3..].TrimEnd('\r') : line.TrimEnd('\r')).ToArray()
                : [];
            var (rootLockRaw, _, rootLockCode) = RunGitArgs(repoRoot, "rev-parse", "--git-path", "index.lock");
            var rootLockPath = rootLockCode == 0 ? Path.GetFullPath(rootLockRaw.Trim(), repoRoot) : null;
            if (rootLockPath is not null && !File.Exists(rootLockPath)) rootLockPath = null;
            return new("not-checked-out", repoRoot, branch, GetBranchTip(repoRoot, $"refs/heads/{branch}"),
                GetBranchTip(repoRoot, $"refs/remotes/origin/{branch}"), 0, rootDirty, rootLockPath,
                "No checkout holds this branch.");
        }

        var localSha = GetBranchTip(holder, $"refs/heads/{branch}");
        // The published remote-tracking ref is the base for a new integration.
        // The Studio lane may contain later gated merges and is never a sync target.
        var publishedSha = GetBranchTip(holder, $"refs/remotes/origin/{branch}");
        if (publishedSha is null)
            return new("no-published-ref", holder, branch, localSha, null, 0, [], null,
                $"origin/{branch} is unavailable.");
        if (localSha is null)
            return new("missing-branch", holder, branch, null, publishedSha, 0, [], null,
                $"Local branch '{branch}' is unavailable.");

        var (countRaw, _, countCode) = RunGitArgs(holder, "rev-list", "--count", $"{localSha}..{publishedSha}");
        var behind = countCode == 0 && int.TryParse(countRaw.Trim(), out var n) ? n : 0;
        var (lockRaw, _, lockCode) = RunGitArgs(holder, "rev-parse", "--git-path", "index.lock");
        var lockPath = lockCode == 0 ? Path.GetFullPath(lockRaw.Trim(), holder) : null;
        if (lockPath is not null && !File.Exists(lockPath)) lockPath = null;
        if (lockPath is null)
        {
            var (refLockRaw, _, refLockCode) = RunGitArgs(holder, "rev-parse", "--git-path", $"refs/heads/{branch}.lock");
            var refLockPath = refLockCode == 0 ? Path.GetFullPath(refLockRaw.Trim(), holder) : null;
            if (refLockPath is not null && File.Exists(refLockPath)) lockPath = refLockPath;
        }
        var (dirtyRaw, dirtyError, dirtyCode) = RunGitReadonly(holder, "status --porcelain=v1 --untracked-files=all");
        var dirty = dirtyCode == 0
            ? dirtyRaw.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Length > 3 ? line[3..].TrimEnd('\r') : line.TrimEnd('\r')).ToArray()
            : [];
        if (dirtyCode != 0)
            return new("error", holder, branch, localSha, publishedSha, behind, dirty, lockPath, dirtyError.Trim());
        if (string.Equals(localSha, publishedSha, StringComparison.OrdinalIgnoreCase))
            return new("up-to-date", holder, branch, localSha, publishedSha, 0, dirty, lockPath, null);
        var contained = TryIsAncestor(holder, localSha, publishedSha);
        if (contained is null)
            return new("error", holder, branch, localSha, publishedSha, behind, dirty, lockPath,
                $"{CheckoutDamagePrefix}: could not compare {localSha} and {publishedSha} at {holder}.");
        if (contained == false)
            return new("diverged", holder, branch, localSha, publishedSha, behind, dirty, lockPath,
                $"Local {branch} has commits outside origin/{branch}.");
        var reason = lockPath is not null ? $"Index lock exists: {lockPath}"
            : dirty.Length > 0 ? $"Dirty files: {string.Join(", ", dirty)}"
            : "Checkout has not been synced.";
        if (_checkoutLagStates.TryGetValue(LagKey(holder, branch), out var recorded)
            && recorded.StartsWith($"{localSha}|{publishedSha}|", StringComparison.OrdinalIgnoreCase))
            reason = recorded[(localSha.Length + publishedSha.Length + 2)..];
        return new("behind", holder, branch, localSha, publishedSha, behind, dirty, lockPath, reason);
    }

    /// <summary>Refreshes origin before showing checkout lag to an operator.</summary>
    public DeveloperCheckoutSyncResult ObserveDeveloperCheckoutStatus(
        string repoRoot, string branch, CancellationToken ct = default)
    {
        var fetched = FetchIntegrationBranch(repoRoot, branch, ct);
        if (!fetched.Success || fetched.Outcome == IntegrationBranchSyncOutcome.NoRemote)
            return new("fetch-failed", repoRoot, branch, null, null, 0, [], null,
                fetched.Error ?? $"origin/{branch} is unavailable.");
        return GetDeveloperCheckoutStatus(repoRoot, branch);
    }

    /// <summary>Fetches the published branch and fast-forwards a clean holder
    /// checkout only. The caller handles dirty files, locks and divergence.</summary>
    public DeveloperCheckoutSyncResult SyncDeveloperCheckout(string repoRoot, string branch, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot) || !IsLikelyBranchName(branch))
            return GetDeveloperCheckoutStatus(repoRoot, branch);
        var fetched = FetchIntegrationBranch(repoRoot, branch, ct);
        if (!fetched.Success || fetched.Outcome == IntegrationBranchSyncOutcome.NoRemote)
            return new("fetch-failed", repoRoot, branch, null, null, 0, [], null,
                fetched.Error ?? $"origin/{branch} is unavailable.");
        var status = GetDeveloperCheckoutStatus(repoRoot, branch);
        if (status.Status != "behind")
            return status;
        return AdvanceObservedCheckout(repoRoot, branch, status, equivalent: false);
    }

    private DeveloperCheckoutSyncResult AdvanceObservedCheckout(
        string repoRoot, string branch, DeveloperCheckoutSyncResult status, bool equivalent, bool allowDirtyFastForward = false)
    {
        if (status.LockFile is not null) return status with { Status = "locked" };
        if (status.DirtyFiles.Count > 0 && (equivalent || !allowDirtyFastForward))
            return status with { Status = "dirty" };
        var (_, error, code) = equivalent
            ? RunGitArgs(status.Checkout, "reset", "--keep", status.PublishedSha!)
            : RunGitArgs(status.Checkout, "merge", "--ff-only", status.PublishedSha!);
        if (code != 0)
            return GetDeveloperCheckoutStatus(repoRoot, branch) with
            {
                Status = "merge-failed",
                Reason = error.Trim()
            };
        _checkoutLagStates.TryRemove(LagKey(status.Checkout, branch), out _);
        return GetDeveloperCheckoutStatus(repoRoot, branch) with { Status = "fast-forwarded" };
    }

    /// <summary>Switches the registered developer checkout onto an unheld integration branch.</summary>
    public DeveloperCheckoutSyncResult SwitchDeveloperCheckout(string repoRoot, string branch, CancellationToken ct = default)
    {
        var status = GetDeveloperCheckoutStatus(repoRoot, branch);
        if (status.Status != "not-checked-out") return status;
        if (status.LockFile is not null) return status with { Status = "locked", Reason = "Checkout index is locked." };
        if (status.DirtyFiles.Count > 0) return status with { Status = "dirty", Reason = "Checkout has uncommitted files." };
        var (_, error, code) = RunGitArgs(repoRoot, "checkout", branch);
        if (code != 0) return status with { Status = "switch-failed", Reason = error.Trim() };
        return GetDeveloperCheckoutStatus(repoRoot, branch) with { Status = "switched" };
    }

    /// <summary>
    /// Fast-forwards <paramref name="integrationBranch"/> onto an already rebased
    /// <paramref name="sourceRef"/>. The local worktree-run integration used to do
    /// this with <c>git merge --ff-only</c> inside the developer checkout, which
    /// silently required that checkout to have the integration branch out
    /// (AGT-2832). The rebase happens in the task worktree. An unheld branch
    /// can advance by reference; a holder must fast-forward through Git or the
    /// local integration reports an error without moving the branch.
    /// </summary>
    public GitWorktreeResult FastForwardIntegrationBranch(
        string repoRoot,
        string integrationBranch,
        string sourceRef)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitWorktreeResult(false, null, "Repo root does not exist.");
        if (!IsLikelyBranchName(integrationBranch))
            return new GitWorktreeResult(false, null, $"Invalid integration branch '{integrationBranch}'.");
        if (!IsLikelyBranchName(sourceRef))
            return new GitWorktreeResult(false, null, $"Invalid source ref '{sourceRef}'.");

        var sourceSha = GetBranchTip(repoRoot, sourceRef);
        if (string.IsNullOrWhiteSpace(sourceSha))
            return new GitWorktreeResult(false, repoRoot, $"Could not resolve the tip of '{sourceRef}'.");

        var branchTip = GetBranchTip(repoRoot, integrationBranch);
        if (string.IsNullOrWhiteSpace(branchTip))
            return new GitWorktreeResult(false, repoRoot, $"Could not resolve the tip of '{integrationBranch}'.");
        if (string.Equals(branchTip, sourceSha, StringComparison.OrdinalIgnoreCase))
            return new GitWorktreeResult(true, repoRoot, null);

        if (!IsAncestor(repoRoot, integrationBranch, sourceRef))
        {
            return new GitWorktreeResult(
                false,
                repoRoot,
                $"'{sourceRef}' is not a fast-forward of '{integrationBranch}'.");
        }

        var compatibility = VerifyRuntimeAssetPublicationAsync(repoRoot, integrationBranch, branchTip, sourceSha!,
            CancellationToken.None).GetAwaiter().GetResult();
        if (!compatibility.Allowed)
            return new GitWorktreeResult(false, repoRoot, compatibility.Detail);
        if (GetRefShaFresh(repoRoot, $"refs/heads/{integrationBranch}") != branchTip)
            return new GitWorktreeResult(false, repoRoot, "The local integration tip moved before publication.");

        if (AdvanceIntegrationBranch(repoRoot, integrationBranch, sourceSha!, branchTip) is { } error)
            return new GitWorktreeResult(false, repoRoot, error);

        _logger.LogInformation(
            "Fast-forwarded {Integration} to {Source} at {Sha}",
            integrationBranch, sourceRef, AbbreviateSha(sourceSha!));
        return new GitWorktreeResult(true, repoRoot, null);
    }

    /// <summary>Synchronize a published batch through a checked-out branch, never a ref-only advance.</summary>
    public GitWorktreeResult FastForwardPublishedBatchCheckout(
        string repoRoot, string integrationBranch, string testedCandidateSha)
    {
        if (!IsLikelyBranchName(integrationBranch)
            || !ReviewSubjectStore.IsValidResultSha(testedCandidateSha))
            return new GitWorktreeResult(false, repoRoot, "Invalid published batch subject.");
        var before = GetBranchTip(repoRoot, integrationBranch);
        if (before is null || !IsAncestor(repoRoot, before, testedCandidateSha))
            return new GitWorktreeResult(false, repoRoot, "Published batch is not a local fast-forward.");
        if (string.Equals(before, testedCandidateSha, StringComparison.OrdinalIgnoreCase))
            return new GitWorktreeResult(true, repoRoot, null);
        var holder = WorktreeHolding(repoRoot, integrationBranch);
        var temporary = holder is null
            ? Path.Combine(Path.GetTempPath(), "agentstudio-batch-checkout-" + Guid.NewGuid().ToString("N"))
            : null;
        if (temporary is not null)
        {
            var added = WorktreeAddExisting(repoRoot, temporary, integrationBranch);
            if (!added.Success)
                return new GitWorktreeResult(false, repoRoot,
                    added.Error ?? "Published batch checkout could not be opened.");
            holder = temporary;
        }
        try
        {
            var (_, error, code) = RunGitArgs(holder!, "merge", "--ff-only", testedCandidateSha);
            if (code != 0)
            {
                // The batch is already published. A refusing holder checkout
                // only lags: its ref stays put and the lag signal is recorded.
                if (temporary is null)
                    RecordCheckoutLag(holder!, integrationBranch, testedCandidateSha, error.Trim());
                return new GitWorktreeResult(false, holder, error.Trim());
            }
            if (temporary is null)
            {
                _checkoutLagStates.TryRemove(LagKey(holder!, integrationBranch), out _);
                _fastForwardedCheckouts[LagKey(holder!, integrationBranch)] = testedCandidateSha;
            }
            return string.Equals(GetBranchTip(repoRoot, integrationBranch), testedCandidateSha,
                    StringComparison.OrdinalIgnoreCase)
                ? new GitWorktreeResult(true, holder, null)
                : new GitWorktreeResult(false, holder,
                    "Checkout did not advance to the verified remote candidate.");
        }
        finally
        {
            if (temporary is not null) WorktreeRemove(repoRoot, temporary);
        }
    }

    /// <summary>
    /// Compare-and-swap on a local branch ref. <c>git update-ref</c> with an old
    /// value fails instead of overwriting when the branch moved since it was
    /// observed. A branch checked out anywhere is refused before update-ref.
    /// </summary>
    private string? UpdateBranchRef(
        string repoRoot,
        string branch,
        string newSha,
        string? expectedPreviousTip,
        bool retryOnTimeout = false)
    {
        if (!IsLikelyBranchName(branch)) return $"Invalid integration branch '{branch}'.";
        if (!IsLikelyShaOrRef(newSha)) return $"Invalid integration commit '{newSha}'.";
        if (WorktreeHolding(repoRoot, branch) is { } holder)
            return $"Branch '{branch}' is checked out at '{holder}'; move it through that checkout.";

        var refName = $"refs/heads/{branch}";
        var args = string.IsNullOrWhiteSpace(expectedPreviousTip)
            ? new[] { "update-ref", refName, newSha }
            : new[] { "update-ref", refName, newSha, expectedPreviousTip! };
        var (_, updateError, updateCode) = retryOnTimeout
            ? RollbackGitArgs(repoRoot, args)
            : RunGitArgs(repoRoot, args);
        if (updateCode == 0
            || (retryOnTimeout && string.Equals(GetBranchTip(repoRoot, branch), newSha, StringComparison.OrdinalIgnoreCase)))
            return null;

        _logger.LogWarning(
            "Integration branch {Branch} at {Path} could not be advanced to {Sha}: {Error}",
            branch, repoRoot, AbbreviateSha(newSha), updateError.Trim());
        return $"Integration branch '{branch}' could not be advanced to {AbbreviateSha(newSha)}: {updateError.Trim()}";
    }

    /// <summary>
    /// The live checkout of this repository that currently has
    /// <paramref name="branch"/> checked out, if any. In the ordinary local setup
    /// this is the developer's project checkout. The detached integration
    /// worktree is never a holder, so callers that run there always see the other
    /// checkout.
    /// </summary>
    private string? WorktreeHolding(string repoRoot, string branch)
        => ListWorktrees(repoRoot)
            .FirstOrDefault(entry =>
                !entry.IsBare
                && !entry.IsDetached
                && string.Equals(entry.Branch, branch, StringComparison.Ordinal)
                && Directory.Exists(entry.Path))
            ?.Path;

    /// <summary>
    /// Returns the integration line of <paramref name="integrationBranch"/> and
    /// the integration working tree to <paramref name="toSha"/> after a gate
    /// rejected a merge this process created. The detached integration worktree
    /// needs both halves - working tree and lane ref. The developer checkout
    /// never received the rejected merge (AGT-2996), so it is not touched. Only
    /// a repository that still integrates on the branch itself (no lane yet)
    /// returns a checkout that was fast-forwarded along, and only while it is
    /// clean and still sits exactly on the commit being rolled back.
    /// </summary>
    public GitWorktreeResult ResetIntegrationBranch(string repoRoot, string integrationBranch, string toSha)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitWorktreeResult(false, null, "Repo root does not exist.");
        if (!IsLikelyBranchName(integrationBranch))
            return new GitWorktreeResult(false, null, $"Invalid integration branch '{integrationBranch}'.");
        if (!IsLikelyShaOrRef(toSha))
            return new GitWorktreeResult(false, null, $"Invalid rollback commit '{toSha}'.");

        if (IsIntegrationHeadAttached(repoRoot, integrationBranch))
            return ResetHardForIntegrationRollback(repoRoot, toSha);

        if (IntegrationLineAt(repoRoot, integrationBranch) is var line
            && !string.Equals(line, integrationBranch, StringComparison.Ordinal))
        {
            var laneTip = GetBranchTip(repoRoot, line);
            var laneReset = ResetHardForIntegrationRollback(repoRoot, toSha);
            if (!laneReset.Success
                || string.Equals(laneTip, toSha, StringComparison.OrdinalIgnoreCase))
                return laneReset;
            return UpdateLaneRef(repoRoot, integrationBranch, toSha, laneTip, retryOnTimeout: true) is { } laneError
                ? new GitWorktreeResult(false, repoRoot, laneError)
                : laneReset;
        }

        var rolledBackFrom = GetBranchTip(repoRoot, integrationBranch);
        // Observed before the ref moves: afterwards the holder's HEAD already
        // resolves through the rolled-back branch and cannot be recognised.
        var forwardedCheckout = FastForwardedCheckout(repoRoot, integrationBranch, rolledBackFrom);
        var reset = ResetHardForIntegrationRollback(repoRoot, toSha);
        if (!reset.Success) return reset;

        if (string.Equals(rolledBackFrom, toSha, StringComparison.OrdinalIgnoreCase))
            return reset;

        if (forwardedCheckout is not null)
        {
            var restored = ResetHardForIntegrationRollback(forwardedCheckout, toSha);
            if (!restored.Success)
            {
                _logger.LogWarning(
                    "Checkout {Path} could not be returned to {Sha} after the {Branch} rollback: {Error}",
                    forwardedCheckout, AbbreviateSha(toSha), integrationBranch, restored.Error);
                return restored;
            }
            _fastForwardedCheckouts.TryRemove(LagKey(forwardedCheckout, integrationBranch), out _);
            return reset;
        }
        if (WorktreeHolding(repoRoot, integrationBranch) is { } holder)
            return new GitWorktreeResult(false, repoRoot,
                $"Rollback left checked-out branch '{integrationBranch}' at {holder} untouched; this process did not fast-forward it.");
        if (UpdateBranchRef(repoRoot, integrationBranch, toSha, rolledBackFrom, retryOnTimeout: true) is { } error)
            return new GitWorktreeResult(false, repoRoot, error);
        return reset;
    }

    /// <summary>
    /// The checkout that this process fast-forwarded along with the integration
    /// branch and that may therefore be returned with it: it still holds the
    /// branch, still sits exactly on the commit being rolled back, and carries
    /// no uncommitted work of its own. Anything else is left untouched.
    /// </summary>
    private string? FastForwardedCheckout(
        string repoRoot,
        string integrationBranch,
        string? rolledBackFrom)
    {
        if (string.IsNullOrWhiteSpace(rolledBackFrom)) return null;
        if (WorktreeHolding(repoRoot, integrationBranch) is not { } holder) return null;
        if (!string.Equals(ReadHeadShaAt(holder), rolledBackFrom, StringComparison.OrdinalIgnoreCase)) return null;
        if (!_fastForwardedCheckouts.TryGetValue(LagKey(holder, integrationBranch), out var forwardedSha)
            || !string.Equals(forwardedSha, rolledBackFrom, StringComparison.OrdinalIgnoreCase)) return null;

        if (ReadChangedPathsAtRoot(holder) is (true, { Count: 0 })) return holder;

        _logger.LogInformation(
            "Checkout {Path} is left untouched by the {Branch} rollback because it has uncommitted changes",
            holder, integrationBranch);
        return null;
    }

    /// <summary>
    /// Merges <paramref name="sourceRef"/> into <paramref name="integrationBranch"/>
    /// in the working tree at <paramref name="repoRoot"/> and publishes the
    /// result onto the branch. The publication step is what lets the merge run
    /// in the Studio-owned integration worktree (AGT-2832) without that worktree
    /// having to claim the branch.
    /// </summary>
    private MergeIntoIntegrationResult MergeRefIntoIntegration(
        string repoRoot,
        string sourceRef,
        string integrationBranch,
        string? mergeSubject,
        CancellationToken ct,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        var tipBeforeMerge = GetBranchTip(repoRoot, IntegrationLineAt(repoRoot, integrationBranch));
        var deliveryBeforeMerge = GetBranchTip(repoRoot, sourceRef);
        MergeIntoIntegrationResult merged;
        try
        {
            merged = MergeRefIntoIntegrationCore(repoRoot, sourceRef, integrationBranch, mergeSubject, ct,
                environment: environment);
        }
        catch (IntegrationGitTimeoutException ex)
        {
            return MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.GitCommandTimeout, ex.Message);
        }
        // Finalize the exact target before a multi-line release flow changes its target again.
        if (IntegrationConflictCapture.Active is { } capture && tipBeforeMerge is not null
            && deliveryBeforeMerge is not null
            && (merged.ConflictsResolved || merged.Outcome != MergeIntoIntegrationOutcome.Merged))
            capture.Ledger.Resolve(capture.Project, capture.CardKey, deliveryBeforeMerge,
                integrationBranch, merged.Outcome.IsSuccessfulIntegration() ? "mechanical" : "parked",
                preserveUnion: merged.Outcome.IsSuccessfulIntegration(), integrationTip: tipBeforeMerge);
        if (merged.Outcome is not (MergeIntoIntegrationOutcome.Merged or MergeIntoIntegrationOutcome.MergedAfterRebase))
            return merged;

        if (PublishIntegrationHead(repoRoot, integrationBranch, tipBeforeMerge) is not { } publishError)
            return merged;

        // The merge commit exists but no ref points at it; leave the integration
        // worktree on the tip it started from so the next attempt is clean.
        if (!string.IsNullOrWhiteSpace(tipBeforeMerge))
            ResetHard(repoRoot, tipBeforeMerge!);
        return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: publishError);
    }

    private MergeIntoIntegrationResult MergeRefIntoIntegrationCore(
        string repoRoot,
        string sourceRef,
        string integrationBranch,
        string? mergeSubject,
        CancellationToken ct,
        string? detachedBase = null,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        // AGT-4784: every merge commit below, the fallbacks included, uses this message.
        mergeSubject = CoAuthoredMergeSubject(repoRoot, mergeSubject, sourceRef);
        var integrationLine = detachedBase ?? IntegrationLineAt(repoRoot, integrationBranch);
        if (GetBranchTip(repoRoot, integrationLine) is null)
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: $"Integration branch '{integrationBranch}' does not exist.");

        // Never merge into a dirty tree - that would entangle leftover edits
        // with the delivery merge. Integration runs in the Studio-owned
        // worktree, which is reset before every attempt, so this is a safety
        // net rather than a refusal aimed at a person's working copy.
        var status = RunIntegrationGit(repoRoot,
            ["--no-optional-locks", "status", "--porcelain=v1", "-z", "--untracked-files=normal"], ct);
        if (!status.Success)
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: status.StandardError.Trim());
        if (ParsePorcelainStatus(status.StandardOutput) is { Count: > 0 } changed)
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error:
                $"Integration working tree has uncommitted changes; refusing to merge. Dirty files: {string.Join(", ", changed.Keys.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))}.");

        if (detachedBase is null && EnterIntegrationHead(repoRoot, integrationBranch) is { } headError)
        {
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: $"Could not check out '{integrationBranch}': {headError}");
        }

        // Idempotent: a re-trigger after a successful merge is a clean no-op.
        var integrationTip = GetBranchTip(repoRoot, integrationLine);
        if (string.IsNullOrWhiteSpace(integrationTip))
        {
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: $"Could not resolve the exact tip of integration branch '{integrationBranch}'.");
        }
        var deliveryTip = GetBranchTip(repoRoot, sourceRef);
        if (string.IsNullOrWhiteSpace(deliveryTip))
        {
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: $"Could not resolve the exact delivery tip of '{sourceRef}'.");
        }

        var contained = RunIntegrationGit(repoRoot, ["merge-base", "--is-ancestor", deliveryTip, integrationTip], ct);
        if (contained.ExitCode == 0)
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.AlreadyMerged);

        using var conflictTarget = IntegrationConflictCapture.Pin(deliveryTip, integrationTip, integrationBranch);

        // Merge rounds can put integration commits inside the delivery range.
        // Replay its final tree as one change while the current tip is pinned;
        // commit-by-commit rebase cannot attribute those merge commits.
        var (mergeBaseCode, mergeBaseRaw, _, _) = RunIntegrationGit(
            repoRoot, ["merge-base", deliveryTip, integrationTip], ct);
        var mergeBase = mergeBaseCode == 0 ? mergeBaseRaw.Trim() : null;
        if (mergeBase is not null)
        {
            var (mergeCountCode, merges, mergeCountError, _) = RunIntegrationGit(repoRoot,
                ["rev-list", "--count", "--merges", $"{mergeBase}..{deliveryTip}", RevisionsOnly], ct);
            if (mergeCountCode != 0 || !int.TryParse(merges.Trim(), out var mergeCount))
                return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error,
                    error: $"Could not inspect delivery history: {mergeCountError.Trim()}");
            if (mergeCount > 0 && !string.Equals(mergeBase, integrationTip, StringComparison.OrdinalIgnoreCase))
            {
                var net = TryMechanicalNetChange(repoRoot, deliveryTip, integrationTip, mergeBase, ct);
                if (!net.Success)
                {
                    if (net.FailureKind != MechanicalRebaseFailureKind.Conflict)
                        return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: net.Error);
                    var report = new IntegrationConflictReport
                    {
                        IntegrationBranch = integrationBranch, IntegrationTipSha = integrationTip,
                        DeliverySha = deliveryTip, ConflictedFiles = net.ConflictedFiles.ToList(),
                        ConflictedFileCount = net.ConflictedFiles.Count,
                        Stages = [new() { Stage = "net-change-replay", Outcome = "conflict",
                            ConflictedFileCount = net.ConflictedFiles.Count }],
                    };
                    return MergeIntoIntegrationResult.RequiresAgentRound(net.ConflictedFiles,
                        $"Net-change replay conflicted: {string.Join(", ", net.ConflictedFiles)}.", report);
                }
                if (!string.Equals(GetBranchTip(repoRoot, integrationLine), integrationTip,
                        StringComparison.OrdinalIgnoreCase))
                    return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error,
                        error: $"Integration branch '{integrationBranch}' moved during net-change replay.");
                var (fastForwardCode, _, fastForwardError, _) = RunIntegrationMerge(
                    repoRoot, integrationTip, net.RebasedTip!, ["merge", "--ff-only", net.RebasedTip!], ct);
                if (fastForwardCode != 0)
                    return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error,
                        error: $"Net-change candidate could not advance the integration tip: {fastForwardError.Trim()}");
                return MergeIntoIntegrationResult.MergedAfterRebase(
                    net.RebasedTip!, integrationTip, net.Replacements);
            }
        }

        var directMergeArgs = new[] { "-c", "rerere.enabled=false", "merge", "--no-ff" }
            .Concat(mergeSubject is null ? ["--no-edit"] : new[] { "-m", mergeSubject })
            .Append(sourceRef).ToArray();
        var (directMergeCode, directMergeOutput, directMergeError, _) = RunIntegrationMerge(
            repoRoot, integrationTip, deliveryTip, directMergeArgs, ct, environment);
        IReadOnlyList<string> directConflicts = directMergeCode == 0 ? [] : ListUnmergedFiles(repoRoot);
        TryCaptureIntegrationConflict(repoRoot, directConflicts);
        var reportOnlyConflict = directMergeCode != 0
            && DeliveryReportPathPolicy.IsEnabled(repoRoot)
            && DeliveryReportPathPolicy.AreOnlyReportConflicts(directConflicts);
        if (directMergeCode == 0 || reportOnlyConflict)
        {
            if (reportOnlyConflict)
            {
                var restoreArgs = new[] { "restore", "--source=HEAD", "--staged", "--worktree", "--" }
                    .Concat(directConflicts).ToArray();
                var (_, restoreError, restoreCode) = RunGitArgs(repoRoot, restoreArgs);
                if (restoreCode != 0)
                {
                    RunGitArgs(repoRoot, "merge", "--abort");
                    return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error,
                        error: $"Could not retain integration report paths: {restoreError.Trim()}");
                }
                var args = mergeSubject is null
                    ? new[] { "commit", "--no-edit", "--no-verify" }
                    : ["commit", "-m", mergeSubject, "--no-verify"];
                var (_, commitError, commitCode) = RunGitArgs(repoRoot, args, stdin: null, environment);
                if (commitCode != 0)
                {
                    RunGitArgs(repoRoot, "merge", "--abort");
                    return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error,
                        error: $"Could not commit the delivery merge: {commitError.Trim()}");
                }
            }
            var directMergedSha = ReadHeadShaAt(repoRoot);
            _logger.LogInformation(
                "Merge-into-develop: directly merged {Task} into {Integration} at {Path} ({Sha}); delivery SHAs preserved",
                sourceRef,
                integrationBranch,
                repoRoot,
                directMergedSha);
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Merged,
                mergedSha: directMergedSha) with
                { ConflictsResolved = reportOnlyConflict };
        }

        RunGitArgs(repoRoot, "merge", "--abort");
        if (directConflicts.Count == 0)
        {
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: $"Direct merge failed before conflict recovery: {directMergeError.Trim()}");
        }

        var mechanicalMerge = TryMechanicalMerge(repoRoot, sourceRef, mergeSubject, integrationTip, deliveryTip, ct, environment);
        if (mechanicalMerge.Success)
        {
            _logger.LogInformation(
                "Merge-into-develop: mechanically merged {Task} into {Integration} at {Path} ({Sha}) with recorded three-way resolution; delivery SHAs preserved",
                sourceRef,
                integrationBranch,
                repoRoot,
                mechanicalMerge.MergedSha);
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Merged,
                mergedSha: mechanicalMerge.MergedSha) with { ConflictsResolved = true };
        }
        if (mechanicalMerge.ConflictedFiles.Count == 0)
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: mechanicalMerge.Error);

        var recovery = TryMechanicalRebase(repoRoot, sourceRef, integrationTip, ct);
        if (!recovery.Success)
        {
            if (recovery.FailureKind == MechanicalRebaseFailureKind.Conflict)
            {
                var report = BuildIntegrationConflictReport(
                    repoRoot, integrationBranch,
                    integrationTip,
                    deliveryTip,
                    directConflicts,
                    mechanicalMerge.ConflictedFiles,
                    recovery, directMergeArgs, directMergeOutput + "\n" + directMergeError);
                return MergeIntoIntegrationResult.RequiresAgentRound(
                    directConflicts.Concat(mechanicalMerge.ConflictedFiles).Concat(recovery.ConflictedFiles)
                        .Distinct(StringComparer.Ordinal).ToArray(),
                    report.RenderDetail(),
                    report);
            }

            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: recovery.Error);
        }

        var currentIntegrationTip = detachedBase is null
            ? GetBranchTip(repoRoot, integrationLine) : ReadHeadShaAt(repoRoot);
        if (!string.Equals(
                currentIntegrationTip,
                integrationTip,
                StringComparison.OrdinalIgnoreCase))
        {
            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: $"Integration branch '{integrationBranch}' moved during the isolated mechanical rebase; retry against its current tip.");
        }

        var netChange = recovery.Outcome == "net-change";
        var finalMergeArgs = netChange
            ? new[] { "merge", "--ff-only", recovery.RebasedTip! }
            : mergeSubject is null
                ? ["-c", "rerere.enabled=false", "merge", "--no-ff", "--no-edit", recovery.RebasedTip!]
                : ["-c", "rerere.enabled=false", "merge", "--no-ff", "-m", mergeSubject, recovery.RebasedTip!];
        var (mergeCode, _, mergeErr, _) = RunIntegrationMerge(
            repoRoot, integrationTip, recovery.RebasedTip!, finalMergeArgs, ct, environment);
        if (mergeCode != 0)
        {
            var conflicted = ListUnmergedFiles(repoRoot);
            TryCaptureIntegrationConflict(repoRoot, conflicted);
            RunGitArgs(repoRoot, "merge", "--abort");
            if (conflicted.Count > 0)
            {
                var finalMergeConflict = recovery with
                {
                    Success = false,
                    ConflictedFiles = conflicted,
                    Error = "The rebased delivery remained conflicted at the final merge.",
                    FailureKind = MechanicalRebaseFailureKind.Conflict,
                    Outcome = "final merge conflicted",
                };
                var report = BuildIntegrationConflictReport(
                    repoRoot, integrationBranch,
                    integrationTip,
                    deliveryTip,
                    directConflicts,
                    mechanicalMerge.ConflictedFiles,
                    finalMergeConflict, directMergeArgs, directMergeOutput + "\n" + directMergeError);
                return MergeIntoIntegrationResult.RequiresAgentRound(
                    directConflicts.Concat(mechanicalMerge.ConflictedFiles).Concat(conflicted)
                        .Distinct(StringComparer.Ordinal).ToArray(),
                    report.RenderDetail(),
                    report);
            }

            return MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Error,
                error: $"The rebased delivery could not be merged: {mergeErr.Trim()}");
        }

        var mergedSha = ReadHeadShaAt(repoRoot);
        _logger.LogInformation(
            "Merge-into-develop: merged {Task} into {Integration} at {Path} ({Sha}) afterMechanicalRebase=true",
            sourceRef,
            integrationBranch,
            repoRoot,
            mergedSha);
        return MergeIntoIntegrationResult.MergedAfterRebase(
            mergedSha!,
            integrationTip,
            recovery.Replacements);
    }

    /// <summary>
    /// Retries a real direct-merge conflict through Git's three-way <c>ort</c>
    /// strategy with recorded rerere resolutions. A rerere resolution is
    /// eligible only when it stages every conflicted path. The source ref is
    /// never rewritten, so success preserves every delivery SHA and adds only
    /// the integration merge commit.
    /// </summary>
    private MechanicalMergeAttempt TryMechanicalMerge(
        string repoRoot,
        string sourceRef,
        string? mergeSubject,
        string integrationTip,
        string deliveryTip,
        CancellationToken ct,
        IReadOnlyDictionary<string, string?>? environment)
    {
        var mergeArgs = new[] { "-c", "rerere.enabled=true", "-c", "rerere.autoupdate=true",
                "merge", "--strategy=ort", "--no-ff" }
            .Concat(mergeSubject is null ? ["--no-edit"] : new[] { "-m", mergeSubject })
            .Append(sourceRef).ToArray();
        var (mergeCode, _, mergeError, _) = RunIntegrationMerge(repoRoot, integrationTip, deliveryTip, mergeArgs, ct, environment);
        if (mergeCode == 0)
            return MechanicalMergeAttempt.Applied(ReadHeadShaAt(repoRoot)!);

        var conflicted = ListUnmergedFiles(repoRoot);
        TryCaptureIntegrationConflict(repoRoot, conflicted);
        var commitArgs = mergeSubject is null ? new[] { "commit", "--no-edit" } : ["commit", "-m", mergeSubject];
        if (conflicted.Count > 0)
        {
            // Registrations bound the individual merge fallback. Each names the
            // rule that proves its file has no decision left for an agent.
            var union = TryResolveAddAddConflicts(repoRoot, conflicted, registeredOnly: true);
            if (union.Resolved)
            {
                var (_, unionError, unionCode) = RunGitArgs(repoRoot, commitArgs, stdin: null, environment);
                if (unionCode == 0)
                    return MechanicalMergeAttempt.Applied(ReadHeadShaAt(repoRoot)!);
                mergeError = unionError;
            }
            else
                _logger.LogInformation(
                    "Mechanical merge of {Source} at {Path} was not combined by registration: {Refusal}",
                    sourceRef, repoRoot, union.Refusal);
            RunGitArgs(repoRoot, "merge", "--abort");
            return MechanicalMergeAttempt.Conflict(
                conflicted,
                $"Mechanical three-way merge remained conflicted: {mergeError.Trim()}");
        }

        var (_, commitError, commitCode) = RunGitArgs(repoRoot, commitArgs, stdin: null, environment);
        if (commitCode == 0)
            return MechanicalMergeAttempt.Applied(ReadHeadShaAt(repoRoot)!);

        RunGitArgs(repoRoot, "merge", "--abort");
        return MechanicalMergeAttempt.Failed(
            $"Mechanical three-way merge resolved its index but could not create the merge commit: {commitError.Trim()}");
    }

    /// <summary>
    /// Replays one immutable batch member onto the batch tip and returns the
    /// original-to-candidate SHA mapping. A linear delivery keeps the identity
    /// or conflict-free mechanical rebase mapping; a delivery with merge commits
    /// in its range is merged into the candidate (<see cref="BatchReplayPolicy"/>).
    /// </summary>
    public BatchReplayResult ReplayBatchMember(
        string repoRoot, string immutableResultRef, string expectedResultSha, string batchTip)
    {
        if (ResolveImmutableResult(repoRoot, immutableResultRef, expectedResultSha) is { } unresolved)
            return unresolved;
        using var conflictTarget = IntegrationConflictCapture.Pin(expectedResultSha, batchTip);
        var (_, _, containedCode) = RunGitArgs(
            repoRoot, "merge-base", "--is-ancestor", expectedResultSha, batchTip);
        var (_, _, descendantCode) = RunGitArgs(
            repoRoot, "merge-base", "--is-ancestor", batchTip, expectedResultSha);
        if (containedCode is not (0 or 1) || descendantCode is not (0 or 1))
            return BatchReplayResult.Infrastructure("Batch tip ancestry could not be verified.");
        var (merges, mergeError, mergeCode) = RunGitArgs(
            repoRoot, "rev-list", "--count", "--merges",
            $"{batchTip}..{expectedResultSha}", RevisionsOnly);
        if (mergeCode != 0 || !int.TryParse(merges.Trim(), out var mergeCount))
            return BatchReplayResult.Infrastructure(
                $"Batch member history could not be read: {mergeError.Trim()}");

        switch (BatchReplayPolicy.Choose(containedCode == 0, descendantCode == 0, mergeCount))
        {
            case BatchReplayRoute.AlreadyContained:
                return BatchReplayResult.Unattributable(
                    "The candidate already contains the result SHA; the member adds no change of its own.",
                    BatchReplayRoute.AlreadyContained);
            case BatchReplayRoute.Merge:
                return MergeBatchMember(repoRoot, immutableResultRef, expectedResultSha, batchTip);
            case BatchReplayRoute.Identity:
            {
                // A delivery already based on the batch tip needs no rewritten
                // commit objects. Preserve an explicit identity mapping for every
                // original commit so the member evidence is complete on the
                // common fast path.
                var commits = ReadFirstParentRange(
                    repoRoot, batchTip, expectedResultSha, out var rangeError);
                if (commits is null)
                    return BatchReplayResult.Infrastructure(rangeError ?? "Batch member commits could not be read.");
                if (commits.Count == 0)
                    return BatchReplayResult.Unattributable("Batch member adds no commits to the candidate.");
                return new BatchReplayResult(true, expectedResultSha,
                    commits.Select(sha => new RebasedCommitReplacement(sha, sha)).ToArray(), [], null);
            }
        }
        var replay = TryMechanicalRebase(repoRoot, immutableResultRef, batchTip);
        if (replay.Success)
            return new BatchReplayResult(true, replay.RebasedTip, replay.Replacements, [], null,
                BatchReplayRoute.Rebase);
        if (replay.FailureKind == MechanicalRebaseFailureKind.Conflict
            && DeliveryReportPathPolicy.IsEnabled(repoRoot)
            && DeliveryReportPathPolicy.AreOnlyReportConflicts(replay.ConflictedFiles))
            return MergeBatchMember(repoRoot, immutableResultRef, expectedResultSha, batchTip);
        // AGT-3968: a conflict whose hunks all only add lines on both sides is
        // resolved by the merge route, which keeps every delivery SHA. Any
        // other conflict stays the rebase conflict it was.
        if (replay.FailureKind == MechanicalRebaseFailureKind.Conflict
            && MergeBatchMember(repoRoot, immutableResultRef, expectedResultSha, batchTip)
                is { Success: true, UnionResolvedHunks.Count: > 0 } union)
            return union;
        return replay.FailureKind switch
        {
            MechanicalRebaseFailureKind.Conflict => BatchReplayResult.Conflict(
                replay.ConflictedFiles, replay.Error ?? "Mechanical rebase conflicted.",
                BatchReplayRoute.Rebase),
            // A rebase that loses its one-to-one mapping (a commit became empty
            // on the tip) keeps every SHA through the merge route instead.
            MechanicalRebaseFailureKind.AttributionAmbiguous
                => MergeBatchMember(repoRoot, immutableResultRef, expectedResultSha, batchTip),
            _ => BatchReplayResult.Infrastructure(replay.Error ?? "Mechanical rebase failed."),
        };
    }

    /// <summary>
    /// Null when the immutable result ref resolves to the expected SHA. The
    /// Studio checkout holds result commits only under refs/remotes/origin, so
    /// a missing local result ref is fetched once.
    /// </summary>
    private BatchReplayResult? ResolveImmutableResult(
        string repoRoot, string immutableResultRef, string expectedResultSha)
    {
        var (resolved, error, code) = RunGitArgs(
            repoRoot, "rev-parse", "--verify", $"{immutableResultRef}^{{commit}}");
        if (code != 0
            && immutableResultRef.StartsWith("refs/heads/agent-studio/results/", StringComparison.Ordinal))
        {
            var (_, fetchError, fetchCode) = RunGitArgs(
                repoRoot, "fetch", "origin", $"{immutableResultRef}:{immutableResultRef}");
            if (fetchCode != 0)
                return BatchReplayResult.Infrastructure(fetchError.Trim());
            (resolved, error, code) = RunGitArgs(
                repoRoot, "rev-parse", "--verify", $"{immutableResultRef}^{{commit}}");
        }
        return code != 0 || !string.Equals(resolved.Trim(), expectedResultSha, StringComparison.OrdinalIgnoreCase)
            ? BatchReplayResult.Unattributable(
                code == 0 ? "Immutable result ref does not resolve to the expected SHA." : error.Trim())
            : null;
    }

    /// <summary>
    /// The tree the per-task batch fallback gate tests (AGT-3434): the
    /// immutable delivery merged onto the integration tip. A delivery already
    /// based on the tip is its own candidate. Any other delivery is merged
    /// without fast-forward in a disposable worktree, keeping the integration
    /// version of a conflict confined to declared report paths, as the merge
    /// runner does; both therefore produce the same tree. Another conflict
    /// names its files. No canonical ref moves.
    /// </summary>
    public BatchReplayResult MergeDeliveryOntoTip(
        string repoRoot, string immutableResultRef, string expectedResultSha, string integrationTip)
    {
        if (ResolveImmutableResult(repoRoot, immutableResultRef, expectedResultSha) is { } unresolved)
            return unresolved;
        var (_, _, containedCode) = RunGitArgs(
            repoRoot, "merge-base", "--is-ancestor", expectedResultSha, integrationTip);
        var (_, _, descendantCode) = RunGitArgs(
            repoRoot, "merge-base", "--is-ancestor", integrationTip, expectedResultSha);
        if (containedCode is not (0 or 1) || descendantCode is not (0 or 1))
            return BatchReplayResult.Infrastructure("Integration tip ancestry could not be verified.");
        if (containedCode == 0)
            return BatchReplayResult.Unattributable(
                "The integration tip already contains the result SHA.", BatchReplayRoute.AlreadyContained);
        if (descendantCode == 0)
            return new BatchReplayResult(true, expectedResultSha,
                [new RebasedCommitReplacement(expectedResultSha, expectedResultSha)], [], null);
        return MergeBatchMember(repoRoot, immutableResultRef, expectedResultSha, integrationTip);
    }

    /// <summary>
    /// Keeps a per-task fallback candidate reachable while its gate runs, so a
    /// remote gate can bundle it and garbage collection cannot drop it. Null
    /// <paramref name="sha"/> removes the pin.
    /// </summary>
    public bool PinFallbackCandidate(string repoRoot, string reviewAttemptId, string? sha)
    {
        var safe = Regex.Replace(reviewAttemptId, "[^A-Za-z0-9_-]", "-", RegexOptions.CultureInvariant);
        if (safe.Length == 0) return false;
        var candidateRef = $"refs/agent-studio/fallback-candidates/{safe}";
        if (sha is null)
            return RunGitArgs(repoRoot, "update-ref", "-d", candidateRef).Code == 0;
        if (!Regex.IsMatch(sha, "^[a-fA-F0-9]{40,64}$", RegexOptions.CultureInvariant)) return false;
        return RunGitArgs(repoRoot, "update-ref", candidateRef, sha).Code == 0;
    }

    /// <summary>
    /// Merges the untouched result commit into the batch tip in a disposable
    /// detached worktree. Attribution is exact only when the new commit has the
    /// tip and the result SHA as its two parents; the result then maps to that
    /// merge commit and every delivery SHA stays an ancestor of the candidate.
    /// </summary>
    private BatchReplayResult MergeBatchMember(
        string repoRoot, string immutableResultRef, string resultSha, string batchTip)
    {
        var container = Path.Combine(
            Path.GetTempPath(), "agent-studio-batch-merge-" + Guid.NewGuid().ToString("N"));
        var worktreePath = Path.Combine(container, "worktree");
        Directory.CreateDirectory(container);
        BatchReplayResult result;
        var added = false;
        try
        {
            var add = AddMechanicalWorktree(repoRoot, worktreePath, batchTip);
            if (!add.Success)
            {
                result = BatchReplayResult.Infrastructure(
                    $"Batch merge worktree could not be created: {add.Error}");
            }
            else
            {
                added = true;
                result = MergeInWorktree(worktreePath, immutableResultRef, resultSha, batchTip);
            }
        }
        catch (Exception ex)
        {
            result = BatchReplayResult.Infrastructure($"Batch merge failed: {ex.Message}");
        }
        var cleanupError = CleanupMechanicalRebaseWorktree(repoRoot, container, worktreePath, added);
        if (cleanupError is not null)
            _logger.LogWarning("Batch merge cleanup deferred at {Path}: {Error}", worktreePath, cleanupError);
        return result;
    }

    private BatchReplayResult MergeInWorktree(
        string worktreePath, string immutableResultRef, string resultSha, string batchTip)
    {
        using var conflictTarget = IntegrationConflictCapture.Pin(resultSha, batchTip);
        var (_, mergeError, mergeCode) = RunGitArgs(
            worktreePath,
            "-c", "rerere.enabled=false",
            "merge", "--no-ff", "--no-edit",
            "-m", WithCommitCoAuthor(worktreePath, $"Batch gate: merge {immutableResultRef}"),
            resultSha);
        if (mergeCode != 0)
        {
            var conflicted = ListUnmergedFiles(worktreePath);
            TryCaptureIntegrationConflict(worktreePath, conflicted);
            if (DeliveryReportPathPolicy.IsEnabled(worktreePath)
                && DeliveryReportPathPolicy.AreOnlyReportConflicts(conflicted))
            {
                var restoreArgs = new[] { "restore", "--source=HEAD", "--staged", "--worktree", "--" }
                    .Concat(conflicted).ToArray();
                var (_, restoreError, restoreCode) = RunGitArgs(worktreePath, restoreArgs);
                if (restoreCode == 0)
                {
                    var (_, commitError, commitCode) = RunGitArgs(worktreePath, "commit", "--no-edit");
                    if (commitCode == 0) return VerifyBatchMergeParents(worktreePath, resultSha, batchTip);
                    mergeError = commitError;
                }
                else mergeError = restoreError;
            }
            // AGT-3968: both sides only added lines at the same places. Keep
            // both; the batch gate then builds and tests the candidate, and a
            // red gate sends the member through isolation as before.
            var union = conflicted.Count > 0 ? TryResolveAddAddConflicts(worktreePath, conflicted) : null;
            if (union is { Resolved: true })
            {
                var (_, commitError, commitCode) = RunGitArgs(worktreePath, "commit", "--no-edit");
                if (commitCode == 0)
                {
                    var verified = VerifyBatchMergeParents(worktreePath, resultSha, batchTip);
                    return verified.Success ? verified with { UnionResolvedHunks = union.Hunks } : verified;
                }
                mergeError = commitError;
            }
            else if (union?.Refusal is { } refusal)
                mergeError = $"{mergeError.Trim()} Not resolved by union: {refusal}";
            RunGitArgs(worktreePath, "merge", "--abort");
            return conflicted.Count > 0
                ? BatchReplayResult.Conflict(conflicted, $"Batch merge conflicted and was aborted: {mergeError.Trim()}",
                    BatchReplayRoute.Merge)
                : BatchReplayResult.Infrastructure($"Batch merge failed: {mergeError.Trim()}");
        }
        return VerifyBatchMergeParents(worktreePath, resultSha, batchTip);
    }

    private BatchReplayResult VerifyBatchMergeParents(string worktreePath, string resultSha, string batchTip)
    {
        var (parents, parentsError, parentsCode) = RunGitArgs(
            worktreePath, "rev-list", "--parents", "-n", "1", "HEAD", RevisionsOnly);
        if (parentsCode != 0)
            return BatchReplayResult.Infrastructure(
                $"Batch merge parents could not be read: {parentsError.Trim()}");
        var shas = parents.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (shas.Length != 3
            || !string.Equals(shas[1], batchTip, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(shas[2], resultSha, StringComparison.OrdinalIgnoreCase))
            return BatchReplayResult.Unattributable(
                "Batch merge did not record exactly the candidate tip and the result SHA as parents.",
                BatchReplayRoute.Merge);
        return new BatchReplayResult(true, shas[0],
            [new RebasedCommitReplacement(resultSha, shas[0])], [], null, BatchReplayRoute.Merge);
    }

    public BatchCandidateRefResult UpdateBatchCandidateRef(
        string repoRoot, string candidateRef, string nextSha, string? expectedOldSha)
    {
        if (!Regex.IsMatch(candidateRef,
                @"^refs/agent-studio/batch-candidates/[a-f0-9]{32}/[a-f0-9]{64}/[1-9][0-9]*$",
                RegexOptions.CultureInvariant)
            || !Regex.IsMatch(nextSha, "^[a-fA-F0-9]{40,64}$", RegexOptions.CultureInvariant)
            || expectedOldSha is not null
            && !Regex.IsMatch(expectedOldSha, "^[a-fA-F0-9]{40,64}$", RegexOptions.CultureInvariant))
            return new BatchCandidateRefResult(false, "Invalid batch candidate ref or SHA.");
        var old = expectedOldSha ?? new string('0', nextSha.Length);
        var (_, error, code) = RunGitArgs(repoRoot, "update-ref", candidateRef, nextSha, old);
        return new BatchCandidateRefResult(code == 0, code == 0 ? null : error.Trim());
    }

    /// <summary>Publish only the tested batch SHA with an exact remote pre-tip lease.</summary>
    public GitPushResult PublishBatchCandidate(
        string repoRoot, string integrationBranch, string preTipSha,
        string testedCandidateSha, CancellationToken ct, Func<bool>? mutationFenceCurrent = null,
        Func<IReadOnlyList<GatedDeliveryRange>>? deliveries = null)
    {
        if (!IsLikelyBranchName(integrationBranch)
            || !ReviewSubjectStore.IsValidResultSha(preTipSha)
            || !ReviewSubjectStore.IsValidResultSha(testedCandidateSha))
            return new GitPushResult(false, testedCandidateSha, "invalid-subject", "Invalid batch publication subject.");
        if (!IsAncestor(repoRoot, preTipSha, testedCandidateSha))
            return new GitPushResult(false, testedCandidateSha, "untested-topology", "Candidate does not descend from the recorded pre-tip.");
        var (before, lookupError, lookupCode) = RunGitArgs(
            repoRoot, ct, "ls-remote", "--heads", "origin", integrationBranch);
        var remoteBefore = lookupCode == 0 ? before.Split('\t')[0].Trim() : null;
        if (!string.Equals(remoteBefore, preTipSha, StringComparison.OrdinalIgnoreCase))
            return new GitPushResult(false, testedCandidateSha, "stale-base",
                lookupCode == 0 ? "Remote integration tip moved before publication." : lookupError.Trim());
        var compatibility = VerifyRuntimeAssetPublicationAsync(repoRoot, integrationBranch, preTipSha,
            testedCandidateSha, ct).GetAwaiter().GetResult();
        if (!compatibility.Allowed)
            return new GitPushResult(false, testedCandidateSha, compatibility.Status, compatibility.Detail);

        // The network lookup can outlive either lease. Check both fences at
        // the last host boundary before the remote ref mutation.
        if (mutationFenceCurrent is not null && !mutationFenceCurrent())
            return new GitPushResult(false, testedCandidateSha, "lease-lost",
                "Publication lease expired before the remote mutation.");
        // The candidate is a fast-forward of preTipSha. An explicit expected
        // ref turns this into a remote compare-and-swap even against writers
        // outside the shared ref lease.
        var (_, pushError, pushCode) = PushGatedIntegration(repoRoot, integrationBranch, preTipSha,
            testedCandidateSha, ct, hasGateSubject: true, deliveries ?? (() => []), mutationFenceCurrent);
        if (pushCode != 0)
            return new GitPushResult(false, testedCandidateSha, pushCode switch
            {
                42 => "ci-review-required",
                43 => "platform-push-required",
                44 => "lease-lost",
                _ => "stale-base",
            }, pushError.Trim());
        var (after, verifyError, verifyCode) = RunGitArgs(
            repoRoot, ct, "ls-remote", "--heads", "origin", integrationBranch);
        var remoteAfter = verifyCode == 0 ? after.Split('\t')[0].Trim() : null;
        return string.Equals(remoteAfter, testedCandidateSha, StringComparison.OrdinalIgnoreCase)
            ? new GitPushResult(true, testedCandidateSha, "verified", null)
            {
                RuntimeCompatibilityReceipt = compatibility.Receipt,
            }
            : new GitPushResult(false, testedCandidateSha, "integration-unverified", verifyError.Trim());
    }

    public string? FetchBatchIntegrationTip(string repoRoot, string branch, CancellationToken ct)
    {
        if (!IsLikelyBranchName(branch)) return null;
        // Fallbacks for different cards can fetch the same repository together.
        // They share FETCH_HEAD and remote-tracking refs, so serialize the fetch.
        using var remoteGate = EnterIntegrationRemoteGate(repoRoot, ct);
        var (_, _, code) = RunGitArgs(repoRoot, ct, "fetch", "origin", branch);
        return code == 0 ? GetBranchTip(repoRoot, $"origin/{branch}") : null;
    }

    public GitPushResult PushBatchCandidateRef(
        string repoRoot, string candidateRef, string expectedSha, CancellationToken ct)
    {
        if (!Regex.IsMatch(candidateRef,
                @"^refs/agent-studio/batch-candidates/[a-f0-9]{32}/[a-f0-9]{64}/[1-9][0-9]*$",
                RegexOptions.CultureInvariant)
            || !Regex.IsMatch(expectedSha, "^[a-fA-F0-9]{40,64}$", RegexOptions.CultureInvariant))
            return new GitPushResult(false, expectedSha, "invalid-batch-ref", "Invalid candidate ref or SHA.");
        var (local, localError, localCode) = RunGitArgs(
            repoRoot, "rev-parse", "--verify", candidateRef);
        if (localCode != 0 || !string.Equals(local.Trim(), expectedSha, StringComparison.OrdinalIgnoreCase))
            return new GitPushResult(false, expectedSha, "candidate-mismatch", localError.Trim());
        var (_, pushError, pushCode) = RunGitArgs(
            repoRoot, ct, "push", "origin", $"{expectedSha}:{candidateRef}");
        if (pushCode != 0)
            return new GitPushResult(false, expectedSha, "push-failed", pushError.Trim());
        var (remote, remoteError, remoteCode) = RunGitArgs(
            repoRoot, ct, "ls-remote", "origin", candidateRef);
        var resolved = remote.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t')[0].Trim())
            .FirstOrDefault();
        return remoteCode == 0 && string.Equals(resolved, expectedSha, StringComparison.OrdinalIgnoreCase)
            ? new GitPushResult(true, expectedSha, "verified", null)
            : new GitPushResult(false, expectedSha, "remote-unverified", remoteError.Trim());
    }

    /// <summary>
    /// Replays a behind-base delivery in a disposable detached worktree. Rerere
    /// and autostash are disabled: only a rebase command that applies every
    /// commit without an unresolved textual conflict is eligible. The delivery
    /// ref and integration branch are never moved by this probe.
    /// </summary>
    internal MechanicalRebaseAttempt TryMechanicalRebase(
        string repoRoot,
        string sourceRef,
        string integrationTip,
        CancellationToken? integrationCancellation = null)
    {
        var (mergeBaseRaw, mergeBaseError, mergeBaseCode) = RunMechanicalReplayGit(
            repoRoot, ["merge-base", sourceRef, integrationTip], integrationCancellation);
        if (mergeBaseCode != 0 || string.IsNullOrWhiteSpace(mergeBaseRaw))
        {
            return MechanicalRebaseAttempt.Failed(
                $"Mechanical rebase could not determine a merge base: {mergeBaseError.Trim()}");
        }

        var mergeBase = mergeBaseRaw.Trim();
        var (mergeCommitCountRaw, mergeCommitCountError, mergeCommitCountCode) =
            RunGitArgs(
                repoRoot,
                "rev-list",
                "--count",
                "--merges",
                $"{mergeBase}..{sourceRef}",
                RevisionsOnly);
        if (mergeCommitCountCode != 0
            || !int.TryParse(mergeCommitCountRaw.Trim(), out var mergeCommitCount))
        {
            return MechanicalRebaseAttempt.Failed(
                $"Mechanical rebase could not verify a linear delivery history: {mergeCommitCountError.Trim()}");
        }
        if (mergeCommitCount > 0)
        {
            return TryMechanicalNetChange(repoRoot, sourceRef, integrationTip, mergeBase, integrationCancellation);
        }

        var originalCommits = ReadFirstParentRange(
            repoRoot,
            mergeBase,
            sourceRef,
            out var originalRangeError);
        if (originalCommits is null || originalCommits.Count == 0)
        {
            return MechanicalRebaseAttempt.Failed(
                originalRangeError ?? "Mechanical rebase found no delivery commits to replay.");
        }

        var treeReplay = TryMechanicalTreeReplay(repoRoot, integrationTip, originalCommits);
        if (treeReplay is not null)
            return treeReplay;

        var container = Path.Combine(
            Path.GetTempPath(),
            "agent-studio-integration-rebase-" + Guid.NewGuid().ToString("N"));
        var worktreePath = Path.Combine(container, "worktree");
        Directory.CreateDirectory(container);

        MechanicalRebaseAttempt attempt;
        var added = false;
        try
        {
            var add = AddMechanicalWorktree(repoRoot, worktreePath, sourceRef);
            if (!add.Success)
            {
                attempt = MechanicalRebaseAttempt.Failed(
                    $"Mechanical rebase worktree could not be created: {add.Error}");
            }
            else
            {
                added = true;
                var (_, rebaseError, rebaseCode) = RunGitArgs(
                    worktreePath,
                    "-c",
                    "rerere.enabled=false",
                    "-c",
                    "rebase.autoStash=false",
                    "rebase",
                    "--rebase-merges",
                    "--onto",
                    integrationTip,
                    mergeBase);
                if (rebaseCode != 0)
                {
                    var conflictedFiles = ListUnmergedFiles(worktreePath);
                    TryCaptureIntegrationConflict(worktreePath, conflictedFiles);
                    var stop = ParseRebaseStop(rebaseError, originalCommits);
                    attempt = conflictedFiles.Count > 0
                        ? MechanicalRebaseAttempt.Conflict(
                            conflictedFiles,
                            "Mechanical rebase conflicted and was aborted.",
                            stop.Sha,
                            stop.Number,
                            originalCommits.Count)
                        : MechanicalRebaseAttempt.Failed(
                            $"Mechanical rebase failed before integration: {rebaseError.Trim()}");
                }
                else
                {
                    var rebasedTip = ReadHeadShaAt(worktreePath);
                    var rebasedCommits = ReadFirstParentRange(
                        worktreePath,
                        integrationTip,
                        "HEAD",
                        out var rebasedRangeError);
                    if (string.IsNullOrWhiteSpace(rebasedTip)
                        || rebasedCommits is null
                        || originalCommits.Count != rebasedCommits.Count)
                    {
                        attempt = MechanicalRebaseAttempt.AttributionAmbiguous(
                            rebasedRangeError
                            ?? "Mechanical rebase changed the delivery commit cardinality; refusing ambiguous SHA attribution.",
                            originalCommits.Count);
                    }
                    else
                    {
                        var replacements = originalCommits
                            .Zip(
                                rebasedCommits,
                                (original, rebased) => new RebasedCommitReplacement(original, rebased))
                            .Where(replacement => !string.Equals(
                                replacement.OriginalSha,
                                replacement.RebasedSha,
                                StringComparison.OrdinalIgnoreCase))
                            .ToArray();
                        attempt = replacements.Length == 0
                            ? MechanicalRebaseAttempt.Failed(
                                "Mechanical rebase produced no replacement commit objects.")
                            : MechanicalRebaseAttempt.Applied(
                                rebasedTip,
                                replacements,
                                originalCommits.Count);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            attempt = MechanicalRebaseAttempt.Failed(
                $"Mechanical rebase failed before integration: {ex.Message}");
        }

        var cleanupError = CleanupMechanicalRebaseWorktree(
            repoRoot,
            container,
            worktreePath,
            added);
        if (cleanupError is not null)
            _logger.LogWarning("Mechanical rebase cleanup deferred at {Path}: {Error}", worktreePath, cleanupError);

        return attempt;
    }

    /// <summary>
    /// Fold a delivery containing merge commits into one commit on the current
    /// integration tip. The explicit merge base makes the candidate tree the
    /// delivery's net change, without replaying either side of a merge round.
    /// Every delivery commit absent from the tip maps to the one published SHA.
    /// </summary>
    private MechanicalRebaseAttempt TryMechanicalNetChange(
        string repoRoot, string sourceRef, string integrationTip, string mergeBase, CancellationToken? integrationCancellation)
    {
        (string Out, string Err, int Code) Run(string[] args, string? stdin = null, IReadOnlyDictionary<string, string?>? env = null)
            => RunMechanicalReplayGit(repoRoot, args, integrationCancellation, stdin, env);

        var sourceSha = ReviewSubjectStore.IsValidResultSha(sourceRef) ? sourceRef : GetBranchTip(repoRoot, sourceRef);
        if (!ReviewSubjectStore.IsValidResultSha(sourceSha))
            return MechanicalRebaseAttempt.Failed("Net-change replay could not resolve the source delivery commit.");
        var (range, rangeError, rangeCode) = Run(
            ["rev-list", "--reverse", $"{integrationTip}..{sourceSha}", RevisionsOnly]);
        if (rangeCode != 0)
            return MechanicalRebaseAttempt.Failed($"Net-change replay could not enumerate delivery commits: {rangeError.Trim()}");
        var originals = range.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (originals.Length == 0)
            return MechanicalRebaseAttempt.Failed("Net-change replay found no delivery commits to attribute.");

        var (merged, mergeError, mergeCode) = Run(
            ["merge-tree", "--write-tree", "--name-only", "--no-messages", "-z",
            "--merge-base=" + mergeBase, integrationTip, sourceSha]);
        if (mergeCode == 1)
        {
            var files = merged.Split('\0', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
            TryCaptureIntegrationConflict(repoRoot, files);
            return files.Length > 0
                ? MechanicalRebaseAttempt.Conflict(files, "Net-change replay conflicted.",
                    sourceRef, originals.Length, originals.Length)
                : MechanicalRebaseAttempt.Failed($"Net-change replay failed: {mergeError.Trim()}");
        }
        if (mergeCode != 0)
            return MechanicalRebaseAttempt.Failed($"Net-change replay failed: {mergeError.Trim()}");

        var tree = merged.Split('\0', 2)[0].Trim();
        var (metadata, metadataError, metadataCode) = Run(
            ["show", "-s", "--format=%an%x00%ae%x00%aI", sourceSha]);
        var author = metadata.TrimEnd('\r', '\n').Split('\0');
        if (metadataCode != 0 || author.Length != 3)
            return MechanicalRebaseAttempt.Failed($"Net-change replay could not read delivery author: {metadataError.Trim()}");
        var environment = new Dictionary<string, string?>
        {
            ["GIT_AUTHOR_NAME"] = author[0],
            ["GIT_AUTHOR_EMAIL"] = author[1],
            ["GIT_AUTHOR_DATE"] = author[2],
        };
        var (candidate, commitError, commitCode) = Run(
            ["commit-tree", tree, "-p", integrationTip, "-F", "-"],
            WithCommitCoAuthor(repoRoot,
                $"Integrate net change from {AbbreviateSha(sourceSha)}\n\nAgent-Studio-Net-Change-Of: {sourceSha}\n",
                author[1]), environment);
        if (commitCode != 0)
            return MechanicalRebaseAttempt.Failed($"Net-change replay could not write a commit: {commitError.Trim()}");
        var sha = candidate.Trim();
        return MechanicalRebaseAttempt.Applied(sha,
            originals.Select(original => new RebasedCommitReplacement(original, sha)).ToArray(),
            originals.Length) with { Outcome = "net-change" };
    }

    private (string Out, string Err, int Code) RunMechanicalReplayGit(
        string repoRoot, string[] args, CancellationToken? integrationCancellation,
        string? stdin = null, IReadOnlyDictionary<string, string?>? environment = null)
    {
        if (integrationCancellation is not { } ct) return RunGitArgs(repoRoot, args, stdin, environment);
        var (code, output, error, _) = RunIntegrationGit(repoRoot, args, ct, stdin, environment);
        return (output, error, code);
    }

    private IntegrationConflictReport BuildIntegrationConflictReport(
        string repoRoot, string integrationBranch,
        string integrationTip,
        string deliveryTip,
        IReadOnlyList<string> directConflicts,
        IReadOnlyList<string> mechanicalConflicts,
        MechanicalRebaseAttempt rebase,
        IReadOnlyList<string> failedArguments,
        string failedOutput)
    {
        var allConflicts = directConflicts
            .Concat(mechanicalConflicts)
            .Concat(rebase.ConflictedFiles)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        try
        {
            if (IntegrationConflictCapture.Active is { } context)
            {
                var (baseValue, baseError, baseCode) = RunGitArgs(repoRoot, "merge-base", deliveryTip, integrationTip);
                if (baseCode != 0) throw new IOException($"Dispatch conflict base unavailable: {baseError}");
                RecordDispatchConflict(repoRoot, context.Project, context.CardKey, "integration-conflict",
                    context.BaseSha ?? baseValue.Trim(), integrationTip, allConflicts,
                    deliveryTip + ":" + integrationTip, DateTimeOffset.UtcNow);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { _logger.LogWarning(ex, "Dispatch integration conflict evidence failed for {Delivery}", deliveryTip); }
        var reported = allConflicts
            .Take(IntegrationConflictReport.MaxReportedFiles)
            .ToList();
        return new IntegrationConflictReport
        {
            IntegrationBranch = integrationBranch,
            IntegrationTipSha = integrationTip,
            DeliverySha = deliveryTip,
            FailedCommand = "git " + string.Join(" ", failedArguments),
            FirstError = failedOutput.Split('\n').Select(line => line.Trim()).FirstOrDefault(line =>
                line.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase)
                || line.Contains("error", StringComparison.OrdinalIgnoreCase)),
            Stages =
            [
                new IntegrationConflictStageReport
                {
                    Stage = "direct-merge",
                    Outcome = "conflict",
                    ConflictedFileCount = directConflicts.Count,
                },
                new IntegrationConflictStageReport
                {
                    Stage = "mechanical-merge",
                    Outcome = "conflict",
                    ConflictedFileCount = mechanicalConflicts.Count,
                },
                new IntegrationConflictStageReport
                {
                    Stage = "rebase-fallback",
                    Outcome = rebase.Outcome,
                    ConflictedFileCount = rebase.ConflictedFiles.Count,
                    StoppedCommitSha = rebase.StoppedCommitSha,
                    StoppedCommitNumber = rebase.StoppedCommitNumber,
                    TotalCommits = rebase.TotalCommits,
                },
            ],
            ConflictedFileCount = allConflicts.Count,
            ConflictedFiles = reported,
            ConflictedFilesTruncated = allConflicts.Count > reported.Count,
        };
    }

    private static RebaseStop ParseRebaseStop(
        string output,
        IReadOnlyList<string> originalCommits)
    {
        var applyMatch = Regex.Match(
            output ?? string.Empty,
            @"could not apply\s+(?<sha>[0-9a-f]{7,40})\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var abbreviated = applyMatch.Success ? applyMatch.Groups["sha"].Value : null;
        var commitNumber = abbreviated is null
            ? null
            : originalCommits
                .Select((sha, index) => new { Sha = sha, Number = index + 1 })
                .FirstOrDefault(item => item.Sha.StartsWith(
                    abbreviated,
                    StringComparison.OrdinalIgnoreCase))
                ?.Number;

        var progressMatches = Regex.Matches(
            output ?? string.Empty,
            @"Rebasing\s*\((?<number>\d+)\s*/\s*(?<total>\d+)\)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (commitNumber is null
            && progressMatches.Count > 0
            && int.TryParse(
                progressMatches[^1].Groups["number"].Value,
                out var parsedNumber))
        {
            commitNumber = parsedNumber;
        }

        var fullSha = commitNumber is > 0 && commitNumber <= originalCommits.Count
            ? originalCommits[commitNumber.Value - 1]
            : abbreviated;
        return new RebaseStop(fullSha, commitNumber);
    }

    private IReadOnlyList<string>? ReadFirstParentRange(
        string repoRoot,
        string fromExclusive,
        string throughInclusive,
        out string? error)
    {
        var (output, rangeError, code) = RunGitArgs(
            repoRoot,
            "rev-list",
            "--reverse",
            "--first-parent",
            $"{fromExclusive}..{throughInclusive}",
            RevisionsOnly);
        if (code != 0)
        {
            error = $"Mechanical rebase could not enumerate delivery commits: {rangeError.Trim()}";
            return null;
        }

        error = null;
        return output.Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    internal string? CleanupMechanicalRebaseWorktree(
        string repoRoot,
        string container,
        string worktreePath,
        bool added)
    {
        if (added && IsRebaseInProgress(worktreePath))
            RunGitArgs(worktreePath, "rebase", "--abort");

        if (added)
        {
            var removed = RemoveMechanicalWorktreeWithRetry(
                () => WorktreeRemove(repoRoot, worktreePath).Success,
                delay => Thread.Sleep(delay));
            if (!removed)
            {
                try
                {
                    if (Directory.Exists(worktreePath))
                        Directory.Delete(worktreePath, recursive: true);
                    WorktreePrune(repoRoot);
                }
                catch (Exception ex)
                {
                    SilentCatch.Note(ex, "GitService: mechanical rebase worktree fallback cleanup");
                }
            }
        }

        try
        {
            if (Directory.Exists(container))
                Directory.Delete(container, recursive: true);
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "GitService: mechanical rebase temp directory cleanup");
        }

        // A timed-out add can register a locked "initializing" entry before
        // checkout is killed. Inspect it after deleting the temporary folder.
        if (!added)
            RemoveAbortedMechanicalWorktreeRegistration(repoRoot, worktreePath);

        var normalizedWorktree = Path.GetFullPath(worktreePath);
        var remainsRegistered = ListWorktrees(repoRoot).Any(entry => string.Equals(
            Path.GetFullPath(entry.Path),
            normalizedWorktree,
            StringComparison.OrdinalIgnoreCase));
        return remainsRegistered || Directory.Exists(worktreePath)
            ? "Mechanical worktree cleanup left an isolated entry for the janitor."
            : null;
    }

    private void RemoveAbortedMechanicalWorktreeRegistration(string repoRoot, string worktreePath)
    {
        var (commonRaw, error, code) = RunGitArgs(repoRoot, "rev-parse", "--git-common-dir");
        if (code != 0)
        {
            _logger.LogWarning("Could not locate aborted worktree registration: {Error}", error.Trim());
            return;
        }
        var common = Path.GetFullPath(Path.IsPathRooted(commonRaw.Trim())
            ? commonRaw.Trim() : Path.Combine(repoRoot, commonRaw.Trim()));
        var registry = Path.Combine(common, "worktrees");
        if (!Directory.Exists(registry)) return;
        var target = Path.GetFullPath(Path.Combine(worktreePath, ".git"));
        foreach (var entry in Directory.EnumerateDirectories(registry))
        {
            try
            {
                var gitdir = Path.Combine(entry, "gitdir");
                if (!File.Exists(gitdir)) continue;
                var pointer = File.ReadAllText(gitdir).Trim();
                if (string.IsNullOrWhiteSpace(pointer)) continue;
                var resolved = Path.GetFullPath(Path.IsPathRooted(pointer)
                    ? pointer : Path.Combine(entry, pointer));
                if (!string.Equals(resolved, target, StringComparison.OrdinalIgnoreCase)
                    || File.Exists(target) || Directory.Exists(target)) continue;
                Directory.Delete(entry, recursive: true);
                _logger.LogWarning("Removed aborted mechanical worktree registration {Entry}", entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not remove aborted mechanical worktree registration {Entry}", entry);
            }
        }
    }

    internal sealed record MechanicalRebaseAttempt(
        bool Success,
        string? RebasedTip,
        IReadOnlyList<RebasedCommitReplacement> Replacements,
        IReadOnlyList<string> ConflictedFiles,
        string? Error,
        MechanicalRebaseFailureKind FailureKind,
        string Outcome,
        string? StoppedCommitSha,
        int? StoppedCommitNumber,
        int? TotalCommits)
    {
        public static MechanicalRebaseAttempt Applied(
            string rebasedTip,
            IReadOnlyList<RebasedCommitReplacement> replacements,
            int totalCommits)
            => new(
                true,
                rebasedTip,
                replacements,
                [],
                null,
                MechanicalRebaseFailureKind.None,
                "applied",
                null,
                null,
                totalCommits);

        public static MechanicalRebaseAttempt Conflict(
            IReadOnlyList<string> conflictedFiles,
            string error,
            string? stoppedCommitSha,
            int? stoppedCommitNumber,
            int totalCommits)
            => new(
                false,
                null,
                [],
                conflictedFiles,
                error,
                MechanicalRebaseFailureKind.Conflict,
                "conflict",
                stoppedCommitSha,
                stoppedCommitNumber,
                totalCommits);

        public static MechanicalRebaseAttempt AttributionAmbiguous(string error, int? totalCommits = null)
            => new(
                false,
                null,
                [],
                [],
                error,
                MechanicalRebaseFailureKind.AttributionAmbiguous,
                "could not retain one-to-one commit mapping",
                null,
                null,
                totalCommits);

        public static MechanicalRebaseAttempt Failed(string error)
            => new(
                false,
                null,
                [],
                [],
                error,
                MechanicalRebaseFailureKind.Error,
                "failed",
                null,
                null,
                null);
    }

    private sealed record RebaseStop(string? Sha, int? Number);

    internal enum MechanicalRebaseFailureKind
    {
        None,
        Conflict,
        AttributionAmbiguous,
        Error,
    }

    private sealed record MechanicalMergeAttempt(
        bool Success,
        string? MergedSha,
        IReadOnlyList<string> ConflictedFiles,
        string? Error)
    {
        public static MechanicalMergeAttempt Applied(string mergedSha)
            => new(true, mergedSha, [], null);

        public static MechanicalMergeAttempt Conflict(
            IReadOnlyList<string> conflictedFiles,
            string error)
            => new(false, null, conflictedFiles, error);

        public static MechanicalMergeAttempt Failed(string error)
            => new(false, null, [], error);
    }

    /// <summary>
    /// Prunes stale worktree administrative entries (<c>git worktree prune</c>)
    /// whose working directory was removed out-of-band. Best-effort: lets a
    /// reuse/attach succeed at a deterministic path after a crash left a dead
    /// registration behind.
    /// </summary>
    public void WorktreePrune(string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return;
        RunGitArgs(repoRoot, "worktree", "prune");
    }

    /// <summary>
    /// Enumerates the refs under a fully-qualified namespace pattern (e.g.
    /// <c>refs/heads/task</c>, <c>refs/remotes/origin/task</c>,
    /// <c>refs/backups</c>) via <c>git for-each-ref</c>. Read-only: it backs the
    /// Git-Management cleanup analysis, which needs the tip SHA of every candidate
    /// ref to check whether it is already contained in the integration branch. The
    /// pattern must start with <c>refs/</c> and is validated against the same
    /// safe-name rules the mutating primitives use, so a crafted argument cannot
    /// smuggle a flag into the git invocation. Returns an empty list when the
    /// pattern is unsafe, the repo is missing, or nothing matches.
    /// </summary>
    public IReadOnlyList<GitRefLine> ListRefs(string repoRoot, string pattern)
        => ListRefs(repoRoot, [pattern]);

    internal IReadOnlyList<GitRefLine> ListRefs(string repoRoot, params string[] patterns)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return [];
        var validPatterns = patterns.Where(IsLikelyRefPattern).ToArray();
        if (validPatterns.Length == 0) return [];

        const char US = '\x1f';
        var fmt = string.Join(US.ToString(), new[]
        {
            "%(refname)", "%(refname:short)", "%(objectname)", "%(objectname:short)",
            "%(committerdate:unix)"
        });
        var (output, _, code) = RunGitArgs(repoRoot, ["for-each-ref", $"--format={fmt}", .. validPatterns]);
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return [];

        var list = new List<GitRefLine>();
        foreach (var raw in output.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var parts = raw.Split(US);
            if (parts.Length < 4) continue;
            var full = parts[0].Trim();
            if (full.Length == 0) continue;
            DateTimeOffset? committedAt = null;
            if (parts.Length >= 5
                && long.TryParse(parts[4].Trim(), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var unixSeconds)
                && unixSeconds is >= -62135596800 and <= 253402300799)
            {
                committedAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
            }
            list.Add(new GitRefLine(
                full, parts[1].Trim(), parts[2].Trim(), parts[3].Trim(), committedAt));
        }
        return list;
    }

    internal IReadOnlySet<string> ListBranchTipsMergedInto(string repoRoot, string commit)
    {
        var tips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!IsLikelyShaOrRef(commit)) return tips;

        var (output, _, code) = RunGitArgs(repoRoot, "for-each-ref", $"--merged={commit}",
            "--format=%(objectname)", "refs/heads", "refs/remotes/origin");
        if (code != 0) return tips;

        // Membership is by the observed tip, even if a ref with the same name moves.
        tips.UnionWith(output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        return tips;
    }

    /// <summary>
    /// Typed <c>git worktree list --porcelain</c> for a repo root, reusing
    /// <see cref="ParseWorktreePorcelain"/>. Read-only helper for the cleanup
    /// analysis, which cross-references the registered worktrees against on-disk
    /// folders to spot stale (orphaned) registrations and to keep branches that
    /// are still checked out out of the delete set.
    /// </summary>
    public IReadOnlyList<GitWorktreeEntry> ListWorktrees(string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return [];
        var (output, _, code) = RunGitArgs(repoRoot, "worktree", "list", "--porcelain");
        return code == 0 ? ParseWorktreePorcelain(output) : [];
    }

    /// <summary>
    /// Deletes a single fully-qualified ref via <c>git update-ref -d</c>. The
    /// Git-Management cleanup uses this to drop <c>refs/backups/*</c> entries whose
    /// commit is already contained in the integration branch (the operational
    /// safety net has served its purpose). Guarded: the ref must start with
    /// <c>refs/</c> and pass the safe-name check, so it can never be coaxed into
    /// deleting a branch head or an arbitrary path. Deleting a missing ref is
    /// treated as success (idempotent teardown).
    /// </summary>
    public GitWorktreeResult DeleteRef(string repoRoot, string fullRef)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitWorktreeResult(false, null, "Repo root does not exist.");
        if (!IsLikelyRefPattern(fullRef) || !fullRef.StartsWith("refs/", StringComparison.Ordinal))
            return new GitWorktreeResult(false, null, $"Invalid ref '{fullRef}'.");

        var (_, err, code) = RunGitArgs(repoRoot, "update-ref", "-d", fullRef);
        if (code == 0)
        {
            _logger.LogInformation("Deleted ref {Ref} at {Path}", fullRef, repoRoot);
            return new GitWorktreeResult(true, null, null);
        }

        var error = err.Trim();
        if (error.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || error.Contains("cannot lock ref", StringComparison.OrdinalIgnoreCase) && error.Contains("unable to resolve", StringComparison.OrdinalIgnoreCase))
            return new GitWorktreeResult(true, null, null);

        _logger.LogWarning("Delete ref {Ref} failed at {Path}: {Error}", fullRef, repoRoot, error);
        return new GitWorktreeResult(false, null, error);
    }

    /// <summary>
    /// Creates a fresh pooled worktree at <paramref name="worktreePath"/> on a
    /// DETACHED HEAD at <paramref name="atRef"/> (<c>git worktree add --detach</c>).
    /// The recycling pool (Slice A / ASS-1664) keeps idle worktrees on a detached
    /// HEAD rather than on a branch so that any <c>task/&lt;id&gt;</c> branch can be
    /// checked out into the slot later without colliding with git's "branch already
    /// checked out in another worktree" rule. The shared <c>.git</c> is reused.
    /// </summary>
    public GitWorktreeResult WorktreeAddDetached(string repoRoot, string worktreePath, string atRef)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitWorktreeResult(false, null, "Repo root does not exist.");
        if (string.IsNullOrWhiteSpace(worktreePath))
            return new GitWorktreeResult(false, null, "Worktree path is required.");
        if (!IsLikelyBranchName(atRef))
            return new GitWorktreeResult(false, null, $"Invalid base ref '{atRef}'.");

        var (_, err, code) = RunGitArgs(repoRoot, "worktree", "add", "--detach", worktreePath, atRef);
        if (code != 0)
        {
            _logger.LogWarning("Detached worktree add failed at {Path} ({AtRef}): {Error}", worktreePath, atRef, err.Trim());
            return new GitWorktreeResult(false, null, err.Trim());
        }
        _logger.LogInformation("Pooled worktree added (detached): {Path} at {AtRef}", worktreePath, atRef);
        return new GitWorktreeResult(true, worktreePath, null);
    }

    /// <summary>
    /// Best-effort <c>git fetch</c> for the worktree-checkout pre-step. A
    /// single-machine repo with no remote (or an offline run) must not fail the
    /// pre-step, so a missing-remote / network error is swallowed and reported as
    /// success-with-no-op. Pass an explicit <paramref name="remote"/> (default
    /// <c>origin</c>); when the remote is absent the call is skipped.
    /// </summary>
    public GitWorktreeResult Fetch(
        string root,
        string remote = "origin",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return new GitWorktreeResult(false, null, "Path does not exist.");

        var (remotesOut, _, remotesCode) = RunGitArgs(root, "remote");
        var hasRemote = remotesCode == 0 && remotesOut
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(remote, StringComparer.Ordinal);
        if (!hasRemote)
            return new GitWorktreeResult(true, root, null); // no remote -> nothing to fetch

        _lockJanitor?.BeforeFetch(root);
        var (_, err, code) = RunGitArgs(root, cancellationToken, "fetch", "--prune", remote);
        if (code != 0)
        {
            // Offline / transient: do not wedge the run, but surface the reason.
            _logger.LogWarning("Fetch from {Remote} at {Path} failed (continuing offline): {Error}", remote, root, err.Trim());
            _lockJanitor?.AfterFetchFailure(root, err);
            return new GitWorktreeResult(true, root, err.Trim());
        }
        return new GitWorktreeResult(true, root, null);
    }

    /// <summary>
    /// Aborts a merge or rebase a previous, interrupted integration left behind
    /// in <paramref name="worktreePath"/>. Preparing the Studio-owned
    /// integration worktree calls this first, so a crashed integration cannot
    /// wedge the next one: the checkout that follows would otherwise refuse to
    /// switch while the index is still half-resolved.
    /// </summary>
    public void AbortInterruptedIntegration(string worktreePath)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath)) return;

        if (IsRebaseInProgress(worktreePath))
        {
            _logger.LogInformation("Aborting an interrupted rebase at {Path}", worktreePath);
            RunGitArgs(worktreePath, "rebase", "--abort");
        }

        var mergeHead = GitRefFiles.TryResolvePseudoRef(worktreePath, "MERGE_HEAD", out _);
        if (mergeHead == GitRefFileAnswer.Found
            || (mergeHead == GitRefFileAnswer.Unknown
                && RunGitArgs(worktreePath, "rev-parse", "--verify", "--quiet", "MERGE_HEAD").Code == 0))
        {
            _logger.LogInformation("Aborting an interrupted merge at {Path}", worktreePath);
            RunGitArgs(worktreePath, "merge", "--abort");
        }
    }

    /// <summary>
    /// Detaches the worktree at <paramref name="worktreePath"/> exactly at
    /// <paramref name="atRef"/> (<c>git checkout --force --detach</c>). The
    /// Studio-owned integration worktree starts every integration this way: a
    /// detached HEAD carries the same commit as the integration branch without
    /// claiming it, so the person working in the project checkout can still
    /// check that branch out. <c>--force</c> is safe here because the worktree
    /// holds no work of its own; it only drops what a previous integration left.
    /// </summary>
    public GitWorktreeResult CheckoutDetachedAt(string worktreePath, string atRef)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath))
            return new GitWorktreeResult(false, null, "Worktree path does not exist.");
        if (!IsLikelyShaOrRef(atRef) && !IsLikelyBranchName(atRef))
            return new GitWorktreeResult(false, null, $"Invalid ref '{atRef}'.");

        var (_, detachError, detachCode) = RunGitArgs(worktreePath, "checkout", "--force", "--detach", atRef);
        if (detachCode != 0)
        {
            _logger.LogWarning(
                "Detached checkout of {Ref} at {Path} failed: {Error}", atRef, worktreePath, detachError.Trim());
            return new GitWorktreeResult(false, worktreePath, detachError.Trim());
        }
        return new GitWorktreeResult(true, worktreePath, null);
    }

    /// <summary>
    /// Hard-resets the worktree at <paramref name="worktreePath"/> to its current
    /// branch tip (or to <paramref name="toRef"/> when given), dropping any
    /// uncommitted index / working-tree changes left by a previous occupant. The
    /// reset half of the recycling-pool pre-step.
    /// </summary>
    public GitWorktreeResult ResetHard(string worktreePath, string? toRef = null)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath))
            return new GitWorktreeResult(false, null, "Worktree path does not exist.");
        if (toRef != null && !IsLikelyBranchName(toRef))
            return new GitWorktreeResult(false, null, $"Invalid reset ref '{toRef}'.");

        var (_, err, code) = toRef is null
            ? RunGitArgs(worktreePath, "reset", "--hard")
            : RunGitArgs(worktreePath, "reset", "--hard", toRef);
        if (code != 0)
        {
            _logger.LogWarning("Reset --hard at {Path} failed: {Error}", worktreePath, err.Trim());
            return new GitWorktreeResult(false, worktreePath, err.Trim());
        }
        return new GitWorktreeResult(true, worktreePath, null);
    }

    private GitWorktreeResult ResetHardForIntegrationRollback(string worktreePath, string toRef)
    {
        var result = RollbackGitArgs(worktreePath, "reset", "--hard", toRef);
        try
        {
            if (IntegrationWorktreeProvider.WorktreeGitDirectory(worktreePath) is { } gitDir)
                File.WriteAllText(Path.Combine(gitDir, IntegrationWorktreeProvider.LastIntegrationMarker),
                    DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record integration rollback completion at {Path}", worktreePath);
        }
        if (result.Code == 0)
            return new GitWorktreeResult(true, worktreePath, null);
        _logger.LogWarning("Integration rollback reset at {Path} failed: {Error}", worktreePath, result.Err.Trim());
        return new GitWorktreeResult(false, worktreePath, result.Err.Trim());
    }

    /// <summary>
    /// Runs a rollback command (<c>reset</c>, <c>clean</c>) with the default
    /// budget and, after a timeout, exactly once more with
    /// <see cref="GitCommandRunner.RollbackRetryTimeout"/>. A rollback is not
    /// cancellable: it restores a checkout its caller already changed.
    /// </summary>
    internal (string Out, string Err, int Code) RollbackGitArgs(string worktreePath, params string[] args)
    {
        var psi = GitCommandRunner.CreateStartInfo(worktreePath, args);
        var result = _commands.Run(psi, stdin: null, GitCommandRunner.DefaultTimeout, CancellationToken.None);
        if (result.FailureKind == GitProcessFailureKind.TimedOut)
        {
            _logger.LogWarning(
                "Integration rollback git {Operation} timed out at {Path}; retrying once with a 120-second budget",
                args[0], worktreePath);
            result = _commands.Run(psi, stdin: null, GitCommandRunner.RollbackRetryTimeout, CancellationToken.None);
        }
        return (result.StandardOutput, result.StandardError, result.ExitCode);
    }

    /// <summary>
    /// Folds a worker-created linear commit range back into the working tree so
    /// the normal platform commit step can record it. This is deliberately a
    /// soft reset: file content and index state are preserved. The operation
    /// refuses stale observations and non-linear history, so it cannot discard
    /// a concurrent commit or rewrite work that predates the run.
    /// </summary>
    public GitWorkerCommitCleanupResult FoldWorkerCommitsIntoPlatformCommit(
        string worktreePath,
        string? headBefore,
        string? observedHeadAfter)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath))
            return new GitWorkerCommitCleanupResult(false, "needs-cleanup", "Worktree path does not exist.");
        if (string.IsNullOrWhiteSpace(headBefore) || !IsLikelyShaOrRef(headBefore))
            return new GitWorkerCommitCleanupResult(false, "needs-cleanup", "Run-start HEAD is missing or invalid.");
        if (string.IsNullOrWhiteSpace(observedHeadAfter) || !IsLikelyShaOrRef(observedHeadAfter))
            return new GitWorkerCommitCleanupResult(false, "needs-cleanup", "Run-end HEAD is missing or invalid.");

        var current = ReadHeadShaAt(worktreePath);
        if (!string.Equals(current, observedHeadAfter, StringComparison.OrdinalIgnoreCase))
        {
            return new GitWorkerCommitCleanupResult(
                false,
                "needs-cleanup",
                "HEAD changed again after the worker finished; automatic cleanup was skipped.");
        }

        if (!IsAncestor(worktreePath, headBefore, observedHeadAfter))
        {
            return new GitWorkerCommitCleanupResult(
                false,
                "unsafe-history",
                "The worker HEAD is not a linear descendant of the run-start HEAD.");
        }

        var (_, error, code) = RunGitArgs(worktreePath, "reset", "--soft", headBefore);
        if (code != 0)
        {
            return new GitWorkerCommitCleanupResult(
                false,
                "needs-cleanup",
                string.IsNullOrWhiteSpace(error) ? "git reset --soft failed." : error.Trim());
        }

        var resetHead = ReadHeadShaAt(worktreePath);
        if (!string.Equals(resetHead, headBefore, StringComparison.OrdinalIgnoreCase))
        {
            return new GitWorkerCommitCleanupResult(
                false,
                "needs-cleanup",
                "Soft reset returned success but HEAD did not return to the run-start commit.");
        }

        return new GitWorkerCommitCleanupResult(true, "platform-commit-ready", null);
    }

    /// <summary>
    /// Removes untracked files and directories from the worktree while PRESERVING
    /// <c>node_modules</c> (<c>git clean -fd -e node_modules</c>). Slice A
    /// invariant: <b>NEVER</b> <c>-x</c> - ignored build artefacts AND the
    /// dependency cache must survive recycling so <c>deps-ensure</c> can skip the
    /// install when the lockfiles are unchanged. This is the leak-proof
    /// replacement for the old <c>git add -A</c> cross-sweep: a recycled worktree
    /// starts each task with only tracked files + node_modules, so a commit can
    /// never sweep in a sibling task's stray output.
    /// </summary>
    public GitWorktreeResult CleanPreservingNodeModules(string worktreePath)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath))
            return new GitWorktreeResult(false, null, "Worktree path does not exist.");

        var (_, err, code) = RunGitArgs(worktreePath, "clean", "-fd", "-e", "node_modules");
        if (code != 0)
        {
            _logger.LogWarning("Clean (preserve node_modules) at {Path} failed: {Error}", worktreePath, err.Trim());
            return new GitWorktreeResult(false, worktreePath, err.Trim());
        }
        return new GitWorktreeResult(true, worktreePath, null);
    }

    /// <summary>
    /// True only when Git confirms that no <c>origin</c> is configured, so waiting cannot help
    /// a push. A failed read is not a confirmation and keeps the retry.
    /// </summary>
    private bool LacksOrigin(string? watchPath)
    {
        if (ResolveRepoRootForWatchPath(watchPath) is not { } root) return false;
        var (remotes, _, code) = RunGitArgs(root, "remote");
        return code == 0 && !remotes
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains("origin", StringComparer.Ordinal);
    }

    private static bool IsRetryablePushStatus(string status)
        => !string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(status, "invalid-sha", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(status, "invalid-branch", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(status, "missing-sha", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(status, "repo-missing", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(status, "already-remote", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Stages then commits the given repo-relative paths into the project repo.
    /// Used by the wiki create-page/create-folder operations: the file already
    /// exists on disk, this records it. A clean tree (nothing to commit) is a
    /// soft failure, not an exception.
    /// </summary>
    public GitCommitResult CommitPaths(string repoRoot, string message, IReadOnlyCollection<string> repoRelPaths)
    {
        var root = ResolveGitToplevel(repoRoot);
        if (root == null) return new GitCommitResult(false, null, $"Not a git repository: {repoRoot}");
        var paths = NormalizePaths(repoRelPaths);
        if (paths.Count == 0) return new GitCommitResult(false, null, "No paths to commit.");

        var addArgs = new List<string> { "add", "-A", "--" };
        addArgs.AddRange(paths);
        var (_, addErr, addCode) = RunGitArgs(root, addArgs.ToArray());
        if (addCode != 0) return new GitCommitResult(false, null, $"git add failed: {addErr.Trim()}");

        return CommitPathspecs(root, message, paths);
    }

    /// <summary>
    /// Restores a bounded set of repository-relative paths to HEAD and removes
    /// only untracked files below those exact pathspecs. This is the rollback
    /// half of the managed on-demand artifact boundary: its caller first proves
    /// the checkout was clean, so every supplied path belongs to the failed
    /// platform write rather than to an operator or another task.
    /// </summary>
    public GitWorktreeResult RestorePathsToHead(
        string repoRoot,
        IReadOnlyCollection<string> repoRelPaths)
    {
        var root = ResolveGitToplevel(repoRoot);
        if (root == null) return new GitWorktreeResult(false, null, $"Not a git repository: {repoRoot}");
        var paths = NormalizePaths(repoRelPaths);
        if (paths.Count == 0) return new GitWorktreeResult(true, null, null);

        var failures = new List<string>();
        foreach (var path in paths)
        {
            var (_, _, trackedCode) = RunGitArgs(root, "ls-files", "--error-unmatch", "--", path);
            if (trackedCode == 0)
            {
                var (_, restoreError, restoreCode) = RunGitArgs(
                    root, "restore", "--source=HEAD", "--staged", "--worktree", "--", path);
                if (restoreCode != 0) failures.Add($"{path}: {restoreError.Trim()}");
                continue;
            }

            var (_, cleanError, cleanCode) = RunGitArgs(root, "clean", "-fd", "--", path);
            if (cleanCode != 0) failures.Add($"{path}: {cleanError.Trim()}");
        }

        return failures.Count == 0
            ? new GitWorktreeResult(true, null, null)
            : new GitWorktreeResult(false, null, string.Join("; ", failures));
    }

    /// <summary>
    /// Moves/renames a wiki node via <c>git mv</c> and commits it. Tracked files
    /// move through git; an untracked source falls back to a filesystem move plus
    /// <c>git add</c> so a never-committed page can still be renamed. Refuses to
    /// overwrite an existing destination.
    /// </summary>
    public GitCommitResult MoveAndCommit(string repoRoot, string fromRel, string toRel, string message)
    {
        var root = ResolveGitToplevel(repoRoot);
        if (root == null) return new GitCommitResult(false, null, $"Not a git repository: {repoRoot}");

        var from = NormalizeRel(fromRel);
        var to = NormalizeRel(toRel);
        if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to))
            return new GitCommitResult(false, null, "Source and destination are required.");

        var fromAbs = Path.GetFullPath(Path.Combine(root, from));
        var toAbs = Path.GetFullPath(Path.Combine(root, to));
        if (!File.Exists(fromAbs) && !Directory.Exists(fromAbs))
            return new GitCommitResult(false, null, "Source does not exist.");
        if (File.Exists(toAbs) || Directory.Exists(toAbs))
            return new GitCommitResult(false, null, "Destination already exists.");

        var toDir = Path.GetDirectoryName(toAbs);
        if (!string.IsNullOrEmpty(toDir)) Directory.CreateDirectory(toDir);

        var (_, mvErr, mvCode) = RunGitArgs(root, "mv", from, to);
        if (mvCode != 0)
        {
            // Untracked source: git mv refuses. Fall back to a plain move + stage.
            try
            {
                if (Directory.Exists(fromAbs)) Directory.Move(fromAbs, toAbs);
                else File.Move(fromAbs, toAbs);
            }
            catch (Exception ex)
            {
                return new GitCommitResult(false, null, $"Move failed: {mvErr.Trim()} / {ex.Message}");
            }
            var addArgs = new List<string> { "add", "-A", "--", from, to };
            RunGitArgs(root, addArgs.ToArray());
        }

        return CommitPathspecs(root, message, new[] { from, to });
    }

    /// <summary>
    /// Deletes a wiki node via <c>git rm -r</c> and commits it. An untracked
    /// target falls back to a filesystem delete so an uncommitted page can still
    /// be removed.
    /// </summary>
    public GitCommitResult RemoveAndCommit(string repoRoot, string repoRel, string message)
    {
        var root = ResolveGitToplevel(repoRoot);
        if (root == null) return new GitCommitResult(false, null, $"Not a git repository: {repoRoot}");

        var rel = NormalizeRel(repoRel);
        if (string.IsNullOrEmpty(rel)) return new GitCommitResult(false, null, "Path is required.");

        var abs = Path.GetFullPath(Path.Combine(root, rel));
        if (!File.Exists(abs) && !Directory.Exists(abs))
            return new GitCommitResult(false, null, "Path does not exist.");

        var (_, rmErr, rmCode) = RunGitArgs(root, "rm", "-r", "--", rel);
        if (rmCode != 0)
        {
            // Untracked target: git rm refuses. Fall back to a filesystem delete.
            try
            {
                if (Directory.Exists(abs)) Directory.Delete(abs, recursive: true);
                else File.Delete(abs);
            }
            catch (Exception ex)
            {
                return new GitCommitResult(false, null, $"Delete failed: {rmErr.Trim()} / {ex.Message}");
            }
            RunGitArgs(root, "add", "-A", "--", rel);
        }

        return CommitPathspecs(root, message, new[] { rel });
    }

    /// <summary>
    /// Commits the staged changes limited to <paramref name="pathspecs"/>,
    /// passing the message on stdin so it survives newlines and quoting. A clean
    /// tree degrades to a soft failure rather than an error.
    /// </summary>
    private GitCommitResult CommitPathspecs(string root, string message, IReadOnlyCollection<string> pathspecs)
    {
        if (string.IsNullOrWhiteSpace(message)) return new GitCommitResult(false, null, "Commit message is required.");
        var commitArgs = new List<string> { "commit", "-F", "-", "--" };
        commitArgs.AddRange(pathspecs);
        var (_, commitErr, commitCode) = RunGitArgs(root, commitArgs.ToArray(),
            WithCommitCoAuthor(root, message, _studioCommitIdentity.Email), _studioCommitIdentity.GitEnvironment());
        if (commitCode != 0)
        {
            if (commitErr.Contains("nothing to commit", StringComparison.OrdinalIgnoreCase))
                return new GitCommitResult(false, null, "Nothing to commit. Working tree is clean.");
            return new GitCommitResult(false, null, commitErr.Trim());
        }

        var (sha, _, _) = RunGitArgs(root, "rev-parse", "--short", "HEAD");
        return new GitCommitResult(true, sha.Trim(), null);
    }

    private static List<string> NormalizePaths(IEnumerable<string> paths) =>
        paths
            .Select(NormalizeRel)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList()!;

    private static string NormalizeRel(string? rel) =>
        string.IsNullOrWhiteSpace(rel) ? "" : rel.Replace('\\', '/').Trim().TrimStart('/');

    public bool OpenInVsCode(string jobId, string? watchPath, out string? error)
    {
        error = null;
        var root = ResolveRepoRoot(jobId, watchPath);
        if (root == null) { error = "Could not resolve repo root."; return false; }
        if (!Directory.Exists(root)) { error = $"Path does not exist: {root}"; return false; }

        var codePath = _config["VsCode:Path"] ?? "code";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = GenericCliExecutionService.ResolveExecutable(codePath),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                WorkingDirectory = root
            };
            // -r reuses the existing window if one is open for this folder; if
            // no instance exists yet, a new one starts. That's the closest
            // we can get without an unreliable PID/window-title scan.
            psi.ArgumentList.Add("-r");
            psi.ArgumentList.Add(root);
            using var p = HostCliSpawnGuard.Start(psi, !SecurityProfiles.IsLocal(_config));
            return p != null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string SanitizeCommitMessage(string raw)
    {
        var lines = raw.Replace("\r\n", "\n").Split('\n')
            .SkipWhile(l => l.StartsWith("```"))
            .Reverse().SkipWhile(l => l.StartsWith("```") || string.IsNullOrWhiteSpace(l)).Reverse();
        return string.Join("\n", lines).Trim();
    }

    private readonly record struct TaskIntent(string Title, string PromptFirstParagraph, string LastUserContinue);

    private TaskIntent ReadTaskIntent(string jobId, string? watchPath)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return new TaskIntent("", "", "");

        var title = info.Title ?? "";
        var firstParagraph = ReadFirstParagraph(Path.Combine(info.FolderPath, "prompt.md"));
        var lastContinue = ReadLastExtensionPrompt(info.FolderPath);
        return new TaskIntent(title, firstParagraph, lastContinue);
    }

    private static string ReadFirstParagraph(string path)
    {
        if (!File.Exists(path)) return "";
        string body;
        try { body = File.ReadAllText(path); }
        catch { return ""; }
        return ExtractFirstParagraph(body);
    }

    internal static string ExtractFirstParagraph(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        var normalized = body.Replace("\r\n", "\n").TrimStart('﻿', ' ', '\t', '\n');
        var blank = normalized.IndexOf("\n\n", StringComparison.Ordinal);
        var paragraph = blank >= 0 ? normalized[..blank] : normalized;
        paragraph = paragraph.Trim();
        // Bound length so a wall-of-text prompt does not dominate the LLM call.
        const int max = 1500;
        if (paragraph.Length > max) paragraph = paragraph[..max].TrimEnd() + "...";
        return paragraph;
    }

    private static string ReadLastExtensionPrompt(string jobFolder)
    {
        if (!Directory.Exists(jobFolder)) return "";
        int bestIndex = -1;
        string? bestPath = null;
        foreach (var path in Directory.EnumerateFiles(jobFolder, "prompt-*.md"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var dash = name.IndexOf('-');
            if (dash < 0 || dash >= name.Length - 1) continue;
            if (!int.TryParse(name[(dash + 1)..], out var index)) continue;
            if (index > bestIndex)
            {
                bestIndex = index;
                bestPath = path;
            }
        }
        if (bestPath == null) return "";
        string body;
        try { body = File.ReadAllText(bestPath); }
        catch { return ""; }
        var trimmed = body.Replace("\r\n", "\n").Trim();
        const int max = 1500;
        if (trimmed.Length > max) trimmed = trimmed[..max].TrimEnd() + "...";
        return trimmed;
    }

    // Process start, read-only environment, timeouts and cancellation are
    // owned by GitCommandRunner (AGT-4853 slice git-command). These members
    // keep the call sites of the facade unchanged.
    private (string Out, string Err, int Code) RunGit(string cwd, string args, string? stdin = null)
        => _commands.RunGit(cwd, args, stdin);

    /// <summary>
    /// Like <see cref="RunGit"/> but with <c>GIT_OPTIONAL_LOCKS=0</c>, so the
    /// spawn never takes the optional <c>index.lock</c> or writes the refreshed
    /// index back. Used for the read-only status/diff reads the live-status view
    /// fans out in parallel (AGT-2007).
    /// </summary>
    private (string Out, string Err, int Code) RunGitReadonly(string cwd, string args)
        => _commands.RunGitReadonly(cwd, args);

    /// <summary>
    /// Like <see cref="RunGit"/> but passes each argument verbatim via
    /// <see cref="ProcessStartInfo.ArgumentList"/> instead of a single
    /// pre-joined string. Use this whenever an argument can contain a space
    /// or other character the string form would re-split (worktree paths,
    /// branch names).
    /// </summary>
    private (string Out, string Err, int Code) RunGitArgs(string cwd, params string[] args)
        => _commands.RunGitArgs(cwd, args);

    private (string Out, string Err, int Code) RunGitArgs(
        string cwd,
        CancellationToken cancellationToken,
        params string[] args)
        => _commands.RunGitArgs(cwd, args, cancellationToken: cancellationToken);

    private (string Out, string Err, int Code) RunGitArgs(string cwd, string[] args, string? stdin)
        => _commands.RunGitArgs(cwd, args, stdin);

    private (string Out, string Err, int Code) RunGitArgs(
        string cwd,
        string[] args,
        string? stdin,
        IReadOnlyDictionary<string, string?>? environment,
        CancellationToken cancellationToken = default)
        => _commands.RunGitArgs(cwd, args, stdin, environment, cancellationToken);

    private static ProcessStartInfo CreateGitStartInfo(
        string cwd, string[] args, string? stdin, IReadOnlyDictionary<string, string?>? environment)
        => GitCommandRunner.CreateStartInfo(cwd, args, stdin, environment);

    /// <summary>
    /// AGT-2749: fetch with a catch-up retry. The 2026-09-06 overload night
    /// killed the develop and delivery branch fetches on a flat 30-second
    /// timeout. A timed-out fetch gets one retry at a longer, separately
    /// configured budget, then reports an environmental failure. A concurrent
    /// ref update gets two short retries under the shared repository gate.
    /// </summary>
    private GitProcessResult FetchWithCatchUpBudget(
        string cwd,
        CancellationToken cancellationToken,
        params string[] args)
    {
        using var remoteGate = EnterIntegrationRemoteGate(cwd, cancellationToken);
        var timeout = _commands.IntegrationCommandTimeout;
        var catchUpTimeout = TimeSpan.FromSeconds(Math.Max(2 * timeout.TotalSeconds,
            _commands.IntegrationFetchCatchUpTimeout.TotalSeconds));
        var refLockRetries = 0;
        _lockJanitor?.BeforeFetch(cwd);
        while (true)
        {
            var psi = CreateGitStartInfo(cwd, args, stdin: null, environment: null);
            var timer = Stopwatch.StartNew();
            var result = IntegrationFetchForTesting(psi, timeout, cancellationToken);
            var elapsed = timer.Elapsed;
            if (result.ExitCode != 0 && IsConcurrentRefUpdate(result.StandardError)
                && refLockRetries < 2 && !cancellationToken.IsCancellationRequested)
            {
                refLockRetries++;
                _logger.LogWarning(
                    "git-fetch-ref-lock-retry cwd={Cwd} attempt={Attempt}/2 error={Error}",
                    cwd, refLockRetries, result.StandardError.Trim());
                if (cancellationToken.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(100 * refLockRetries)))
                    return result;
                continue;
            }
            if (result.ExitCode != 0)
                _lockJanitor?.AfterFetchFailure(cwd, result.StandardError);
            if (result.FailureKind != GitProcessFailureKind.TimedOut) return result;
            var lastAttempt = timeout == catchUpTimeout;
            var reason = DescribeIntegrationGitTimeout("fetch", elapsed, timeout, lastAttempt ? 2 : 1, 2);
            if (lastAttempt) return result with { StandardError = reason };
            _logger.LogWarning("{Reason} Retrying the integration fetch in 1 second", reason);
            if (cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(1)))
                return new GitProcessResult(-1, string.Empty, "git operation cancelled", GitProcessFailureKind.Cancelled);
            timeout = catchUpTimeout;
        }
    }

    internal static bool IsConcurrentRefUpdate(string? error)
        => error?.Contains("cannot lock ref", StringComparison.OrdinalIgnoreCase) == true
           && error.Contains("is at", StringComparison.OrdinalIgnoreCase)
           && error.Contains("but expected", StringComparison.OrdinalIgnoreCase);

    private IDisposable EnterIntegrationRemoteGate(string cwd, CancellationToken ct)
    {
        // Linked worktrees have different git dirs but one common ref store.
        var key = GitRefFiles.CommonDirectory(cwd);
        if (key is null)
        {
            var (commonDir, _, code) = RunGitArgs(cwd, "rev-parse", "--git-common-dir");
            key = code == 0
                ? Path.GetFullPath(commonDir.Trim(), cwd)
                : Path.GetFullPath(cwd);
        }
        var gate = IntegrationRemoteGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        gate.Wait(ct);
        return new IntegrationRemoteGate(gate);
    }

    private sealed class IntegrationRemoteGate(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private (string Out, string Err, int Code) RunGitProcess(
        ProcessStartInfo psi,
        string? stdin,
        CancellationToken cancellationToken = default)
        => _commands.RunTuple(psi, stdin, cancellationToken);

}
