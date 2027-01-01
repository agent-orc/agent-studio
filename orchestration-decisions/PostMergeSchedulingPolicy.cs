using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>Daily admission from stored starts. An inconclusive run consumes a turn but supplies no result.</summary>
public readonly record struct PostMergeNightlySchedule(DateTimeOffset? LastResultAtUtc, bool Overdue, bool Eligible)
{
    private static readonly TimeSpan Opens = new(2, 15, 0);
    private static readonly TimeSpan Closes = new(6, 15, 0);
    public bool TakesPriority => Overdue && Eligible;

    public static bool DayHasOpened(DateTimeOffset now) => now.UtcDateTime.TimeOfDay >= Opens;

    public static bool InHours(DateTimeOffset now) => DayHasOpened(now) && now.UtcDateTime.TimeOfDay < Closes;

    public static PostMergeNightlySchedule Decide(PostMergeProjectState state, DateTimeOffset now)
    {
        var nightlies = state.Runs.Where(run => run.Kind == "nightly");
        var last = nightlies.Where(run => run.Status is "green" or "red" && !run.HasMissingEnvelopeEvidence())
            .Max(run => (DateTimeOffset?)run.StartedAtUtc);
        var overdue = DayHasOpened(now) && last is { } started && now - started > TimeSpan.FromDays(1);
        var today = now.UtcDateTime.Date;
        var attempts = nightlies.Where(run => run.StartedAtUtc.UtcDateTime.Date == today
            && run.Status is "green" or "red" or "inconclusive");
        // An expired active start becomes inconclusive only when its successor starts.
        // Count it now so a replacement cannot become the third start of the day.
        if (state.ActiveRun is { Kind: "nightly" } active && active.StartedAtUtc.UtcDateTime.Date == today)
            attempts = attempts.Append(active);
        var eligible = last?.UtcDateTime.Date != today
            && (overdue ? attempts.Select(run => run.Id).Distinct().Take(2).Count() < 2 : InHours(now));
        return new(last, overdue, eligible);
    }
}

/// <summary>Post-merge admission facts, independent of host queues and transports.</summary>
public static class PostMergeSchedulingPolicy
{
    public static bool ContainerEligible(bool delegated, bool dedicated, long? memoryLimit, bool hasProcessList)
        => !delegated && dedicated && memoryLimit > 0 && hasProcessList;

    public static string? ContainerSizingRefusal(long? limit, IReadOnlyList<ProjectExecutionStage> stages, long fallback)
    {
        var required = stages.Max(stage => stage.Resources?.MemoryBytes) ?? fallback;
        if (limit >= required) return null;
        var available = limit?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        return FormattableString.Invariant(
            $"container memory.max={available} bytes, plan requires {required} bytes");
    }

    public static bool ContainerIdle(int codingSlots, bool checking = false, int pendingClaims = 0)
        => !checking && pendingClaims == 0 && codingSlots == 0;

    // A dedicated worker subtree can run beside coding work. A shared container must drain.
    public static bool ReservesCodingCapacity(bool dedicated, bool requiresEmptyContainer)
        => !dedicated || requiresEmptyContainer;

    public static bool RequestsDedicatedWindow(bool dedicated, bool planRefused, bool yielding)
        => dedicated && !planRefused && !yielding;

    public static bool CodingHostHasCapacity(int occupiedSlots, int slots, double? loadPerCore, double maxLoadPerCore)
        => !CodingSlotsFull(occupiedSlots, slots) && !LoadAboveLimit(loadPerCore, maxLoadPerCore);

    /// <summary>No free coding slot, or an occupancy that cannot be trusted.</summary>
    public static bool CodingSlotsFull(int occupiedSlots, int slots)
        => occupiedSlots < 0 || occupiedSlots >= slots;

    /// <summary>A load above the limit, or a load value that cannot be trusted. Unknown load admits.</summary>
    public static bool LoadAboveLimit(double? loadPerCore, double maxLoadPerCore)
        => loadPerCore is { } load && (!double.IsFinite(load) || load < 0 || load > maxLoadPerCore);

    /// <summary>
    /// AGT-5583: whether the coding claim gate also holds a post-merge window. A host whose
    /// own post-merge limit is above both the default and the gate's threshold accepts that
    /// load, so only a closure for another reason (memory) holds its window.
    /// </summary>
    public static bool ClaimGateHoldsWindow(ClaimLoadGateDto? gate, double maxLoadPerCore)
        => gate?.State == "closed"
           && !(gate.Reason is null or ClaimGateReasons.Load
               && maxLoadPerCore > Math.Max(gate.Threshold, PostMergeClaimProtocol.MaxLoadPerCore));

    /// <summary>AGT-5583: how long a dedicated host's last request keeps a project's window for dedicated hosts.</summary>
    public static readonly TimeSpan DedicatedRequestLifetime = TimeSpan.FromMinutes(5);

