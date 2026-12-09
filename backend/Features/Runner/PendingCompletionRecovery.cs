using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>AGT-4790: what a pending-completion recovery did.</summary>
public enum PendingCompletionRecoveryAction
{
    /// <summary>The terminal attempt's completion receipt was recorded from server evidence.</summary>
    Settle,
    /// <summary>A never-terminal attempt whose lease expired was closed without a result.</summary>
    Abandon,
    /// <summary>The evidence does not agree; nothing changed.</summary>
    Refuse,
}

/// <summary>Stable refusal and outcome codes of a pending-completion recovery.</summary>
public static class PendingCompletionRecoveryCodes
{
    public const string Settled = "settled";
    public const string Abandoned = "abandoned";
    public const string NotFound = "not-found";
    public const string NotPending = "not-pending";
    public const string NotCurrent = "not-current";
    public const string PendingTooRecent = "pending-too-recent";
    public const string LeaseLive = "lease-live";
    public const string NotTerminal = "not-terminal";
    public const string ResultMissing = "result-missing";
    public const string EnvelopeMissing = "envelope-missing";
    public const string EnvelopeMismatch = "envelope-mismatch";
    public const string ResultRefMissing = "result-ref-missing";
    public const string ResultRefMismatch = "result-ref-mismatch";
    public const string ResultRefUnverified = "result-ref-unverified";
    public const string ReasonRequired = "reason-required";
    public const string CardNotFound = "card-not-found";
}

/// <summary>
/// What the server observed on the target repository for the attempt's
/// immutable result ref. <see cref="Ref"/> and <see cref="ExpectedSha"/> name
/// the facts that were checked, so the authority can refuse an observation of
/// facts that are no longer the attempt's.
/// </summary>
public sealed record ResultRefObservation(
    DeliveryVerificationStatus Status,
    string? Ref,
    string? ExpectedSha,
    string? ResolvedSha,
    string? Message)
{
    /// <summary>The attempt carries no immutable result ref, so nothing was checked.</summary>
    public static readonly ResultRefObservation NotRequired =
        new(DeliveryVerificationStatus.NotVerifiable, null, null, null, "No immutable result ref to check.");
}

public sealed record PendingCompletionRecoveryDecision(
    PendingCompletionRecoveryAction Action,
    string Code,
    string Message);

public sealed record PendingCompletionRecoveryResult(
    PendingCompletionRecoveryAction Action,
    string Code,
    string Message,
    RunAttemptDto? RunAttempt = null,
    RemoteRunCompletionResponse? Receipt = null,
    string? ReviewSubject = null)
{
    public bool Recovered => Action is PendingCompletionRecoveryAction.Settle or PendingCompletionRecoveryAction.Abandon;
}

/// <summary>
/// AGT-4790: when a pending completion may be settled from the evidence the
/// server holds. A completion the server never acknowledged keeps its attempt
/// current and refuses every new lease (AGT-4774). The recovery never changes
/// a run's result: a terminal attempt keeps its outcome, result SHA and
/// envelope and only gains its receipt; an attempt that never became terminal
/// is closed without a result. It refuses whenever the facts disagree.
/// </summary>
public static class PendingCompletionRecoveryPolicy
{
    /// <summary>A completion normally settles within seconds; this is far longer than normal.</summary>
    public const int DefaultThresholdMinutes = 30;
    public const string ThresholdKey = "Runner:CompletionPendingThresholdMinutes";
    public const string AbandonedOutcome = "completion-abandoned";

    public static TimeSpan Threshold(IConfiguration configuration)
        => TimeSpan.FromMinutes(Math.Clamp(
            configuration.GetValue<int?>(ThresholdKey) ?? DefaultThresholdMinutes, 1, 24 * 60));

    /// <summary>
    /// When the completion became pending. Records written before AGT-4774
    /// have no timestamp and fall back to the settle time or the last heartbeat.
    /// </summary>
    public static DateTime PendingSince(RunAttemptDto run)
        => run.CompletionPendingSince ?? run.TerminalAt ?? run.Lease?.LastHeartbeat ?? run.CreatedAt;

    public static bool IsOverdue(RunAttemptDto run, DateTime now, TimeSpan threshold)
        => run.CompletionPending && now - PendingSince(run) >= threshold;

