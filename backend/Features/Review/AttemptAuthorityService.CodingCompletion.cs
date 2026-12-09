namespace AgentStudio.Review;

public sealed partial class AttemptAuthorityService
{
    /// <summary>Invalidate a live coding attempt after an explicit operator revoke.</summary>
    public bool RevokeRunForOperatorMove(string taskKey, string attemptId, string reason,
        bool abandonSettled = false)
    {
        lock (_gate)
        {
            var run = CurrentRun(taskKey);
            if (run is null || !Same(run.AttemptId, attemptId))
                return false;
            if (abandonSettled && IsSettledCodingRun(run))
            {
                RecordCodingAbandonmentLocked(run, BacklogCompletionReceipt(run.TaskKey, run.AttemptId), reason);
                return true;
            }
            if (run.State != AttemptLifecycleState.Leased) return false;
            var now = _utcNow();
            run.State = AttemptLifecycleState.Superseded;
            run.TerminalAt = now;
            run.TerminalOutcome = "operator-revoked";
            run.TerminalReason = reason;
            run.CompletionPending = false;
            run.CompletionPendingSince = null;
            NextFenceLocked(taskKey);
            PersistLocked(flushJournalDirectory: true);
            return true;
        }
    }

    public AttemptWriteResult SettleRun(SettleRunAttemptRequest request)
        => SettleRun(request, persistCompletionReceipt: null);

    internal AttemptWriteResult SettleRun(SettleRunAttemptRequest request, Func<bool>? persistCompletionReceipt,
        RemoteRunCompletionResponse? abandonmentReceipt = null)
    {
        lock (_gate)
        {
            var existing = FindRun(request.Write.AttemptId);
            var deliveryKey = DeliveryKey("settle", request.Write.IdempotencyKey);
            if (existing is not null && existing.IdempotencyKeys.Contains(deliveryKey))
            {
                var duplicateStatus = !MatchesAttemptEpoch(request.Write.AuthorityEpoch, existing.AuthorityEpoch)
                    ? AttemptWriteStatus.AuthorityEpochMismatch
                    : request.Write.Fence != existing.LastFence
                      || (request.LeaseId is not null && !Same(existing.Lease?.LeaseId, request.LeaseId))
                      || (request.ExecutorId is not null && !Same(existing.Lease?.ExecutorId, request.ExecutorId))
                        ? AttemptWriteStatus.StaleFence
                        : request.ExpectedTaskKey is not null && !Same(existing.TaskKey, request.ExpectedTaskKey)
                            ? AttemptWriteStatus.SubjectMismatch
                            : IsCurrentRun(existing) ? AttemptWriteStatus.Duplicate : AttemptWriteStatus.Superseded;
                return new AttemptWriteResult(duplicateStatus, existing.AttemptId, RunAttempt: ToDto(existing));
            }
            // AGT-4790: before AGT-4774 a trim could drop the settle key of a
            // completion the server never acknowledged, and every replay became
            // a write-authority refusal. A replay that matches the recorded
            // settlement is that same delivery, so it is answered as a duplicate.
            if (existing is not null && IsRecordedSettlementReplay(existing, request))
                return new AttemptWriteResult(AttemptWriteStatus.Duplicate, existing.AttemptId,
                    SettleReplayRecovered, RunAttempt: ToDto(existing));

            var validation = ValidateRunWriteLocked(
                request.Write,
                request.ExecutorId,
                recordIdempotency: false,
                idempotencyScope: "settle",
                leaseId: request.LeaseId,
                expectedTaskKey: request.ExpectedTaskKey,
                allowExpired: request.RequiresCompletionReceipt && existing?.CompletionPending == true);
            // A result already pushed before revocation can be retained as
            // evidence. Match the exact former holder and never restore its
            // lease or authorize delivery.
            if (validation.Status != AttemptWriteStatus.Accepted
                && !(abandonmentReceipt is not null && request.ResultEnvelope is not null
                    && validation.Status == AttemptWriteStatus.Superseded
                    && existing is { TerminalOutcome: "operator-revoked", CompletionReceipt: null, Lease: { } lease }
                    && IsCurrentRun(existing)
                    && request.Write.Fence == existing.LastFence
                    && Same(request.ExpectedTaskKey, existing.TaskKey)
                    && Same(request.LeaseId, lease.LeaseId)
                    && Same(request.ExecutorId, lease.ExecutorId)))
                return validation;
            var run = FindRun(request.Write.AttemptId)!;
            var normalizedOutcome = Normalize(request.Outcome).ToLowerInvariant();
            if (request.RequireResultSha
                && normalizedOutcome is ("done" or "noop")
                && Blank(request.ResultSha))
            {
                return new AttemptWriteResult(
                    AttemptWriteStatus.Invalid,
                    run.AttemptId,
                    "Successful remote completion requires the immutable Result-SHA.",
                    RunAttempt: ToDto(run));
            }
            string? computedDigest = null;
            if (request.ResultEnvelope is not null)
            {
                try
                {
                    AgentStudio.TaskServer.Contracts.ResultEnvelopeDigest.Validate(request.ResultEnvelope);
                }
                catch (Exception exception) when (exception is ArgumentException or FormatException)
                {
                    return new AttemptWriteResult(
                        AttemptWriteStatus.Invalid,
                        run.AttemptId,
                        exception.Message,
                        RunAttempt: ToDto(run));
                }
                computedDigest =
                    AgentStudio.TaskServer.Contracts.ResultEnvelopeDigest.Compute(request.ResultEnvelope);
                if (!Same(request.ResultEnvelope.SourceRunAttemptId, run.AttemptId)
                    || !Same(request.ResultEnvelope.RepositoryId, run.RepositoryId)
                    || !Same(request.ResultEnvelope.ResultSha, request.ResultSha)
                    || (!Blank(request.ResultEnvelopeDigest)
                        && !Same(computedDigest, request.ResultEnvelopeDigest)))
                {
                    return new AttemptWriteResult(
                        AttemptWriteStatus.SubjectMismatch,
                        run.AttemptId,
                        "Immutable result envelope does not match the fenced RunAttempt.",
                        RunAttempt: ToDto(run));
                }
            }

            // Keep the fenced lease retryable until the card receipt is durable.
            // Replaying after a settlement write failure replaces the same receipt.
            if (abandonmentReceipt is null && persistCompletionReceipt?.Invoke() == false)
                return new AttemptWriteResult(
                    AttemptWriteStatus.ReceiptPersistenceFailed, run.AttemptId, RunAttempt: ToDto(run));
            if (request.ResultEnvelope is not null)
            {
                run.ResultEnvelope = request.ResultEnvelope;
                run.ResultEnvelopeDigest = computedDigest;
            }
            run.IdempotencyKeys.Add(deliveryKey);
            run.ResultSha = NormalizeNull(request.ResultSha)?.ToLowerInvariant();
            if (abandonmentReceipt is not null)
            {
                RecordCodingAbandonmentLocked(run, abandonmentReceipt, abandonmentReceipt.Message!);
                return new AttemptWriteResult(AttemptWriteStatus.Accepted, run.AttemptId, RunAttempt: ToDto(run));
            }
            MarkCompletionPending(run, request.RequiresCompletionReceipt, _utcNow());
            run.State = normalizedOutcome is "done" or "noop"
                ? AttemptLifecycleState.Completed
                : normalizedOutcome is "cancelled" or "stopped" ? AttemptLifecycleState.Cancelled : AttemptLifecycleState.Failed;
            run.TerminalAt = _utcNow();
            run.TerminalOutcome = normalizedOutcome;
            run.TerminalReason = NormalizeNull(request.Reason);
            if (run.State == AttemptLifecycleState.Completed
                && CurrentReview(run.TaskKey) is { } olderReview
                && !Terminal(olderReview.State)
                && !Same(olderReview.SourceRunAttemptId, run.AttemptId))
            {
                olderReview.State = AttemptLifecycleState.Superseded;
                olderReview.Outcome = ReviewTerminalOutcome.Superseded;
                olderReview.TerminalAt = run.TerminalAt;
                olderReview.TerminalReason = $"RunAttempt {run.AttemptId} produced a newer immutable result.";
            }
            PersistLocked();
            return new AttemptWriteResult(AttemptWriteStatus.Accepted, run.AttemptId, RunAttempt: ToDto(run));
        }
    }

