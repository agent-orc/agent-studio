namespace AgentStudio.OrchestrationDecisions;

public sealed record IntegrationRecoveryReservation(
    string Card, string Target, DateTimeOffset DeliveredAtUtc, IReadOnlyList<string> Paths,
    string? ReceiptDeliverySha = null, DateTimeOffset? ReservedAtUtc = null)
{
    public DateTimeOffset StartedAtUtc => ReservedAtUtc ?? DeliveredAtUtc;

    public bool IsActive(DateTimeOffset now)
        => Paths.Count > 0 && now - StartedAtUtc < IntegrationConflictPolicy.ReservationLimit;
}

public enum IntegrationConflictAction { None, StartAgentRound, LeaveForHumanReview }

public enum ConflictClaimAction { Acquire, Replay, Wait }

public sealed record ConflictOwner(string CardId, string AttemptId, long Fence, long AuthorityEpoch);

public enum ConflictOwnerReleaseReason
{
    Completed, Archived, Integrated, Accepted, DeliverySuperseded, SourceRecoveryActive, OwnerMissing,
}

/// <summary>AGT-4657: what a publication does with one queued delivery before it reaches the lane head.</summary>
public enum QueuedConflictPrecheckAction
{
    Check,
    SkipOtherTarget,
    SkipReleaseLine,
    SkipSuperseded,
    SkipAlreadyChecked,
    SkipConflictRound,
    SkipQuarantined,
    SkipHeldByOwner,
}

/// <summary>
/// Facts of one queued delivery when its integration target was published.
/// <paramref name="ReleaseTarget"/> names a target whose lane merge first runs
/// through another line, so a check against this tip would not match the merge.
/// <paramref name="CheckedAtTip"/> is the durable precheck row for this tip and delivery SHA.
/// <paramref name="ConflictReceiptForDelivery"/> is a conflict receipt already held for this delivery SHA.
/// <paramref name="HeldByOlderOwner"/> is an older recovery reservation on its paths.
/// </summary>
public sealed record QueuedConflictPrecheckFacts(
    bool SameTarget, bool ReleaseTarget, bool CurrentDelivery, bool CheckedAtTip,
    bool ConflictReceiptForDelivery, bool Quarantined, bool HeldByOlderOwner);

/// <summary>AGT-5876: what an operator move does with the integration round queued for its card.</summary>
public enum QueuedRoundMoveAction
{
    KeepNotRequested,
    KeepNoWaitingRound,
    KeepRunStarted,
    CheckDelivery,
    KeepNotIntegrated,
    TakeBack,
}

/// <summary>
/// Facts of one move of a card with a queued integration round.
/// <paramref name="RoundWaiting"/> is a queued round that no earlier move took back.
/// <paramref name="RunSinceQueued"/> is an agent run that started after it was queued.
/// <paramref name="DeliveryIntegrated"/> is the Git answer, or null before Git was asked.
/// </summary>
public sealed record QueuedRoundMoveFacts(
    string FromLane, string TargetLane, bool OperatorMove, bool RevokeIntent,
    bool RoundWaiting, bool RunSinceQueued, bool? DeliveryIntegrated = null);

/// <summary>Conflict recovery limits, retry admission and overlapping delivery order.</summary>
public static class IntegrationConflictPolicy
{
    public static bool MaySettlePublishedRepair(string originalLane, bool originalDeliveryContained)
        => originalDeliveryContained && originalLane is TaskStates.Ready or TaskStates.Backlog or TaskStates.Escalated;

    public const int MaximumRounds = 2;
    public static readonly TimeSpan ReservationLimit = TimeSpan.FromMinutes(30);

    public static ConflictClaimAction Claim(ConflictOwner? owner, ConflictOwner claimant,
        bool previousAttemptRetired, bool hasPublication, bool usesRecordedResolution)
    {
        if (owner is null) return ConflictClaimAction.Acquire;
        if (owner == claimant) return ConflictClaimAction.Replay;
        return owner.CardId == claimant.CardId && previousAttemptRetired && !hasPublication
            && usesRecordedResolution
            ? ConflictClaimAction.Acquire : ConflictClaimAction.Wait;
    }

    public static bool Owns(ConflictOwner? owner, string cardId, string attemptId, long fence)
        => owner is not null && owner.CardId == cardId && owner.AttemptId == attemptId && owner.Fence == fence;

    public static ConflictOwnerReleaseReason? ReleaseOwner(string? lane, bool integrated,
        bool accepted = false, bool deliverySuperseded = false, bool sourceRecoveryActive = false,
        bool retiredAttempt = false, bool repairOwner = false)
    {
        if (lane == TaskStates.Completed) return ConflictOwnerReleaseReason.Completed;
        if (lane == TaskStates.Archive) return ConflictOwnerReleaseReason.Archived;
        if (accepted) return ConflictOwnerReleaseReason.Accepted;
        if (integrated) return ConflictOwnerReleaseReason.Integrated;
        if (deliverySuperseded) return ConflictOwnerReleaseReason.DeliverySuperseded;
        if (lane is null && retiredAttempt) return ConflictOwnerReleaseReason.OwnerMissing;
        return sourceRecoveryActive && repairOwner && retiredAttempt ? ConflictOwnerReleaseReason.SourceRecoveryActive : null;
    }