    public static PendingCompletionRecoveryDecision Decide(
        RunAttemptDto run,
        bool isCurrent,
        DateTime now,
        TimeSpan minimumPendingAge,
        ResultRefObservation remote)
    {
        if (!run.CompletionPending)
            return Refuse(PendingCompletionRecoveryCodes.NotPending,
                $"Run {run.AttemptId} has no pending completion.");
        if (!isCurrent)
            return Refuse(PendingCompletionRecoveryCodes.NotCurrent,
                $"Run {run.AttemptId} is no longer the current attempt of {run.TaskKey}.");
        var since = PendingSince(run);
        if (now - since < minimumPendingAge)
            return Refuse(PendingCompletionRecoveryCodes.PendingTooRecent,
                $"Run {run.AttemptId} has been pending since {since:O}; recovery opens after "
                + $"{minimumPendingAge.TotalMinutes:0} minutes, while the runner may still deliver.");

        if (run.State == AttemptLifecycleState.Leased)
        {
            // The runner announced finalization and never delivered. Only an
            // expired lease, expired for as long as the threshold, proves that
            // no runner still holds the delivery.
            if (run.Lease is not { } lease || now - lease.ExpiresAt < minimumPendingAge)
                return Refuse(PendingCompletionRecoveryCodes.LeaseLive,
                    $"Run {run.AttemptId} is leased until {run.Lease?.ExpiresAt:O}; its runner may still deliver the completion.");
            return new(PendingCompletionRecoveryAction.Abandon, PendingCompletionRecoveryCodes.Abandoned,
                $"Run {run.AttemptId} never became terminal and its lease expired at {lease.ExpiresAt:O}. "
                + "It is closed without a result; a new claim may start.");
        }
        if (run.State is not (AttemptLifecycleState.Completed or AttemptLifecycleState.Failed
            or AttemptLifecycleState.Cancelled))
            return Refuse(PendingCompletionRecoveryCodes.NotTerminal,
                $"Run {run.AttemptId} is {run.State}; only a terminal or an expired leased attempt can be recovered.");

        var successful = run.State == AttemptLifecycleState.Completed
                         && run.TerminalOutcome is ("done" or "noop");
        if (successful && !ReviewSubjectStore.IsValidResultSha(run.ResultSha))
            return Refuse(PendingCompletionRecoveryCodes.ResultMissing,
                $"Run {run.AttemptId} completed {run.TerminalOutcome} without a full result SHA.");
        if (run.ResultEnvelope is not { } envelope)
        {
            return successful
                ? Refuse(PendingCompletionRecoveryCodes.EnvelopeMissing,
                    $"Run {run.AttemptId} completed without an immutable result envelope; there is no pushed result to check.")
                : Settle(run);
        }
        if (EnvelopeMismatch(run, envelope) is { } mismatch)
            return Refuse(PendingCompletionRecoveryCodes.EnvelopeMismatch, mismatch);
        if (!string.Equals(remote.Ref, envelope.ImmutableRemoteRef, StringComparison.Ordinal)
            || !string.Equals(remote.ExpectedSha, run.ResultSha, StringComparison.OrdinalIgnoreCase))
            return Refuse(PendingCompletionRecoveryCodes.ResultRefUnverified,
                $"The repository check did not cover result ref {envelope.ImmutableRemoteRef} at {run.ResultSha}.");
        return remote.Status switch
        {
            // An immutable result ref never moves, so only its exact tip proves the result.
            DeliveryVerificationStatus.Verified => Settle(run),
            DeliveryVerificationStatus.RefMissing => Refuse(PendingCompletionRecoveryCodes.ResultRefMissing,
                $"Result ref {envelope.ImmutableRemoteRef} is missing on the target repository: {remote.Message}"),
            DeliveryVerificationStatus.ShaMismatch or DeliveryVerificationStatus.VerifiedContained
                or DeliveryVerificationStatus.CommitMissing => Refuse(PendingCompletionRecoveryCodes.ResultRefMismatch,
                $"Result ref {envelope.ImmutableRemoteRef} resolves to {remote.ResolvedSha ?? "nothing"}, not {run.ResultSha}."),
            _ => Refuse(PendingCompletionRecoveryCodes.ResultRefUnverified,
                $"Result ref {envelope.ImmutableRemoteRef} could not be checked: {remote.Message}"),
        };
    }

