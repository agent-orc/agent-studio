using System.Diagnostics;
using AgentStudio.Tasks;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentStudio.Git;

public enum BranchRetentionDecision
{
    Delete,
    UnsupportedNamespace,
    CheckedOut,
    MissingCommitTime,
    TooYoung,
    DevelopUnavailable,
    MainUnavailable,
    NotMergedIntoDevelop,
    NotMergedIntoMain,
    ChangedBeforeDelete,
    DeleteFailed,
    ResultRefNotInMain,
    ResultRefPending,
    SalvageRefTaskNotTerminal,
    SalvageRefTooYoung,
    QuarantineRefTooYoung,
    QuarantineRefReferenced,
    /// <summary>
    /// Stale-branch sweep (AGT-2794): the ref is not contained in the
    /// integration line, but its owning card is archived or no longer exists
    /// and the tip has passed the abandoned window. This is a deletion.
    /// </summary>
    AbandonedRefAged,
    /// <summary>
    /// An open (non-terminal) card still points at this ref, so the sweep
    /// keeps it regardless of age or containment.
    /// </summary>
    TaskRefReferenced,
    AuthorityUnavailable,
    CurrentAttemptRef,
    ActiveReviewRef,
    ResultRefTaskNotTerminal,
    ResultRefTooYoung,
    ResultRefAged,
    OrphanResultRefTooYoung,
    OrphanResultRefAged,
}

public enum BranchNamespace
{
    Unknown,
    Task,
    Runner,
    Delivery,
    ResultsRef,
    SalvageRef,
    QuarantineRef,
    Protected,
}

public sealed record BranchRetentionFacts(
    string Branch,
    BranchNamespace Namespace,
    DateTimeOffset? TipCommittedAtUtc,
    bool CheckedOut,
    bool DevelopAvailable,
    bool MainAvailable,
    bool MergedIntoDevelop,
    bool MergedIntoMain,
    bool MergedIntoIntegrationBranch = false,
    string? IntegrationBranch = null,
    bool IsTaskIntegrated = false,
    bool IsTaskTerminal = false,
    // --- stale-branch sweep facts (AGT-2794) ---
    /// <summary>
    /// False when the sweep found no owning card. Null when ownership was not
    /// collected, which preserves the lifecycle cleanup's containment rules.
    /// </summary>
    bool? TaskResolved = null,
    /// <summary>The resolved card sits in <c>7-archive</c>.</summary>
    bool TaskArchived = false,
    /// <summary>An open (non-terminal) card still references this exact ref.</summary>
    bool ReferencedByOpenCard = false,
    bool LatestDeliveryPending = false);

/// <summary>
/// Per-class retention windows in days. <see cref="Default"/> carries the
/// values decided on the branch lifecycle card (AGT-2793); a project may
/// override any of them through its branch-sweep settings (AGT-2794).
/// </summary>
public sealed record BranchRetentionWindows(
    int TaskDays = BranchRetentionWindows.DefaultTaskDays,
    int SalvageDays = BranchRetentionWindows.DefaultSalvageDays,
    int QuarantineDays = BranchRetentionWindows.DefaultQuarantineDays,
    int AbandonedDays = BranchRetentionWindows.DefaultAbandonedDays,
    int ResultDays = BranchRetentionWindows.DefaultResultDays)
{
    public const int DefaultTaskDays = GitBranchRetentionService.DefaultRetentionDays;
    public const int DefaultSalvageDays = 14;
    public const int DefaultQuarantineDays = 30;
    public const int DefaultResultDays = 30;

    /// <summary>
    /// Recovery window for orphan result refs and for unmerged task, runner,
    /// or delivery refs whose card is archived or gone.
    /// </summary>
    public const int DefaultAbandonedDays = 90;

    public static readonly BranchRetentionWindows Default = new();

    /// <summary>Clamps every window into a sane range so a bad setting cannot disable or invert a rule.</summary>
    public BranchRetentionWindows Clamped() => new(
        Math.Clamp(TaskDays, 1, 3650),
        Math.Clamp(SalvageDays, 1, 3650),
        Math.Clamp(QuarantineDays, 1, 3650),
        Math.Clamp(AbandonedDays, 1, 3650),
        Math.Clamp(ResultDays, 1, 3650));
}

/// <summary>
/// Pure retention decision for managed task-delivery and build-proof refs across all namespaces.
/// Classifies refs by namespace and applies namespace-specific retention rules. Missing facts always retain.
/// </summary>
public static class BranchRetentionPolicy
{
    public static BranchRetentionDecision Evaluate(
        BranchRetentionFacts facts,
        DateTimeOffset now,
        TimeSpan minimumAge)
        => Evaluate(
            facts,
            now,
            BranchRetentionWindows.Default with { TaskDays = DaysOf(minimumAge) });

    /// <summary>
    /// Same decision matrix as the <see cref="TimeSpan"/> overload, with every
    /// per-class window supplied explicitly. The stale-branch sweep uses this
    /// so a project can override the defaults without a second policy.
    /// </summary>
    public static BranchRetentionDecision Evaluate(
        BranchRetentionFacts facts,
        DateTimeOffset now,
        BranchRetentionWindows windows)
    {
        var ns = ClassifyNamespace(facts.Branch, facts.IntegrationBranch);
        var clamped = windows.Clamped();

        if (facts.ReferencedByOpenCard && ns is not (BranchNamespace.Unknown or BranchNamespace.Protected))
            return OpenCardProtection(ns);
        if (facts.LatestDeliveryPending && !facts.CheckedOut && !facts.MergedIntoIntegrationBranch
            && ns is not (BranchNamespace.Unknown or BranchNamespace.Protected))
            return BranchRetentionDecision.ResultRefPending;

        return ns switch
        {
            BranchNamespace.Task or BranchNamespace.Runner or BranchNamespace.Delivery
                => EvaluateTaskDeliveryBranch(facts, now, clamped),
            BranchNamespace.ResultsRef
                => EvaluateResultsRef(facts, now, clamped),
            BranchNamespace.SalvageRef
                => EvaluateSalvageRef(facts, now, clamped),
            BranchNamespace.QuarantineRef
                => EvaluateQuarantineRef(facts, now, clamped),
            BranchNamespace.Protected or BranchNamespace.Unknown
                => BranchRetentionDecision.UnsupportedNamespace,
            _ => BranchRetentionDecision.UnsupportedNamespace
        };
    }

    /// <summary>
    /// Whether a decision authorises removing the ref, including the sweep's
    /// age-based decisions.
    /// </summary>
    public static bool IsDeletion(BranchRetentionDecision decision)
        => decision is BranchRetentionDecision.Delete or BranchRetentionDecision.AbandonedRefAged
            or BranchRetentionDecision.ResultRefAged or BranchRetentionDecision.OrphanResultRefAged;

    internal static BranchRetentionDecision OpenCardProtection(BranchNamespace ns)
        => ns == BranchNamespace.QuarantineRef
            ? BranchRetentionDecision.QuarantineRefReferenced
            : BranchRetentionDecision.TaskRefReferenced;

    private static int DaysOf(TimeSpan minimumAge)
        => (int)Math.Clamp(Math.Ceiling(minimumAge.TotalDays), 1, 3650);

