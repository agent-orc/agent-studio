using AgentStudio.TaskServer.Contracts;
using AgentRunner.WorkContainers;

namespace AgentRunner;

internal enum ReviewSlotContinuationKind
{
    Reattach,
    /// <summary>
    /// The worker is gone but the lease is still this host's: run the attempt
    /// again from its checkpoint instead of settling a restart loss (AGT-3647).
    /// </summary>
    Relaunch,
    SettleNonAdoptable,
}

internal sealed record ReviewSlotContinuation(
    PersistedReviewSlot Slot,
    ReviewSlotContinuationKind Kind,
    string Reason);

internal sealed record ReviewSlotReconciliation(
    int Scanned,
    IReadOnlyList<ReviewSlotContinuation> Continuations,
    int Purged,
    int AgedPurged,
    int Deferred)
{
    internal string JournalLine(string scope)
        => $"review-slot-reconciliation scope={scope} scanned={Scanned} " +
           $"recovered={Continuations.Count} purged={Purged} deferred={Deferred}";

    internal string AgingJournalLine(string scope, TimeSpan maximumDormantAge)
        => $"review-slot-aging scope={scope} purged={AgedPurged} " +
           $"thresholdHours={maximumDormantAge.TotalHours:0}";
}

internal sealed record ReviewProcessObservation(bool Live, string Reason);

internal enum ReviewSlotRecoveryAction
{
    Reattach,
    Relaunch,
    SettleNonAdoptable,
    PurgeInvalidAuthority,
    PurgeAged,
    Defer,
}

internal static class ReviewSlotRecoveryPolicy
{
    internal static ReviewSlotRecoveryAction Decide(
        bool processLive,
        bool hasDurableResult,
        bool exceedsMaximumDormantAge,
        bool? leaseValid,
        bool relaunchable = false)
    {
        if (processLive) return ReviewSlotRecoveryAction.Reattach;
        if (exceedsMaximumDormantAge) return ReviewSlotRecoveryAction.PurgeAged;
        if (leaseValid is null) return ReviewSlotRecoveryAction.Defer;
        if (!leaseValid.Value) return ReviewSlotRecoveryAction.PurgeInvalidAuthority;
        if (hasDurableResult) return ReviewSlotRecoveryAction.Reattach;
        // A daemon or container restart ended the worker, not the review. The
        // lease still belongs to this host, so the attempt runs again from its
        // checkpoint; only a worker that keeps dying is settled as lost.
        return relaunchable
            ? ReviewSlotRecoveryAction.Relaunch
            : ReviewSlotRecoveryAction.SettleNonAdoptable;
    }

    internal static bool LeaseMatches(
        PersistedReviewSlot slot,
        ReviewAttemptDto? serverAttempt,
        DateTime utcNow,
        out string reason)
    {
        if (serverAttempt is null)
        {
            reason = "review attempt no longer exists on the Task Server";
            return false;
        }

        var localAttempt = slot.Claim.Attempt!;
        var lease = slot.Claim.Lease!;
        if (!string.Equals(serverAttempt.Status, "leased", StringComparison.OrdinalIgnoreCase))
        {
            reason = $"review attempt is server-side status '{serverAttempt.Status}'";
            return false;
        }
        if (!MatchesFence(localAttempt, lease, serverAttempt))
        {
            reason = "server-side review authority does not match the persisted lease";
            return false;
        }
        if (lease.ExpiresAt <= utcNow)
        {
            reason = $"persisted review lease expired at {lease.ExpiresAt:O}";
            return false;
        }

        reason = "server-side review attempt and unexpired persisted lease match";
        return true;
    }

    internal static bool MatchesFence(ReviewAttemptDto local, ReviewLeaseDto lease, ReviewAttemptDto remote)
        => remote.AttemptId == local.AttemptId && remote.SubjectId == local.SubjectId
            && remote.Fence == lease.Fence && remote.ExecutorId == lease.ExecutorId && remote.HostId == lease.HostId;
}

/// <summary>
/// Reconciles host-local review handoff records with process and Task Server
/// authority before the daemon lets them consume admission slots.
/// </summary>
internal sealed class ReviewSlotReconciler
{
    internal static readonly TimeSpan MaximumDormantAge = TimeSpan.FromHours(24);

    private readonly ReviewStateStore _state;
    private readonly Func<string, CancellationToken, Task<ReviewAttemptDto?>> _getAttempt;
    private readonly Func<PersistedReviewSlot, ReviewProcessObservation> _observeProcess;
    private readonly Func<PersistedReviewSlot, bool> _hasDurableResult;
    private readonly Action<string> _log;