    private static string? EnvelopeMismatch(RunAttemptDto run, ImmutableResultEnvelope envelope)
    {
        if (!string.Equals(envelope.SourceRunAttemptId, run.AttemptId, StringComparison.Ordinal)
            || !string.Equals(envelope.RepositoryId, run.RepositoryId, StringComparison.Ordinal)
            || !string.Equals(envelope.ResultSha, run.ResultSha, StringComparison.OrdinalIgnoreCase))
            return $"The result envelope of run {run.AttemptId} names another attempt, repository or result.";
        if (string.IsNullOrWhiteSpace(envelope.ImmutableRemoteRef))
            return $"The result envelope of run {run.AttemptId} has no immutable result ref.";
        string digest;
        try
        {
            ResultEnvelopeDigest.Validate(envelope);
            digest = ResultEnvelopeDigest.Compute(envelope);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            return $"The result envelope of run {run.AttemptId} is invalid: {exception.Message}";
        }
        return string.Equals(digest, run.ResultEnvelopeDigest, StringComparison.Ordinal)
            ? null
            : $"The result envelope of run {run.AttemptId} does not match its recorded digest.";
    }

    private static PendingCompletionRecoveryDecision Settle(RunAttemptDto run)
        => new(PendingCompletionRecoveryAction.Settle, PendingCompletionRecoveryCodes.Settled,
            $"Run {run.AttemptId} is {run.State} with outcome {run.TerminalOutcome}"
            + (run.ResultSha is null ? "." : $" and result {run.ResultSha}.")
            + " Its completion receipt is recorded from server evidence.");

    private static PendingCompletionRecoveryDecision Refuse(string code, string message)
        => new(PendingCompletionRecoveryAction.Refuse, code, message);
}

/// <summary>
/// AGT-4790: settles a pending completion that the server never acknowledged,
/// from the evidence it already holds. Two callers share it: an operator
/// action for an attempt pending longer than the threshold, and a runner
/// completion replay that matches the recorded settlement after the card has
/// left Progress. Neither moves the card or changes the run's result.
/// </summary>
public sealed class PendingCompletionRecoveryService
{
    public const string OperatorSource = "operator";
    public const string RunnerReplaySource = "runner-replay";

    private readonly AttemptAuthorityService _authority;
    private readonly TaskScannerService _scanner;
    private readonly TimelineLog _timeline;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PendingCompletionRecoveryService> _logger;
    private readonly Func<TaskInfo, string, string, DeliveryVerificationResult> _verifyResultRef;

    public PendingCompletionRecoveryService(
        AttemptAuthorityService authority,
        TaskScannerService scanner,
        TimelineLog timeline,
        GitService git,
        IConfiguration configuration,
        ILogger<PendingCompletionRecoveryService> logger)
        : this(authority, scanner, timeline, configuration, logger,
            (task, gitRef, sha) => git.VerifyDeliveredCommit(
                git.ResolveRepoRootForWatchPath(task.WatchPath), gitRef, sha))
    {
    }

    internal PendingCompletionRecoveryService(
        AttemptAuthorityService authority,
        TaskScannerService scanner,
        TimelineLog timeline,
        IConfiguration configuration,
        ILogger<PendingCompletionRecoveryService> logger,
        Func<TaskInfo, string, string, DeliveryVerificationResult> verifyResultRef)
    {
        _authority = authority;
        _scanner = scanner;
        _timeline = timeline;
        _configuration = configuration;
        _logger = logger;
        _verifyResultRef = verifyResultRef;
    }

    public TimeSpan Threshold => PendingCompletionRecoveryPolicy.Threshold(_configuration);

    /// <summary>The operator action: requires the threshold and a written reason.</summary>
    public PendingCompletionRecoveryResult RecoverForOperator(string attemptId, string actor, string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return Refused(PendingCompletionRecoveryCodes.ReasonRequired,
                "A reason is required to recover a pending completion.");
        return Recover(attemptId, actor, reason.Trim(), OperatorSource, Threshold, task: null);
    }