    internal static RemoteRunCompletionResponse BacklogCompletionReceipt(string taskKey, string attemptId)
        => new(taskKey, PendingCompletionRecoveryPolicy.AbandonedOutcome, TaskStates.Backlog,
            "Coding delivery was abandoned in Backlog. Any recorded result ref is retained.", RunAttemptId: attemptId);

    internal RemoteRunCompletionResponse? AbandonSettledCodingCompletion(string attemptId)
    {
        lock (_gate)
        {
            var run = FindRun(attemptId);
            if (run is null || !IsCurrentRun(run)) return null;
            if (run.CompletionReceipt?.Outcome == PendingCompletionRecoveryPolicy.AbandonedOutcome)
                return run.CompletionReceipt;
            if (!IsSettledCodingRun(run)) return null;
            var receipt = BacklogCompletionReceipt(run.TaskKey, attemptId);
            RecordCodingAbandonmentLocked(run, receipt, receipt.Message!);
            return receipt;
        }
    }

    private static bool IsSettledCodingRun(RunAttemptRecord run)
        => run.Lease is not null && run.State is (AttemptLifecycleState.Completed
            or AttemptLifecycleState.Failed or AttemptLifecycleState.Cancelled);

    private void RecordCodingAbandonmentLocked(RunAttemptRecord run, RemoteRunCompletionResponse receipt, string reason)
    {
        if (run.State != AttemptLifecycleState.Superseded)
        {
            NextFenceLocked(run.TaskKey);
            run.State = AttemptLifecycleState.Superseded;
            run.TerminalAt ??= _utcNow();
            run.TerminalOutcome = PendingCompletionRecoveryPolicy.AbandonedOutcome;
            run.TerminalReason = reason;
        }
        SetCompletionReceipt(run, receipt);
        PersistLocked(flushJournalDirectory: true);
    }

    private static void SetCompletionReceipt(RunAttemptRecord run, RemoteRunCompletionResponse response)
    {
        run.CompletionReceipt = response;
        run.CompletionPending = false;
        run.CompletionPendingSince = null;
    }
}