    public static bool LeftToDedicatedHost(DateTimeOffset? dedicatedAskedAt, DateTimeOffset now)
        => dedicatedAskedAt is { } asked && now - asked <= DedicatedRequestLifetime;

    /// <summary>
    /// AGT-5701: a runner whose drain was requested in Studio takes no window. It keeps a check
    /// that already runs on its host, under its live grant or as the custody owner that recovers it.
    /// </summary>
    public static bool DrainRefusesWindow(bool drained, bool runsCheck, bool ownsGrant, bool recovering)
        => drained && !(runsCheck && (ownsGrant || recovering));

    /// <summary>
    /// AGT-5344: how long a reservation may keep coding slots closed without its
    /// window starting, and how long the host then takes coding work before the
    /// window reserves again. Source: 437 coding runs of PROJ-002 measured from the
    /// task result folders of the coding host, 2026-12-06 to 2026-12-22 (first to
    /// last result file): median 19 minutes, p90 49 minutes. Within this bound nine
    /// of ten coding runs that were active when the reservation began have ended; a
    /// window still waiting after it waits for something the reservation does not free.
    /// </summary>
    public static readonly TimeSpan CodingReservationBound = TimeSpan.FromMinutes(50);

    /// <summary>
    /// AGT-5532: how long a reservation may keep coding slots closed while its window
    /// waits for a lower machine load alone. The coding slots are then within the
    /// post-merge share, so the reservation has nothing left to free. Two of the
    /// five-minute intervals in which the runner repeats its admission line, so the
    /// reason is visible in the log before the slots open.
    /// </summary>
    public static readonly TimeSpan LoadReservationBound = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Since when a reservation waits for the load alone. Another refusing condition
    /// (slots or memory) clears the time. A sample in which nothing refuses keeps it,
    /// so a load that moves around the limit does not restart the wait.
    /// </summary>
    public static DateTimeOffset? LoadWaitSince(DateTimeOffset? current, bool otherRefuses, bool loadRefuses, DateTimeOffset now)
        => otherRefuses ? null : current ?? (loadRefuses ? now : null);

    /// <summary>
    /// The bound that ends the reservation held since <paramref name="reservedSince"/>,
    /// the one reached first, or null while the reservation holds.
    /// </summary>
    public static TimeSpan? ReservationBoundReached(DateTimeOffset reservedSince, DateTimeOffset? loadWaitSince, DateTimeOffset now)
    {
        var (ends, bound) = (reservedSince + CodingReservationBound, CodingReservationBound);
        if (loadWaitSince is { } since && since + LoadReservationBound < ends)
            (ends, bound) = (since + LoadReservationBound, LoadReservationBound);
        return now >= ends ? bound : null;
    }

    /// <summary>
    /// When a window whose reservation yielded at <paramref name="yieldedAt"/> may
    /// reserve again, whichever bound ended the reservation.
    /// </summary>
    public static DateTimeOffset YieldEnds(DateTimeOffset yieldedAt) => yieldedAt + CodingReservationBound;

    public static bool MayClaimWindow(bool grantLive, bool ownsGrant, bool mayRecoverActiveRun, bool mayReplaceActiveRun,
        bool codingHasCapacity, bool mayObserveAndPlace)
        => (!grantLive || ownsGrant)
           && (codingHasCapacity && (ownsGrant || mayRecoverActiveRun || mayReplaceActiveRun)
               || mayObserveAndPlace && (mayReplaceActiveRun || mayRecoverActiveRun));

    public static bool DeadlineReached(DateTimeOffset? opened, int minutes, DateTimeOffset now)
        => opened is { } at && now - at >= TimeSpan.FromMinutes(Math.Max(0, minutes));

    public static bool NeedsOwner(DateTimeOffset? opened, int minutes, DateTimeOffset now)
        => opened is { } at && now - at > TimeSpan.FromMinutes(Math.Max(1, minutes) * 3d);

    public static bool MaySupersede(string phase)
        => phase is "queued" or "infra-retry" or "claimed" or "materializing";

    public static bool MayShareGateLane(string? active, string? candidate)
        => active == "post-merge" && candidate == "merge" || active == "merge" && candidate == "post-merge";

    /// <summary>Two bounded flights allow the reserved lane to claim while another executes.</summary>
    public static bool MayClaim(bool firstFlightActive, bool secondFlightActive)
        => !firstFlightActive || !secondFlightActive;

    /// <summary>Keep an integration grant free or held by an active merge.</summary>
    public static bool MayReservePostMergeGrant(int maxParallelism, int occupiedGrants,
        IReadOnlyCollection<string> activeKinds)
        => occupiedGrants < maxParallelism && (maxParallelism == 1
            || occupiedGrants < maxParallelism - 1
            || activeKinds.Any(kind => MayShareGateLane(kind, "post-merge")));

    /// <summary>Tie-breaker at the same creation instant, after age in PostMergeQueueOrder.</summary>
    public static int QueuePriority(string? kind) => kind == "post-merge" ? 1 : 0;
}