    /// <summary>
    /// A runner replay of a completion the authority recognized as its recorded
    /// settlement. The runner is the source, so no waiting threshold applies.
    /// </summary>
    public PendingCompletionRecoveryResult RecoverRunnerReplay(TaskInfo task, string attemptId, string runnerId)
        => Recover(attemptId, runnerId, "The runner replayed the completion the server never acknowledged.",
            RunnerReplaySource, TimeSpan.Zero, task);

    private PendingCompletionRecoveryResult Recover(string attemptId, string actor, string reason, string source,
        TimeSpan minimumPendingAge, TaskInfo? task)
    {
        var run = _authority.GetRun(attemptId);
        if (run is null)
            return Refused(PendingCompletionRecoveryCodes.NotFound, $"Run {attemptId} was not found.");
        task ??= FindCard(run.TaskKey);
        if (task is null)
            return Refused(PendingCompletionRecoveryCodes.CardNotFound,
                $"No card holds task {run.TaskKey}.", run);

        // The repository check runs outside the authority lock; the authority
        // refuses an observation of facts that are no longer the attempt's.
        var remote = Observe(task, run);
        var lane = task.State;
        var review = _authority.GetTaskProjection(run.TaskKey).CurrentReviewAttempt;
        var result = _authority.RecoverPendingCompletion(attemptId, minimumPendingAge, remote, settled =>
        {
            var reviewed = review is not null && review.SourceRunAttemptId == settled.AttemptId;
            return new RemoteRunCompletionResponse(
                settled.TaskKey,
                settled.TerminalOutcome ?? string.Empty,
                lane,
                $"Completion recovered by {actor} ({source}): {reason}",
                RunAttemptId: settled.AttemptId,
                ReviewAttemptId: reviewed ? review!.AttemptId : null,
                ReviewSubjectId: reviewed ? review!.Subject.SubjectId : null);
        }, PendingCompletionRecoveryPolicy.AbandonedOutcome, $"{actor}: {reason}");
        if (!result.Recovered)
        {
            _logger.LogWarning(
                "pending-completion-recovery-refused task={TaskKey} attempt={AttemptId} source={Source} code={Code} reason={Reason}",
                run.TaskKey, attemptId, source, result.Code, result.Message);
            return result;
        }

        var subject = result.Action == PendingCompletionRecoveryAction.Settle
            ? RestoreReviewSubject(task, result.RunAttempt!)
            : "not-applicable";
        result = result with { ReviewSubject = subject };
        var pendingSince = PendingCompletionRecoveryPolicy.PendingSince(run);
        var details = new Dictionary<string, string>
        {
            ["attemptId"] = attemptId,
            ["action"] = result.Code,
            ["source"] = source,
            ["pendingSince"] = pendingSince.ToUniversalTime().ToString("O"),
            ["lane"] = lane,
            ["reviewSubject"] = subject,
            ["reason"] = reason,
        };
        if (result.RunAttempt?.TerminalOutcome is { } outcome) details["outcome"] = outcome;
        if (result.RunAttempt?.ResultSha is { } resultSha) details["resultSha"] = resultSha;
        if (result.RunAttempt?.ResultEnvelope?.ImmutableRemoteRef is { } resultRef) details["resultRef"] = resultRef;
        var summary = result.Action == PendingCompletionRecoveryAction.Settle
            ? $"Completion of run {attemptId} recovered from server evidence; pending since {pendingSince.ToUniversalTime():O}. "
              + $"The card stays in {lane}."
            : $"Run {attemptId} never delivered its completion and was closed without a result; pending since "
              + $"{pendingSince.ToUniversalTime():O}. A new claim may start.";
        if (!_timeline.Append(task.FolderPath, TimelineEventKinds.RunCompletionRecovered, actor, summary,
                attemptId, details: details))
            _logger.LogWarning("pending-completion-recovery-timeline-failed task={TaskKey} attempt={AttemptId}",
                run.TaskKey, attemptId);
        _logger.LogInformation(
            "pending-completion-recovered task={TaskKey} attempt={AttemptId} source={Source} action={Action} lane={Lane} reviewSubject={ReviewSubject}",
            run.TaskKey, attemptId, source, result.Code, lane, subject);
        _scanner.InvalidateCache();
        return result;
    }

