namespace AgentStudio.Operator;

/// <summary>
/// Pure rules for which waiting items a phone gets a message about, and when. The service calls
/// <see cref="Next"/> in each pass, stores <see cref="Started"/> before it sends and
/// <see cref="Delivered"/> or <see cref="Failed"/> after it.
/// </summary>
internal static class PushSchedule
{
    internal static readonly TimeSpan MinimumGap = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)];
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(30);
    // The passes are one minute apart, so a timer that fires a moment early must not cost a whole pass.
    private static readonly TimeSpan TimerTolerance = TimeSpan.FromSeconds(1);
    /// <summary>
    /// Known ids stay when their item leaves the list, because a source that is not loaded after a
    /// restart must not make old items new. Above this number the oldest closed ones are dropped.
    /// </summary>
    internal const int MaxKnown = 2_000;

    /// <summary>False while no message may go out, so the waiting list needs no read.</summary>
    internal static bool IsDue(PushDevice device, DateTimeOffset now)
    {
        var state = device.Delivery;
        if (state.Known is null) return true;
        if (device.QuietTime.Covers(now, device.TimeZone)) return false;
        if (state.RetryAt is { } retry) return now >= retry - TimerTolerance;
        return state.LastMessageAt is not { } last || now - last >= MinimumGap;
    }

    /// <summary>The state after comparing the list, and the items to send; no item means no message.</summary>
    internal static (PushDeliveryState State, IReadOnlyList<DecisionBriefItem> Send) Next(
        PushDeliveryState state, WaitingDecisions waiting)
    {
        var items = waiting.Items
            .Where(item => item.Group is DecisionBriefGroups.Questions or DecisionBriefGroups.Stuck).ToArray();
        if (state.Known is null)
            return (state with
            {
                Known = items.Select(item => item.OccurrenceId).ToArray(),
                UnreadProjects = waiting.UnreadProjects,
            }, []);

        var nowRead = state.UnreadProjects.Except(waiting.UnreadProjects).ToHashSet(StringComparer.Ordinal);
        if (nowRead.Count > 0)
            state = Remember(state with { UnreadProjects = state.UnreadProjects.Where(id => !nowRead.Contains(id)).ToArray() },
                items.Where(item => item.SubjectKind == "dossier" && item.Project is { } id && nowRead.Contains(id)), items);

        var known = state.Known!.ToHashSet(StringComparer.Ordinal);
        var send = items.Where(item => !known.Contains(item.OccurrenceId)).ToArray();
        if (send.Length == 0)
            return (state.RetryAt is null && state.FailedAttempts == 0 ? state
                : state with { RetryAt = null, FailedAttempts = 0 }, []);
        return (state, state.FailedAttempts > 0 || send.Any(item => !state.Undelivered.Contains(item.OccurrenceId))
            ? send : []);
    }

    /// <summary>
    /// Stored before the request, so a stop in the middle of it cannot cause a second message within
    /// ten minutes. The items stay new until the push service has accepted them.
    /// </summary>
    internal static PushDeliveryState Started(PushDeliveryState state, DateTimeOffset now)
        => state with { LastMessageAt = now, RetryAt = null };

    internal static PushDeliveryState Delivered(PushDeliveryState state, IReadOnlyList<DecisionBriefItem> sent,
        IReadOnlyList<DecisionBriefItem> waiting, DateTimeOffset now)
        => Remember(state, sent, waiting) with { LastMessageAt = now, RetryAt = null, FailedAttempts = 0, Undelivered = [] };

    /// <summary>
    /// The phone got nothing, so the earlier message still counts for the ten minutes. After the last
    /// attempt the items wait for the next message.
    /// </summary>
    internal static PushDeliveryState Failed(PushDeliveryState state, IReadOnlyList<DecisionBriefItem> sent,
        DateTimeOffset now, bool retry, TimeSpan? retryAfter)
    {
        if (!retry || state.FailedAttempts >= RetryDelays.Length)
            return state with
            {
                RetryAt = null, FailedAttempts = 0, Undelivered = sent.Select(item => item.OccurrenceId).ToArray(),
            };
        var delay = RetryDelays[state.FailedAttempts];
        if (retryAfter is { } asked && asked > delay) delay = asked < MaxRetryAfter ? asked : MaxRetryAfter;
        return state with { RetryAt = now + delay, FailedAttempts = state.FailedAttempts + 1 };
    }

    private static PushDeliveryState Remember(PushDeliveryState state, IEnumerable<DecisionBriefItem> items,
        IReadOnlyList<DecisionBriefItem> waiting)
    {
        var known = state.Known!.Concat(items.Select(item => item.OccurrenceId)).Distinct(StringComparer.Ordinal).ToList();
        if (known.Count > MaxKnown)
        {
            var open = waiting.Select(item => item.OccurrenceId).ToHashSet(StringComparer.Ordinal);
            var surplus = known.Where(id => !open.Contains(id)).Take(known.Count - MaxKnown).ToHashSet(StringComparer.Ordinal);
            known.RemoveAll(surplus.Contains);
        }
        return state with { Known = known };
    }
}
