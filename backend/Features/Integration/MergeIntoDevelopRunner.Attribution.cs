using AgentStudio.Git;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

public sealed partial class MergeIntoDevelopRunner
{
    private sealed record ReviewedAttribution(
        ReviewSubjectRecord Subject, string ReviewAttemptId, string BaseSha, string SourceRef);

    // A missing chain must be repaired before a worktree, merge or gate can
    // depend on it. A linked publication is handled here for the same reason.
    private MergeIntoIntegrationResult? PrepareReviewedAttribution(
        string project, string jobId, string folder, string? watchPath, string root, string branch,
        DeliveryRefResolution delivery, ReviewSubjectRecord? subject, string? reviewedResultSha,
        Func<Action, bool>? publicationFence, CancellationToken ct)
    {
        if (_taskMutations is null || (subject is null && reviewedResultSha is null)) return null;

        var chain = TaskMutationService.ReadPersistedCommitChain(folder);
        if (chain is null) return Hold("The persisted commit chain is unreadable.");
        var missing = chain.Count == 0;
        var task = _taskScanner?.FindJob(jobId, watchPath);
        var references = subject is null || task is null ? null : _taskScanner!.GetReferenceIndex();
        var repairs = references is null ? []
            : references.Dependents(subject!.TaskKey, TaskReferenceKinds.Supersedes)
                .Select(link => references.Resolve(link.SourceKey))
                .OfType<TaskInfo>()
                .Where(card => !card.Fixture && card.ProjectName == project
                    && WatchPathComparison.PathsEqual(card.WatchPath, task!.WatchPath)
                    && !SameAttributionValue(card.Key, subject.TaskKey))
                .ToArray();
        var recorded = task?.IntegrationRecords.Where(record => record.IsSupersedingRepair
                && record.DeliveryEpoch == subject?.RunAttemptId
                && SameAttributionValue(record.SourceSha, subject?.ResultSha)
                && IntegrationVerificationProjection.SameBranch(record.IntegrationBranch, branch))
            .ToArray() ?? [];
        var recovered = subject is not null && chain.Any(commit => commit.RecoveredAttribution
            && commit.DeliveryAttemptId == subject.RunAttemptId);
        // AGT-4812: an integration repair card delivers the commits of the
        // card it repairs; that card's chain must list them as well.
        var repairedSource = task is null ? null : new IntegrationConflictOwnership(_taskScanner!).RepairedSource(task);
        if (!missing && !recovered && repairs.Length == 0 && recorded.Length == 0)
        {
            RecordRepairedSourceCommits(repairedSource, root, chain);
            return null;
        }

        if (subject is null || task is null || _attemptAuthority is null)
            return Hold("The task, immutable review subject or attempt authority is unavailable.");
        var origin = _git.ReadOriginUrlAt(root);
        var repositoryId = RepositoryIdentityContract.FromUrl(origin);
        var proof = ReadReviewedAttribution(folder, project, repositoryId, subject, out var gap);
        if (proof is null) return Hold(gap!);

        bool Apply(Action write)
        {
            bool applied = false;
            void ApplyCurrent()
            {
                if (ReviewSubjectStore.Read(folder) != subject) return;
                write();
                applied = true;
            }

            return (publicationFence is null
                ? _attemptAuthority.TryApplyForCurrentReviewedDelivery(proof.ReviewAttemptId, ApplyCurrent)
                : publicationFence(() =>
                    _attemptAuthority.TryApplyForCurrentReviewedDelivery(proof.ReviewAttemptId, ApplyCurrent)))
                && applied;
        }

        var commits = chain;
        string? published;
        if (missing)
        {
            var range = _git.InspectRemoteDeliveryCommitRange(
                root, proof.SourceRef, subject.ResultSha, branch, proof.BaseSha, ct);
            // AGT-4695: an unchanged redelivery's pickup range is empty or holds
            // only the round's develop sync merge. The card's own earlier
            // commits on the delivery are then the basis of the restored chain.
            var continuation = false;
            if (range.Success && SameAttributionValue(range.MergeBaseSha, proof.BaseSha)
                && RemoteCommitAttributionGuard.NeedsContinuationRange(range.Commits, chain))
            {
                var widened = _git.InspectRemoteDeliveryCommitRange(
                    root, proof.SourceRef, subject.ResultSha, branch, expectedBaseSha: null, ct,
                    taskKey: subject.TaskKey);
                if (widened.Success && widened.Commits.Count > 0)
                {
                    range = widened;
                    continuation = true;
                }
            }
            if (!range.Success
                || !continuation && !SameAttributionValue(range.MergeBaseSha, proof.BaseSha)
                || range.Commits.Count == 0 || !SameAttributionValue(range.TipSha, subject.ResultSha)
                || !range.Commits.Any(commit => SameAttributionValue(commit.Sha, subject.ResultSha)))
                return Hold(range.Warning ?? "The immutable source ref and pickup base did not prove a non-empty commit chain.");

            published = _git.GetBranchTip(root, $"refs/remotes/origin/{branch}");
            if (published is null) return Hold($"The published {branch} tip is unavailable.");

            var attribution = RemoteCommitAttributionGuard.Attribute(subject.TaskKey, proof.SourceRef,
                range.Commits, origin, RemoteCommitAttributionGuard.CardReferencedKeys(task),
                mergeParentOnIntegration: parent => _git.IsAncestor(root, parent, published),
                continuationRange: continuation,
                linkedSourceKey: repairedSource is null ? null : repairedSource.Key ?? repairedSource.Id);
            if (!attribution.Accepted)
                return Hold(attribution.Warning ?? "The immutable range could not be attributed to the reviewed task.");
            if (attribution.Commits.Count == 0)
                return Hold("The delivery carries no task-owned commit outside the integration branch; a sync merge alone cannot be attributed.");
            commits = attribution.Commits.ToList();
        }
        else
        {
            if (!RemoteCommitAttributionGuard.CoversDelivery(commits, subject.RunAttemptId, subject.ResultSha))
                return Hold("The stored chain does not belong to the current reviewed delivery.");
            published = _git.FetchPublishedIntegrationTip(root, branch, ct);
            if (published is null) return Hold($"The published {branch} tip could not be fetched.");
        }

        TaskIntegrationRecord? repairRecord = recorded.FirstOrDefault(record =>
            ReviewSubjectStore.IsValidResultSha(record.IntegrationSha)
            && _git.IsOnFirstParentLine(root, record.IntegrationSha!, published));
        var alreadyPublished = _git.IsAncestor(root, subject.ResultSha, published)
            || commits.Any(commit => SameAttributionValue(commit.Sha, subject.ResultSha)
                && ReviewSubjectStore.IsValidResultSha(commit.SupersededBySha)
                && _git.IsAncestor(root, commit.SupersededBySha!, published));
        if (repairRecord is null && !alreadyPublished
            && (repairs.Length > 0 || recorded.Length > 0
                || _git.IsDeliveryInPublished(root, subject.ResultSha, published)))
        {
            repairRecord = FindSupersedingPublication(project, root, branch, watchPath, repositoryId,
                proof, commits, repairs, published);
            if (repairRecord is null)
            {
                return Hold(recorded.Length > 0
                    ? $"Published {branch} no longer carries the recorded repair publication."
                    : repairs.Length == 0
                    ? $"Published {branch} has equivalent content. An explicit superseding repair and its exact-tree gate receipt are missing."
                    : $"Superseding repair {string.Join(", ", repairs.Select(card => card.Key ?? card.Id))} "
                      + $"has no matching reviewed change, attributable publication and exact-tree gate receipt on {branch}.");
            }
        }

        if (!missing && repairRecord is null)
        {
            RecordRepairedSourceCommits(repairedSource, root, commits);
            return null;
        }
        bool saved = false;
        if (!Apply(() =>
            {
                if (missing && !_taskMutations.SetRemoteCommitAttributionOnFolder(
                        folder, subject.RunAttemptId, subject.Executor, subject.ResultSha, commits,
                        restoreEmptyChainFor: subject))
                    return;
                saved = repairRecord is null
                    || _taskMutations.AppendIntegrationRecordOnFolder(folder, repairRecord).Succeeded;
            }))
            return MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.StaleAttempt,
                "The reviewed delivery changed before attribution could be saved.");
        if (!saved) return Hold("The recovered commit chain or the repair publication record could not be saved.");
        RecordRepairedSourceCommits(repairedSource, root, commits);

