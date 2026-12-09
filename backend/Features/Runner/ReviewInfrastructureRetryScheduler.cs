using AgentStudio.Git;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Tasks;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>
/// Fires the bounded-backoff infrastructure retries recorded by
/// <see cref="AttemptAuthorityService.ScheduleReviewInfrastructureRetry"/>.
/// <c>/reviews/attempts/{id}/report</c> only decides WHEN a retry is due and
/// writes that decision onto the card; this service is the driver that mints
/// the successor ReviewAttempt once the delay elapses, so a card recovers from
/// a transient host or provider fault (AspectTimeout, ToolUnavailable,
/// BaselineUnavailable, a workspace failure, ...) without an operator having to
/// move the card to get a new attempt (AGT-2841).
/// </summary>
public sealed class ReviewInfrastructureRetryScheduler : BackgroundService
{
    public const int DefaultIntervalSeconds = 15;
    public const int DefaultMissingAttemptTimeoutMinutes = 30;

    private readonly AttemptAuthorityService _authority;
    private readonly ReviewAttemptTaskLifecycleService _lifecycle;
    private readonly TaskScannerService _scanner;
    private readonly AgentStudio.Registry.ProjectRegistry _projects;
    private readonly AgentStudio.Projects.Settings.ProjectSettingsService _settings;
    private readonly RemoteReviewPlanBuilder _remoteReviewPlans;
    private readonly GitService _git;
    private readonly HumanReviewEscalation _escalation;
    private readonly TimelineLog _timeline;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ReviewInfrastructureRetryScheduler> _logger;
    private readonly object _retryGate = new();
    private volatile bool _tickFailed;

    public bool TickFailed => _tickFailed;

