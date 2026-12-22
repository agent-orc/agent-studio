using AgentStudio.Git;
using AgentStudio.Bus;

namespace AgentStudio.Integration;

/// <summary>
/// Durable compatibility safety net for an acceptance integration transaction
/// written by an older backend process. New acceptance requests never create
/// the integrating phase. A restart before a legacy volatile queue drains may
/// resume that transaction and move the task to Completed only after successful
/// integration. Legacy Completed cards and remote <c>no-branch</c> outcomes
/// remain recoverable.
/// </summary>
public sealed class AcceptedIntegrationBackstopHostedService : BackgroundService
{
    private readonly TaskScannerService _scanner;
    private readonly ProjectSettingsService _settings;
    private readonly MergeIntoDevelopRunner _runner;
    private readonly TaskIntegrationStatusService _integrationStatus;
    private readonly TaskMutationService _mutations;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AcceptedIntegrationBackstopHostedService> _logger;
    private readonly TaskTransitionService? _transitions;
    private readonly TimelineLog? _timeline;
    private readonly PipelineExecutionLog? _pipelineLog;
    private readonly HistoricalIntegrationVerificationSweep? _historicalSweep;
    private readonly AcceptedIntegrationInventorySweep? _historicalInventory;
    private readonly GitService? _git;
    private readonly AgentMessageBusBridge? _bus;
    private readonly IIntegrationLaneStallAlarm? _checkoutAlarm;
    private readonly TaskStateMachine? _states;
    private const string CheckoutRecoveryEvidence =
        "Restored the earlier acceptance after the 2026-12-22 server checkout damage was repaired.";
    private readonly object _alertGate = new();
    private readonly AcceptedIntegrationAlertLogState _alertLog = new();
    private AcceptedIntegrationAlertSnapshot _currentAlert = new()
    {
        ObservedAt = DateTime.UtcNow,
        ThresholdMinutes = 30,
    };

    public AcceptedIntegrationBackstopHostedService(
        TaskScannerService scanner,
        ProjectSettingsService settings,
        MergeIntoDevelopRunner runner,
        TaskIntegrationStatusService integrationStatus,
        TaskMutationService mutations,
        IConfiguration configuration,
        ILogger<AcceptedIntegrationBackstopHostedService> logger,
        TaskTransitionService? transitions = null,
        TimelineLog? timeline = null,
        PipelineExecutionLog? pipelineLog = null,
        HistoricalIntegrationVerificationSweep? historicalSweep = null,
        AcceptedIntegrationInventorySweep? historicalInventory = null,
        GitService? git = null,
        AgentMessageBusBridge? bus = null,
        IIntegrationLaneStallAlarm? checkoutAlarm = null,
        TaskStateMachine? states = null)
    {
        _scanner = scanner;
        _settings = settings;
        _runner = runner;
        _integrationStatus = integrationStatus;
        _mutations = mutations;
        _configuration = configuration;
        _logger = logger;
        _transitions = transitions;
        _timeline = timeline;
        _pipelineLog = pipelineLog;
        _historicalSweep = historicalSweep;
        _historicalInventory = historicalInventory;
        _git = git;
        _bus = bus;
        _checkoutAlarm = checkoutAlarm;
        _states = states;
    }

    public AcceptedIntegrationAlertSnapshot CurrentAlert
    {
        get { lock (_alertGate) return _currentAlert; }
    }