        return repairRecord is null ? null : MergeIntoIntegrationResult.Of(
            MergeIntoIntegrationOutcome.AlreadyMerged, mergedSha: repairRecord.IntegrationSha) with
        {
            GateSkipReason = repairRecord.Evidence,
            ContainmentSha = published,
            EvidenceShas = [repairRecord.IntegrationSha!],
        };

        MergeIntoIntegrationResult Hold(string reason) => MergeIntoIntegrationResult.Failed(
            AcceptedIntegrationFailureCodes.ReviewedAttributionPending,
            $"Reviewed delivery attribution is pending for {delivery.ExpectedResultSha ?? reviewedResultSha ?? jobId}. {reason}");
    }

    /// <summary>
    /// AGT-4812: adds to <paramref name="source"/>'s chain the commits of its
    /// reviewed delivery that its linked repair carries: the ancestors of the
    /// source's reviewed result. A refused write is logged; the repair's own
    /// integration does not depend on it.
    /// </summary>
    private void RecordRepairedSourceCommits(TaskInfo? source, string root, IReadOnlyList<TaskCommitInfo> commits)
    {
        if (source is null || _taskMutations is null || commits.Count == 0) return;
        var subject = ReviewSubjectStore.Read(source.FolderPath);
        if (subject is null || !ReviewSubjectStore.IsValidResultSha(subject.ResultSha)) return;
        var carried = commits.Where(commit => _git.IsAncestor(root, commit.Sha, subject.ResultSha)).ToList();
        if (carried.Count > 0 && !_taskMutations.RecordRepairedSourceCommitsOnFolder(source.FolderPath, subject, carried))
            _logger.LogWarning(
                "repaired-source-commits-not-recorded source={SourceId} resultSha={ResultSha} commits={Commits}",
                source.Id, subject.ResultSha, carried.Count);
    }

    private ReviewedAttribution? ReadReviewedAttribution(string folder, string project, string? repositoryId,
        ReviewSubjectRecord subject, out string? gap)
    {
        if (!ReviewSubjectStore.TryValidateCurrentAttempt(folder, subject, _attemptAuthority!, out gap))
            return null;

        var projection = _attemptAuthority!.GetTaskProjection(subject.TaskKey);
        var run = projection.CurrentRunAttempt;
        var envelope = run?.ResultEnvelope;
        gap = "The settled run and review subject do not agree on the attempt fence, result, pickup base or immutable source ref.";
        if (run is null || envelope is null || run.AttemptId != subject.RunAttemptId
            || run.LastFence != subject.FencingToken || subject.FencingToken <= 0
            || string.IsNullOrWhiteSpace(subject.Executor) || string.IsNullOrWhiteSpace(subject.LeaseId)
            || run.Lease is { } lease && (lease.LeaseId != subject.LeaseId || lease.ExecutorId != subject.Executor)
            || envelope.SourceRunAttemptId != subject.RunAttemptId
            || !SameAttributionValue(envelope.ResultSha, subject.ResultSha)
            || !ReviewSubjectStore.IsValidResultSha(envelope.BaseSha)
            || !SameAttributionValue(envelope.BaseSha, subject.BaseSha)
            || string.IsNullOrWhiteSpace(envelope.ImmutableRemoteRef)
            || envelope.ImmutableRemoteRef != subject.ImmutableResultRef)
            return null;

        gap = "The settled run, review subject and checkout origin do not identify the same repository.";
        if (subject.Project != project || repositoryId is null
            || run.RepositoryId != repositoryId || envelope.RepositoryId != repositoryId
            || (envelope.RepositoryUrl is not null && RepositoryIdentityContract.FromUrl(envelope.RepositoryUrl) != repositoryId)
            || RepositoryIdentityContract.FromUrl(subject.Repository) != repositoryId)
            return null;

        var review = projection.CurrentReviewAttempt;
        gap = "The current terminal review does not confirm the same run, repository, result and source ref.";
        if (review is not { State: AttemptLifecycleState.Completed,
                Outcome: ReviewTerminalOutcome.Pass or ReviewTerminalOutcome.IntegrationBranchDefect }
            || review.SourceRunAttemptId != subject.RunAttemptId || review.RepositoryId != repositoryId
            || review.Subject.RepositoryId != repositoryId || review.Subject.SourceRunAttemptId != subject.RunAttemptId
            || !SameAttributionValue(review.TestedResultSha, subject.ResultSha)
            || !SameAttributionValue(review.Subject.ExpectedResultSha, subject.ResultSha)
            || TaskIntegrationBranch.Name(review.Subject.ResultRef, fallback: "")
                != TaskIntegrationBranch.Name(envelope.ImmutableRemoteRef, fallback: ""))
            return null;

        gap = null;
        return new(subject, review.AttemptId, envelope.BaseSha,
            TaskIntegrationBranch.Name(envelope.ImmutableRemoteRef, fallback: ""));
    }

    private TaskIntegrationRecord? FindSupersedingPublication(string project, string root, string branch,
        string? watchPath, string? repositoryId, ReviewedAttribution original, IReadOnlyList<TaskCommitInfo> commits,
        IReadOnlyList<TaskInfo> repairs, string published)
    {
        var delta = _git.ReadExactTreeDelta(root, original.BaseSha, original.Subject.ResultSha);
        if (string.IsNullOrEmpty(delta)) return null;

        var gateStep = IsReleaseBranch(branch) ? PreMainTestGateStep : IntegrationGateJournal.PreDevelopBuildGateStep;
        var publishedGates = PublishedGateEvidenceStore.Read(watchPath).Where(gate =>
            gate.Passed && gate.Project == project && gate.GateStep == gateStep
            && gate.TestLevel is null or TestExecutionLevels.Full
            && IntegrationVerificationProjection.SameBranch(gate.IntegrationBranch, branch)).ToArray();
        foreach (var repair in repairs)
        {
            var repairSubject = ReviewSubjectStore.Read(repair.FolderPath);
            if (repairSubject is null
                || ReadReviewedAttribution(repair.FolderPath, project, repositoryId, repairSubject, out _) is not { } repaired
                || _git.ReadExactTreeDelta(root, repaired.BaseSha, repairSubject.ResultSha) != delta)
                continue;

            var gates = publishedGates.Where(gate => gate.SourceJobId == repair.Id).ToArray();
            var candidates = gates.Select(gate => gate.TreeSha)
                .Append(IntegrationVerificationStore.Read(repair.FolderPath)?.Sha)
                .Concat(repair.IntegrationRecords.Where(record => record.DeliveryEpoch == repairSubject.RunAttemptId
                    && SameAttributionValue(record.SourceSha, repairSubject.ResultSha)
                    && IntegrationVerificationProjection.SameBranch(record.IntegrationBranch, branch))
                    .Select(record => record.IntegrationSha))
                .Append(repairSubject.ResultSha)
                .Where(ReviewSubjectStore.IsValidResultSha).Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in candidates)
            {
                if (!_git.IsOnFirstParentLine(root, candidate!, published)
                    || _git.GetFirstParent(root, candidate!) is not { } parent
                    || _git.ReadExactTreeDelta(root, parent, candidate!) != delta
                    || (!_git.IsAncestor(root, repairSubject.ResultSha, candidate!)
                        && !SameAttributionValue(_git.GetNetChangeSource(root, candidate!), repairSubject.ResultSha)
                        && !repair.IntegrationRecords.Any(record =>
                            record.Classification == IntegrationRecordClasses.CuratedMapping
                            && record.DeliveryEpoch == repairSubject.RunAttemptId
                            && SameAttributionValue(record.SourceSha, repairSubject.ResultSha)
                            && SameAttributionValue(record.IntegrationSha, candidate)
                            && IntegrationVerificationProjection.SameBranch(record.IntegrationBranch, branch))))
                    continue;

                var tree = _git.GetCommitTree(root, candidate!);
                var gate = gates.FirstOrDefault(item => SameAttributionValue(item.TreeSha, candidate));
                var receipt = gate is not null || tree is null ? null : IntegrationGateReceipts.ReadNewest(
                    repair.FolderPath, [gateStep], sha => _git.GetCommitTree(root, sha) == tree);
                var evidence = gate?.Describe() ?? (receipt is { Verdict: BuildTestGateVerdict.Ok,
                    FailureKind: BuildTestGateFailureKind.None }
                    && receipt.TestSelection?.Level is null or TestExecutionLevels.Full
                    ? $"Gate {gateStep} of {repair.Id} passed on {receipt.TestedSha} with tree {tree}." : null);
                if (evidence is null) continue;

                return new TaskIntegrationRecord
                {
                    Id = TaskIntegrationRecord.SupersedingRepairPrefix + original.Subject.RunAttemptId
                        + "-" + branch + "-" + candidate,
                    Classification = IntegrationRecordClasses.IntegratedVerified,
                    RecordedAtUtc = DateTime.UtcNow,
                    IntegrationBranch = branch,
                    SourceSha = original.Subject.ResultSha,
                    IntegrationSha = candidate,
                    DeliveryEpoch = original.Subject.RunAttemptId,
                    CommitShas = commits.Select(commit => commit.Sha).ToList(),
                    FenceRefs = [original.SourceRef, repaired.SourceRef],
                    Actor = TimelineActors.System,
                    Evidence = $"Explicitly linked repair {repair.Key ?? repair.Id} published the same change. {evidence}",
                };
            }
        }

        return null;
    }

    private static bool SameAttributionValue(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// AGT-4802: waits between attribution writes after a store error. Each
    /// retry reads the persisted chain again under the task-file gate, and a
    /// replay of the same replacement mapping is idempotent.
    /// </summary>
    internal static readonly IReadOnlyList<TimeSpan> RebaseAttributionRetryDelays =
        [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(400)];

    /// <summary>
    /// Persists the mechanical rebase attribution of a merge that is still
    /// local. A transient store error is retried a bounded number of times
    /// before the caller rolls the merge back; every refusal is logged with
    /// the store, the exception and the delivery it belongs to. The waits do
    /// not observe the merge's cancellation: the caller must still roll back.
    /// </summary>
    private async Task<(MechanicalRebaseAttributionWrite Write, int Attempts)> PersistMechanicalRebaseAttributionAsync(
        string jobId,
        string folder,
        IReadOnlyList<RebasedCommitReplacement> replacements,
        ReviewSubjectRecord? subject)
    {
        var delivery = subject ?? ReviewSubjectStore.Read(folder);
        var limit = RebaseAttributionRetryDelays.Count + 1;
        for (var attempt = 1; ; attempt++)
        {
            var write = _taskMutations!.TryRecordMechanicalRebaseOnFolder(folder, replacements, subject);
            if (write.Persisted)
            {
                if (attempt > 1)
                    _logger.LogInformation(
                        "rebase-attribution-persisted job={JobId} runAttempt={RunAttempt} resultSha={ResultSha} attempt={Attempt}/{Limit}",
                        jobId, delivery?.RunAttemptId ?? "none", delivery?.ResultSha ?? "none", attempt, limit);
                return (write, attempt);
            }

            var retry = write.Transient && attempt < limit;
            _logger.Log(retry ? LogLevel.Warning : LogLevel.Error, write.Error,
                "rebase-attribution-refused job={JobId} runAttempt={RunAttempt} resultSha={ResultSha} attempt={Attempt}/{Limit} "
                + "refusal={Refusal} store={Store} exception={ExceptionType} message={ExceptionMessage} retry={Retry}",
                jobId, delivery?.RunAttemptId ?? "none", delivery?.ResultSha ?? "none", attempt, limit,
                write.Refusal, write.Store, write.Error?.GetType().FullName ?? "none",
                OneLine(write.Error?.Message), retry);
            if (!retry) return (write, attempt);
            await Task.Delay(RebaseAttributionRetryDelays[attempt - 1], CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>The failure reason of an attribution write that stayed refused.</summary>
    internal static string RebaseAttributionFailure(
        MechanicalRebaseAttributionWrite write, int attempts, string rolledBack, GitWorktreeResult? rollback)
    {
        var cause = $"Mechanical rebase attribution could not be persisted after {attempts} attempt(s) ({OneLine(write.Describe())})";
        return rollback?.Success == true
            ? $"{cause}; {rolledBack}."
            : $"{cause} and rollback failed ({rollback?.Error ?? "missing rollback anchor"}); "
              + AcceptedIntegrationFailureCodes.RebaseAttributionManualRepair + ".";
    }
}
