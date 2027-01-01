using System.Collections.Concurrent;

namespace AgentStudio.Git;

/// <summary>One ref the operator confirmed for deletion.</summary>
public sealed record BranchSweepExecutionItem(string Ref, string TipSha);

/// <summary>The confirmed selection posted to <see cref="BranchSweepService.Execute"/>.</summary>
public sealed record BranchSweepExecuteRequest(IReadOnlyList<BranchSweepExecutionItem> Items);

/// <summary>
/// Result of an operator-confirmed execute: how many refs were dropped, how
/// many were kept and why, and the per-ref detail.
/// </summary>
public sealed record BranchSweepExecutionResult(
    string Project,
    bool IsRepo,
    int DeletedCount,
    int KeptCount,
    IReadOnlyList<BranchSweepDeletion> Actions,
    string? Error);

/// <summary>
/// The stale-branch sweep (AGT-2794). Per project repository it fetches with
/// prune, classifies <b>every</b> remote ref through the shared
/// <see cref="BranchRetentionPolicy"/> (the one retention policy; this service
/// contributes facts, never a second rule set), writes a report, and - only in
/// <see cref="BranchSweepModes.Reclaim"/> - deletes what the policy allows.
///
/// <para>
/// Flow order per repository is deliberate: boundary checks, then fact
/// collection (refs, protected tips, worktrees, task index), then the pure
/// decision, then the bounded side effects (batched delete push, report write,
/// Activity line). <see cref="BranchSweepModes.ReportOnly"/> stops after the
/// decision, so no delete primitive is reachable in that mode.
/// </para>
/// </summary>
public sealed class BranchSweepService
{
    private const string RemoteRefRoot = "refs/remotes/origin";
    private const string RemoteRefPrefix = RemoteRefRoot + "/";
    private const string SweepAlreadyRunning = "A branch sweep is already running for this project. Wait for it to finish and try again.";

    // Shared by the operator endpoints and the scheduled sweep on this singleton.
    private readonly ConcurrentDictionary<string, byte> _activeProjects = new(StringComparer.OrdinalIgnoreCase);

    private readonly GitService _git;
    private readonly AgentStudio.Registry.ProjectRegistry _projects;
    private readonly ProjectSettingsService _settings;
    private readonly TaskIntegrationStatusService _integrationStatus;
    private readonly BranchRetentionBoundary _boundary;
    private readonly BranchSweepReportStore _reports;
    private readonly ILogger<BranchSweepService> _logger;
    private readonly TimeProvider _time;
    private readonly AgentMessageBusBridge? _bus;

    public BranchSweepService(
        GitService git,
        AgentStudio.Registry.ProjectRegistry projects,
        ProjectSettingsService settings,
        TaskScannerService tasks,
        AttemptAuthorityService attempts,
        BranchSweepReportStore reports,
        ILogger<BranchSweepService> logger,
        TaskIntegrationStatusService integrationStatus,
        TimeProvider? time = null,
        AgentMessageBusBridge? bus = null,
        IConfiguration? configuration = null)
    {
        _git = git;
        _projects = projects;
        _settings = settings;
        _integrationStatus = integrationStatus;
        _boundary = new BranchRetentionBoundary(git, tasks, attempts, configuration, logger);
        _reports = reports;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _bus = bus;
    }

    /// <summary>Sweeps every registered project once, one report per project.</summary>
    public IReadOnlyList<BranchSweepReport> RunAll(CancellationToken cancellationToken = default)
    {
        var reports = new List<BranchSweepReport>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in _projects.List())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = _git.ResolveProjectRepoRoot(project.DisplayName);
            if (string.IsNullOrWhiteSpace(root)) continue;
            string normalized;
            try { normalized = Path.GetFullPath(root); }
            catch { normalized = root; }
            if (!seenRoots.Add(normalized)) continue;

            try
            {
                reports.Add(Run(project.DisplayName, modeOverride: null, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Branch sweep failed for project {Project}", project.DisplayName);
            }
        }
        return reports;
    }