    public int RunOnce()
    {
        // AGT-2480: the automation scanner excludes fixture cards. Keep the
        // acceptedJobs name from AGT-2428 because it describes the recovery set.
        var scanned = _scanner.ScanAllAutomationJobsWithArchive();
        var damaged = CheckServerCheckouts();
        var restored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in scanned.Where(job => !damaged.Contains(job.ProjectName)))
            if (RestoreCheckoutIncidentAcceptance(job)) restored.Add(job.TaskKey);
        ClearPromotionPhases(scanned);
        var acceptedJobs = scanned
            .Where(job => !damaged.Contains(job.ProjectName) && !restored.Contains(job.TaskKey))
            .Where(AcceptedIntegrationBackstopPolicy.IsRecoveryCandidate)
            .OrderBy(job => job.ProjectName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(DeliveryOrder)
            .ThenBy(job => job.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var statusByKey = _integrationStatus.BuildLookup(acceptedJobs);
        var attemptOutcomes = new List<MergeIntoIntegrationOutcome>();
        foreach (var job in acceptedJobs)
        {
            var attemptRecorded = false;
            try
            {
                var branch = _settings.Get(job.ProjectName).IntegrationBranch;
                if (HasRestoredCheckoutAcceptance(job, branch) ||
                    AcceptedIntegrationPublishedDeliveryGuard.HasPublishedCurrentAcceptance(job, branch, _git, polling: true))
                    continue;
                if (AcceptedIntegrationPublishedDeliveryGuard.CarriesNetChangePublication(job, branch, _git))
                {
                    _logger.LogDebug(
                        "accepted-integration-backstop skips {JobId}: {Branch} carries its delivery as a net-change publication",
                        job.Id, branch);
                    continue;
                }
                var lost = AcceptedIntegrationPublishedDeliveryGuard.LostOperatorAcceptance(job, branch, _git, polling: true);
                if (lost is not null)
                {
                    ReturnTransactionalAcceptToReview(job, "PublishedContainmentLost", lost, null);
                    continue;
                }
                statusByKey.TryGetValue(job.TaskKey, out var status);
                var decision = _integrationStatus.ResolveAcceptedIntegrationRecovery(
                    job, status, _timeline is null ? null : () => _timeline.ReadAll(job.FolderPath));
                if (decision.Action == AcceptedIntegrationRecoveryAction.Ignore)
                    continue;
                if (decision.Action == AcceptedIntegrationRecoveryAction.AwaitBranchChange)
                {
                    NoteAwaitingBranchChange(job, status?.Verification, decision.Reason);
                    continue;
                }
                if (decision.Action == AcceptedIntegrationRecoveryAction.RecordAcceptanceWithoutRunAttempt)
                {
                    RecordAcceptanceWithoutRunAttempt(job, status);
                    ClearPendingTag(job);
                    continue;
                }
                if (decision.Action == AcceptedIntegrationRecoveryAction.Finalize)
                {
                    FinalizeTransactionalAccept(job);
                    ClearPendingTag(job);
                    continue;
                }
                if (decision.Action == AcceptedIntegrationRecoveryAction.ReturnToReview)
                {
                    ReturnTransactionalAcceptToReview(
                        job,
                        NormalizeOutcome(decision.LastMergeAttempt?.Verdict) ?? "IntegrationFailed",
                        decision.LastMergeAttempt?.Reason ?? decision.LastMergeAttempt?.VerdictSummary,
                        decision.LastMergeAttempt?.FailureCode);
                    continue;
                }

                var settings = _settings.Get(job.ProjectName);
                var result = _runner.Run(
                    job.ProjectName,
                    job.Id,
                    job.FolderPath,
                    job.WatchPath,
                    settings.IntegrationBranch,
                    settings.IntegrationStrategy,
                    PipelineTypes.Resolve(job));
                attemptOutcomes.Add(result.Outcome);
                attemptRecorded = true;
                // AGT-3103: a no-op integration without gate evidence stays
                // integrated-unverified; the backstop never completes it.
                if (result.Outcome.IsSuccessfulIntegration() && !result.VerificationPending)
                {
                    FinalizeTransactionalAccept(job);
                    ClearPendingTag(job);
                }
                else if (result.VerificationPending
                         || !AcceptedIntegrationPublishedDeliveryGuard.KeepCompleted(
                             job, branch, AcceptedIntegrationFailureCodes.For(result), _git, _bus, _logger,
                             recoveryMerge: true))
                {
                    ReturnTransactionalAcceptToReview(
                        job,
                        result.VerificationPending
                            ? MergeIntoDevelopRunner.IntegrationUnverifiedFailureCode
                            : result.Outcome.ToString(),
                        result.Error,
                        AcceptedIntegrationFailureCodes.For(result));
                }
            }
            catch (Exception ex)
            {
                if (!attemptRecorded)
                    attemptOutcomes.Add(MergeIntoIntegrationOutcome.Error);
                RecordUnexpectedFailure(job, ex.Message);
                ReturnTransactionalAcceptToReview(
                    job,
                    MergeIntoIntegrationOutcome.Error.ToString(),
                    ex.Message,
                    null);
                _logger.LogError(
                    ex,
                    "accepted-integration-backstop item failed project={Project} job={JobId}",
                    job.ProjectName,
                    job.Id);
            }
        }

        var summary = AcceptedIntegrationBackstopPolicy.Summarize(attemptOutcomes);
        AcceptedIntegrationBackstopTelemetry.LogSweep(_logger, summary);
        try
        {
            RefreshAlert(DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "accepted-integration-alert-refresh-failed");
        }
        return summary.Integrated;
    }

    internal AcceptedIntegrationAlertSnapshot RefreshAlert(DateTime nowUtc)
    {
        var now = nowUtc.ToUniversalTime();
        var thresholdMinutes = Math.Clamp(
            _configuration.GetValue<int?>("Integration:AcceptedAlertThresholdMinutes") ?? 30,
            1,
            24 * 60);
        // The alert is a filesystem invariant, so each interval reads current
        // task.json records rather than relying on the board snapshot cache.
        // This bounds convergence after an external recovery append to one
        // backstop interval even when the watcher misses the write.
        var candidates = _scanner.ScanAllJobsRaw()
            .Where(job => !job.Fixture)
            .Where(IsPotentialAlertLane)
            .OrderBy(job => job.EnteredLaneAt)
            .ThenBy(job => job.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var statusByKey = _integrationStatus.BuildLookup(candidates);
        var policyCandidates = new List<AcceptedIntegrationAlertCandidate>(candidates.Count);

        foreach (var job in candidates)
        {
            statusByKey.TryGetValue(job.TaskKey, out var status);
            var recovery = _integrationStatus.ResolveAcceptedIntegrationRecovery(
                job, status, _timeline is null ? null : () => _timeline.ReadAll(job.FolderPath));
            if (recovery.Action is AcceptedIntegrationRecoveryAction.Ignore
                or AcceptedIntegrationRecoveryAction.RecordAcceptanceWithoutRunAttempt)
                continue;
            var acceptanceRecord = ResolveAcceptanceRecord(job, recovery.LastMergeAttempt);
            var candidate = new AcceptedIntegrationAlertCandidate
            {
                Task = job,
                AcceptedAt = acceptanceRecord.RecordedAt,
                HasIntegrationRecord = acceptanceRecord.Exists,
                HasHistoricalVerification = TaskIntegrationRecordDetector.LatestVerification(job) is not null,
                IntegrationStatus = status?.Status,
                LastOutcome = NormalizeOutcome(recovery.LastMergeAttempt?.Verdict),
                Detail = recovery.LastMergeAttempt?.Reason
                         ?? recovery.LastMergeAttempt?.VerdictSummary
                         ?? status?.Detail,
                AttributedCommitCount = TaskIntegrationStatusService.AttributedCommits(job).Count,
                IntegrationBranch = status?.IntegrationBranch,
            };
            if (AcceptedIntegrationBackstopPolicy.IsAlertCandidate(candidate))
                policyCandidates.Add(candidate);
        }

        var next = AcceptedIntegrationBackstopPolicy.EvaluateAlert(
            now,
            TimeSpan.FromMinutes(thresholdMinutes),
            policyCandidates);
        lock (_alertGate)
        {
            _alertLog.Publish(_logger, _currentAlert, next, now);
            _currentAlert = next;
            return _currentAlert;
        }
    }

    private static bool IsPotentialAlertLane(TaskInfo job)
        => job.State is TaskStates.Completed or TaskStates.Archive;

    private (bool Exists, DateTime RecordedAt) ResolveAcceptanceRecord(
        TaskInfo job,
        PipelineStepExecution? lastMergeAttempt)
    {
        // Only an acceptance-stage start counts as the acceptance record; the
        // integrate-on-delivery start (stage pre-human-review) precedes Human
        // Review and would make a later acceptance look older than it is.
        var integrationStarted = _timeline is null
            ? null
            : TaskIntegrationRecordDetector.LatestAcceptanceStarted(
                _timeline.ReadAll(job.FolderPath));
        if (integrationStarted is not null)
            return (true, integrationStarted.Ts.ToUniversalTime());

        var mergeRecordedAt = lastMergeAttempt?.StartedAt ?? lastMergeAttempt?.CompletedAt;
        if (mergeRecordedAt is { } recordedAt)
            return (true, recordedAt.ToUniversalTime());

        var verification = TaskIntegrationRecordDetector.LatestOperatorVisibleVerification(job);
        return verification is null
            ? (false, default)
            : (true, verification.AcceptedAtUtc?.ToUniversalTime() ?? job.EnteredLaneAt.ToUniversalTime());
    }

    private static string? NormalizeOutcome(string? verdict)
        => verdict?.Trim().ToLowerInvariant() switch
        {
            "merged" => nameof(MergeIntoIntegrationOutcome.Merged),
            "merged-after-rebase" => nameof(MergeIntoIntegrationOutcome.MergedAfterRebase),
            "already-merged" or "already-integrated" => nameof(MergeIntoIntegrationOutcome.AlreadyMerged),
            "no-branch" => nameof(MergeIntoIntegrationOutcome.NoTaskBranch),
            "conflict" => nameof(MergeIntoIntegrationOutcome.Conflict),
            "gate-failed" => nameof(MergeIntoIntegrationOutcome.GateFailed),
            "gate-environment-failure" => nameof(MergeIntoIntegrationOutcome.GateEnvironmentFailure),
            "pushed-for-review" => nameof(MergeIntoIntegrationOutcome.PushedForReview),
            "error" => nameof(MergeIntoIntegrationOutcome.Error),
            null or "" => null,
            _ => verdict,
        };

    /// <summary>
    /// AGT-5338: tells the card once per branch tip that recovery waits for
    /// the branch to advance. The timeline is the durable dedupe, so a
    /// restart neither repeats the gate nor the message.
    /// </summary>
    private void NoteAwaitingBranchChange(TaskInfo job, TaskIntegrationVerification? verification, string reason)
    {
        if (_timeline is null) return;
        var sha = verification?.Sha ?? string.Empty;
        var noted = _timeline.ReadAll(job.FolderPath).Any(evt =>
            evt.Kind == TimelineEventKinds.IntegrationRecoveryAwaitingBranchChange
            && evt.Details?.TryGetValue("sha", out var notedSha) == true
            && string.Equals(notedSha, sha, StringComparison.OrdinalIgnoreCase));
        if (noted) return;
        _logger.LogWarning(
            "accepted-integration-backstop waits for a new branch tip project={Project} job={JobId} sha={Sha} gateVerdict={GateVerdict}",
            job.ProjectName, job.Id, sha, verification?.GateVerdict);
        _timeline.Append(
            job.FolderPath,
            TimelineEventKinds.IntegrationRecoveryAwaitingBranchChange,
            TimelineActors.System,
            reason,
            details: new Dictionary<string, string>
            {
                ["sha"] = sha,
                ["gateVerdict"] = verification?.GateVerdict ?? string.Empty,
            });
    }

    private void RecordUnexpectedFailure(TaskInfo job, string detail)
    {
        var now = DateTime.UtcNow;
        _pipelineLog?.RecordStep(job.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            StartedAt = now,
            CompletedAt = now,
            Verdict = "error",
            VerdictSummary = "Accepted integration recovery failed.",
            Reason = detail,
        });
    }

    private static DateTimeOffset DeliveryOrder(TaskInfo job)
        => ReviewSubjectStore.Read(job.FolderPath)?.CompletedAtUtc
           ?? (job.EnteredLaneAt == default
               ? DateTimeOffset.MaxValue
               : new DateTimeOffset(DateTime.SpecifyKind(job.EnteredLaneAt, DateTimeKind.Utc)));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Run the one-time historical bookkeeping migration before the
        // mutating recovery loop. The initial yield keeps disk and Git work
        // off the host startup path, while the ordering prevents legacy cards
        // from being mistaken for live acceptance transactions.
        await Task.Yield();
        await _scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        CheckServerCheckouts();
        if (_historicalSweep is not null)
        {
            try
            {
                var report = await _historicalSweep.RunOnceAsync(stoppingToken);
                if (!report.Completed)
                {
                    _logger.LogError(
                        "accepted-integration-backstop paused because historical verification had {Failures} write failure(s)",
                        report.WriteFailures);
                    return;
                }
                _historicalInventory?.Run();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "accepted-integration-backstop paused because historical verification failed");
                return;
            }
        }