    private ResultRefObservation Observe(TaskInfo task, RunAttemptDto run)
    {
        if (run.ResultEnvelope?.ImmutableRemoteRef is not { Length: > 0 } resultRef
            || !ReviewSubjectStore.IsValidResultSha(run.ResultSha)
            || run.State is not (AttemptLifecycleState.Completed or AttemptLifecycleState.Failed
                or AttemptLifecycleState.Cancelled)
            || !run.CompletionPending)
            return ResultRefObservation.NotRequired;
        try
        {
            var verified = _verifyResultRef(task, resultRef, run.ResultSha!);
            return new ResultRefObservation(verified.Status, resultRef, run.ResultSha, verified.ResolvedRefSha,
                verified.Message);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "pending-completion-result-ref-check-failed task={TaskKey} attempt={AttemptId}",
                run.TaskKey, run.AttemptId);
            return new ResultRefObservation(DeliveryVerificationStatus.NotVerifiable, resultRef, run.ResultSha,
                null, exception.Message);
        }
    }

    /// <summary>
    /// The completion's last durable write is the folder review subject that
    /// review and integration read. It is restored only when no subject exists,
    /// a review of exactly this result exists, and the card is not opening a
    /// new attempt. An existing subject is never replaced.
    /// </summary>
    private string RestoreReviewSubject(TaskInfo task, RunAttemptDto run)
    {
        if (run is not { State: AttemptLifecycleState.Completed, ResultEnvelope: { } envelope, ResultSha: { } resultSha })
            return "not-applicable";
        if (task.State is TaskStates.Ready or TaskStates.Progress)
            return "not-restored: the card is opening a new attempt";
        var existing = ReviewSubjectStore.Read(task.FolderPath);
        if (existing is not null)
            return existing.RunAttemptId == run.AttemptId
                   && string.Equals(existing.ResultSha, resultSha, StringComparison.OrdinalIgnoreCase)
                ? "present"
                : $"not-restored: the card holds the subject of run {existing.RunAttemptId}";
        var review = _authority.GetTaskProjection(run.TaskKey).CurrentReviewAttempt;
        if (review is null || review.SourceRunAttemptId != run.AttemptId
            || !string.Equals(review.Subject.ExpectedResultSha, resultSha, StringComparison.OrdinalIgnoreCase))
            return "not-restored: no review of this result";
        try
        {
            ReviewSubjectStore.Write(task.FolderPath, new ReviewSubjectRecord
            {
                TaskKey = run.TaskKey,
                RunAttemptId = run.AttemptId,
                Project = task.ProjectName,
                Repository = envelope.RepositoryUrl ?? review.Subject.RepositoryUrl ?? string.Empty,
                ResultSha = resultSha,
                BaseSha = envelope.BaseSha,
                AttemptChainId = run.Lease?.LeaseId ?? run.AttemptId,
                Executor = run.Lease?.ExecutorId ?? "authority-recovery",
                LeaseId = run.Lease?.LeaseId ?? run.AttemptId,
                FencingToken = run.LastFence,
                ImmutableResultRef = envelope.ImmutableRemoteRef,
                ResultRef = review.Subject.ResultRef ?? envelope.ImmutableRemoteRef,
                IntegrationBranch = task.IntegrationBranch,
                CompletedAtUtc = run.TerminalAt ?? DateTimeOffset.UtcNow,
            });
            return "restored";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(exception, "pending-completion-review-subject-failed task={TaskKey} attempt={AttemptId}",
                run.TaskKey, run.AttemptId);
            return "not-restored: " + exception.Message;
        }
    }

    private TaskInfo? FindCard(string taskKey)
        => _scanner.ScanAllJobs().FirstOrDefault(card =>
            string.Equals(card.TaskKey, taskKey, StringComparison.OrdinalIgnoreCase)
            || string.Equals(card.Key, taskKey, StringComparison.OrdinalIgnoreCase)
            || string.Equals(card.Id, taskKey, StringComparison.OrdinalIgnoreCase));

    private static PendingCompletionRecoveryResult Refused(string code, string message, RunAttemptDto? run = null)
        => new(PendingCompletionRecoveryAction.Refuse, code, message, run);
}