    /// <summary>
    /// One sweep of one project. <paramref name="modeOverride"/> lets the
    /// operator force a report-only preview on a reclaim project (or the
    /// reverse) without changing the stored setting.
    /// </summary>
    public BranchSweepReport Run(
        string project,
        string? modeOverride = null,
        CancellationToken cancellationToken = default)
    {
        var startedAt = _time.GetUtcNow();
        var mode = modeOverride is null
            ? ResolveMode(project)
            : BranchSweepModes.Normalize(modeOverride);
        var windows = ResolveWindows(project);

        if (!_activeProjects.TryAdd(project, 0))
            return BranchSweepReport.Failed(project, null, mode, startedAt, windows, SweepAlreadyRunning);

        try
        {
            return RunCore(project, mode, startedAt, windows, cancellationToken);
        }
        finally
        {
            _activeProjects.TryRemove(project, out _);
        }
    }

    private BranchSweepReport RunCore(
        string project, string mode, DateTimeOffset startedAt, BranchRetentionWindows windows,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var classification = Classify(project, startedAt, windows, cancellationToken);
        if (classification.Error is not null)
        {
            var failed = BranchSweepReport.Failed(
                project, classification.RepositoryPath, mode, startedAt, windows, classification.Error);
            return Publish(failed);
        }

        var (deletions, recheckReason) = mode == BranchSweepModes.Reclaim
            ? DeleteRefs(
                project, classification.RepositoryPath!,
                classification.Refs.Where(item => item.Candidate.Eligible).ToList(),
                classification.Scope!, startedAt, windows, cancellationToken)
            : ((IReadOnlyList<BranchSweepDeletion>)[], null);

        return Complete(project, mode, startedAt, windows, classification, deletions, recheckReason);
    }

    private BranchSweepReport Complete(
        string project, string mode, DateTimeOffset startedAt, BranchRetentionWindows windows,
        Classification classification, IReadOnlyList<BranchSweepDeletion> deletions, string? recheckReason)
    {
        var candidates = classification.Refs.Select(item => item.Candidate).ToList();
        var deletedRefs = deletions.Where(d => d.Deleted).Select(d => d.Ref).ToHashSet(StringComparer.Ordinal);
        var report = new BranchSweepReport(
            project,
            classification.RepositoryPath,
            mode,
            startedAt,
            _time.GetUtcNow(),
            windows,
            candidates.Count,
            candidates.Count - deletedRefs.Count,
            BranchSweepReportBuilder.Totals(candidates, deletions),
            BranchSweepReportBuilder.AgeHistogram(candidates),
            candidates,
            deletions,
            null,
            classification.AuthorityUnavailableReason ?? recheckReason);

        return Publish(report);
    }

    /// <summary>
    /// Read-only classification for the operator UI. Never writes a report and
    /// never deletes: it is the fresh plan the confirm-and-execute action is
    /// checked against.
    /// </summary>
    public BranchSweepReport Plan(string project, CancellationToken cancellationToken = default)
    {
        var startedAt = _time.GetUtcNow();
        var windows = ResolveWindows(project);
        var classification = Classify(project, startedAt, windows, cancellationToken);
        if (classification.Error is not null)
        {
            return BranchSweepReport.Failed(
                project, classification.RepositoryPath, ResolveMode(project), startedAt, windows, classification.Error);
        }

        var candidates = classification.Refs.Select(item => item.Candidate).ToList();
        return new BranchSweepReport(
            project,
            classification.RepositoryPath,
            ResolveMode(project),
            startedAt,
            _time.GetUtcNow(),
            windows,
            candidates.Count,
            candidates.Count,
            BranchSweepReportBuilder.Totals(candidates, []),
            BranchSweepReportBuilder.AgeHistogram(candidates),
            candidates,
            [],
            null,
            classification.AuthorityUnavailableReason);
    }