        var interval = TimeSpan.FromMinutes(Math.Clamp(
            _configuration.GetValue<int?>("Integration:BackstopIntervalMinutes") ?? 15,
            1,
            24 * 60));
        using var timer = new PeriodicTimer(interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                RunOnce();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Accepted integration backstop sweep failed");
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

    /// <summary>
    /// AGT-3621: drops the integration phase a delivery-chain promotion carried
    /// into Human Review, so the card waits for a person instead of reading as an
    /// interrupted acceptance.
    /// </summary>
    private void ClearPromotionPhases(IEnumerable<TaskInfo> jobs)
    {
        foreach (var job in jobs.Where(AcceptedIntegrationBackstopPolicy.CarriesPromotionPhase))
        {
            try
            {
                _mutations.SetJobPhase(job.FolderPath, null);
                _logger.LogInformation(
                    "accepted-integration-backstop cleared promotion phase project={Project} job={JobId}",
                    job.ProjectName,
                    job.Id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "accepted-integration-backstop promotion phase clear failed project={Project} job={JobId}",
                    job.ProjectName,
                    job.Id);
            }
        }
    }

    private void ClearPendingTag(TaskInfo job)
    {
        var tags = (job.Tags ?? [])
            .Where(tag => !IntegrationStatuses.IsPendingTag(tag))
            .ToList();
        if (tags.Count == (job.Tags?.Count ?? 0)) return;
        _mutations.SetJobTags(job.Id, tags, job.WatchPath);
    }

    /// <summary>
    /// AGT-3098 - the operator accepted this integrated delivery without a run
    /// attempt in the current authority epoch. The merge runner would refuse
    /// the earlier-epoch run attempt the review subject names, so the
    /// acceptance itself is recorded as the outcome, once.
    /// </summary>
    private void RecordAcceptanceWithoutRunAttempt(TaskInfo job, TaskIntegrationStatus? status)
    {
        _timeline?.Append(
            job.FolderPath,
            TimelineEventKinds.IntegrationSucceeded,
            TimelineActors.System,
            "Acceptance integration recorded the operator acceptance without a run attempt: the delivery "
            + "was integrated when it was accepted, so no merge replay ran.",
            details: new Dictionary<string, string>
            {
                ["outcome"] = AcceptanceAttemptLineagePolicy.AcceptedWithoutRunAttemptOutcome,
                ["subjectRunAttemptId"] =
                    TaskIntegrationStatusService.CurrentReviewSubject(job)?.RunAttemptId ?? "unknown",
                ["integrationStatus"] = status?.Status ?? "unknown",
                ["integrationBranch"] = status?.IntegrationBranch ?? "unknown",
            });
        _logger.LogInformation(
            "accepted-integration-backstop recorded acceptance without run attempt project={Project} job={JobId}",
            job.ProjectName,
            job.Id);
    }

    private HashSet<string> CheckServerCheckouts()
    {
        var damaged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_git is null) return damaged;
        foreach (var entry in _scanner.GetWatchPaths())
        {
            var root = _git.ResolveRepoRootForWatchPath(entry.Path);
            if (root is null) continue;
            var damage = _git.RepairCheckoutIntegrity(root, observedDamage: detail =>
                _checkoutAlarm?.CheckoutIntegrityObserved(entry.Name, entry.Path, detail, DateTime.UtcNow));
            _checkoutAlarm?.CheckoutIntegrityObserved(entry.Name, entry.Path, damage, DateTime.UtcNow);
            if (damage is not null) damaged.Add(entry.Name);
        }
        return damaged;
    }

