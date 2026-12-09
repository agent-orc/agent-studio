using AgentStudio.Git;
using AgentStudio.Shared;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

internal sealed record StackedIntegrationItem(RemoteDeliveryIntegrationRequest Request, long Sequence);

internal sealed record StackedIntegrationCandidate(
    StackedIntegrationItem Item, string Parent, MergeIntoIntegrationResult Merge,
    Task<BuildTestGateResult>? Gate = null, string? PostMergeLevel = null, string? TestingStrategy = null);

internal sealed class StackedIntegrationBatch(CancellationTokenSource cancellation, Action release, ILogger logger) : IAsyncDisposable
{
    private readonly Queue<StackedIntegrationCandidate> _candidates = new();

    internal bool HasRemaining => _candidates.Count > 0;

    internal void Add(StackedIntegrationCandidate candidate) => _candidates.Enqueue(candidate);

    internal bool TryTake(RemoteDeliveryIntegrationRequest request, out StackedIntegrationCandidate? candidate)
    {
        if (_candidates.TryPeek(out var head) && ReferenceEquals(head.Item.Request, request))
        {
            candidate = _candidates.Dequeue();
            return true;
        }

        candidate = null;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            try { await cancellation.CancelAsync().ConfigureAwait(false); }
            catch (Exception ex) { logger.LogWarning(ex, "Stacked integration cancellation callback failed"); }
            await Task.WhenAll(_candidates.Select(item => (Task?)item.Gate ?? Task.CompletedTask)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "An invalidated stacked candidate failed while draining");
        }
        finally
        {
            cancellation.Dispose();
            release();
        }
    }
}

public sealed partial class MergeIntoDevelopRunner
{
    internal const string StackedCandidateInvalidated = "stacked-candidate-invalidated";
    private const string StackedGateId = "merge-into-develop-build-gate";
    private readonly GateSlotUsageTracker? _stackedGateSlots;
    private readonly PullGateStore? _stackedPullGates;
    private readonly GateCapacitySettings? _stackedGateCapacity;
    private readonly object _stackedSlotsLock = new();
    private int _stackedSlotsReserved;