    public ReviewInfrastructureRetryScheduler(
        AttemptAuthorityService authority,
        ReviewAttemptTaskLifecycleService lifecycle,
        TaskScannerService scanner,
        AgentStudio.Registry.ProjectRegistry projects,
        AgentStudio.Projects.Settings.ProjectSettingsService settings,
        RemoteReviewPlanBuilder remoteReviewPlans,
        GitService git,
        HumanReviewEscalation escalation,
        TimelineLog timeline,
        IConfiguration configuration,
        ILogger<ReviewInfrastructureRetryScheduler> logger)
    {
        _authority = authority;
        _lifecycle = lifecycle;
        _scanner = scanner;
        _projects = projects;
        _settings = settings;
        _remoteReviewPlans = remoteReviewPlans;
        _git = git;
        _escalation = escalation;
        _timeline = timeline;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>
    /// Fires every currently-due retry once. Returns the number of successor
    /// ReviewAttempts created. Public and synchronous so tests can drive a
    /// single deterministic tick instead of racing the background loop.
    /// </summary>
    public int RunOnce()
    {
        var due = _authority.DueReviewInfrastructureRetries();
        var created = 0;
        var failed = false;
        foreach (var item in due)
        {
            try
            {
                lock (_retryGate)
                {
                    if (FireDue(item)) created++;
                }
            }
            catch (Exception ex)
            {
                failed = true;
                _logger.LogWarning(
                    ex,
                    "review-infrastructure-retry-fire-failed attempt={AttemptId} task={TaskKey}",
                    item.AttemptId,
                    item.TaskKey);
            }
        }
        try
        {
            foreach (var review in _authority.PendingReviewsWithExhaustedPlans())
                if (V1ReviewPlaneEndpoints.FindTask(_scanner, review.TaskKey) is { State: TaskStates.AutoReview } card
                    && _authority.PlanFailure(review.AttemptId) is { RetryAtUtc: null } exhausted)
                    ParkPlanFailure(card, review.AttemptId, exhausted);
            created += RecoverMissingReviewAttempts();
        }
        catch
        {
            _tickFailed = true;
            throw;
        }
        _tickFailed = failed;
        return created;
    }

    /// <summary>
    /// Repairs an Auto Review card whose handoff never produced a canonical
    /// ReviewAttempt. This is deliberately separate from AGT-2841: a terminal
    /// ReviewInfra attempt with a scheduled successor is not "missing" and is
    /// left to the bounded-backoff path above.
    /// </summary>
    private int RecoverMissingReviewAttempts()
    {
        var timeoutMinutes = Math.Clamp(
            _configuration.GetValue<int?>("Runner:ReviewMissingAttemptTimeoutMinutes")
            ?? DefaultMissingAttemptTimeoutMinutes,
            1,
            24 * 60);
        var cutoff = DateTime.UtcNow.AddMinutes(-timeoutMinutes);
        var created = 0;
        foreach (var task in _scanner.ScanAllAutomationJobs()
                     .Where(task => string.Equals(task.State, TaskStates.AutoReview, StringComparison.OrdinalIgnoreCase))
                     .Where(task => task.ParkedBlocker is null)
                     .Where(task => task.EnteredLaneAt != default && task.EnteredLaneAt.ToUniversalTime() <= cutoff))
        {
            var candidateKeys = new[] { task.Key, task.Id, task.TaskKey }
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Select(key => key!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var taskKey = candidateKeys[0];
            var projection = _authority.GetTaskProjection(taskKey);
            foreach (var candidateKey in candidateKeys.Skip(1))
            {
                if (projection.CurrentRunAttempt is not null || projection.CurrentReviewAttempt is not null) break;
                var candidate = _authority.GetTaskProjection(candidateKey!);
                if (candidate.CurrentRunAttempt is null && candidate.CurrentReviewAttempt is null) continue;
                taskKey = candidateKey!;
                projection = candidate;
            }
            // Pending, leased, terminal, and scheduled ReviewInfra attempts all
            // have canonical authority and must not be replaced by this sweep.
            if (projection.CurrentReviewAttempt is not null) continue;
            var run = projection.CurrentRunAttempt;
            if (run is not { State: AttemptLifecycleState.Completed, ResultSha: { Length: > 0 }, ResultEnvelope: not null })
                continue;

            var plan = ScheduledPlan(task, run.AttemptId, () => BuildPlan(task, run.ResultSha));
            if (plan is null) continue;
            var requirementsPath = Path.Combine(task.FolderPath, "prompt.md");
            var requirements = File.Exists(requirementsPath) ? File.ReadAllText(requirementsPath) : task.Id;
            var result = _lifecycle.CreateReviewAttemptInAutoReview(task, new CreateReviewAttemptRequest(
                taskKey,
                run.RepositoryId,
                run.ResultSha,
                run.AttemptId,
                AttemptAuthorityService.Hash(requirements),
                AttemptAuthorityService.Hash("remote-review-policy:v1"),
                run.EvidenceDigests,
                $"missing-review-attempt:{run.AttemptId}",
                RepositoryUrl: run.ResultEnvelope.RepositoryUrl,
                ResultRef: run.ResultEnvelope.ImmutableRemoteRef,
                Plan: plan));
            if (!result.Accepted)
            {
                if (result.Status == AttemptWriteStatus.Invalid)
                    FailedPlan(task, run.AttemptId, result.Message ?? "Invalid review subject or plan.");
                continue;
            }

            created++;
            _logger.LogWarning(
                "review-missing-attempt-recovered task={TaskKey} runAttempt={RunAttemptId} reviewAttempt={ReviewAttemptId} timeoutMinutes={TimeoutMinutes}",
                taskKey, run.AttemptId, result.AttemptId, timeoutMinutes);
        }
        return created;
    }

    private bool FireDue(ReviewInfrastructureRetryDue item)
    {
        var review = _authority.GetReview(item.AttemptId);
        if (review is null || !_authority.HasScheduledReviewInfrastructureRetry(item.AttemptId)) return false;

        var task = V1ReviewPlaneEndpoints.FindTask(_scanner, review.TaskKey);
        if (task is null)
        {
            // The card is gone (archived or deleted) before the retry came
            // due. The schedule is moot, not failed - abandon it instead of
            // spinning on it forever.
            _authority.ClearScheduledReviewInfrastructureRetry(item.AttemptId);
            _logger.LogWarning(
                "review-infrastructure-retry-dropped attempt={AttemptId} task={TaskKey} reason=card-not-found "
                + "retryNumber={RetryNumber}/{RetryBudget}",
                item.AttemptId, item.TaskKey, item.RetryNumber, item.RetryBudget);
            return false;
        }
        if (!string.Equals(task.State, TaskStates.AutoReview, StringComparison.OrdinalIgnoreCase))
        {
            // The card left Auto Review (an operator moved it, or it was
            // resolved some other way) before the retry came due. AGT-3691:
            // say so on the card, a silent clear hid a lost review.
            _authority.ClearScheduledReviewInfrastructureRetry(item.AttemptId);
            Dropped(item, task, "card-left-auto-review",
                $"the card is in {task.State}, not Auto Review", ("lane", task.State));
            return false;
        }
        if (!_authority.IsReviewedDeliveryCurrent(item.AttemptId))
        {
            _authority.ClearScheduledReviewInfrastructureRetry(item.AttemptId);
            Dropped(item, task, "delivery-superseded", "a newer delivery owns review");
            return false;
        }

        // AGT-W57: a card parked behind an open cause breaker gets no
        // successor here; the breaker releases it when the cause closes.
        var causeWait = CauseWaitMarker.TryRead(task.FolderPath, _logger);
        if (causeWait is { Probe: false })
        {
            if (review.PlanReaderHold is not null) return false;
            _authority.ClearScheduledReviewInfrastructureRetry(item.AttemptId);
            Dropped(item, task, "cause-breaker-wait",
                $"the card waits for {causeWait.CauseKey}, the cause breaker releases it",
                ("causeKey", causeWait.CauseKey), ("fingerprint", causeWait.Fingerprint));
            return false;
        }

        Contract.ReviewPlanDto? plan;
        try
        {
            plan = ScheduledPlan(task, item.AttemptId, () => BuildPlan(review, task), holdable: true);
        }
        catch (ReviewPlanReaderIncompatibleException failure)
        {
            _authority.HoldReviewPlan(review, failure);
            return false;
        }
        catch (ReviewPlanInputUnconfirmedException)
        {
            // The compatibility check lost its input. The existing hold still owns the retry.
            return false;
        }
        if (plan is null) return false;
        var request = SuccessorRequest(review, $"review-infra-retry:{item.AttemptId}", true, plan, scheduledRetry: true);
        var created = _lifecycle.CreateReviewAttemptInAutoReview(task, request);

        if (created is null) return false;
        if (!created.Accepted)
        {
            if (created.Status == AttemptWriteStatus.Superseded) return false;
            if (created.Status == AttemptWriteStatus.Invalid)
                FailedPlan(task, item.AttemptId, created.Message ?? "Invalid successor plan.");
            _logger.LogWarning(
                "review-infrastructure-retry-create-refused attempt={AttemptId} task={TaskKey} status={Status} message={Message}",
                item.AttemptId,
                item.TaskKey,
                created.Status,
                created.Message);
            return false;
        }

        _logger.LogInformation(
            "review-infrastructure-retry-fired attempt={AttemptId} successor={SuccessorId} task={TaskKey} "
            + "retryNumber={RetryNumber}/{RetryBudget}",
            item.AttemptId,
            created.AttemptId,
            item.TaskKey,
            item.RetryNumber,
            item.RetryBudget);
        return true;
    }

    private void Dropped(ReviewInfrastructureRetryDue item, TaskInfo task, string reasonCode, string reason,
        params (string Key, string Value)[] extra)
    {
        _logger.LogWarning(
            "review-infrastructure-retry-dropped attempt={AttemptId} task={TaskKey} reason={Reason} "
            + "retryNumber={RetryNumber}/{RetryBudget} detail={Detail}",
            item.AttemptId, item.TaskKey, reasonCode, item.RetryNumber, item.RetryBudget, reason);
        var details = new Dictionary<string, string>
        {
            ["attemptId"] = item.AttemptId,
            ["retryNumber"] = item.RetryNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["retryBudget"] = item.RetryBudget.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["dueAtUtc"] = item.DueAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["reason"] = reasonCode,
        };
        foreach (var (key, value) in extra) details[key] = value;
        _timeline.Append(
            task.FolderPath,
            TimelineEventKinds.ReviewInfrastructureRetryDropped,
            TimelineActors.System,
            $"Review infrastructure retry {item.RetryNumber}/{item.RetryBudget} dropped: {reason}.",
            runId: item.AttemptId,
            details: details);
    }

    /// <summary>
    /// Mints the successor of a terminal ReviewInfra attempt with a plan built
    /// from the CURRENT project settings (AGT-W57 §5 E1). A frozen plan kept
    /// asking for a withdrawn review model for 59 attempts; planning afresh on
    /// every attempt means a corrected setting costs exactly one attempt. The
    /// immutable ReviewSubject identity (result SHA, requirements, policy,
    /// evidence) is unchanged; only the execution plan is renewed.
    /// After a ReviewInfra outcome the fresh plan also names the failed
    /// attempt whose passed verify results the executor may carry over
    /// (<see cref="ReviewVerifyReusePolicy"/>); only commands of this plan that
    /// still match are reused.
    /// </summary>
    public AttemptWriteResult CreateFreshSuccessor(ReviewAttemptDto review, TaskInfo task, string deliveryKey,
        bool linkTerminalReview = true)
    {
        var refusal = new AttemptWriteResult(AttemptWriteStatus.InvalidState, review.AttemptId,
            "The Task Server review plan reader is on hold.");
        try
        {
            return BuildPlan(review, task) is { } plan
                ? _lifecycle.CreateReviewAttemptInAutoReview(task, SuccessorRequest(review, deliveryKey,
                    linkTerminalReview, plan, scheduledRetry: review.PlanReaderHold is not null))
                : refusal;
        }
        catch (ReviewPlanReaderIncompatibleException failure) when (review.PlanReaderHold is not null)
        {
            _authority.HoldReviewPlan(review, failure);
            return refusal;
        }
        catch (ReviewPlanInputUnconfirmedException)
        {
            return refusal;
        }
    }

    internal CreateReviewAttemptRequest PlanFreshSuccessor(ReviewAttemptDto review, TaskInfo task, string deliveryKey,
        bool linkTerminalReview)
        => SuccessorRequest(review, deliveryKey, linkTerminalReview,
            BuildPlan(review, task) ?? throw new ReviewPlanInputUnconfirmedException());

    private Contract.ReviewPlanDto? ScheduledPlan(TaskInfo task, string attemptId, Func<Contract.ReviewPlanDto?> build,
        bool holdable = false)
    {
        if (_authority.DeferredPlanFailure(attemptId) is { } failure)
        {
            if (failure.RetryAtUtc is null) ParkPlanFailure(task, attemptId, failure);
            return null;
        }
        try
        {
            return build();
        }
        // Without an attempt there is no hold to record, so typed failures back off like any other.
        catch (Exception ex) when (!holdable || ex is not (ReviewPlanReaderIncompatibleException or ReviewPlanInputUnconfirmedException))
        {
            _logger.LogWarning(ex, "review-plan-build-failed task={TaskKey} attempt={AttemptId}", task.Id, attemptId);
            FailedPlan(task, attemptId, ex.Message);
            return null;
        }
    }

    private void FailedPlan(TaskInfo task, string attemptId, string reason)
    {
        if (_authority.RecordPlanFailure(attemptId, reason) is { RetryAtUtc: null } failure)
            ParkPlanFailure(task, attemptId, failure);
    }

    internal void ParkPlanFailure(TaskInfo task, string attemptId, ReviewPlanFailure failure)
    {
        var reason = HumanReviewEscalation.FormatReason(ParkedBlockerCatalog.ReviewInfrastructureExhausted,
            HeldPlanFailureSummary(attemptId, failure));
        var parked = _escalation.EscalateAsync(task.Id, task.WatchPath, task.ProjectName,
            ParkedBlockerCatalog.ReviewInfrastructureExhausted, reason, expectedSourceState: TaskStates.AutoReview,
            acquireMoveGuard: () => _authority.TryGuardExhaustedPlan(attemptId, failure))
            .GetAwaiter().GetResult();
        if (parked.Status == MoveJobStatus.Success && _authority.HasScheduledReviewInfrastructureRetry(attemptId))
            _authority.ClearScheduledReviewInfrastructureRetry(attemptId);
    }

    /// <summary>
    /// AGT-4655: the visible cause of a held attempt names the typed stage, so
    /// the card and the operations feed tell a hand-out fault from a plan that
    /// could not be prepared. Failures recorded before the stage existed keep
    /// the original wording.
    /// </summary>
    internal static string HeldPlanFailureSummary(string attemptId, ReviewPlanFailure failure)
        => failure.Stage is not { } stage
            ? $"Review plan for {attemptId} failed {failure.Count} times. {failure.Reason}"
            : $"Review {(stage == ReviewPlanFailure.HandOutStage ? "hand-out" : "plan")} for {attemptId} failed "
              + $"{failure.Count} times and the attempt is held ({stage}). {failure.Reason}";

    /// <summary>Builds the plan for a delivery that has no review attempt yet.</summary>
    private Contract.ReviewPlanDto BuildPlan(TaskInfo task, string resultSha)
    {
        var project = _projects.FindByStorageLocation(task.WatchPath)
                      ?? _projects.FindByIdOrDisplayName(task.ProjectName);
        var integrationRef = V1ReviewPlaneEndpoints.ResolveBaselineBranch(task, project, _settings).IntegrationRef;
        var repositoryPath = _git.ResolveRepoRootForWatchPath(task.WatchPath) ?? project?.RepositoryPath;
        return _remoteReviewPlans.Build(task, repositoryPath, _settings.Get(task.ProjectName), integrationRef, resultSha,
            RemoteReviewPlanBuilder.DeliveryChangedFiles(_git, repositoryPath, integrationRef, resultSha));
    }

    /// <summary>Null while a plan reader hold has no new facts to build from.</summary>
    private Contract.ReviewPlanDto? BuildPlan(ReviewAttemptDto review, TaskInfo task)
    {
        var project = _projects.FindByStorageLocation(task.WatchPath)
                      ?? _projects.FindByIdOrDisplayName(task.ProjectName);
        var taskSettings = _settings.Get(task.ProjectName);
        var integrationRef = V1ReviewPlaneEndpoints
            .ResolveBaselineBranch(task, project, _settings).IntegrationRef;
        var repositoryPath = _git.ResolveRepoRootForWatchPath(task.WatchPath) ?? project?.RepositoryPath;
        if (!_remoteReviewPlans.MayBuild(review.PlanReaderHold, repositoryPath, taskSettings))
            return null;
        return _remoteReviewPlans.BuildForReviewAttempt(
            review,
            task,
            repositoryPath,
            taskSettings,
            integrationRef,
            changedFilesAtTarget: target => RemoteReviewPlanBuilder.DeliveryChangedFiles(
                _git, repositoryPath, target, review.Subject.ExpectedResultSha));
    }

    private static CreateReviewAttemptRequest SuccessorRequest(ReviewAttemptDto review, string deliveryKey,
        bool linkTerminalReview, Contract.ReviewPlanDto plan, bool scheduledRetry = false)
    {
        var reuseSources = ReviewVerifyReusePolicy.SourceAttemptIds(review);
        if (reuseSources.Count > 0)
            plan = plan with { VerifyReuseFromAttemptIds = reuseSources };

        return new CreateReviewAttemptRequest(
            review.TaskKey,
            review.RepositoryId,
            review.Subject.ExpectedResultSha,
            review.SourceRunAttemptId,
            review.Subject.TaskRequirementsHash,
            review.Subject.ReviewPolicyHash,
            review.Subject.EvidenceDigestInputs,
            deliveryKey,
            linkTerminalReview ? review.AttemptId : null,
            review.Subject.RepositoryUrl,
            review.Subject.ResultRef,
            plan)
        {
            ExpectedScheduledRetryAttemptId = scheduledRetry ? review.AttemptId : null,
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        if (!_configuration.GetValue("Runner:ReviewInfrastructureRetry:Enabled", true))
        {
            _logger.LogInformation(
                "ReviewInfrastructureRetryScheduler: disabled via Runner:ReviewInfrastructureRetry:Enabled=false");
            return;
        }

        var intervalSeconds = Math.Clamp(
            _configuration.GetValue<int?>("Runner:ReviewInfrastructureRetry:IntervalSeconds")
            ?? DefaultIntervalSeconds,
            5, 60);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                RunOnce();
            }
            catch (Exception ex)
            {
                _tickFailed = true;
                _logger.LogWarning(ex, "review-infrastructure-retry-scheduler-tick-failed");
            }
        }
    }
}