    private bool RestoreCheckoutIncidentAcceptance(TaskInfo job)
    {
        if (_git is null || _timeline is null || _states is null ||
            job.State != TaskStates.HumanReview ||
            !string.Equals(job.ProjectName, "Coding Agent Runner", StringComparison.OrdinalIgnoreCase)) return false;
        var acceptance = CheckoutIncidentAcceptance(job, _timeline);
        if (acceptance is null) return false;

        var branch = _settings.Get(job.ProjectName).IntegrationBranch;
        var delivery = CheckoutIncidentDeliverySha(job);
        var root = _git.ResolveRepoRootForWatchPath(job.WatchPath);
        if (root is null || delivery is null ||
            _git.CheckPublishedDelivery(root, branch, delivery) != PublishedDeliveryContainment.Contained) return false;

        var subject = TaskIntegrationStatusService.CurrentReviewSubject(job);
        if (subject is not null && subject.CompletedAtUtc.UtcDateTime > acceptance.Ts.ToUniversalTime()) return false;
        var record = job.IntegrationRecords.LastOrDefault(item =>
            string.Equals(item.SourceSha, delivery, StringComparison.OrdinalIgnoreCase)
            && item.AcceptedAtUtc is not null);
        var latestCommit = job.Commits.Where(TaskCommitSupersession.IsEffectiveDelivery)
            .OrderBy(commit => commit.DeliveryGeneration ?? 0).ThenBy(commit => commit.At).LastOrDefault();
        var claim = new TaskCompletionClaim
        {
            Basis = CompletionClaimBases.IntegratedDelivery,
            Evidence = CheckoutRecoveryEvidence,
            Actor = record?.Actor ?? acceptance.Actor,
            RecordedAtUtc = record?.AcceptedAtUtc ?? acceptance.Ts,
            CommitSha = delivery,
            ResultSha = delivery,
            DeliveryEpoch = subject?.RunAttemptId ?? latestCommit?.RunAttemptId
                ?? latestCommit?.DeliveryGeneration?.ToString() ?? latestCommit?.Sha
                ?? record?.DeliveryEpoch ?? delivery,
            IntegrationBranch = branch,
        };
        var moved = _states.MoveJob(job.Id, TaskStates.Completed, job.WatchPath,
            cause: TimelineActors.System, expectedSourceState: TaskStates.HumanReview,
            reason: claim.Evidence, transitionCause: LaneChangeCauses.Accepted,
            transitionDetail: "server-checkout-damage-repair-2026-12-22",
            expectedSourceEnteredLaneAt: job.EnteredLaneAt,
            expectedSourceTaskJsonWriteTicks: job.TaskJsonWriteTicks,
            checkoutIncidentAcceptance: claim);
        if (moved.Status != MoveJobStatus.Success) return false;
        var completed = _scanner.FindJob(job.Id, job.WatchPath) ?? job;
        TryClearAcceptanceIntegrationStatus(completed);
        ClearPendingTag(completed);
        _logger.LogInformation("Restored checkout incident acceptance {CardKey} to Completed", job.TaskKey);
        return true;
    }

