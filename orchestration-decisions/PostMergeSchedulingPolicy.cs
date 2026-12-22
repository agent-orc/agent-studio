using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>Post-merge admission facts, independent of host queues and transports.</summary>
public static class PostMergeSchedulingPolicy
{
    public static bool CodingHostHasCapacity(int occupiedSlots, int slots, double? loadPerCore, double maxLoadPerCore)
        => !CodingSlotsFull(occupiedSlots, slots) && !LoadAboveLimit(loadPerCore, maxLoadPerCore);

    /// <summary>No free coding slot, or an occupancy that cannot be trusted.</summary>
    public static bool CodingSlotsFull(int occupiedSlots, int slots)
        => occupiedSlots < 0 || occupiedSlots >= slots;

    /// <summary>A load above the limit, or a load value that cannot be trusted. Unknown load admits.</summary>
    public static bool LoadAboveLimit(double? loadPerCore, double maxLoadPerCore)
        => loadPerCore is { } load && (!double.IsFinite(load) || load < 0 || load > maxLoadPerCore);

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

    /// <summary>The reservation held since <paramref name="reservedSince"/> yields to coding work.</summary>
    public static bool ReservationOverdue(DateTimeOffset reservedSince, DateTimeOffset now)
        => now - reservedSince >= CodingReservationBound;

    /// <summary>When a window whose reservation yielded at <paramref name="yieldedAt"/> may reserve again.</summary>
    public static DateTimeOffset YieldEnds(DateTimeOffset yieldedAt) => yieldedAt + CodingReservationBound;

    public static bool MayClaimWindow(bool grantLive, bool ownsGrant, bool mayRecoverActiveRun, bool mayReplaceActiveRun,
        bool codingHasCapacity, bool mayObserveAndPlace)
        => (!grantLive || ownsGrant)
           && (codingHasCapacity && (ownsGrant || mayRecoverActiveRun || mayReplaceActiveRun)
               || mayObserveAndPlace && mayReplaceActiveRun);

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
        if (state.NightlyRequiredTipSha is { } requiredTip) return new(requiredTip, "nightly");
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
    public static bool MayReplace(DateTimeOffset started, string kind, DateTimeOffset? leaseExpires,
        DateTimeOffset now)
        => started.AddHours(kind == "nightly" ? 14 : 4) <= now && (leaseExpires is null || leaseExpires <= now);
    public static bool NeedsVerdict(string status) => status != "inconclusive";
    public static bool AdvancesWindow(string status, string kind)
        => status == "green" || kind == "window" && status == "red";
}