    private static BranchRetentionDecision EvaluateTaskDeliveryBranch(
        BranchRetentionFacts facts,
        DateTimeOffset now,
        BranchRetentionWindows windows)
    {
        if (facts.CheckedOut)
            return BranchRetentionDecision.CheckedOut;
        if (facts.TipCommittedAtUtc is null)
            return BranchRetentionDecision.MissingCommitTime;
        if (facts.TipCommittedAtUtc.Value > now - TimeSpan.FromDays(windows.TaskDays))
            return BranchRetentionDecision.TooYoung;
        if (facts.DevelopAvailable)
        {
            if (!facts.MainAvailable)
                return BranchRetentionDecision.MainUnavailable;
            if (facts.MergedIntoDevelop && facts.MergedIntoMain)
                return BranchRetentionDecision.Delete;
        }
        else
        {
            if (facts.IntegrationBranch is null)
                return BranchRetentionDecision.DevelopUnavailable;
            if (facts.MergedIntoIntegrationBranch)
                return BranchRetentionDecision.Delete;
        }
        // Unmerged. The event-driven path can only ever keep these, which is
        // how the backlog of refs from cards archived without integration and
        // from crashed runs accumulated. The sweep reclaims them only once the
        // card is archived (or gone) AND the tip has passed the long
        // abandoned window - never while a live card could still resume them.
        if (Abandoned(facts, now, windows))
            return BranchRetentionDecision.AbandonedRefAged;

        return facts.MergedIntoDevelop
            ? BranchRetentionDecision.NotMergedIntoMain
            : BranchRetentionDecision.NotMergedIntoDevelop;
    }

    /// <summary>
    /// Unmerged task, runner and delivery refs need an archived or missing
    /// card and a tip past the abandoned window.
    /// </summary>
    private static bool Abandoned(
        BranchRetentionFacts facts,
        DateTimeOffset now,
        BranchRetentionWindows windows)
    {
        if (facts.TaskResolved is not false && !facts.TaskArchived) return false;
        if (facts.TipCommittedAtUtc is null) return false;
        return facts.TipCommittedAtUtc.Value <= now - TimeSpan.FromDays(windows.AbandonedDays);
    }

    private static BranchRetentionDecision EvaluateResultsRef(
        BranchRetentionFacts facts,
        DateTimeOffset now,
        BranchRetentionWindows windows)
    {
        if (facts.CheckedOut)
            return BranchRetentionDecision.CheckedOut;
        if (facts.TipCommittedAtUtc is null)
            return BranchRetentionDecision.MissingCommitTime;

        if (!facts.MainAvailable && facts.IntegrationBranch is null)
            return BranchRetentionDecision.MainUnavailable;

        if (facts.MergedIntoIntegrationBranch || facts.MergedIntoMain)
            return BranchRetentionDecision.Delete;
        if (facts.TaskResolved is null)
            return BranchRetentionDecision.ResultRefNotInMain;
        if (facts.TaskResolved is false)
            return facts.TipCommittedAtUtc.Value <= now.AddDays(-windows.AbandonedDays)
                ? BranchRetentionDecision.OrphanResultRefAged
                : BranchRetentionDecision.OrphanResultRefTooYoung;
        if (!facts.IsTaskTerminal)
            return BranchRetentionDecision.ResultRefTaskNotTerminal;
        return facts.TipCommittedAtUtc.Value <= now.AddDays(-windows.ResultDays)
            ? BranchRetentionDecision.ResultRefAged
            : BranchRetentionDecision.ResultRefTooYoung;
    }

    private static BranchRetentionDecision EvaluateSalvageRef(
        BranchRetentionFacts facts,
        DateTimeOffset now,
        BranchRetentionWindows windows)
    {
        if (facts.CheckedOut)
            return BranchRetentionDecision.CheckedOut;
        if (facts.TipCommittedAtUtc is null)
            return BranchRetentionDecision.MissingCommitTime;
        var age = now - facts.TipCommittedAtUtc.Value;
        var ageDays = (int)age.TotalDays;

        if (!facts.MainAvailable)
            return BranchRetentionDecision.MainUnavailable;

        if (facts.MergedIntoMain)
            return BranchRetentionDecision.Delete;

        if (ageDays >= windows.SalvageDays)
            return BranchRetentionDecision.Delete;

        if (!facts.IsTaskTerminal)
            return BranchRetentionDecision.SalvageRefTaskNotTerminal;

        return BranchRetentionDecision.SalvageRefTooYoung;
    }

    private static BranchRetentionDecision EvaluateQuarantineRef(
        BranchRetentionFacts facts,
        DateTimeOffset now,
        BranchRetentionWindows windows)
    {
        if (facts.CheckedOut)
            return BranchRetentionDecision.CheckedOut;
        if (facts.TipCommittedAtUtc is null)
            return BranchRetentionDecision.MissingCommitTime;
        var age = now - facts.TipCommittedAtUtc.Value;
        if (age < TimeSpan.FromDays(windows.QuarantineDays))
            return BranchRetentionDecision.QuarantineRefTooYoung;

        return BranchRetentionDecision.Delete;
    }

    public static BranchNamespace ClassifyNamespace(string branch, string? integrationBranch = null)
    {
        if (branch == integrationBranch)
            return BranchNamespace.Protected;
        if (branch.StartsWith("task/", StringComparison.Ordinal))
            return BranchNamespace.Task;
        if (branch.StartsWith("runner/", StringComparison.Ordinal))
            return BranchNamespace.Runner;
        if (branch.StartsWith("delivery/", StringComparison.Ordinal))
            return BranchNamespace.Delivery;
        if (branch.StartsWith(ResultRefPrefix, StringComparison.Ordinal))
            return BranchNamespace.ResultsRef;
        if (branch.StartsWith("agent-studio/salvage/", StringComparison.Ordinal))
            return BranchNamespace.SalvageRef;
        if (branch.StartsWith("agent-studio/quarantine/", StringComparison.Ordinal))
            return BranchNamespace.QuarantineRef;
        if (IsProtectedRef(branch))
            return BranchNamespace.Protected;
        return BranchNamespace.Unknown;
    }

    private const string ResultRefPrefix = "agent-studio/results/";

    internal static string? ResultRunId(string branch)
    {
        if (!branch.StartsWith(ResultRefPrefix, StringComparison.Ordinal)) return null;
        var end = branch.IndexOf('/', ResultRefPrefix.Length);
        if (end < 0) end = branch.Length;
        return end > ResultRefPrefix.Length ? branch[ResultRefPrefix.Length..end] : null;
    }

    private static bool IsProtectedRef(string branch)
        => branch == "main" || branch == "develop" || branch.StartsWith("release/", StringComparison.Ordinal)
           || branch.StartsWith("v", StringComparison.Ordinal);

    public static bool IsManagedBranch(string branch)
    {
        var ns = ClassifyNamespace(branch);
        return ns is BranchNamespace.Task or BranchNamespace.Runner or BranchNamespace.Delivery
            or BranchNamespace.ResultsRef or BranchNamespace.SalvageRef or BranchNamespace.QuarantineRef;
    }

