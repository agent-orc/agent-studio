using AgentStudio.Git;
using AgentStudio.Shared;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

internal sealed record StackedIntegrationItem(RemoteDeliveryIntegrationRequest Request, long Sequence);

internal sealed record StackedIntegrationCandidate(
    StackedIntegrationItem Item, string Parent, MergeIntoIntegrationResult Merge,
    BuildTestGateResult Gate, string? PostMergeLevel, string TestingStrategy, long? SettingsVersion)
{
    internal bool VerdictApplied { get; set; }
}

/// <summary>One lookahead owned by the queue head until the next delivery settles.</summary>
internal sealed class IntegrationLookAhead(Func<StackedIntegrationItem?> next)
{
    internal Task<StackedIntegrationCandidate?>? Candidate { get; private set; }
    internal string? Parent { get; private set; }
    internal StackedIntegrationItem? Item { get; private set; }
    private Func<string, bool, Task>? _finish;

    internal void Start(string parent, Func<StackedIntegrationItem, Task<StackedIntegrationCandidate?>> run,
        Func<string, bool, Task> finish)
    {
        if (Candidate is not null) return;
        Item = next();
        if (Item is null) return;
        Parent = parent;
        _finish = finish;
        Candidate = run(Item);
    }

    internal Task FinishAsync(string reason, bool useVerdict = false)
        => _finish?.Invoke(reason, useVerdict) ?? Task.CompletedTask;
}

public sealed partial class MergeIntoDevelopRunner
{
    internal const string StackedCandidateInvalidated = "stacked-candidate-invalidated";
    private const string StackedGateId = "merge-into-develop-build-gate";
    private sealed record SpeculativeGatePlan(IReadOnlyList<string> Changed, BuildProfile? Profile,
        string Level, string? PostMergeLevel, string? GuardTree, IntegrationGateReuseDecision Reuse,
        string TestingStrategy, long? SettingsVersion);

    private readonly GateSlotUsageTracker? _stackedGateSlots;
    private readonly PullGateStore? _stackedPullGates;
    private readonly GateCapacitySettings? _stackedGateCapacity;
    private readonly object _stackedSlotsLock = new();
    private int _stackedSlotsReserved;
    private DateTimeOffset _deploySwitchUntil;

    internal void HoldSpeculativeAdmissionUntil(DateTimeOffset until)
    {
        lock (_stackedSlotsLock)
            if (until > _deploySwitchUntil) _deploySwitchUntil = until;
    }

    internal void OpenSpeculativeAdmission()
    {
        lock (_stackedSlotsLock) _deploySwitchUntil = default;
    }

    internal bool IsSpeculativeAdmissionHeld
    {
        get { lock (_stackedSlotsLock) return _deploySwitchUntil > _gateTime.GetUtcNow(); }
    }

    private void StartSpeculativeGate(IntegrationLookAhead? lookAhead, string root, string branch,
        string parent, RemoteDeliveryIntegrationRequest? head)
    {
        if (lookAhead is null || lookAhead.Candidate is not null || head is null || branch != "develop") return;
        try
        {
            if (!(ProjectSettingsFor(head.Project)?.StackedIntegrationQueue ?? new()).AllowsLookAhead
                || !CanStack(head) || !PublishWithinGate(head.Project, head.PipelineType, root, branch))
                return;
            if (BatchGateOwnershipStore.Read(head.JobFolderPath) is not null) return;
            // Reserve before queuing the detached work. The same admission boundary
            // counts the run for deploy and prevents dispatch inside a switch window.
            var dispatch = TryBeginSpeculativeIntegration(out var release);
            if (!dispatch) return;
            var cancellation = new CancellationTokenSource();
            var pin = $"refs/agent-studio/speculative-integration/{branch}/{Guid.NewGuid():N}";
            try
            {
                using var flow = ExecutionContext.SuppressFlow();
                lookAhead.Start(parent, item => Task.Run(() =>
                    PrepareAndGateSpeculativeAsync(root, head, item, parent, pin, cancellation.Token)),
                    async (reason, useVerdict) =>
                    {
                        try
                        {
                            var task = lookAhead.Candidate!;
                            var cancelled = !task.IsCompleted;
                            if (cancelled)
                            {
                                try { await cancellation.CancelAsync().ConfigureAwait(false); }
                                catch (Exception ex) { _logger.LogWarning(ex, "Speculative integration cancellation callback failed"); }
                            }
                            var candidate = await task.ConfigureAwait(false);
                            RecordSpeculativeDisposition(lookAhead,
                                useVerdict ? "used" : cancelled ? "cancelled" : "discarded",
                                reason, candidate?.Gate, candidate?.Merge.MergedSha);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Speculative integration cleanup failed project={Project} job={JobId}",
                                head.Project, head.JobId);
                        }
                        finally
                        {
                            cancellation.Dispose();
                            try { _git.ReleaseStackedIntegrationCandidate(root, pin); }
                            catch (Exception ex) { _logger.LogWarning(ex, "Speculative integration ref cleanup failed"); }
                            finally { release!(); }
                        }
                    });
            }
            finally
            {
                if (lookAhead.Candidate is null)
                {
                    cancellation.Dispose();
                    release!();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Speculative integration admission failed project={Project} job={JobId}",
                head.Project, head.JobId);
        }
    }