    /// <summary>
    /// Deletes an operator-confirmed subset. Eligibility is re-derived from a
    /// fresh classification and the tip must still match the one the operator
    /// saw, so a stale or hand-crafted selection can never drop a ref the
    /// policy would keep. Mirrors <see cref="GitCleanupService.Execute"/>:
    /// explicit subset in, per-ref outcome out.
    /// </summary>
    public BranchSweepExecutionResult Execute(
        string project,
        BranchSweepExecuteRequest request,
        CancellationToken cancellationToken = default)
    {
        var items = request?.Items ?? [];
        if (items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Ref)))
            return new BranchSweepExecutionResult(project, false, 0, 0, [], "Every sweep selection item must name a ref.");

        if (!_activeProjects.TryAdd(project, 0))
            return new BranchSweepExecutionResult(project, false, 0, 0, [], SweepAlreadyRunning);

        try
        {
            return ExecuteCore(project, items, cancellationToken);
        }
        finally
        {
            _activeProjects.TryRemove(project, out _);
        }
    }

    private BranchSweepExecutionResult ExecuteCore(
        string project, IReadOnlyList<BranchSweepExecutionItem> items, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        var windows = ResolveWindows(project);
        var classification = Classify(project, now, windows, cancellationToken);
        if (classification.Error is not null)
        {
            var failed = Publish(BranchSweepReport.Failed(project, classification.RepositoryPath,
                BranchSweepModes.Reclaim, now, windows, classification.Error));
            return new BranchSweepExecutionResult(project, false, 0, 0, [], failed.Error);
        }

        var eligible = classification.Refs
            .Where(item => item.Candidate.Eligible)
            .ToDictionary(item => item.Candidate.Ref, StringComparer.Ordinal);

        var confirmed = new List<ClassifiedRef>();
        var confirmedRefs = new HashSet<string>(StringComparer.Ordinal);
        var rejected = new List<BranchSweepDeletion>();
        foreach (var item in items)
        {
            if (!eligible.TryGetValue(item.Ref, out var classified))
            {
                rejected.Add(new BranchSweepDeletion(
                    item.Ref, BranchSweepClasses.Of(BranchRetentionPolicy.ClassifyNamespace(item.Ref)),
                    item.TipSha, false, "No longer eligible under the retention policy; kept."));
                continue;
            }
            var candidate = classified.Candidate;
            if (!string.IsNullOrWhiteSpace(item.TipSha)
                && !string.Equals(item.TipSha, candidate.TipSha, StringComparison.OrdinalIgnoreCase))
            {
                rejected.Add(new BranchSweepDeletion(
                    item.Ref, candidate.Class, candidate.TipSha, false,
                    "Tip changed after the report was produced; kept."));
                continue;
            }
            if (confirmedRefs.Add(candidate.Ref)) confirmed.Add(classified);
        }

        var (deletions, recheckReason) = DeleteRefs(project, classification.RepositoryPath!, confirmed,
            classification.Scope!, now, windows, cancellationToken);
        var actions = rejected.Concat(deletions).ToList();
        var deleted = actions.Count(action => action.Deleted);
        var report = Complete(project, BranchSweepModes.Reclaim, now, windows, classification, actions, recheckReason);
        _logger.LogInformation(
            "branch-sweep-executed project={Project} requested={Requested} deleted={Deleted} kept={Kept}",
            project, items.Count, deleted, actions.Count - deleted);
        return new BranchSweepExecutionResult(
            project, true, deleted, actions.Count - deleted, actions, report.Error);
    }

    public string ResolveMode(string project)
        => BranchSweepModes.Normalize(_settings.Get(project).BranchSweep?.Mode);

    public BranchRetentionWindows ResolveWindows(string project)
    {
        var sweep = _settings.Get(project).BranchSweep;
        var defaults = BranchRetentionWindows.Default;
        if (sweep is null) return defaults;
        return new BranchRetentionWindows(
            sweep.TaskRetentionDays ?? defaults.TaskDays,
            sweep.SalvageRetentionDays ?? defaults.SalvageDays,
            sweep.QuarantineRetentionDays ?? defaults.QuarantineDays,
            sweep.AbandonedRetentionDays ?? defaults.AbandonedDays,
            sweep.ResultDays ?? defaults.ResultDays).Clamped();
    }

    private sealed record ClassifiedRef(BranchSweepObservation Observation, BranchSweepCandidate Candidate);

    private sealed record Classification(
        string? RepositoryPath,
        IReadOnlyList<ClassifiedRef> Refs,
        string? Error,
        BranchRetentionBoundary.SweepScope? Scope = null,
        string? AuthorityUnavailableReason = null);

    /// <summary>
    /// Fact collection plus the pure decision for every remote ref. Containment
    /// is collected once per distinct target tip with <c>for-each-ref --merged</c>.
    /// </summary>
    private Classification Classify(
        string project,
        DateTimeOffset now,
        BranchRetentionWindows windows,
        CancellationToken cancellationToken)
    {
        var root = _git.ResolveProjectRepoRoot(project);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return new Classification(root, [], "Project has no resolvable git repository.");

        var fetch = _git.Fetch(root, cancellationToken: cancellationToken);
        if (!string.IsNullOrWhiteSpace(fetch.Error))
            return new Classification(root, [], $"Origin refresh failed; sweep skipped: " +
                GitMaintenanceLocks.DescribePackedRefsFailure(root, fetch.Error, _time.GetUtcNow()));

        var main = ResolveProtectedRef(root, "main");
        var develop = ResolveProtectedRef(root, "develop");
        var integration = GitBranchRetentionService.ResolveIntegrationRef(
            _git, root, _settings.Get(project).IntegrationBranch, develop, main) ?? (develop is null ? main : null);
        var integrationBranch = BranchRetentionBoundary.ToBranchName(integration?.FullName);
        var merged = GitBranchRetentionService.ReadMergedTips(_git, root, main, develop, integration);
        bool Contains(GitRefLine? target, string sha) => GitBranchRetentionService.IsMerged(merged, target, sha);

        var checkedOut = _git.ListWorktrees(root)
            .Where(worktree => Directory.Exists(worktree.Path) && !string.IsNullOrWhiteSpace(worktree.Branch))
            .Select(worktree => worktree.Branch!)
            .ToHashSet(StringComparer.Ordinal);

        var remoteRefs = _git.ListRefs(root, RemoteRefRoot)
            .Where(reference => reference.FullName.StartsWith(RemoteRefPrefix, StringComparison.Ordinal)
                && reference.FullName != RemoteRefPrefix + "HEAD")
            .ToDictionary(reference => reference.FullName[RemoteRefPrefix.Length..], StringComparer.Ordinal);
        var scope = new BranchRetentionBoundary.SweepScope(_integrationStatus,
            branch => remoteRefs.TryGetValue(branch, out var reference) && !Contains(integration, reference.Sha));
        var authority = _boundary.Collect(project, root, scope);

        var candidates = new List<ClassifiedRef>(remoteRefs.Count);
        foreach (var (branch, reference) in remoteRefs.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var observation = new BranchSweepObservation(
                branch,
                reference.Sha,
                reference.ShortSha,
                reference.CommittedAtUtc,
                Contains(main, reference.Sha),
                Contains(develop, reference.Sha),
                main is not null,
                develop is not null,
                checkedOut.Contains(branch),
                IntegrationBranch: integrationBranch,
                ContainedInIntegrationBranch: Contains(integration, reference.Sha));
            candidates.Add(new ClassifiedRef(observation, ClassifyRef(observation, authority, now, windows)));
        }

        return new Classification(root, candidates, null, scope, authority.AuthorityUnavailableReason);
    }

    private static BranchSweepCandidate ClassifyRef(
        BranchSweepObservation observation,
        BranchRetentionBoundary.Snapshot authority,
        DateTimeOffset now,
        BranchRetentionWindows windows)
    {
        var pending = authority.PendingCompletedDeliveries.GetValueOrDefault(observation.Branch);
        var taskKey = authority.TaskKeyFor(observation.Branch);
        var card = taskKey is null ? null : authority.CardsByKey.GetValueOrDefault(taskKey);
        var candidate = BranchSweepPolicy.Classify(observation with
        {
            TaskKey = BranchRetentionPolicy.ResultRunId(observation.Branch) is null ? taskKey : card?.Key ?? taskKey,
            TaskState = card?.State,
            ReferencedByOpenCard = authority.ReferencedByOpenCard(observation.Branch),
            LatestDeliveryPending = pending is not null,
        }, now, windows);
        var protection = authority.ProtectionFor(observation.Branch, observation.TipSha);
        if (protection is { } keep)
            return candidate with { Eligible = false, Decision = keep.ToString(), Reason = BranchRetentionPolicy.ReasonFor(keep) };
        if (pending is not null && candidate.Decision == nameof(BranchRetentionDecision.ResultRefPending))
            return candidate with
            {
                Reason = BranchRetentionPolicy.ReasonFor(
                    BranchRetentionDecision.ResultRefPending, pending.Key ?? pending.TaskKey, pending.State),
            };
        return candidate;
    }

    private (IReadOnlyList<BranchSweepDeletion> Deletions, string? AuthorityUnavailableReason) DeleteRefs(
        string project,
        string repositoryPath,
        IReadOnlyList<ClassifiedRef> candidates,
        BranchRetentionBoundary.SweepScope scope,
        DateTimeOffset now,
        BranchRetentionWindows windows,
        CancellationToken cancellationToken)
    {
        var byRef = candidates.ToDictionary(item => item.Candidate.Ref, StringComparer.Ordinal);
        var outcomes = _boundary.DeleteAtTip(
                project,
                repositoryPath,
                candidates.Select(item => (item.Candidate.Ref, item.Candidate.TipSha)).ToList(),
                remote: true,
                dryRun: false,
                cancellationToken,
                scope,
                (authority, branch) =>
                {
                    var refreshed = ClassifyRef(byRef[branch].Observation, authority, now, windows);
                    return refreshed.Eligible ? null : refreshed.Reason;
                });
        var deletions = outcomes.Select(outcome =>
            {
                var candidate = byRef[outcome.Branch].Candidate;
                return new BranchSweepDeletion(
                    outcome.Branch, candidate.Class, candidate.TipSha,
                    outcome.Deleted, outcome.KeepDecision == BranchRetentionDecision.AuthorityUnavailable
                        ? outcome.AuthorityUnavailableReason ?? candidate.Reason
                        : outcome.Reason ?? candidate.Reason);
            })
            .ToList();
        return (deletions, outcomes.FirstOrDefault(outcome => outcome.AuthorityUnavailableReason is not null)
            ?.AuthorityUnavailableReason);
    }

    private GitRefLine? ResolveProtectedRef(string root, string branch)
    {
        var remote = _git.ListRefs(root, $"refs/remotes/origin/{branch}")
            .SingleOrDefault(reference => string.Equals(
                reference.FullName, $"refs/remotes/origin/{branch}", StringComparison.Ordinal));
        if (remote is not null) return remote;
        return _git.ListRefs(root, $"refs/heads/{branch}")
            .SingleOrDefault(reference => string.Equals(
                reference.FullName, $"refs/heads/{branch}", StringComparison.Ordinal));
    }

    /// <summary>Stores the completed report and emits one Activity-feed line with its totals.</summary>
    private BranchSweepReport Publish(BranchSweepReport report)
    {
        var reportPath = _reports.Write(report);
        if (reportPath is null && _reports.DirectoryFor(report.Project) is not null)
        {
            var error = $"Branch sweep report could not be written. {report.DeletedCount} refs were deleted.";
            report = report with { Error = report.Error is null ? error : $"{report.Error} {error}" };
        }
        _logger.LogInformation(
            "branch-sweep-complete project={Project} mode={Mode} refs={Refs} eligible={Eligible} deleted={Deleted} failed={Failed} authorityUnavailableReason={AuthorityUnavailableReason} reportPersisted={ReportPersisted} error={Error}",
            report.Project, report.Mode, report.TotalRefs, report.EligibleCount,
            report.DeletedCount, report.DeleteFailedCount, report.AuthorityUnavailableReason, reportPath is not null, report.Error);
        if (_bus is null) return report;
        try
        {
            _ = _bus.EmitBranchSweepAsync(report);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "branch-sweep-activity-line-skipped project={Project}", report.Project);
        }
        return report;
    }
}