    public static string ReasonFor(BranchRetentionDecision decision, string? taskKey = null, string? taskState = null)
        => decision switch
    {
        BranchRetentionDecision.Delete => "Eligible for deletion; deletion policy met.",
        BranchRetentionDecision.UnsupportedNamespace => "Branch is protected or outside managed namespaces.",
        BranchRetentionDecision.CheckedOut => "Branch is checked out in a live worktree.",
        BranchRetentionDecision.MissingCommitTime => "Tip commit time is unavailable.",
        BranchRetentionDecision.TooYoung => "Tip commit is within the retention window.",
        BranchRetentionDecision.DevelopUnavailable => "Protected develop ref is unavailable.",
        BranchRetentionDecision.MainUnavailable => "Protected main ref is unavailable.",
        BranchRetentionDecision.NotMergedIntoDevelop => "Tip is not contained in integration branch.",
        BranchRetentionDecision.NotMergedIntoMain => "Tip is not contained in main.",
        BranchRetentionDecision.ChangedBeforeDelete => "Branch changed before deletion attempt.",
        BranchRetentionDecision.DeleteFailed => "Deletion failed; branch kept.",
        BranchRetentionDecision.ResultRefNotInMain => "Result ref tip is not contained in main.",
        BranchRetentionDecision.ResultRefPending => $"Latest delivery of {taskKey} ({taskState}) is pending integration.",
        BranchRetentionDecision.ResultRefTaskNotTerminal => $"Result belongs to {taskKey} ({taskState}), a card in an active lane.",
        BranchRetentionDecision.ResultRefTooYoung => $"Result of {taskKey} ({taskState}) is within the result retention window.",
        BranchRetentionDecision.ResultRefAged => $"Result of {taskKey} ({taskState}) passed the result retention window.",
        BranchRetentionDecision.OrphanResultRefTooYoung => $"{MissingOwner(taskKey)} Result is within the abandoned window.",
        BranchRetentionDecision.OrphanResultRefAged => $"{MissingOwner(taskKey)} Result passed the abandoned window.",
        BranchRetentionDecision.SalvageRefTaskNotTerminal => "Task is not terminal; ref retained for recovery.",
        BranchRetentionDecision.SalvageRefTooYoung => "Salvage ref is within 14-day retention window.",
        BranchRetentionDecision.QuarantineRefTooYoung => "Quarantine ref is within 30-day retention window.",
        BranchRetentionDecision.QuarantineRefReferenced => "An open card still needs this quarantine ref.",
        BranchRetentionDecision.AbandonedRefAged => "Owning card is archived or gone and the tip passed the abandoned window.",
        BranchRetentionDecision.TaskRefReferenced => "An open card still references this ref.",
        BranchRetentionDecision.AuthorityUnavailable => "Current task or attempt authority is unavailable. Ref kept.",
        BranchRetentionDecision.CurrentAttemptRef => "A current coding attempt may still need this ref.",
        BranchRetentionDecision.ActiveReviewRef => "A current review may still need this ref.",
        _ => "Unknown retention decision.",
    };

    private static string MissingOwner(string? taskKey)
        => taskKey is null ? "No owning card was found." : $"No owning card was found for {taskKey}.";
}

public sealed record BranchRetentionAction(
    string Scope,
    string Branch,
    string TipSha,
    DateTimeOffset? TipCommittedAtUtc,
    BranchRetentionDecision Decision,
    bool Deleted,
    string Reason,
    BranchNamespace? Namespace = null,
    string? TaskKey = null,
    bool Reachable = false,
    string? ProofBranch = null);

public sealed record BranchRetentionProjectReport(
    string Project,
    string? RepositoryPath,
    string? DevelopRef,
    string? MainRef,
    int StaleWorktreesPruned,
    IReadOnlyList<BranchRetentionAction> Actions,
    string? Error,
    DateTimeOffset RecordedAtUtc = default)
{
    public int DeletedCount => Actions.Count(action => action.Deleted);
    public int KeptCount => Actions.Count - DeletedCount;
}

public sealed record BranchRetentionRunReport(
    DateTimeOffset StartedAtUtc,
    int RetentionDays,
    IReadOnlyList<BranchRetentionProjectReport> Projects)
{
    public int DeletedCount => Projects.Sum(project => project.DeletedCount);
    public int KeptCount => Projects.Sum(project => project.KeptCount);
    public int StaleWorktreesPruned => Projects.Sum(project => project.StaleWorktreesPruned);
}

/// <summary>
/// Coordinates one bounded branch-retention pass. It refreshes origin first,
/// prunes missing worktree registrations, classifies local and remote
/// <c>task/*</c> and <c>runner/*</c> refs, then rechecks the immutable candidate
/// tip against both <c>develop</c> and <c>main</c> before deletion.
/// </summary>
public sealed class GitBranchRetentionService
{
    public const int DefaultRetentionDays = 7;

    private const string OriginPrefix = "origin/";
    private static readonly string[] CandidatePatterns =
    [
        "refs/heads/task",
        "refs/heads/runner",
        "refs/heads/delivery",
        "refs/heads/agent-studio/results",
        "refs/heads/agent-studio/salvage",
        "refs/heads/agent-studio/quarantine",
        "refs/remotes/origin/task",
        "refs/remotes/origin/runner",
        "refs/remotes/origin/delivery",
        "refs/remotes/origin/agent-studio/results",
        "refs/remotes/origin/agent-studio/salvage",
        "refs/remotes/origin/agent-studio/quarantine"
    ];

    private static readonly string[] ProtectedPatterns =
    [
        "refs/remotes/origin/develop", "refs/heads/develop",
        "refs/remotes/origin/main", "refs/heads/main"
    ];

    private static readonly string[] SweepPatterns = [.. CandidatePatterns, .. ProtectedPatterns];

    private readonly GitService _git;
    private readonly AgentStudio.Registry.ProjectRegistry _projects;
    private readonly IConfiguration _configuration;
    private readonly ILogger<GitBranchRetentionService> _logger;
    private readonly TimeProvider _time;
    private readonly BranchRetentionEvidenceWriter? _evidence;
    private readonly BranchRetentionBoundary _boundary;

    public GitBranchRetentionService(
        GitService git,
        AgentStudio.Registry.ProjectRegistry projects,
        IConfiguration configuration,
        ILogger<GitBranchRetentionService> logger,
        TimeProvider? time = null,
        BranchRetentionEvidenceWriter? evidence = null,
        TaskScannerService? tasks = null,
        AttemptAuthorityService? attempts = null)
    {
        _git = git;
        _projects = projects;
        _configuration = configuration;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _evidence = evidence;
        _boundary = new BranchRetentionBoundary(git, tasks, attempts, configuration, logger);
    }

    public BranchRetentionRunReport RunOnce(CancellationToken cancellationToken = default)
        => RunOnce(dryRun: false, cancellationToken);

    public BranchRetentionRunReport RunOnce(bool dryRun, CancellationToken cancellationToken = default)
    {
        var startedAt = _time.GetUtcNow();
        var retentionDays = ResolveRetentionDays();
        var reports = new List<BranchRetentionProjectReport>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var project in _projects.List())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = _git.ResolveProjectRepoRoot(project.DisplayName);
            if (string.IsNullOrWhiteSpace(root))
                continue;

