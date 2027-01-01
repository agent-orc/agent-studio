using AgentStudio.Registry;
using AgentStudio.OrchestrationDecisions;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberWake(DateTime AtUtc, string Cause);

/// <summary>
/// One session the scheduler will start. <see cref="Retry"/> marks a session that was due and could not start;
/// <see cref="Target"/> is the goal reference of a goal session.
/// </summary>
internal sealed record TeamMemberPlannedSession(DateTime AtUtc, string Cause, string? Target, bool Retry);

public sealed partial class TeamMemberSchedulingService
{
    private const string BaseWake = "base-rhythm";
    private const string SelfWake = "self-set";
    private const string AlarmWake = "alarm";

    private static bool IsToolUseAlarm(string reference) =>
        reference.StartsWith(ToolUseOutlierPolicy.EventType + ":", StringComparison.Ordinal);

    private sealed record WakeCandidate(DateTime At, string Cause, IReadOnlyList<string> Refs, string Key);

    internal static TimeZoneInfo WorkspaceZone(WorkspaceSettingsService settings, string workspaceId)
    {
        var zoneId = settings.Get(workspaceId).UsageTimeZone;
        try { return string.IsNullOrWhiteSpace(zoneId) ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(zoneId); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
    }

    internal static TeamMemberWake? NextWake(string workspaceId, TeamMemberActivationV1 activation,
        IReadOnlyList<TeamMemberOccurrenceReceipt> receipts, DateTime now, TimeZoneInfo zone)
    {
        if (!KeepsRhythm(activation)) return null;

        var history = receipts.Where(r => Owns(activation, r)).ToArray();
        var outstanding = history.Where(r => IsCurrentWake(activation, r) && IsOutstanding(r, now))
            .Select(r => new TeamMemberWake(r.WindowEndUtc, Cause(r)!));
        var upcoming = Due(workspaceId, activation, now, [], history, zone)
            .Where(w => !history.Any(r => r.Key == w.Key ||
                r.Key == Key(workspaceId, activation.TeamMemberId, w.At, activation.ScheduleRevision())))
            .Select(w => new TeamMemberWake(w.At, w.Cause));
        var next = outstanding.Concat(upcoming).OrderBy(w => w.Cause != AlarmWake).ThenBy(w => w.AtUtc).FirstOrDefault();
        if (next is not null) return next;
        var baseAt = NextBase(activation, now, zone);
        var selfAt = RequestedWake(activation, history, zone);
        if (selfAt > now && (baseAt is null || selfAt < baseAt))
            return new(selfAt.Value, SelfWake);
        return baseAt is { } at ? new(at, BaseWake) : null;
    }

    /// <summary>Whether the member starts at times that can be known before; the others wait for an event.</summary>
    internal static bool KeepsRhythm(TeamMemberActivationV1 activation)
        => activation.State is TeamMemberStates.Active or TeamMemberStates.Shadow
            && activation.Hiring is not { Onboarded: false } && activation.Steering is null
            && !FleetOperatorPolicy.Is(activation) && !CardStewardRole.Is(activation) && !ChroniclerRole.Is(activation);

    private static bool IsOutstanding(TeamMemberOccurrenceReceipt receipt, DateTime now)
        => receipt.State == TeamMemberOccurrenceStates.Waiting && receipt.WindowEndUtc.AddDays(7) > now
            && (!receipt.TriggerKinds.Contains(ToolUseOutlierPolicy.EventType) || receipt.WindowEndUtc >= WeekStart(now))
            || receipt.State == TeamMemberOccurrenceStates.Admitted && CanClaimBefore(receipt, now);

    /// <summary>Why a session started or starts; a request by a person is <see cref="ManualRunTrigger"/>.</summary>
    internal static string? SessionCause(TeamMemberOccurrenceReceipt receipt)
        => receipt.WakeCause == ManualRunTrigger || receipt.TriggerKinds.Contains(ManualRunTrigger) ? ManualRunTrigger : Cause(receipt);

    /// <summary>
    /// The sessions of one member until <paramref name="until"/> on its own rhythm, and the ones that are due
    /// and have not started. The daily goal sessions come from the goals and are not listed here.
    /// </summary>
    internal static IReadOnlyList<TeamMemberPlannedSession> PlannedSessions(TeamMemberActivationV1 activation,
        IReadOnlyList<TeamMemberOccurrenceReceipt> receipts, DateTime now, DateTime until, TimeZoneInfo zone)
    {
        if (!KeepsRhythm(activation)) return [];
        var history = receipts.Where(r => Owns(activation, r)).ToArray();
        // A member that could not start for days has one waiting session a day; the next start answers them all.
        var planned = history.Where(r => activation.Continues(r.DescriptorRevision)
                && SessionCause(r) is not null && IsOutstanding(r, now))
            .GroupBy(r => (Cause: SessionCause(r)!, Target: GoalOccurrence.Target(r)))
            .Select(group => (group.Key, Latest: group.MaxBy(r => r.WindowEndUtc)!))
            .Select(row => new TeamMemberPlannedSession(row.Latest.WindowEndUtc, row.Key.Cause, row.Key.Target,
                row.Latest.State == TeamMemberOccurrenceStates.Waiting)).ToList();
        var next = NextBase(activation, now, zone);
        if (RequestedWake(activation, history, zone) is { } requested && requested > now && requested <= until
            && (next is null || requested < next))
            planned.Add(new(requested, SelfWake, null, false));
        for (; next is { } at && at <= until; next = NextBase(activation, at, zone))
            planned.Add(new(at, BaseWake, null, false));
        return planned;
    }

    /// <summary>Whether this cause is the member's own report rhythm.</summary>
    internal static bool IsBaseRhythm(string? cause) => cause == BaseWake;

    /// <summary>
    /// AGT-5768: the session kind <see cref="TeamMemberSkillPolicy"/> matches, from the wake reason
    /// this occurrence recorded (<see cref="TeamMemberSweepCoordinator"/> assembles the triggers that
    /// become that reason). A person's request is <see cref="Manual"/>; a department alarm or an
    /// outlier trigger wakes as <see cref="Alarm"/>; the cadence investigation and the investigation
    /// occurrence kind wake as <see cref="Investigation"/>; an unread event with no alarm or
    /// investigation cause wakes as <see cref="Trigger"/>; everything else, including the base
    /// cadence report and self-set wakes, is <see cref="Report"/>.
    /// </summary>
    internal static string SessionKind(TeamMemberOccurrenceReceipt receipt) =>
        receipt.WakeCause == ManualRunTrigger || receipt.TriggerKinds.Contains(ManualRunTrigger, StringComparer.Ordinal)
            ? Manual
        : receipt.WakeCause == AlarmWake ? Alarm
        : IsInvestigation(receipt) ? Investigation
        : receipt.UnreadEvents.Count > 0 ? Trigger
        : Report;

    private const string Manual = TeamMemberSessionKindSkills.Manual;
    private const string Alarm = TeamMemberSessionKindSkills.Alarm;
    private const string Investigation = TeamMemberSessionKindSkills.Investigation;
    private const string Trigger = TeamMemberSessionKindSkills.Trigger;
    private const string Report = TeamMemberSessionKindSkills.Report;

    private static IEnumerable<WakeCandidate> WaitingWakes(TeamMemberActivationV1 activation,
        IReadOnlyList<TeamMemberOccurrenceReceipt> history, DateTime now, bool retryWaitingOnly,
        IReadOnlyList<TeamMemberTrigger> triggers)
        => history.Where(r => activation.Continues(r.DescriptorRevision)
                && r.State == TeamMemberOccurrenceStates.Waiting && IsOutstanding(r, now)
                && (Cause(r) is not null || r.TriggerKinds.Contains(ManualRunTrigger) || retryWaitingOnly && RoundOccurrence.IsRound(r.WakeCause))
                && (!GoalOccurrence.IsGoal(r.WakeCause) || retryWaitingOnly ||
                    triggers.Any(trigger => GoalOccurrence.IsGoal(trigger.Type) && trigger.Ref == GoalOccurrence.Target(r)))
                && (!retryWaitingOnly || IsWaitingForSlot(r, now)))
            .Select(r => new WakeCandidate(r.WindowEndUtc, RoundOccurrence.IsRound(r.WakeCause) ? r.WakeCause! : Cause(r) ?? ManualRunTrigger,
                r.TriggerRefs, r.Key));

    /// <summary>The round sessions that may still start. Only a pass for rounds plans them, see <see cref="TeamMemberSweepCoordinator.SweepRoundsAsync"/>.</summary>
    private static IEnumerable<WakeCandidate> RoundWakes(string workspaceId, TeamMemberActivationV1 activation,
        IReadOnlyList<TeamMemberTrigger> triggers, DateTime now)
        => triggers.Where(trigger => RoundOccurrence.IsRound(trigger.Type) && trigger.At <= now && trigger.At + RoundOccurrence.StartWithin > now)
            .Select(trigger => new WakeCandidate(trigger.At, trigger.Type, [trigger.Ref],
                RoundOccurrence.Key(workspaceId, activation.InstanceId ?? activation.TeamMemberId, trigger.Type, trigger.Ref)));

    private static bool IsCurrentWake(TeamMemberActivationV1 activation, TeamMemberOccurrenceReceipt receipt)
        => activation.Continues(receipt.DescriptorRevision) && Cause(receipt) is not null;

    private static string? Cause(TeamMemberOccurrenceReceipt receipt)
        => receipt.WakeCause is BaseWake or SelfWake or AlarmWake or GoalOccurrence.Daily or GoalOccurrence.Event ? receipt.WakeCause
            : receipt.TriggerRefs.Contains("cadence") || receipt.TriggerRefs.Contains("investigation") ? BaseWake : null;

    private static DateTime? RequestedWake(TeamMemberActivationV1 activation,
        IReadOnlyList<TeamMemberOccurrenceReceipt> history, TimeZoneInfo zone)
    {
        var lastRun = history.Where(r => !GoalOccurrence.IsGoal(r.WakeCause) && !RoundOccurrence.IsRound(r.WakeCause) && r.State == TeamMemberOccurrenceStates.Completed && r.FinishedAtUtc >= activation.ActivatedAt)
            .MaxBy(r => r.FinishedAtUtc);
        if (lastRun?.RequestedWakeAtUtc is not { } requested || lastRun.FinishedAtUtc is not { } finished ||
            !activation.Continues(lastRun.DescriptorRevision)) return null;

        var earliest = finished + TeamMemberDescriptorValidator.MinimumWakeGap(activation.Descriptor.Cadence);
        var wake = requested > earliest ? requested : earliest;
        var nextBase = NextBase(activation, finished, zone);
        return nextBase is null || wake < nextBase ? wake : null;
    }

    private static DateTime? NextBase(TeamMemberActivationV1 activation, DateTime after, TimeZoneInfo zone)
    {
        var cadence = activation.Descriptor.Cadence;
        var localActivation = TimeZoneInfo.ConvertTimeFromUtc(activation.ActivatedAt, zone);
        var localAfter = TimeZoneInfo.ConvertTimeFromUtc(after, zone);
        var first = localAfter.Date > localActivation.Date ? localAfter.Date : localActivation.Date;
        for (var offset = 0; offset <= TeamMemberReportRhythm.HorizonDays(cadence); offset++)
        {
            var local = first.AddDays(offset).Add(LocalDueTime(cadence));
            if (IsReportDay(activation, local, zone) && LocalToUtc(local, zone) is { } at &&
                at >= activation.ActivatedAt && at > after)
                return at;
        }
        return null;
    }

    private static TimeSpan LocalDueTime(TeamMemberCadenceV1 cadence)
        => TimeSpan.TryParse(cadence.DueAtLocal, out var time) ? time : TimeSpan.Zero;

    private static bool IsReportDay(TeamMemberActivationV1 activation, DateTime local, TimeZoneInfo zone)
    {
        var cadence = activation.Descriptor.Cadence;
        var activationDay = TimeZoneInfo.ConvertTimeFromUtc(activation.ActivatedAt, zone).Date;
        var dueOnActivationDay = LocalToUtc(activationDay.Add(LocalDueTime(cadence)), zone) >= activation.ActivatedAt;
        return TeamMemberReportRhythm.IsReportDay(cadence, activationDay, dueOnActivationDay, local);
    }

    private static DateTime? LocalToUtc(DateTime local, TimeZoneInfo zone)
        => zone.IsInvalidTime(local) ? null : TimeZoneInfo.ConvertTimeToUtc(local, zone);

    private static IReadOnlyList<WakeCandidate> Due(string workspaceId, TeamMemberActivationV1 activation, DateTime now,
        IReadOnlyList<TeamMemberTrigger> triggers, IReadOnlyList<TeamMemberOccurrenceReceipt> history, TimeZoneInfo zone,
        IReadOnlyList<TeamMemberOccurrenceReceipt>? goalHistory = null)
    {
        var wakes = new List<WakeCandidate>();
        var revision = activation.ScheduleRevision();
        void Add(DateTime at, string cause, string reference)
        {
            var key = Key(workspaceId, activation.InstanceId ?? activation.TeamMemberId, at, revision);
            if (cause == AlarmWake) key += "|alarm|" + reference;
            wakes.Add(new(at, cause, [reference], key));
        }
        var cadence = activation.Descriptor.Cadence;
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(now, zone);
        var localActivation = TimeZoneInfo.ConvertTimeFromUtc(activation.ActivatedAt, zone);
        var local = localNow.Date.Add(LocalDueTime(cadence));
        if (local > localNow) local = local.AddDays(-1);
        var elapsed = (local.Date - localActivation.Date).Days;
        if (elapsed >= 0 && LocalToUtc(local, zone) is { } scheduledAt && scheduledAt >= activation.ActivatedAt)
        {
            if (scheduledAt <= now && IsReportDay(activation, local, zone))
                Add(scheduledAt, BaseWake, "cadence");
            var investigationAt = scheduledAt.AddSeconds(1);
            if ((activation.Attributes.Thoroughness >= 4 ||
                 (activation.RoleId ?? activation.Descriptor.Id) == "improvement-scout") &&
                activation.Allowance.InvestigationsPerWeek is > 0 &&
                cadence.Investigation == "P7D" && elapsed % 7 == 0 && investigationAt <= now)
                Add(investigationAt, BaseWake, "investigation");
        }

        if (RequestedWake(activation, history, zone) is { } requestedAt && requestedAt <= now)
            Add(requestedAt, SelfWake, "self-set");

        var priorAlarmRefs = history.Where(r => r.WakeCause == AlarmWake)
            .SelectMany(r => r.TriggerRefs.Except(r.UnreadEvents.Select(e => e.Ref))).ToHashSet(StringComparer.Ordinal);
        var currentTriggers = triggers.Where(t => t.At >= activation.ActivatedAt && t.At <= now).ToArray();
        var goalTriggers = currentTriggers.Where(t => GoalOccurrence.IsGoal(t.Type))
            .GroupBy(t => (t.Type, t.Ref)).Select(group => group.MaxBy(t => t.At)!);
        foreach (var trigger in currentTriggers.Where(t => !GoalOccurrence.IsGoal(t.Type)).Concat(goalTriggers))
        {
            if (GoalOccurrence.IsGoal(trigger.Type))
            {
                var sessions = (goalHistory ?? history).Where(row => GoalOccurrence.Target(row) == trigger.Ref && row.WakeCause == trigger.Type).ToArray();
                // A session that ended because the lead changed does not hold back the current lead.
                var prior = sessions.Where(row => row.Reason != TeamMemberClaimSkip.GoalLeadChanged).ToArray();
                if (prior.Any(row => row.WindowEndUtc >= trigger.At) ||
                    trigger.Type == GoalOccurrence.Event && prior.Any(row => (row.FinishedAtUtc ?? row.ClaimedAtUtc ?? row.CreatedAtUtc) > now.AddHours(-1) ||
                        row.State == TeamMemberOccurrenceStates.Waiting && row.WindowEndUtc.AddDays(7) > now)) continue;
                var key = GoalOccurrence.Key(Key(workspaceId, activation.InstanceId ?? activation.TeamMemberId, trigger.At, revision),
                    trigger.Type, trigger.Ref);
                // A member that leads the goal again needs a key of its own beside the ended session.
                var ended = sessions.Count(row => row.Reason == TeamMemberClaimSkip.GoalLeadChanged
                    && row.WindowEndUtc == trigger.At && Owns(activation, row));
                if (ended > 0) key += "|lead-" + ended;
                wakes.Add(new(trigger.At, trigger.Type, [trigger.Ref], key));
            }
            else if (trigger.Type == ManualRunTrigger)
                Add(trigger.At, ManualRunTrigger, trigger.Ref);
            else if (activation.Descriptor.Alarms?.Contains(trigger.Type, StringComparer.Ordinal) == true &&
                     !priorAlarmRefs.Contains(trigger.Ref))
                Add(trigger.At, AlarmWake, trigger.Ref);
        }
        return wakes.GroupBy(wake => wake.Key)
            .Select(group => group.First() with { Refs = group.SelectMany(wake => wake.Refs).Distinct().ToArray() })
            .ToArray();
    }

    private static State StoreUnread(State state, TeamMemberActivationV1 activation,
        IReadOnlyList<TeamMemberTrigger> triggers, IReadOnlyList<TeamMemberOccurrenceReceipt> history, DateTime now)
    {
        var key = activation.InstanceId ?? activation.TeamMemberId;
        var pending = state.Unread.GetValueOrDefault(key) ?? [];
        var completed = history.Where(r => r.State == TeamMemberOccurrenceStates.Completed).ToArray();
        var read = completed.SelectMany(r => r.TriggerRefs).ToHashSet(StringComparer.Ordinal);
        // Probe references identify a condition. A newer observation of it can inform a later run.
        var lastObserved = completed.SelectMany(r => r.UnreadEvents)
            .GroupBy(e => (e.Type, e.Ref)).ToDictionary(g => g.Key, g => g.Max(e => e.At));
        var known = pending.Select(e => (e.Type, e.Ref)).ToHashSet();
        var additions = triggers.Where(e => e.At >= activation.ActivatedAt && e.At <= now &&
                activation.Descriptor.Triggers.Contains(e.Type, StringComparer.Ordinal) &&
                activation.Descriptor.Alarms?.Contains(e.Type, StringComparer.Ordinal) != true &&
                (e.IsObservation ? e.At > lastObserved.GetValueOrDefault((e.Type, e.Ref)) : !read.Contains(e.Ref)) &&
                known.Add((e.Type, e.Ref)))
            .ToArray();
        if (additions.Length == 0) return state;
        var unread = state.Unread.ToDictionary();
        unread[key] = [.. pending, .. additions];
        return state with { Unread = unread };
    }

    internal TeamMemberOccurrenceReceipt WithUnreadEvents(TeamMemberOccurrenceReceipt receipt, IReadOnlySet<string>? scopedProjects = null)
    {
        if (GoalOccurrence.IsGoal(receipt.WakeCause) || RoundOccurrence.IsRound(receipt.WakeCause)) return receipt;
        lock (_gate)
        {
            var state = Load(receipt.WorkspaceId);
            var events = (state.Unread.GetValueOrDefault(receipt.InstanceId)
                    ?? state.Unread.GetValueOrDefault(receipt.TeamMemberId) ?? [])
                .Where(e => e.Project is null || scopedProjects?.Contains(e.Project) != false)
                .OrderBy(e => e.At).Take(50).ToArray();
            if (events.Length == 0) return receipt;
            return receipt with
            {
                UnreadEvents = events,
                TriggerRefs = receipt.TriggerRefs.Concat(events.Select(e => e.Ref)).Distinct().ToArray(),
                TriggerKinds = receipt.TriggerKinds.Concat(events.Select(e => e.Type)).Distinct().ToArray(),
                FactFloors = receipt.FactFloors.Concat(events.Where(e => e.Floor >= 70)
                        .Select(e => new KeyValuePair<string, int>(e.Ref, e.Floor)))
                    .GroupBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Max(pair => pair.Value), StringComparer.Ordinal),
            };
        }
    }

    private static State MarkRead(State state, TeamMemberOccurrenceReceipt receipt)
    {
        var key = state.Unread.ContainsKey(receipt.InstanceId) ? receipt.InstanceId : receipt.TeamMemberId;
        if (!state.Unread.TryGetValue(key, out var pending)) return state;
        var delivered = receipt.UnreadEvents.Select(e => (e.Type, e.Ref)).ToHashSet();
        var remaining = pending.Where(e => !delivered.Contains((e.Type, e.Ref))).ToArray();
        var unread = state.Unread.ToDictionary();
        if (remaining.Length == 0) unread.Remove(key);
        else unread[key] = remaining;
        return state with { Unread = unread };
    }
}