    internal ReviewSlotReconciler(
        ReviewStateStore state,
        Func<string, CancellationToken, Task<ReviewAttemptDto?>> getAttempt,
        Func<PersistedReviewSlot, ReviewProcessObservation>? observeProcess = null,
        Func<PersistedReviewSlot, bool>? hasDurableResult = null,
        Action<string>? log = null)
    {
        _state = state;
        _getAttempt = getAttempt;
        _observeProcess = observeProcess ?? ObserveProcess;
        _hasDurableResult = hasDurableResult ?? (slot => DurableReviewProcess.HasCompleted(slot)
            || WorkContainerResultSpool.For(slot).OwnsAttempt);
        _log = log ?? (_ => { });
    }

    internal async Task<ReviewSlotReconciliation> ReconcileAsync(
        IReadOnlySet<string> activeAttemptIds,
        DateTime utcNow,
        CancellationToken shutdown)
    {
        var slots = _state.LoadAll()
            .Where(slot => !activeAttemptIds.Contains(slot.AttemptId))
            .ToArray();
        var continuations = new List<ReviewSlotContinuation>();
        var purged = 0;
        var agedPurged = 0;
        var deferred = 0;

        foreach (var persisted in slots)
        {
            shutdown.ThrowIfCancellationRequested();
            if (persisted.Phase == ReviewStateStore.AuthorityLostPhase)
            {
                continuations.Add(new(persisted, ReviewSlotContinuationKind.Reattach,
                    "review authority loss cleanup pending"));
                continue;
            }
            var slot = await RecoverLaunchingIdentityAsync(persisted, shutdown);
            var process = _observeProcess(slot);
            var hasDurableResult = _hasDurableResult(slot);
            var containerSpool = WorkContainerResultSpool.For(slot);
            var createdAt = slot.CreatedAtUtc
                            ?? slot.Claim.Attempt?.CreatedAt
                            ?? slot.UpdatedAtUtc;
            var dormantAge = utcNow - createdAt;
            var exceedsMaximumDormantAge = !process.Live
                                           && dormantAge >= MaximumDormantAge;

            bool? leaseValid = null;
            var reason = process.Reason;
            var holdsGrant = slot.Claim.PhysicalGrant?.Limits is not null;
            if (containerSpool.OwnsAttempt || (!process.Live && (!exceedsMaximumDormantAge || holdsGrant)))
            {
                try
                {
                    var serverAttempt = await _getAttempt(slot.AttemptId, shutdown);
                    if (!containerSpool.OwnsAttempt && serverAttempt is { Status: "superseded" })
                    {
                        slot = _state.Save(slot.WithLostAuthority());
                        continuations.Add(new(slot, ReviewSlotContinuationKind.Reattach,
                            "review attempt is server-side status 'superseded'"));
                        continue;
                    }
                    var acceptedContainerReport = serverAttempt?.Status == "reported" && containerSpool.OwnsAttempt;
                    if ((holdsGrant || acceptedContainerReport) && serverAttempt is not null
                        && ReviewSlotRecoveryPolicy.MatchesFence(slot.Claim.Attempt!, slot.Claim.Lease!, serverAttempt)
                        && (serverAttempt.Status is "reported" or "process-unknown"
                            || (serverAttempt.Status == "leased" && !containerSpool.OwnsAttempt && slot.Claim.Lease!.ExpiresAt <= utcNow)))
                    {
                        var cleanup = serverAttempt.Status == "reported" || containerSpool.OwnsAttempt || !hasDurableResult;
                        if (cleanup) slot = _state.Save(slot with { Phase = "report-accepted" });
                        continuations.Add(new(slot, ReviewSlotContinuationKind.Reattach,
                            cleanup ? "fenced physical cleanup pending" : "durable review result requires fence recovery"));
                        continue;
                    }
                    if (containerSpool.OwnsAttempt && serverAttempt is { Status: "leased" }
                        && ReviewSlotRecoveryPolicy.MatchesFence(slot.Claim.Attempt!, slot.Claim.Lease!, serverAttempt))
                    {
                        continuations.Add(new(slot, ReviewSlotContinuationKind.Reattach, "persisted container custody"));
                        continue;
                    }
                    leaseValid = ReviewSlotRecoveryPolicy.LeaseMatches(
                        slot,
                        serverAttempt,
                        utcNow,
                        out reason);
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    throw;
                }
                catch (TaskServerException exception) when (exception.StatusCode is 401 or 403)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    reason = $"Task Server authority check deferred: {exception.Message}";
                }
            }

            // A container handle always goes through exact renewal or fenced
            // cleanup. The process age and relaunch policy applies to workers.
            if (containerSpool.OwnsAttempt && leaseValid is null)
            {
                continuations.Add(new(slot, ReviewSlotContinuationKind.Reattach, reason));
                continue;
            }

            var action = ReviewSlotRecoveryPolicy.Decide(
                process.Live,
                hasDurableResult,
                exceedsMaximumDormantAge && !holdsGrant,
                leaseValid,
                DurableReviewProcess.CanRelaunch(slot));
            switch (action)
            {
                case ReviewSlotRecoveryAction.Reattach:
                    continuations.Add(new ReviewSlotContinuation(
                        slot,
                        ReviewSlotContinuationKind.Reattach,
                        process.Live ? process.Reason : reason));
                    break;
                case ReviewSlotRecoveryAction.Relaunch:
                    continuations.Add(new ReviewSlotContinuation(
                        slot,
                        ReviewSlotContinuationKind.Relaunch,
                        process.Reason));
                    break;
                case ReviewSlotRecoveryAction.SettleNonAdoptable:
                    continuations.Add(new ReviewSlotContinuation(
                        slot,
                        ReviewSlotContinuationKind.SettleNonAdoptable,
                        process.Reason));
                    break;
                case ReviewSlotRecoveryAction.PurgeInvalidAuthority:
                    if (await MarkCleanedAndDeleteAsync(slot, reason, shutdown)) purged++;
                    else deferred++;
                    break;
                case ReviewSlotRecoveryAction.PurgeAged:
                    if (await MarkCleanedAndDeleteAsync(
                        slot,
                        $"record age {Math.Max(0, dormantAge.TotalHours):0.0}h exceeded " +
                        $"the {MaximumDormantAge.TotalHours:0}h dormant limit",
                        shutdown))
                    {
                        purged++;
                        agedPurged++;
                    }
                    else deferred++;
                    break;
                case ReviewSlotRecoveryAction.Defer:
                    deferred++;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(action), action, null);
            }
        }

        return new ReviewSlotReconciliation(
            slots.Length,
            continuations,
            purged,
            agedPurged,
            deferred);
    }

    private async Task<PersistedReviewSlot> RecoverLaunchingIdentityAsync(
        PersistedReviewSlot slot,
        CancellationToken shutdown)
    {
        if (slot.ProcessId is not null || _hasDurableResult(slot)) return slot;
        var attempts = string.Equals(slot.Phase, "launching", StringComparison.Ordinal)
            ? 20
            : 1;
        var reason = "no persisted review process identity";
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (DurableReviewProcess.TryRecoverIdentity(slot, out var recovered, out reason))
                return _state.Save(recovered with { Phase = "running" });
            if (attempt + 1 < attempts)
                await Task.Delay(TimeSpan.FromMilliseconds(250), shutdown);
        }
        return slot with { AdoptionFailure = reason };
    }

    private async Task<bool> MarkCleanedAndDeleteAsync(PersistedReviewSlot slot, string reason, CancellationToken ct)
    {
        if (WorkContainerResultSpool.For(slot).IsPending)
            await WorkContainerExecutor.RecoverPendingResultAsync(
                Path.GetDirectoryName(_state.Root)!, WorkResultOwner.From(slot),
                slot.Claim.Subject!.ExpectedResultSha, ct, abandon: true);
        if (!WorkerCgroup.TryReleaseReviewFor(slot.WorkerDirectory, slot.Claim.PhysicalGrant, _log, out _))
            return false;
        try
        {
            slot = _state.Save(slot with
            {
                Phase = "cleaned",
                AdoptionFailure = reason,
            });
            // The worker generation that owned this workspace is confirmed dead
            // (both purge branches require !process.Live). Reap any CLI child it
            // left behind now, on the reconciliation cadence, instead of leaving
            // it for the day-scale workspace retention sweep to eventually
            // out-live (AGT-2759).
            await CliProcessReaper.ReapWorkspaceAsync(slot.WorkspacePath, slot.AttemptId, _log, ct);
        }
        finally
        {
            _state.Delete(slot);
        }
        return true;
    }

    private static ReviewProcessObservation ObserveProcess(PersistedReviewSlot slot)
    {
        var live = DurableReviewProcess.VerifyLive(slot, out var reason);
        return new ReviewProcessObservation(live, reason);
    }
}