            string normalizedRoot;
            try { normalizedRoot = Path.GetFullPath(root); }
            catch { normalizedRoot = root; }
            if (!seenRoots.Add(normalizedRoot))
                continue;

            try
            {
                var projectReport = RunRepository(
                    project.DisplayName,
                    normalizedRoot,
                    startedAt,
                    retentionDays,
                    dryRun,
                    cancellationToken);
                reports.Add(projectReport);
                _logger.LogInformation(
                    "git-branch-retention-project project={Project} repository={Repository} deleted={Deleted} kept={Kept} staleWorktreesPruned={Pruned} error={Error}",
                    project.DisplayName, normalizedRoot, projectReport.DeletedCount,
                    projectReport.KeptCount, projectReport.StaleWorktreesPruned,
                    projectReport.Error ?? "none");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Git branch retention failed for project {Project} at {Repository}",
                    project.DisplayName, normalizedRoot);
                reports.Add(Failed(project.DisplayName, normalizedRoot, ex.Message));
            }
        }

        var report = new BranchRetentionRunReport(startedAt, retentionDays, reports);
        _logger.LogInformation(
            "git-branch-retention-complete projects={Projects} deleted={Deleted} kept={Kept} staleWorktreesPruned={Pruned} retentionDays={RetentionDays}",
            reports.Count, report.DeletedCount, report.KeptCount,
            report.StaleWorktreesPruned, retentionDays);
        return report;
    }

    public BranchRetentionProjectReport RunRepository(
        string project,
        string repositoryPath,
        DateTimeOffset now,
        int retentionDays,
        CancellationToken cancellationToken = default)
        => RunRepository(project, repositoryPath, now, retentionDays, dryRun: false, cancellationToken);

    public BranchRetentionProjectReport RunRepository(
        string project,
        string repositoryPath,
        DateTimeOffset now,
        int retentionDays,
        bool dryRun,
        CancellationToken cancellationToken = default)
    {
        using var telemetry = GitProcessTelemetry.BeginRequest(
            "branch-retention", NullLogger.Instance, includeNested: true);
        var timer = Stopwatch.StartNew();
        try
        {
            return RunRepositoryCore(project, repositoryPath, now, retentionDays, dryRun, cancellationToken);
        }
        finally
        {
            var spawns = GitProcessTelemetry.CurrentTally()?.Spawns ?? 0;
            _logger.LogInformation(
                "git-branch-retention-repository project={Project} repository={Repository} gitProcesses={GitProcesses} elapsedMs={ElapsedMs}",
                project, repositoryPath, spawns, timer.ElapsedMilliseconds);
        }
    }

    private BranchRetentionProjectReport RunRepositoryCore(
        string project,
        string repositoryPath,
        DateTimeOffset now,
        int retentionDays,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
            return Failed(project, repositoryPath, "Repository path does not exist.");

        var staleBefore = _git.ListWorktrees(repositoryPath)
            .Count(worktree => !worktree.IsPrimary && !Directory.Exists(worktree.Path));
        if (!dryRun)
            _git.WorktreePrune(repositoryPath);
        var staleAfter = dryRun ? staleBefore : _git.ListWorktrees(repositoryPath)
            .Count(worktree => !worktree.IsPrimary && !Directory.Exists(worktree.Path));
        var pruned = dryRun ? 0 : Math.Max(0, staleBefore - staleAfter);

        var fetch = _git.Fetch(repositoryPath, cancellationToken: cancellationToken);
        if (!string.IsNullOrWhiteSpace(fetch.Error))
        {
            return new BranchRetentionProjectReport(
                project, repositoryPath, null, null, pruned, [],
                $"Origin refresh failed; retention skipped: {fetch.Error}");
        }

        var refs = ListSweepRefs(repositoryPath);
        var develop = ResolveProtectedRef(refs, "develop");
        var main = ResolveProtectedRef(refs, "main");
        var merged = ReadMergedTips(_git, repositoryPath, develop, main);
        var worktrees = _git.ListWorktrees(repositoryPath);
        var checkedOut = worktrees
            .Where(worktree => Directory.Exists(worktree.Path) && !string.IsNullOrWhiteSpace(worktree.Branch))
            .Select(worktree => worktree.Branch!)
            .ToHashSet(StringComparer.Ordinal);

        var candidates = refs.Values
            .Where(reference => MatchesSweepPattern(reference.FullName))
            .Select(reference => ToCandidate(reference,
                remote: reference.FullName.StartsWith("refs/remotes/origin/", StringComparison.Ordinal)))
            .OrderBy(candidate => candidate.Branch, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.Remote ? 0 : 1)
            .ToList();

        var actions = new List<BranchRetentionAction>(candidates.Count);
        var authority = _boundary.Collect(project, repositoryPath);
        var minimumAge = TimeSpan.FromDays(Math.Clamp(retentionDays, 1, 3650));
        IReadOnlyDictionary<string, GitRefLine>? dryRunRefs = null;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var facts = FactsFor(candidate, checkedOut.Contains(candidate.Branch), develop, main,
                IsMerged(merged, develop, candidate.Reference.Sha),
                IsMerged(merged, main, candidate.Reference.Sha));
            var decision = authority.ProtectionFor(candidate.Branch, candidate.Reference.Sha)
                ?? BranchRetentionPolicy.Evaluate(facts, now, minimumAge);
            if (!BranchRetentionPolicy.IsDeletion(decision))
            {
                actions.Add(ToKeptAction(candidate, decision));
                continue;
            }

            // Preview the current refs once. Actual deletions still read live refs per candidate.
            if (dryRun)
                dryRunRefs ??= ListSweepRefs(repositoryPath);
            actions.Add(DeleteAfterRecheck(
                project, repositoryPath, candidate, now, minimumAge, merged, dryRunRefs, cancellationToken));
        }

        _evidence?.AppendDeleted(project, actions);
        return new BranchRetentionProjectReport(
            project,
            repositoryPath,
            develop?.ShortName,
            main?.ShortName,
            pruned,
            actions,
            null,
            now);
    }

    private BranchRetentionAction DeleteAfterRecheck(
        string project,
        string root,
        RetentionCandidate candidate,
        DateTimeOffset now,
        TimeSpan minimumAge,
        IReadOnlyDictionary<string, IReadOnlySet<string>> merged,
        IReadOnlyDictionary<string, GitRefLine>? dryRunRefs,
        CancellationToken cancellationToken)
    {
        var refs = dryRunRefs ?? _git.ListRefs(root, [candidate.Reference.FullName, .. ProtectedPatterns])
            .ToDictionary(reference => reference.FullName, StringComparer.Ordinal);
        var current = refs.GetValueOrDefault(candidate.Reference.FullName);
        if (current is null)
            return Changed(candidate, "Candidate disappeared before deletion.");
        if (!string.Equals(current.Sha, candidate.Reference.Sha, StringComparison.OrdinalIgnoreCase))
            return Changed(candidate, "Branch tip changed after retention classification; kept.");

        var develop = ResolveProtectedRef(refs, "develop");
        var main = ResolveProtectedRef(refs, "main");
        var checkedOut = _git.ListWorktrees(root)
            .Any(worktree => Directory.Exists(worktree.Path)
                && string.Equals(worktree.Branch, candidate.Branch, StringComparison.Ordinal));
        var facts = FactsFor(candidate with { Reference = current }, checkedOut, develop, main,
            RecheckMerged(develop), RecheckMerged(main));
        var decision = BranchRetentionPolicy.Evaluate(facts, now, minimumAge);
        if (!BranchRetentionPolicy.IsDeletion(decision))
            return ToKeptAction(candidate with { Reference = current }, decision);

        var result = _boundary.DeleteAtTip(
            project, root, [(candidate.Branch, current.Sha)], candidate.Remote,
            dryRun: dryRunRefs is not null, cancellationToken).Single();
        return new BranchRetentionAction(
            candidate.Remote ? "remote" : "local",
            candidate.Branch,
            current.Sha,
            current.CommittedAtUtc,
            result.KeepDecision ?? decision,
            result.Deleted,
            result.Reason ?? "Deleted after ancestry and authority recheck.",
            BranchRetentionPolicy.ClassifyNamespace(candidate.Branch));

        // The candidate still has its original tip. A changed protected tip needs a fresh proof.
        bool RecheckMerged(GitRefLine? target)
            => target is not null && (merged.TryGetValue(target.Sha, out var tips)
                ? tips.Contains(current.Sha)
                : _git.IsAncestor(root, current.Sha, target.Sha));
    }

    private static BranchRetentionFacts FactsFor(
        RetentionCandidate candidate,
        bool checkedOut,
        GitRefLine? develop,
        GitRefLine? main,
        bool mergedIntoDevelop,
        bool mergedIntoMain)
        => new(
            candidate.Branch,
            BranchRetentionPolicy.ClassifyNamespace(candidate.Branch),
            candidate.Reference.CommittedAtUtc,
            checkedOut,
            develop is not null,
            main is not null,
            mergedIntoDevelop,
            mergedIntoMain);

    private Dictionary<string, GitRefLine> ListSweepRefs(string root)
        => _git.ListRefs(root, SweepPatterns).ToDictionary(reference => reference.FullName, StringComparer.Ordinal);

    private static bool MatchesSweepPattern(string fullName)
        => CandidatePatterns.Any(pattern => fullName.StartsWith(pattern, StringComparison.Ordinal)
            && (fullName.Length == pattern.Length || fullName[pattern.Length] == '/'));

    private static GitRefLine? ResolveProtectedRef(IReadOnlyDictionary<string, GitRefLine> refs, string branch)
        => refs.GetValueOrDefault($"refs/remotes/origin/{branch}")
            ?? refs.GetValueOrDefault($"refs/heads/{branch}");

    internal static GitRefLine? ResolveIntegrationRef(
        GitService git, string root, string? configuredBranch, GitRefLine? develop, GitRefLine? main)
    {
        var branch = string.IsNullOrWhiteSpace(configuredBranch) ? "develop" : configuredBranch.Trim();
        return branch switch
        {
            "develop" => develop,
            "main" => main,
            _ => ResolveProtectedRef(git.ListRefs(root, $"refs/remotes/origin/{branch}", $"refs/heads/{branch}")
                .ToDictionary(reference => reference.FullName, StringComparer.Ordinal), branch),
        };
    }

    internal static Dictionary<string, IReadOnlySet<string>> ReadMergedTips(
        GitService git, string root, params GitRefLine?[] targets)
    {
        var merged = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            if (target is not null && !merged.ContainsKey(target.Sha))
                merged.Add(target.Sha, git.ListBranchTipsMergedInto(root, target.Sha));
        }
        return merged;
    }

    internal static bool IsMerged(
        IReadOnlyDictionary<string, IReadOnlySet<string>> merged, GitRefLine? target, string tip)
        => target is not null && merged[target.Sha].Contains(tip);

    private static RetentionCandidate ToCandidate(GitRefLine reference, bool remote)
    {
        var branch = remote && reference.ShortName.StartsWith(OriginPrefix, StringComparison.Ordinal)
            ? reference.ShortName[OriginPrefix.Length..]
            : reference.ShortName;
        return new RetentionCandidate(reference, branch, remote);
    }

    private static BranchRetentionAction ToKeptAction(
        RetentionCandidate candidate,
        BranchRetentionDecision decision)
        => new(
            candidate.Remote ? "remote" : "local",
            candidate.Branch,
            candidate.Reference.Sha,
            candidate.Reference.CommittedAtUtc,
            decision,
            false,
            BranchRetentionPolicy.ReasonFor(decision),
            BranchRetentionPolicy.ClassifyNamespace(candidate.Branch));

    private static BranchRetentionAction Changed(RetentionCandidate candidate, string reason)
        => new(
            candidate.Remote ? "remote" : "local",
            candidate.Branch,
            candidate.Reference.Sha,
            candidate.Reference.CommittedAtUtc,
            BranchRetentionDecision.ChangedBeforeDelete,
            false,
            reason,
            BranchRetentionPolicy.ClassifyNamespace(candidate.Branch));

    private int ResolveRetentionDays()
        => Math.Clamp(
            _configuration.GetValue<int?>("GitRetention:RetentionDays") ?? DefaultRetentionDays,
            1,
            3650);

    private static BranchRetentionProjectReport Failed(
        string project,
        string? repositoryPath,
        string error)
        => new(project, repositoryPath, null, null, 0, [], error, DateTimeOffset.UtcNow);

    /// <summary>
    /// Reclaim refs for a specific task after integration. Runs on task's configured
    /// integration branch and main, evaluating task/runner/delivery refs for the task key.
    /// Does not block integration if reclamation fails; failures are logged.
    /// </summary>
    public BranchRetentionProjectReport ReclaimForTask(
        string project,
        string repositoryPath,
        string taskKey,
        string integrationBranch = "develop",
        bool isArchive = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var startedAt = _time.GetUtcNow();
            if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
                return Failed(project, repositoryPath, "Repository path does not exist.");

            var fetch = _git.Fetch(repositoryPath, cancellationToken: cancellationToken);
            if (!string.IsNullOrWhiteSpace(fetch.Error))
            {
                return new BranchRetentionProjectReport(
                    project, repositoryPath, null, null, 0, [],
                    $"Origin refresh failed; reclamation skipped: {fetch.Error}",
                    startedAt);
            }

            var protectedRefs = _git.ListRefs(repositoryPath, ProtectedPatterns)
                .ToDictionary(reference => reference.FullName, StringComparer.Ordinal);
            var main = ResolveProtectedRef(protectedRefs, "main");
            // Reclaim classifies against the configured integration line. The final sweep
            // policy still rechecks develop and main before allowing a deletion.
            var develop = ResolveProtectedRef(protectedRefs, "develop");
            var integration = ResolveIntegrationRef(_git, repositoryPath, integrationBranch, develop, main);
            var merged = ReadMergedTips(_git, repositoryPath, integration, main, develop);
            var worktrees = _git.ListWorktrees(repositoryPath);
            var checkedOut = worktrees
                .Where(worktree => Directory.Exists(worktree.Path) && !string.IsNullOrWhiteSpace(worktree.Branch))
                .Select(worktree => worktree.Branch!)
                .ToHashSet(StringComparer.Ordinal);

            var taskPatterns = new[] { $"refs/remotes/origin/task/{taskKey}", $"refs/remotes/origin/runner/*/{taskKey}*", $"refs/remotes/origin/delivery/{taskKey}" };
            var candidates = _git.ListRefs(repositoryPath, taskPatterns)
                .Select(reference => ToCandidate(reference, remote: true))
                .OrderBy(candidate => candidate.Branch, StringComparer.Ordinal)
                .ToList();

            var actions = new List<BranchRetentionAction>();
            var authority = _boundary.Collect(project, repositoryPath);
            var minimumAge = TimeSpan.FromDays(1);
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var facts = FactsForReclaim(
                    candidate, checkedOut.Contains(candidate.Branch), integration, main, merged, isArchive);
                var decision = authority.ProtectionFor(candidate.Branch, candidate.Reference.Sha)
                    ?? BranchRetentionPolicy.Evaluate(facts, startedAt, minimumAge);
                if (!BranchRetentionPolicy.IsDeletion(decision))
                {
                    actions.Add(ToKeptAction(candidate, decision));
                    continue;
                }

                actions.Add(DeleteAfterRecheck(
                    project, repositoryPath, candidate, startedAt, minimumAge, merged, dryRunRefs: null, cancellationToken));
            }

            // Every candidate here was scoped to this one task key (the
            // patterns above only match task/<taskKey>, runner/*/<taskKey>*,
            // delivery/<taskKey>), unlike the generic RunRepository sweep
            // which spans every task - stamp it onto the evidence.
            for (var i = 0; i < actions.Count; i++)
                actions[i] = actions[i] with { TaskKey = taskKey };

            _evidence?.AppendDeleted(project, actions);
            return new BranchRetentionProjectReport(
                project,
                repositoryPath,
                integration?.ShortName,
                main?.ShortName,
                0,
                actions,
                null,
                startedAt);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Branch reclaim failed for task {Project}/{TaskKey}", project, taskKey);
            return Failed(project, repositoryPath, ex.Message);
        }
    }

    private static BranchRetentionFacts FactsForReclaim(
        RetentionCandidate candidate,
        bool checkedOut,
        GitRefLine? integration,
        GitRefLine? main,
        IReadOnlyDictionary<string, IReadOnlySet<string>> merged,
        bool isArchive)
        => FactsFor(candidate, checkedOut, integration, main,
            IsMerged(merged, integration, candidate.Reference.Sha),
            IsMerged(merged, main, candidate.Reference.Sha)) with
        {
            IntegrationBranch = integration?.ShortName,
            IsTaskIntegrated = true,
            IsTaskTerminal = isArchive
        };

    private sealed record RetentionCandidate(GitRefLine Reference, string Branch, bool Remote);
}