/// <summary>The exact tip and verification strength required of a post-merge measurement.</summary>
public readonly record struct PostMergeVerification(string TipSha, string Kind)
{
    public string? NightlyTipSha => Kind == "nightly" ? TipSha : null;

    public PostMergeVerification IncludeNightly(string? outstandingTipSha)
        => outstandingTipSha is null ? this : this with { Kind = "nightly" };

    public static PostMergeVerification? ForPlacement(PostMergeProjectState state, PostMergeVerification? requested,
        DateTimeOffset now)
    {
        if (state.NightlyRequiredTipSha is { } requiredTip)
        {
            // Gate maintenance replays pending verification independently of host polling.
            // Keep the obligation durable while this date's overdue starts are exhausted.
            var schedule = PostMergeNightlySchedule.Decide(state, now);
            if (!schedule.Overdue || schedule.Eligible) return new(requiredTip, "nightly");
            if (requested?.Kind == "nightly") return null;
        }
        if (requested is not null) return requested;
        // AGT-4760: an owner lift or a run-again request measures the tip again, receipt or not.
        // The newest observation names the current tip once develop moved after the request.
        if (state.FreshRun is { } fresh) return new(state.PendingWindow?.TipSha ?? fresh.TipSha, "window");
        return state.PendingWindow is { } window
            && PostMergeSchedulingPolicy.DeadlineReached(window.OpenedAtUtc, window.WindowMinutes, now)
            ? new(window.TipSha, "window") : null;
    }

    public static string? MissingNightlyFromGate(PostMergeProjectState state, GateSubject? subject, string? requestedTip)
    {
        if (state.NightlyRequiredTipSha is not null || subject is null || state.GateSubjectId != subject.SubjectId
            || subject.Plan.PostMerge?.Kind != "nightly") return null;
        var verification = new PostMergeVerification(subject.ExpectedSha, "nightly");
        return state.Runs.Any(run => run.Id == subject.SubjectId && verification.IsMeasuredBy(run))
            ? null : requestedTip ?? state.PendingWindow?.TipSha ?? verification.TipSha;
    }

    public bool IsCoveredBy(PostMergeVerification candidate)
        => string.Equals(TipSha, candidate.TipSha, StringComparison.OrdinalIgnoreCase)
           && (Kind == candidate.Kind || candidate.Kind == "nightly");

    public bool IsMeasuredBy(PostMergeRunRecord run)
        => run.Status is "green" or "red" && !run.HasMissingEnvelopeEvidence() && IsCoveredBy(new(run.TipSha, run.Kind));
}

/// <summary>
/// FIFO admission key shared by the gate authorities. Age precedes kind so a
/// finite prefix bounds either queue's wait across later creation instants.
/// SQL authorities order the same tuple before applying their page limit.
/// </summary>
public readonly record struct PostMergeQueueOrder(DateTime CreatedAt, int Priority, long ArrivalOrder)
    : IComparable<PostMergeQueueOrder>
{
    public int CompareTo(PostMergeQueueOrder other)
    {
        var age = CreatedAt.CompareTo(other.CreatedAt);
        if (age != 0) return age;
        var priority = Priority.CompareTo(other.Priority);
        return priority != 0 ? priority : ArrivalOrder.CompareTo(other.ArrivalOrder);
    }
}

/// <summary>Fenced post-merge custody and infrastructure settlement rules.</summary>
public static class PostMergeCustodyPolicy
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);
    public static bool MayWrite(string? owner, long fence, string currentOwner, long currentFence,
        DateTimeOffset expires, DateTimeOffset now, bool acquiring, bool settling = false)
        => owner == currentOwner && (fence == currentFence || acquiring && fence == 0) && (expires > now || settling || acquiring && fence == 0);
    public static bool MayRecover(string owner, long fence, string currentOwner, long currentFence)
        => owner == currentOwner && fence == currentFence;
    /// <summary>
    /// AGT-5652: whether a grant without execution permission may deliver this receipt. Only the
    /// terminal result of the project's active run qualifies, sent by its execution host with the
    /// owner and fence of the run's custody.
    /// </summary>
    public static bool MaySettleWithoutExecution(PostMergeRunRecord receipt, PostMergeRunRecord? active,
        string grantHostId, string? owner, long fence, string? custodyRunId, string? currentOwner, long currentFence)
        => receipt.Status is "green" or "red" or "inconclusive"
           && active is not null && active.Id == receipt.Id && active.ExecutionHost == grantHostId
           && custodyRunId == receipt.Id && owner is not null && currentOwner is not null
           && MayRecover(owner, fence, currentOwner, currentFence);
    public static bool MayReplace(DateTimeOffset started, string kind, DateTimeOffset? leaseExpires,
        DateTimeOffset now)
        => started.AddHours(kind == "nightly" ? 14 : 4) <= now && (leaseExpires is null || leaseExpires <= now);
    public static bool NeedsVerdict(string status) => status != "inconclusive";
    public static bool AdvancesWindow(string status, string kind)
        => status == "green" || kind == "window" && status == "red";
}