    internal async Task<StackedIntegrationBatch?> PlanStackedIntegrationAsync(IReadOnlyList<StackedIntegrationItem> queue)
    {
        var head = queue[0].Request;
        if (ProjectSettingsFor(head.Project)?.StackedIntegrationQueue is not { Enabled: true } settings
            || !CanStack(head) || _preDevelopBuildGate is null)
            return null;

        var root = _git.ResolveRepoRootForWatchPath(head.WatchPath) ?? head.WatchPath;
        if (string.IsNullOrWhiteSpace(root)
            || _git.ResolveIntegrationBranch(root, head.IntegrationBranch) != "develop"
            || !PublishWithinGate(head.Project, head.PipelineType, root, "develop"))
            return null;

        await WaitForHostGitCredentialsAsync(head.Project, head.JobId, CancellationToken.None).ConfigureAwait(false);
        await WaitForStartupAdmissionAsync(StartupAdmission.Integration, head.Project, head.JobId,
            head.JobFolderPath, root, "develop", CancellationToken.None).ConfigureAwait(false);

        var limit = queue.TakeWhile(item => CanStack(item.Request)
                && item.Request.IntegrationBranch == head.IntegrationBranch
                && WatchPathComparison.PathsEqual(item.Request.WatchPath, head.WatchPath))
            .Take(Math.Clamp(settings.Width, 1, StackedIntegrationQueueSettings.MaxWidth)).Count();
        var width = await ReserveStackedSlotsAsync(limit).ConfigureAwait(false);
        Interlocked.Increment(ref _mergeGateUsers);
        var cancellation = new CancellationTokenSource();
        var batch = new StackedIntegrationBatch(cancellation, () =>
        {
            lock (_stackedSlotsLock) _stackedSlotsReserved -= width;
            Interlocked.Decrement(ref _mergeGateUsers);
        }, _logger);
        try
        {
            var parent = _git.FetchPublishedIntegrationTip(root, "develop");
            if (parent is null)
            {
                batch.Add(new(queue[0], "", MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.IntegrationRefUnresolved,
                    "The published develop tip is unavailable for stacked integration.")));
                return batch;
            }

            var laneTip = _git.GetBranchTip(root, GitService.IntegrationLaneRef("develop"));
            if (laneTip is not null && laneTip != parent && _git.IsAncestor(root, parent, laneTip))
            {
                // A legacy approved push still owns this unpublished prefix.
                // Do not start a stack that could bypass its publication.
                batch.Add(new(queue[0], parent, InvalidateStackedCandidate()));
                return batch;
            }

            var keyProject = _projectRegistry?.FindByIdOrDisplayName(head.Project);
            var projectSettings = ProjectSettingsFor(head.Project);
            var testingStrategy = TestingStrategies.Resolve(projectSettings);
            var postMerge = PostMergeModeService.Effective(_postMergeMode, head.Project, projectSettings)
                == IntegrationTestModes.PostMerge;
            var profile = BuildProfileFor(head.Project);
            foreach (var item in queue.Take(width))
            {
                var request = item.Request;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var delivery = DeliveryRefResolver.Resolve(request.JobId, request.JobFolderPath);
                MergeIntoIntegrationResult merge;
                try
                {
                    merge = PrepareStackedMerge(root, parent, delivery, request, keyProject);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    _logger.LogWarning(ex, "Stacked candidate preparation failed project={Project} job={JobId}",
                        request.Project, request.JobId);
                    merge = MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.IntegrationError, ex.Message);
                }
                IntegrationLaneEvents.Append(request.JobFolderPath, request.Project, request.JobId, "merge-finished",
                    sequence: item.Sequence, outcome: merge.Outcome.ToString(), receipt: merge.MergedSha,
                    durationMs: timer.ElapsedMilliseconds,
                    stageDurationsMs: new Dictionary<string, long> { ["merge"] = timer.ElapsedMilliseconds });
                var candidate = new StackedIntegrationCandidate(item, parent, merge);
                if (!merge.Outcome.IsFreshMerge() || merge.MergedSha is not { } merged)
                {
                    batch.Add(candidate);
                    break;
                }

                var postMergeLevel = postMerge
                    ? ResolvePostMergeLevel(root, request.JobFolderPath, parent, testingStrategy, merge)
                    : null;
                batch.Add(candidate with
                {
                    PostMergeLevel = postMergeLevel,
                    TestingStrategy = testingStrategy,
                    Gate = GateStackedCandidateAsync(root, candidate, profile, postMergeLevel,
                        TestingStrategies.Normalize(testingStrategy) == TestingStrategies.Fast, cancellation.Token),
                });
                parent = merged;
            }
            return batch;
        }
        catch
        {
            await batch.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static bool CanStack(RemoteDeliveryIntegrationRequest request)
        => request.ReviewAttemptId is not null && ReviewSubjectStore.IsValidResultSha(request.ReviewedResultSha)
            && IntegrationStrategies.Normalize(request.IntegrationStrategy) == IntegrationStrategies.DirectMerge
            && IntegrationGateJournal.Read(request.JobFolderPath)?.Handoff is null;

    private MergeIntoIntegrationResult PrepareStackedMerge(string root, string parent, DeliveryRefResolution delivery,
        RemoteDeliveryIntegrationRequest request, ProjectRecord? keyProject)
    {
        var sha = request.ReviewedResultSha!;
        if (!string.Equals(delivery.ExpectedResultSha, sha, StringComparison.OrdinalIgnoreCase))
            return MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.StaleAttempt,
                "The reviewed delivery changed during stack preparation.");
        if (_git.HasCommitObject(root, sha) && _git.IsDeliveryInPublished(root, sha, parent))
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.AlreadyMerged, mergedSha: parent);
        if (!delivery.IsRemote)
            return MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.StaleAttempt,
                "The reviewed delivery has no fenced remote result ref.");
        if (_git.FetchFencedDeliveryForInspection(root, delivery.Ref, sha) is { } error)
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.NoTaskBranch, error: error);
        return _git.BuildStackedIntegrationCandidate(root, "develop", parent, sha,
            MergeSubjectFor(request.JobId, request.WatchPath), keyProject, _projectRegistry);
    }

    private async Task<int> ReserveStackedSlotsAsync(int limit)
    {
        while (true)
        {
            var pullHosts = _stackedPullGates?.HealthyHosts();
            var free = pullHosts is { Count: > 0 }
                ? pullHosts.Sum(host => Math.Max(0, host.Slots - host.Busy))
                : FreeBridgeSlots();
            lock (_stackedSlotsLock)
            {
                var width = Math.Min(limit, free - _stackedSlotsReserved);
                if (width > 0)
                {
                    _stackedSlotsReserved += width;
                    return width;
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(1), _gateTime).ConfigureAwait(false);
        }
    }

    private int FreeBridgeSlots()
    {
        var local = _stackedGateSlots?.Snapshot();
        var reportedBusy = _stackedGateSlots?.RemoteSnapshot(TimeSpan.FromSeconds(15))?.Busy ?? 0;
        var slots = _stackedGateCapacity?.Current().Slots
            ?? _configuration?.GetValue<int?>("RemoteGate:GateSlots")
            ?? _configuration?.GetValue<int?>("LocalGate:GateSlots") ?? local?.Total ?? 1;
        var busy = Math.Max(reportedBusy, Math.Max(local?.Busy ?? 0, _stackedGateSlots?.Dispatching ?? 0));
        return Math.Max(0, slots - busy);
    }

    private async Task<BuildTestGateResult> GateStackedCandidateAsync(string root, StackedIntegrationCandidate candidate,
        BuildProfile? profile, string? postMergeLevel, bool fast, CancellationToken ct)
    {
        var (request, sequence) = candidate.Item;
        var sha = candidate.Merge.MergedSha!;
        var level = postMergeLevel;
        long acquiredAtTicks = 0;
        using var timing = IntegrationLaneEvents.BeginDelivery(sequence);
        BuildTestGateResult result;
        try
        {
            var changed = ReadPublicationPaths(root, candidate.Parent, sha);
            var tree = fast && postMergeLevel == TestExecutionLevels.CompileOnly
                && IntegrationBackendGuardCheck.IsEnabled(_configuration)
                && (changed is null || IntegrationBackendGuardCheck.AppliesTo(root, changed))
                    ? _git.GetCommitTree(root, sha) ?? string.Empty : null;
            RepositoryFileCompatibility.InspectCandidate(_git, root, sha, changed, _logger);
            // The verification plan is read from the isolated candidate by the
            // gate. A new repository declaration must still get its affected checks.
            level ??= PreDevelopBuildGate.AppliesTo(profile, changed, root)
                ? PreDevelopBuildGate.ResolveTestLevel(changed, root, profile)
                : TestExecutionLevels.WorkPackage;
            IntegrationLaneEvents.Append(request.JobFolderPath, request.Project, request.JobId, "gate-requested",
                level: level, receipt: sha, reason: "Stacked integration candidate");
            if (changed is null)
                result = UnresolvedPublicationPaths(sha);
            else
            {
                var (timeout, source) = ResolveGateTimeout(request.Project, _preDevelopTimeout);
                result = await _preDevelopBuildGate!.RunAsync(
                    new BuildTestGateRequest(root, sha, StackedGateId)
                    {
                        Project = request.Project,
                        JobId = request.JobId,
                        Lane = TaskStates.Completed,
                        JobFolderPath = request.JobFolderPath,
                        SubjectRef = "develop",
                        TestExecution = TestExecutionFor(request.Project),
                        InfrastructureTimeout = ResolveGateInfrastructureTimeout(),
                        TimeoutBudgetSource = source,
                        BackendGuardTree = tree,
                        DisableVerdictCache = true,
                        StackedIntegration = true,
                        OnMachineGateAcquired = () => Interlocked.Exchange(ref acquiredAtTicks, _gateTime.GetUtcNow().UtcTicks),
                    }, changed, profile, timeout, ct, postMergeLevel: level).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result = UnresolvedPublicationPaths(sha) with
            { FailureKind = BuildTestGateFailureKind.Cancellation, Reason = "The stacked candidate was invalidated." };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Stacked candidate gate failed project={Project} job={JobId} sha={Sha}",
                request.Project, request.JobId, sha);
            result = UnresolvedPublicationPaths(sha) with
            { FailureKind = BuildTestGateFailureKind.Environment, Reason = ex.Message };
        }

        var acquired = Interlocked.Read(ref acquiredAtTicks);
        var gateStarted = acquired > 0
            ? new DateTimeOffset(acquired, TimeSpan.Zero)
            : result.GateStartedAtUtc?.AddMilliseconds(result.GateQueueWaitMs);
        IntegrationLaneEvents.Append(request.JobFolderPath, request.Project, request.JobId, "gate-finished",
            level: level, durationMs: result.DurationMs, queueWaitMs: result.GateQueueWaitMs,
            outcome: result.Verdict.ToString(), reason: result.Reason, receipt: sha,
            collisionDetected: result.GateCollisionDetected, stageDurationsMs: result.StageDurationsMs,
            gateAttempts: result.GateAttempts, gateRetryReasons: result.GateRetryReasons,
            stageTimingsIncomplete: result.StageTimingsIncomplete,
            gateStartedAtUtc: gateStarted, gateCompletedAtUtc: acquired > 0 ? _gateTime.GetUtcNow() : result.GateCompletedAtUtc);
        return result;
    }

    private (MergeIntoIntegrationResult, BuildTestGateResult?) ApplyStackedCandidate(
        string project, string jobId, string folder, string developerRoot, string repoRoot, string branch,
        StackedIntegrationCandidate candidate, DeliveryRefResolution delivery,
        PublishedDeliveryContainment published, string pipelineType, CancellationToken ct)
    {
        var merge = candidate.Merge;
        if (published == PublishedDeliveryContainment.Contained)
            return (MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.AlreadyMerged,
                mergedSha: _git.GetBranchTip(repoRoot, _git.IntegrationLineRef(repoRoot, branch))), null);
        if (candidate.Parent.Length == 0 || merge.FailureCode == StackedCandidateInvalidated) return (merge, null);
        if (branch != "develop" || !PublishWithinGate(project, pipelineType, developerRoot, branch)
            || !string.Equals(candidate.Parent, _git.GetBranchTip(repoRoot, _git.IntegrationLineRef(repoRoot, branch)), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(candidate.Parent, _git.GetBranchTip(repoRoot, _git.PublishedIntegrationRef(repoRoot, branch)), StringComparison.OrdinalIgnoreCase))
            return (InvalidateStackedCandidate(), null);
        if (!merge.Outcome.IsFreshMerge()) return (merge, null);

        var sha = merge.MergedSha!;
        if (!string.Equals(_git.GetFirstParent(repoRoot, sha), candidate.Parent, StringComparison.OrdinalIgnoreCase))
            return (InvalidateStackedCandidate(), null);
        if (_git.FetchFencedDeliveryForInspection(repoRoot, delivery.Ref, delivery.ExpectedResultSha!, ct) is { } error)
            return (MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.NoTaskBranch, error: error), null);
        var gate = candidate.Gate!.GetAwaiter().GetResult();
        var exact = string.Equals(gate.ExpectedSha, sha, StringComparison.OrdinalIgnoreCase)
            && string.Equals(gate.TestedSha, sha, StringComparison.OrdinalIgnoreCase);
        if (PreDevelopBuildGate.IsGreen(gate) && (!exact
            || merge.Outcome == MergeIntoIntegrationOutcome.MergedAfterRebase && gate.Verdict != BuildTestGateVerdict.Ok))
        {
            gate = gate with
            {
                Verdict = BuildTestGateVerdict.Fail,
                FailureKind = BuildTestGateFailureKind.MissingSource,
                Reason = "The stacked candidate has no passing gate on its exact commit.",
            };
        }
        if (gate.FailureKind != BuildTestGateFailureKind.Cancellation)
            IntegrationGateReceipts.Record(folder, IntegrationGateJournal.PreDevelopBuildGateStep, gate, _timeline,
                mergeLockWaitMs: _mergeLockWaitMs.Value);
        if (VerifyDefinitionPolicy.IsMissingDefinition(gate))
            return (MissingVerifyDefinition(repoRoot, BuildProfileFor(project)), gate);
        if (MonolithTransitionAdapter.IsGateQueueOverrun(gate.ViolatedBudget?.Name, gate.ViolatedBudget?.Phase))
            return (MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.GateCapacity, gate.Reason), gate);
        if (gate.ProjectDefinitionIncompatible)
            return (MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible, gate.Reason), gate);
        if (!PreDevelopBuildGate.IsGreen(gate))
            return (MergeIntoIntegrationResult.Of(gate.FailureKind == BuildTestGateFailureKind.Environment
                ? MergeIntoIntegrationOutcome.GateEnvironmentFailure : MergeIntoIntegrationOutcome.GateFailed,
                error: gate.Reason) with { GateExecuted = true }, gate);

        AfterGateReceiptForTesting?.Invoke();
        if (candidate.PostMergeLevel is { } level)
            RecordWindowCoverage(project, jobId, folder, sha, candidate.TestingStrategy!, level, null);
        return (merge with { GateExecuted = gate.GateAttempts > 0 }, gate);
    }

    private static MergeIntoIntegrationResult InvalidateStackedCandidate()
        => MergeIntoIntegrationResult.Failed(StackedCandidateInvalidated,
            "The stacked candidate's publication base changed. Rebuild on the current develop tip.");

    private string? ResolvePostMergeLevel(string repoRoot, string jobFolderPath, string? preMergeTip,
        string testingStrategy, MergeIntoIntegrationResult result)
    {
        var review = ReviewVerificationStore.Read(jobFolderPath);
        IReadOnlyList<string>? deliveryPaths = null;
        IReadOnlyList<string>? developPaths = null;
        if (PostMergeIntegrationPolicy.NeedsPathEvidence(testingStrategy)
            && review is not null
            && ReviewSubjectStore.IsValidResultSha(review.ResultSha)
            && !string.IsNullOrWhiteSpace(review.IntegrationTipSha)
            && !string.IsNullOrWhiteSpace(preMergeTip)
            && _git.IsAncestor(repoRoot, review.IntegrationTipSha, preMergeTip)
            && !string.Equals(review.IntegrationTipSha, preMergeTip,
                StringComparison.OrdinalIgnoreCase))
        {
            deliveryPaths = _git.ChangedPathsAgainstMergeBase(repoRoot,
                review.IntegrationTipSha, review.ResultSha);
            developPaths = _git.ChangedPathsAgainstMergeBase(repoRoot,
                review.IntegrationTipSha, preMergeTip);
        }
        return PostMergeIntegrationPolicy.ForStrategy(testingStrategy, review, preMergeTip, deliveryPaths,
            developPaths, result.Outcome == MergeIntoIntegrationOutcome.MergedAfterRebase
                || result.RebasedCommits.Count > 0 || result.ConflictsResolved);
    }
}