/// <summary>Collects owner protection and refreshes it before each expected-tip mutation.</summary>
internal sealed class BranchRetentionBoundary(
    GitService git,
    TaskScannerService? tasks,
    AttemptAuthorityService? attempts,
    IConfiguration? configuration,
    ILogger logger)
{
    internal sealed record SweepScope(
        TaskIntegrationStatusService IntegrationStatus,
        Func<string, bool> NeedsIntegrationStatus);

    internal sealed record Snapshot(
        Dictionary<string, TaskInfo> CardsByKey,
        HashSet<string> OpenRefs,
        HashSet<string> CurrentRunKeys,
        HashSet<string> CurrentRunIds,
        HashSet<string> ReviewRefs,
        HashSet<string> ReviewShas,
        IReadOnlyDictionary<string, string> RunTaskKeys,
        IReadOnlyDictionary<string, TaskInfo> PendingCompletedDeliveries,
        string? AuthorityUnavailableReason = null)
    {
        internal bool Available => AuthorityUnavailableReason is null;

        internal static Snapshot Unavailable(string reason) => new([], [], [], [], [], [],
            new Dictionary<string, string>(), new Dictionary<string, TaskInfo>(), reason);

        internal string? TaskKeyFor(string branch)
            => BranchRetentionPolicy.ResultRunId(branch) is { } runId
                ? RunTaskKeys.GetValueOrDefault(runId)
                : BranchSweepPolicy.DeriveTaskKey(branch);

        internal bool ReferencedByOpenCard(string branch)
        {
            if (OpenRefs.Contains(branch)) return true;

            // Recovery refs can be published before a runner can report them.
            // A live card can recover a matching generation by its task key.
            return BranchRetentionPolicy.ClassifyNamespace(branch) is BranchNamespace.SalvageRef or BranchNamespace.QuarantineRef
                && BranchSweepPolicy.DeriveTaskKey(branch) is { } key
                && CardsByKey.TryGetValue(key, out var card)
                && card.State is not (TaskStates.Archive or TaskStates.Completed);
        }

        internal BranchRetentionDecision? ProtectionFor(string branch, string sha)
        {
            var ns = BranchRetentionPolicy.ClassifyNamespace(branch);
            if (ns is BranchNamespace.Unknown or BranchNamespace.Protected) return null;
            if (ReviewRefs.Contains(branch) || ns == BranchNamespace.ResultsRef && ReviewShas.Contains(sha))
                return BranchRetentionDecision.ActiveReviewRef;
            if (ReferencedByOpenCard(branch))
                return BranchRetentionPolicy.OpenCardProtection(ns);
            if (BranchSweepPolicy.DeriveTaskKey(branch) is { } key && CurrentRunKeys.Contains(key)
                || BranchRetentionPolicy.ResultRunId(branch) is { } runId && CurrentRunIds.Contains(runId))
                return BranchRetentionDecision.CurrentAttemptRef;
            return Available ? null : BranchRetentionDecision.AuthorityUnavailable;
        }
    }

    internal Snapshot Collect(string project, string root, SweepScope? sweep = null)
    {
        try
        {
            if (tasks is null || attempts is null || configuration is null)
                return Snapshot.Unavailable("Local task or attempt authority is not configured.");
            if (configuration["TaskRepository"] is not { Length: > 0 } workspace || !Directory.Exists(workspace))
                return Snapshot.Unavailable("Task workspace is unavailable.");
            if (attempts.RecoverySource is { } recovery)
                return Snapshot.Unavailable($"Attempt authority recovered from {recovery}.");
            if (TaskServerPlaneProxy.IsConfigured(configuration))
                return Snapshot.Unavailable("Task Server owns task and attempt authority.");

            var watchPaths = tasks.GetWatchPaths()
                .Where(path => string.Equals(path.Name, project, StringComparison.OrdinalIgnoreCase)
                    || WatchPathComparison.PathsEqual(
                        string.IsNullOrWhiteSpace(path.RepositoryPath) ? path.RootPath : path.RepositoryPath, root))
                .ToList();
            if (watchPaths.Count == 0)
                return Snapshot.Unavailable($"No card index watch path for {project}.");
            if (watchPaths.FirstOrDefault(path => !Directory.Exists(path.Path)) is { } missingPath)
                return Snapshot.Unavailable($"Card index watch path is missing: {missingPath.Path}.");

            var projects = watchPaths.Select(path => path.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var cards = tasks.ScanAllJobsWithArchiveForBackgroundIndex()
                .Where(card => projects.Contains(card.ProjectName))
                .ToList();
            var board = attempts.ReadBoardAuthoritySnapshot();
            var pendingDeliveries = new Dictionary<string, TaskInfo>(StringComparer.Ordinal);
            var snapshot = new Snapshot(
                new(StringComparer.OrdinalIgnoreCase),
                new(StringComparer.Ordinal),
                new(StringComparer.OrdinalIgnoreCase),
                new(StringComparer.OrdinalIgnoreCase),
                new(StringComparer.Ordinal),
                new(StringComparer.OrdinalIgnoreCase),
                sweep is not null ? attempts.GetIndexedRunTaskKeys() : new Dictionary<string, string>(),
                pendingDeliveries);

            foreach (var run in board.Runs!.Values.Where(run => run.State == AttemptLifecycleState.Leased))
            {
                snapshot.CurrentRunKeys.Add(run.TaskKey);
                snapshot.CurrentRunIds.Add(run.AttemptId);
            }

            var openKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var completedKeys = new Dictionary<string, TaskInfo>(StringComparer.OrdinalIgnoreCase);
            var latestByFolder = new Dictionary<string, string>(FileSystemPathComparer.Instance);
            // On overlapping publications, an open copy takes precedence.
            foreach (var card in cards.OrderBy(card => card.State == TaskStates.Archive ? 2
                : sweep is not null && card.State == TaskStates.Completed ? 1 : 0))
            {
                var completed = sweep is not null && card.State == TaskStates.Completed;
                var keys = new[] { card.Key, card.TaskKey, card.Id };
                var running = keys.Any(key => key is not null && snapshot.CurrentRunKeys.Contains(key));
                foreach (var key in keys)
                {
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    var ownsKey = snapshot.CardsByKey.TryAdd(key, card);
                    if (running) snapshot.CurrentRunKeys.Add(key);
                    if (completed && ownsKey) completedKeys.Add(key, card);
                    if (!completed && card.State != TaskStates.Archive) openKeys.Add(key);
                }

                if (card.State == TaskStates.Archive) continue;
                if (!Directory.Exists(card.FolderPath))
                    return snapshot with { AuthorityUnavailableReason = $"Missing card folder for {card.Key ?? card.TaskKey}." };

                var continuation = ReadCardRecord(
                    Path.Combine(card.FolderPath, ContinuationBaseStore.FileName),
                    () => ContinuationBaseStore.Read(card.FolderPath));
                if (completed)
                {
                    if (ToBranchName(continuation?.Ref) is { } branch)
                        latestByFolder.Add(card.FolderPath, branch);
                    continue;
                }
                AddRef(snapshot.OpenRefs, continuation?.Ref);

                var subject = ReadCardRecord(ReviewSubjectStore.PathFor(card.FolderPath),
                    () => ReviewSubjectStore.Read(card.FolderPath));
                if (subject is not null)
                {
                    AddRef(snapshot.ReviewRefs, subject.ImmutableResultRef);
                    AddRef(snapshot.ReviewRefs, subject.ResultRef);
                    snapshot.ReviewShas.Add(subject.ResultSha);
                }
            }

            foreach (var review in board.Reviews.Values)
            {
                if (review.State is not (AttemptLifecycleState.Pending or AttemptLifecycleState.Leased)
                    && review.PendingInfrastructureRetryAt is null)
                    continue;
                ReviewSubjectDto? subject;
                try
                {
                    subject = review.AttemptId is { } id ? attempts.GetReview(id)?.Subject : null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Branch retention review subject could not be read for {AttemptId}", review.AttemptId);
                    return snapshot with
                    {
                        AuthorityUnavailableReason = $"Unreadable pending-review subject for attempt {review.AttemptId}.",
                    };
                }
                if (subject is null || !ReviewSubjectStore.IsValidResultSha(subject.ExpectedResultSha))
                    return snapshot with
                    {
                        AuthorityUnavailableReason = $"Unreadable pending-review subject for attempt {review.AttemptId}.",
                    };
                AddRef(snapshot.ReviewRefs, subject.ResultRef);
                snapshot.ReviewShas.Add(subject.ExpectedResultSha);
            }

            foreach (var reference in attempts.GetIndexedDeliveryRefs(openKeys.Concat(completedKeys.Keys), includeArchived: true))
            {
                if (openKeys.Contains(reference.TaskKey))
                    AddRef(snapshot.OpenRefs, reference.Ref);
                else if (completedKeys.TryGetValue(reference.TaskKey, out var card)
                    && ToBranchName(reference.Ref) is { } branch)
                    latestByFolder.TryAdd(card.FolderPath, branch);
            }

            if (sweep is not null && latestByFolder.Count > 0)
            {
                var unmerged = cards.Where(card => latestByFolder.TryGetValue(card.FolderPath, out var branch)
                    && sweep.NeedsIntegrationStatus(branch)).ToArray();
                if (unmerged.Length > 0)
                {
                    var statuses = sweep.IntegrationStatus.ReadForBranchRetention(unmerged);
                    foreach (var card in unmerged)
                    {
                        if (statuses.GetValueOrDefault(card.TaskKey)?.Status
                            is not (IntegrationStatuses.Integrated or IntegrationStatuses.NotApplicable))
                            pendingDeliveries.TryAdd(latestByFolder[card.FolderPath], card);
                    }
                }
            }

            // A move can hide a sidecar at its former path or make an archived
            // card live again while the attempt snapshot stays unchanged.
            var reason = ArchiveIndexUnavailableReason(workspace, attempts)
                ?? CardIndexUnavailableReason(watchPaths, cards);
            // Every committed ownership change advances this version, including
            // changes that are reversed during collection. Board snapshots also
            // publish heartbeat and log receipt writes, which leave ref ownership
            // and the pending-delivery decision unchanged.
            if (reason is null && board.BranchRetentionVersion != attempts.ReadBoardAuthoritySnapshot().BranchRetentionVersion)
                reason = "Board snapshot changed during collection.";
            return snapshot with { AuthorityUnavailableReason = reason };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Branch retention authority could not be read for {Project}", project);
            return Snapshot.Unavailable($"Authority read failed: {ex.Message}");
        }
    }

    private static string? CardIndexUnavailableReason(IReadOnlyList<WatchPathEntry> paths, IReadOnlyList<TaskInfo> cards)
    {
        var folders = new HashSet<string>(FileSystemPathComparer.Instance);
        foreach (var path in paths)
        {
            if (!Directory.Exists(path.Path)) return $"Card index watch path is missing: {path.Path}.";
            var flat = TaskStorageLayout.EnumerateJobDirs(path.Path).ToList();
            var expected = flat.Count > 0
                ? flat
                : Directory.EnumerateDirectories(path.Path)
                    .Where(lane => TaskStates.All.Contains(Path.GetFileName(lane)))
                    .SelectMany(Directory.EnumerateDirectories)
                    .Where(folder => !Path.GetFileName(folder).StartsWith('_'));
            folders.UnionWith(expected);
        }

        foreach (var card in cards)
        {
            if (!folders.Contains(card.FolderPath))
                return $"Card index folder differs for {card.Key ?? card.TaskKey}: {card.FolderPath}.";
            var taskJson = new FileInfo(Path.Combine(card.FolderPath, "task.json"));
            if (!taskJson.Exists || taskJson.Length != card.TaskJsonLength
                || taskJson.LastWriteTimeUtc.Ticks != card.TaskJsonWriteTicks)
                return $"Card index task.json differs for {card.Key ?? card.TaskKey}: {taskJson.FullName}.";
        }
        var indexedFolders = cards.Select(card => card.FolderPath).ToHashSet(FileSystemPathComparer.Instance);
        var unindexed = folders.FirstOrDefault(folder => !indexedFolders.Contains(folder));
        return unindexed is null ? null : $"Card index is missing folder {unindexed}.";
    }

    private static T? ReadCardRecord<T>(string path, Func<T?> read) where T : class
    {
        try { File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        return read() ?? throw new InvalidDataException($"Branch retention could not read {path}.");
    }

    private static string? ArchiveIndexUnavailableReason(string workspace, AttemptAuthorityService attempts)
    {
        var metadata = Path.GetDirectoryName(Path.Combine(workspace, AttemptAuthorityService.RelativePath))!;
        string[] shards;
        try { shards = Directory.GetFiles(metadata, "attempt-authority.archive-*.json*"); }
        catch (DirectoryNotFoundException) { shards = []; }
        // The index can serve partial history after an unreadable shard. That
        // is useful for display, but an incomplete index cannot authorize GC.
        var corrupt = shards.FirstOrDefault(path => path.Contains(".json.corrupt-", StringComparison.Ordinal));
        if (corrupt is not null)
            return $"Archive index incomplete: quarantined shard {corrupt}.";
        var indexed = attempts.GetIndexedArchiveShardPaths().Select(Path.GetFullPath)
            .ToHashSet(FileSystemPathComparer.Instance);
        var onDisk = shards.Where(path => path.EndsWith(".json", StringComparison.Ordinal))
            .Select(Path.GetFullPath).ToHashSet(FileSystemPathComparer.Instance);
        var missing = indexed.Except(onDisk, FileSystemPathComparer.Instance).Order(StringComparer.Ordinal).FirstOrDefault();
        if (missing is not null)
            return $"Archive index incomplete: indexed shard {missing} is not on disk.";
        var unindexed = onDisk.Except(indexed, FileSystemPathComparer.Instance).Order(StringComparer.Ordinal).FirstOrDefault();
        return unindexed is null ? null : $"Archive index incomplete: shard {unindexed} is not indexed.";
    }

    private static void AddRef(HashSet<string> refs, string? value)
    {
        if (ToBranchName(value) is { } branch) refs.Add(branch);
    }

    internal static string? ToBranchName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var branch = value.Trim();
        foreach (var prefix in new[] { "refs/remotes/origin/", "refs/heads/", "origin/" })
        {
            if (branch.StartsWith(prefix, StringComparison.Ordinal))
                return branch[prefix.Length..];
        }
        return branch;
    }

    internal sealed record Deletion(string Branch, bool Deleted, BranchRetentionDecision? KeepDecision, string? Reason,
        string? AuthorityUnavailableReason = null);

    internal IReadOnlyList<Deletion> DeleteAtTip(
        string project,
        string root,
        IReadOnlyList<(string Branch, string ExpectedSha)> candidates,
        bool remote,
        bool dryRun,
        CancellationToken cancellationToken,
        SweepScope? sweep = null,
        Func<Snapshot, string, string?>? sweepRefusal = null)
    {
        var outcomes = new List<Deletion>(candidates.Count);
        foreach (var batch in candidates.Chunk(GitService.MaxRefsPerDeletePush))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var checkedOut = git.ListWorktrees(root)
                .Where(worktree => Directory.Exists(worktree.Path) && worktree.Branch is not null)
                .Select(worktree => worktree.Branch!)
                .ToHashSet(StringComparer.Ordinal);
            var authority = Collect(project, root, sweep);
            var allowed = new List<(string Branch, string ExpectedSha)>(batch.Length);
            foreach (var candidate in batch)
            {
                var protection = authority.ProtectionFor(candidate.Branch, candidate.ExpectedSha);
                if (protection is null && checkedOut.Contains(candidate.Branch))
                    protection = BranchRetentionDecision.CheckedOut;
                if (protection is { } keep)
                    outcomes.Add(new Deletion(candidate.Branch, false, keep, BranchRetentionPolicy.ReasonFor(keep),
                        authority.AuthorityUnavailableReason));
                else if (sweepRefusal?.Invoke(authority, candidate.Branch) is { } reason)
                    outcomes.Add(new Deletion(candidate.Branch, false, null, reason));
                else if (dryRun)
                    outcomes.Add(new Deletion(candidate.Branch, false, null,
                        "[DRY RUN] Would be deleted after ancestry and authority recheck."));
                else
                    allowed.Add(candidate);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (remote)
            {
                outcomes.AddRange(git.DeleteRemoteBranchesAtTip(root, allowed, cancellationToken: cancellationToken)
                    .Select(result => Outcome(result.Branch, result.Deleted, result.Error)));
            }
            else
            {
                foreach (var (branch, expectedSha) in allowed)
                {
                    var result = git.DeleteBranchAtTip(root, branch, expectedSha);
                    outcomes.Add(Outcome(branch, result.Success, result.Error));
                }
            }
        }
        return outcomes;
    }

    private static Deletion Outcome(string branch, bool deleted, string? error)
        => deleted
            ? new Deletion(branch, true, null, null)
            : new Deletion(branch, false, BranchRetentionDecision.DeleteFailed, error ?? "Deletion failed. Ref kept.");
}

/// <summary>
/// Recurring host-owned retention loop. It runs once at startup and then at the
/// configured bounded interval; individual project failures are reported and do
/// not stop later maintenance passes.
/// </summary>
public sealed class GitBranchRetentionHostedService : BackgroundService
{
    private readonly TaskScannerService _scanner;
    private readonly GitBranchRetentionService _retention;
    private readonly BranchSweepService _sweep;
    private readonly IConfiguration _configuration;
    private readonly ILogger<GitBranchRetentionHostedService> _logger;

    public GitBranchRetentionHostedService(
        TaskScannerService scanner,
        GitBranchRetentionService retention,
        BranchSweepService sweep,
        IConfiguration configuration,
        ILogger<GitBranchRetentionHostedService> logger)
    {
        _scanner = scanner;
        _retention = retention;
        _sweep = sweep;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!(_configuration.GetValue<bool?>("GitRetention:Enabled") ?? true))
        {
            _logger.LogInformation("Git branch retention disabled via GitRetention:Enabled=false");
            return;
        }

        await _scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);

        var intervalHours = Math.Clamp(
            _configuration.GetValue<int?>("GitRetention:IntervalHours") ?? 24,
            1,
            24 * 7);
        using var timer = new PeriodicTimer(TimeSpan.FromHours(intervalHours));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Run(() => _retention.RunOnce(stoppingToken), stoppingToken);
                // AGT-2794: the same run then classifies every remaining remote
                // ref across all namespaces and writes one report per project.
                // Deletion here is gated on the project's own sweep mode, which
                // defaults to report-only, so this step only reports until an
                // operator has read a report and opted in.
                if (_configuration.GetValue<bool?>("GitRetention:Sweep:Enabled") ?? true)
                    await Task.Run(() => _sweep.RunAll(stoppingToken), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Git branch retention sweep failed");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