    private bool HasRestoredCheckoutAcceptance(TaskInfo job, string branch)
    {
        if (job.State != TaskStates.Completed || _git is null ||
            job.CompletionClaim is not { Evidence: CheckoutRecoveryEvidence } claim ||
            !IntegrationVerificationProjection.SameBranch(claim.IntegrationBranch, branch) ||
            !ReviewSubjectStore.IsValidResultSha(claim.ResultSha) ||
            !string.Equals(claim.ResultSha, CheckoutIncidentDeliverySha(job), StringComparison.OrdinalIgnoreCase))
            return false;
        var root = _git.ResolveRepoRootForWatchPath(job.WatchPath);
        return root is not null && _git.CheckPublishedDelivery(root, branch, claim.ResultSha!)
            == PublishedDeliveryContainment.Contained;
    }

    internal static string? CheckoutIncidentDeliverySha(TaskInfo job)
        => AcceptedIntegrationPublishedDeliveryGuard.CurrentDeliverySha(job)
            ?? job.Commits.Where(TaskCommitSupersession.IsEffectiveDelivery)
                .OrderBy(commit => commit.DeliveryGeneration ?? 0).ThenBy(commit => commit.At)
                .Select(commit => commit.ResultSha ?? commit.Sha)
                .LastOrDefault();