    /// <summary>
    /// A move with the revoke intent takes a waiting round back when its delivery
    /// is integrated. A card that already left Ready had its round taken back
    /// earlier, so its move to Human Review needs no intent. Git is asked last.
    /// </summary>
    public static QueuedRoundMoveAction QueuedRoundMove(QueuedRoundMoveFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var leavesQueue = facts.TargetLane is TaskStates.Backlog or TaskStates.Preparation
            or TaskStates.AutoReview or TaskStates.HumanReview;
        var repairsEarlierMove = facts.TargetLane == TaskStates.HumanReview
            && facts.FromLane is TaskStates.Preparation or TaskStates.AutoReview;
        if (!facts.OperatorMove || !leavesQueue || !facts.RevokeIntent && !repairsEarlierMove)
            return QueuedRoundMoveAction.KeepNotRequested;
        if (!facts.RoundWaiting) return QueuedRoundMoveAction.KeepNoWaitingRound;
        if (facts.RunSinceQueued) return QueuedRoundMoveAction.KeepRunStarted;
        return facts.DeliveryIntegrated switch
        {
            null => QueuedRoundMoveAction.CheckDelivery,
            true => QueuedRoundMoveAction.TakeBack,
            false => QueuedRoundMoveAction.KeepNotIntegrated,
        };
    }

    public static IntegrationConflictAction Round(string outcome, int used, int maximum = MaximumRounds)
    {
        if (outcome is not ("Conflict" or "AgentRoundRequired")) return IntegrationConflictAction.None;
        return MayQueueRound(used, maximum) ? IntegrationConflictAction.StartAgentRound
            : IntegrationConflictAction.LeaveForHumanReview;
    }

    public static bool MayQueueRound(int used, int maximum = MaximumRounds)
        => Math.Max(0, used) < Math.Clamp(maximum, 1, MaximumRounds);

    /// <summary>
    /// AGT-4657: a queued delivery is checked against a newly published tip
    /// once per tip and delivery. A delivery that already holds its conflict,
    /// is quarantined, or waits behind the older owner of the same paths keeps
    /// the round it has; the lane head decides it as before.
    /// </summary>
    public static QueuedConflictPrecheckAction Precheck(QueuedConflictPrecheckFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.SameTarget) return QueuedConflictPrecheckAction.SkipOtherTarget;
        if (facts.ReleaseTarget) return QueuedConflictPrecheckAction.SkipReleaseLine;
        if (!facts.CurrentDelivery) return QueuedConflictPrecheckAction.SkipSuperseded;
        if (facts.Quarantined) return QueuedConflictPrecheckAction.SkipQuarantined;
        if (facts.ConflictReceiptForDelivery) return QueuedConflictPrecheckAction.SkipConflictRound;
        if (facts.HeldByOlderOwner) return QueuedConflictPrecheckAction.SkipHeldByOwner;
        return facts.CheckedAtTip ? QueuedConflictPrecheckAction.SkipAlreadyChecked : QueuedConflictPrecheckAction.Check;
    }

    public static bool MayRetry(bool deliveryChanged, bool targetChanged, bool targetTouchedConflictPaths)
        => deliveryChanged || (targetChanged && targetTouchedConflictPaths);

    public static IReadOnlyList<string> ReservationPaths(IReadOnlyList<string> paths,
        IReadOnlySet<string>? registeredPaths = null)
        // Shared documentation is edited across cards, so the cost of blocking
        // the lane exceeds the protection it gives the recovery. Registered
        // append-only paths and generated registries already have merge handling.
        => paths.Where(path => !path.StartsWith("docs/", StringComparison.Ordinal)
            && registeredPaths?.Contains(path) != true).Distinct(StringComparer.Ordinal).ToArray();

    public static IEnumerable<IntegrationRecoveryReservation> BlockingReservations(string card, string target,
        DateTimeOffset deliveredAtUtc, DateTimeOffset now, IReadOnlyList<string>? changedPaths,
        IReadOnlyList<IntegrationRecoveryReservation> reservations)
        => reservations.Select(reservation => reservation with { Paths = ReservationPaths(reservation.Paths) })
            .Where(reservation => reservation.Card != card && reservation.Target == target
            && reservation.DeliveredAtUtc < deliveredAtUtc && reservation.IsActive(now)
            && (changedPaths is null || reservation.Paths.Intersect(changedPaths, StringComparer.Ordinal).Any()));

    public static DateTimeOffset OrderAt(string card, string target, DateTimeOffset deliveredAtUtc,
        IReadOnlyList<IntegrationRecoveryReservation> reservations)
        => reservations.FirstOrDefault(item => item.Card == card && item.Target == target)?.DeliveredAtUtc
            ?? deliveredAtUtc;
}