    private async Task<StackedIntegrationCandidate?> PrepareAndGateSpeculativeAsync(string root,
        RemoteDeliveryIntegrationRequest head, StackedIntegrationItem item,
        string parent, string pin, CancellationToken ct)
    {
        var request = item.Request;
        try
        {
            if (!CanStack(request) || IntegrationGateJournal.Read(request.JobFolderPath)?.Handoff is not null
                || BatchGateOwnershipStore.Read(request.JobFolderPath) is not null
                || !WatchPathComparison.PathsEqual(head.WatchPath, request.WatchPath)
                || request.IntegrationBranch != head.IntegrationBranch
                || !PublishWithinGate(request.Project, request.PipelineType, root, "develop"))
                return null;

            ct.ThrowIfCancellationRequested();
            var delivery = DeliveryRefResolver.Resolve(request.JobId, request.JobFolderPath);
            var project = _projectRegistry?.FindByIdOrDisplayName(request.Project);
            SpeculativeGatePlan? plan = null;
            var merge = PrepareStackedMerge(root, parent, delivery, request, project, pin,
                (worktree, candidate) => plan = PlanSpeculativeGate(worktree, request, parent, candidate), ct);
            if (!merge.Outcome.IsFreshMerge() || merge.MergedSha is not { } sha || plan is null) return null;

            Task<BuildTestGateResult> runningGate;
            lock (_stackedSlotsLock)
            {
                if (IsSpeculativeAdmissionHeld) return null;
                runningGate = GateStackedCandidateAsync(root, item, parent, sha, plan, ct);
            }
            var gate = await runningGate.ConfigureAwait(false);
            return new(item, parent, merge, gate, plan.PostMergeLevel, plan.TestingStrategy, plan.SettingsVersion);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Speculative integration failed project={Project} job={JobId}",
                request.Project, request.JobId);
            return null;
        }
    }

    private SpeculativeGatePlan? PlanSpeculativeGate(string worktree, RemoteDeliveryIntegrationRequest request,
        string parent, MergeIntoIntegrationResult merge)
    {
        var settingsVersion = _projectSettings?.Version;
        var settings = ProjectSettingsFor(request.Project);
        var profile = BuildProfileFor(request.Project);
        var testingStrategy = TestingStrategies.Resolve(settings);
        var postMerge = PostMergeModeService.Effective(_postMergeMode, request.Project, settings)
            == IntegrationTestModes.PostMerge;
        var level = postMerge
            ? ResolvePostMergeLevel(worktree, request.JobFolderPath, parent, testingStrategy, merge)
            : null;
        var sha = merge.MergedSha!;
        var changed = ReadPublicationPaths(worktree, parent, sha);
        var fast = postMerge && TestingStrategies.Normalize(testingStrategy) == TestingStrategies.Fast;
        var guard = fast && IntegrationBackendGuardCheck.IsEnabled(_configuration)
            && (changed is null || IntegrationBackendGuardCheck.AppliesTo(worktree, changed))
                ? _git.GetCommitTree(worktree, sha) ?? string.Empty : null;
        if (changed is null || guard is null && (!PreDevelopBuildGate.AppliesTo(profile, changed, worktree)
                || DocumentsOnlySkipReason(request.Project, "develop", worktree, sha, changed) is not null))
            return null;

        var reuse = DecideGateReuse(request.Project, worktree, "develop", request.JobFolderPath, sha, parent,
            merge, level == TestExecutionLevels.CompileOnly);
        if (reuse.Reused && guard is null) return null;
        return new(changed, profile, level ?? PreDevelopBuildGate.LevelFor(changed, reuse.Reused, worktree, profile),
            level, guard, reuse, testingStrategy, settingsVersion);
    }

    private static bool CanStack(RemoteDeliveryIntegrationRequest request)
        => request.ReviewAttemptId is not null && ReviewSubjectStore.IsValidResultSha(request.ReviewedResultSha)
            && IntegrationStrategies.Normalize(request.IntegrationStrategy) == IntegrationStrategies.DirectMerge;

    private MergeIntoIntegrationResult PrepareStackedMerge(string root, string parent, DeliveryRefResolution delivery,
        RemoteDeliveryIntegrationRequest request, ProjectRecord? keyProject, string pin,
        Action<string, MergeIntoIntegrationResult> inspect, CancellationToken ct)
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
        if (_git.FetchFencedDeliveryForInspection(root, delivery.Ref, sha, ct) is { } error)
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.NoTaskBranch, error: error);
        return _git.BuildStackedIntegrationCandidate(root, "develop", parent, sha,
            MergeSubjectFor(request.JobId, request.WatchPath), keyProject, _projectRegistry, pin, inspect, ct);
    }

    private bool TryBeginSpeculativeIntegration(out Action? release)
    {
        release = null;
        var pullHosts = _stackedPullGates?.HealthyHosts();
        var free = pullHosts is { Count: > 0 }
            ? Math.Min(pullHosts.Sum(host => host.Slots) - 1,
                pullHosts.Sum(host => Math.Max(0, host.Slots - host.Busy)))
            : FreeBridgeSlots();
        lock (_stackedSlotsLock)
        {
            if (IsSpeculativeAdmissionHeld || free <= _stackedSlotsReserved
                || _stackedPullGates?.HasRestartFence(_configuration?["RemoteGate:Host"] ?? "") == true)
                return false;
            var dispatch = _stackedGateSlots?.TryBeginDispatch($"speculation-{Guid.NewGuid():N}");
            if (_stackedGateSlots is not null && dispatch is null) return false;
            _stackedSlotsReserved++;
            Interlocked.Increment(ref _mergeGateUsers);
            release = () =>
            {
                dispatch?.Dispose();
                lock (_stackedSlotsLock) _stackedSlotsReserved--;
                Interlocked.Decrement(ref _mergeGateUsers);
            };
            return true;
        }
    }

    private int FreeBridgeSlots()
    {
        var local = _stackedGateSlots?.Snapshot();
        var reportedBusy = _stackedGateSlots?.RemoteSnapshot(TimeSpan.FromSeconds(15))?.Busy ?? 0;
        var slots = _stackedGateCapacity?.Current().Slots
            ?? _configuration?.GetValue<int?>("RemoteGate:GateSlots")
            ?? _configuration?.GetValue<int?>("LocalGate:GateSlots") ?? local?.Total ?? 1;
        var busy = Math.Max(1, Math.Max(reportedBusy, Math.Max(local?.Busy ?? 0, _stackedGateSlots?.Dispatching ?? 0)));
        return Math.Max(0, slots - busy);
    }

    private async Task<BuildTestGateResult> GateStackedCandidateAsync(string root, StackedIntegrationItem item,
        string parent, string sha, SpeculativeGatePlan plan, CancellationToken ct)
    {
        var (request, sequence) = item;
        ct.ThrowIfCancellationRequested();
        RepositoryFileCompatibility.InspectCandidate(_git, root, sha, plan.Changed, _logger);
        IntegrationLaneEvents.Append(request.JobFolderPath, request.Project, request.JobId, "speculative-gate-requested",
            sequence: sequence, level: plan.Level, receipt: sha);
        var (timeout, source) = ResolveGateTimeout(request.Project, _preDevelopTimeout);
        long acquiredAtTicks = 0;
        var result = await _preDevelopBuildGate!.RunAsync(
            IntegrationGateRequest(root, sha, StackedGateId, request.Project, request.JobId,
                null, "develop", source, holdsLane: true) with
            {
                DiffBaseSha = parent,
                TestExecution = TestExecutionFor(request.Project),
                BackendGuardTree = plan.GuardTree,
                CoveredRequirements = plan.Reuse.Reused ? plan.Reuse.CoveredRequirements : [],
                UseBackendGuardBuild = plan.Reuse.Reused,
                DisableVerdictCache = true,
                StackedIntegration = true,
                OnMachineGateAcquired = () => Interlocked.Exchange(ref acquiredAtTicks, _gateTime.GetUtcNow().UtcTicks),
            }, plan.Changed, plan.Profile, timeout, ct, plan.Reuse.Reused, plan.Level).ConfigureAwait(false);
        var acquired = Interlocked.Read(ref acquiredAtTicks);
        return acquired <= 0 ? result : result with
        {
            GateStartedAtUtc = new DateTimeOffset(acquired, TimeSpan.Zero),
            GateCompletedAtUtc = _gateTime.GetUtcNow(),
        };
    }

    private (MergeIntoIntegrationResult, BuildTestGateResult?) ApplyStackedCandidate(
        string project, string jobId, string folder, string developerRoot, string repoRoot, string branch,
        StackedIntegrationCandidate candidate, DeliveryRefResolution delivery,
        PublishedDeliveryContainment published, string pipelineType, CancellationToken ct)
    {
        if (published == PublishedDeliveryContainment.Contained)
            return (MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.AlreadyMerged,
                mergedSha: _git.GetBranchTip(repoRoot, _git.IntegrationLineRef(repoRoot, branch))), null);

        var merge = candidate.Merge;
        var sha = merge.MergedSha!;
        if (branch != "develop" || candidate.SettingsVersion != _projectSettings?.Version
            || BatchGateOwnershipStore.Read(folder) is not null
            || !PublishWithinGate(project, pipelineType, developerRoot, branch)
            || !SameCommit(candidate.Parent, _git.GetBranchTip(repoRoot, _git.IntegrationLineRef(repoRoot, branch)))
            || !SameCommit(candidate.Parent, _git.GetBranchTip(repoRoot, _git.PublishedIntegrationRef(repoRoot, branch)))
            || !SameCommit(candidate.Parent, _git.GetFirstParent(repoRoot, sha)))
            return (InvalidateStackedCandidate(), null);
        if (_git.FetchFencedDeliveryForInspection(repoRoot, delivery.Ref, delivery.ExpectedResultSha!, ct) is { } error)
            return (MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.NoTaskBranch, error: error), null);
        // Fetch after the gate and delivery check, including for a red result.
        // A red verdict on a superseded base is evidence for no delivery.
        if (!SameCommit(candidate.Parent, _git.FetchPublishedIntegrationTip(repoRoot, branch, ct)))
            return (InvalidateStackedCandidate(), null);

        var gate = candidate.Gate;
        var exact = SameCommit(gate.ExpectedSha, sha) && SameCommit(gate.TestedSha, sha);
        if (!exact || gate.FailureKind is BuildTestGateFailureKind.Cancellation or BuildTestGateFailureKind.Environment)
            return (InvalidateStackedCandidate(), null);
        if (PreDevelopBuildGate.IsGreen(gate) && merge.Outcome == MergeIntoIntegrationOutcome.MergedAfterRebase
            && gate.Verdict != BuildTestGateVerdict.Ok)
            return (InvalidateStackedCandidate(), null);

        IntegrationGateReceipts.Record(folder, IntegrationGateJournal.PreDevelopBuildGateStep, gate, _timeline,
            mergeLockWaitMs: _mergeLockWaitMs.Value, deliverySha: delivery.ExpectedResultSha,
            fallbackQuarantineUnproven: _fallbackQuarantineUnproven.Value);
        IntegrationLaneEvents.Append(folder, project, jobId, "gate-finished",
            level: candidate.PostMergeLevel, durationMs: gate.DurationMs, queueWaitMs: gate.GateQueueWaitMs,
            outcome: gate.Verdict.ToString(), reason: gate.Reason, receipt: sha,
            collisionDetected: gate.GateCollisionDetected, stageDurationsMs: gate.StageDurationsMs,
            gateAttempts: gate.GateAttempts, gateRetryReasons: gate.GateRetryReasons,
            stageTimingsIncomplete: gate.StageTimingsIncomplete,
            gateStartedAtUtc: gate.GateStartedAtUtc, gateCompletedAtUtc: gate.GateCompletedAtUtc);
        if (VerifyDefinitionPolicy.IsMissingDefinition(gate))
            return (MissingVerifyDefinition(repoRoot, BuildProfileFor(project)), gate);
        if (MonolithTransitionAdapter.IsGateQueueOverrun(gate.ViolatedBudget?.Name, gate.ViolatedBudget?.Phase))
            return (MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.GateCapacity, gate.Reason), gate);
        if (gate.ProjectDefinitionIncompatible)
            return (MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible, gate.Reason), gate);
        if (!PreDevelopBuildGate.IsGreen(gate))
            return (MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.GateFailed,
                error: gate.Reason) with { GateExecuted = true }, gate);

        AfterGateReceiptForTesting?.Invoke();
        if (candidate.PostMergeLevel is { } level)
            RecordWindowCoverage(project, jobId, folder, sha, candidate.TestingStrategy, level, null);
        return (merge with { GateExecuted = gate.GateAttempts > 0 }, gate);
    }

    private static bool SameCommit(string? left, string? right)
        => left is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static MergeIntoIntegrationResult InvalidateStackedCandidate()
        => MergeIntoIntegrationResult.Failed(StackedCandidateInvalidated,
            "The speculative result could not be used. Rebuild on the current develop tip.");

    private void RecordSpeculativeDisposition(IntegrationLookAhead flight, string disposition,
        string reason, BuildTestGateResult? gate, string? sha)
    {
        var (request, sequence) = flight.Item!;
        _logger.LogInformation(
            "remote-delivery-integration speculation project={Project} job={JobId} sequence={Sequence} disposition={Disposition} gateTimeMs={GateTimeMs} reason={Reason}",
            request.Project, request.JobId, sequence, disposition, gate?.DurationMs, reason);
        IntegrationLaneEvents.Append(request.JobFolderPath, request.Project, request.JobId, "speculative-gate-settled",
            sequence: sequence, outcome: disposition, reason: reason, durationMs: gate?.DurationMs, receipt: sha);
    }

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