    internal static TimelineEvent? CheckoutIncidentAcceptance(TaskInfo job, TimelineLog timeline)
    {
        if (job.State != TaskStates.HumanReview ||
            !string.Equals(job.ProjectName, "Coding Agent Runner", StringComparison.OrdinalIgnoreCase)) return null;
        var laneHistory = timeline.ReadLaneHistory(job.FolderPath)
            .Where(item => item.Kind == TimelineEventKinds.LaneChanged).ToArray();
        if (laneHistory.Length < 2) return null;
        var move = laneHistory[^1];
        var acceptance = laneHistory[^2];
        if (move.Details is not { } details ||
            details.GetValueOrDefault("from") != TaskStates.Completed ||
            details.GetValueOrDefault("to") != TaskStates.HumanReview ||
            details.GetValueOrDefault(LaneChangeCauses.DetailKey) != LaneChangeCauses.AcceptanceIntegrationFailed ||
            move.Ts.ToUniversalTime() < new DateTime(2026, 12, 22, 12, 33, 16, DateTimeKind.Utc) ||
            move.Ts.ToUniversalTime() > new DateTime(2026, 12, 22, 12, 35, 39, DateTimeKind.Utc) ||
            details.GetValueOrDefault("reason") is not { } reason ||
            !reason.Contains("diverged from origin", StringComparison.Ordinal) ||
            !reason.Contains("a645c0e", StringComparison.Ordinal) ||
            acceptance.Details?.GetValueOrDefault("to") != TaskStates.Completed) return null;
        return acceptance;
    }

    private void FinalizeTransactionalAccept(TaskInfo job)
    {
        if (job.State != TaskStates.HumanReview || _transitions == null) return;
        var moved = _transitions.MoveAsync(
                job.Id,
                TaskStates.Completed,
                job.WatchPath,
                CancellationToken.None,
                cause: TimelineActors.System,
                reason: "Completed the interrupted operator acceptance after integration succeeded.",
                expectedSourceState: TaskStates.HumanReview,
                suppressIntegrationTrigger: true,
                transitionCause: LaneChangeCauses.Accepted,
                transitionDetail: "acceptance-integration-recovered")
            .GetAwaiter()
            .GetResult();
        if (moved.Status != MoveJobStatus.Success)
        {
            _logger.LogWarning(
                "Backstop integrated {JobId}, but finalizing Completed failed with {Status}: {Message}",
                job.Id,
                moved.Status,
                moved.Message);
            return;
        }

        var completed = _scanner.FindJob(job.Id, job.WatchPath) ?? job;
        _mutations.SetJobPhase(completed.FolderPath, null);
        completed = _scanner.FindJob(job.Id, job.WatchPath) ?? completed;
        TryClearAcceptanceIntegrationStatus(completed);
        _timeline?.Append(
            completed.FolderPath,
            TimelineEventKinds.IntegrationSucceeded,
            TimelineActors.System,
            "The interrupted operator acceptance integrated; task moved to Completed.");
    }

    private void ReturnTransactionalAcceptToReview(
        TaskInfo job,
        string outcome,
        string? detail,
        string? failureCode)
    {
        if (job.State == TaskStates.Completed && _transitions != null)
        {
            var branch = _settings.Get(job.ProjectName).IntegrationBranch;
            if (AcceptedIntegrationPublishedDeliveryGuard.KeepCompleted(job, branch, failureCode, _git, _bus, _logger)) return;
            var moveReason = $"Acceptance integration ended with {outcome}: "
                             + (detail ?? "The delivery was not integrated.");
            var moved = _transitions.MoveAsync(
                    job.Id,
                    TaskStates.HumanReview,
                    job.WatchPath,
                    CancellationToken.None,
                    cause: TimelineActors.System,
                    reason: moveReason,
                    expectedSourceState: TaskStates.Completed,
                    suppressIntegrationTrigger: true,
                    transitionCause: LaneChangeCauses.AcceptanceIntegrationFailed,
                    transitionDetail: outcome)
                .GetAwaiter()
                .GetResult();
            if (moved.Status != MoveJobStatus.Success)
            {
                _logger.LogWarning(
                    "Backstop integration failed for {JobId}, but returning to Human Review failed with {Status}: {Message}",
                    job.Id,
                    moved.Status,
                    moved.Message);
                return;
            }
            job = _scanner.FindJob(job.Id, job.WatchPath) ?? job;
        }

        if (job.State != TaskStates.HumanReview) return;

        _mutations.SetJobPhase(job.FolderPath, null);
        var reviewed = _scanner.FindJob(job.Id, job.WatchPath) ?? job;
        TryWriteAcceptanceIntegrationFailure(reviewed, outcome, detail);
        _timeline?.Append(
            reviewed.FolderPath,
            TimelineEventKinds.IntegrationFailed,
            TimelineActors.System,
            $"Recovered acceptance integration failed ({outcome}); the task remains in Human Review.",
            details: new Dictionary<string, string>
            {
                ["outcome"] = outcome,
                ["detail"] = detail ?? string.Empty,
            });
    }

    private void TryWriteAcceptanceIntegrationFailure(
        TaskInfo job,
        string outcome,
        string? detail)
    {
        try
        {
            AcceptanceIntegrationStatusDocument.WriteFailure(
                job.FolderPath,
                outcome,
                detail,
                _settings.Get(job.ProjectName).IntegrationBranch);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "acceptance-integration-status-write-failed project={Project} job={JobId} outcome={Outcome}",
                job.ProjectName,
                job.Id,
                outcome);
        }
    }

    private void TryClearAcceptanceIntegrationStatus(TaskInfo job)
    {
        try
        {
            AcceptanceIntegrationStatusDocument.Clear(job.FolderPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "acceptance-integration-status-clear-failed project={Project} job={JobId}",
                job.ProjectName,
                job.Id);
        }
    }
}

public static class AcceptedIntegrationBackstopEndpoints
{
    public static void MapAcceptedIntegrationBackstopEndpoints(this WebApplication app)
    {
        app.MapGet("/api/pipeline/accepted-integration-alert", (
            HttpContext context,
            AcceptedIntegrationBackstopHostedService backstop,
            ProjectRegistry projects) =>
        {
            var snapshot = backstop.CurrentAlert;
            if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal human)
                return Results.Ok(snapshot);

            var visibleItems = snapshot.Items
                .Where(item => ProjectAccessAuthorization.Allows(human.User, item.ProjectName, projects))
                .ToList();
            return Results.Ok(snapshot with
            {
                Active = visibleItems.Count > 0,
                StalledTaskCount = visibleItems.Count,
                OldestAcceptedAt = visibleItems.FirstOrDefault()?.AcceptedAt,
                Items = visibleItems,
            });
        });
    }
}
