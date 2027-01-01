using System.Globalization;
using AgentStudio.TeamMembers;

namespace AgentStudio.MorningRound;

/// <summary>The schedule and the members with a text of the day.</summary>
internal sealed record RoundObjectionFacts(bool Enabled, IReadOnlyList<string> Authors);

/// <summary>The pure rules of a run: when it starts, who is due, and what a session made of its member.</summary>
internal static class RoundRunPolicy
{
    /// <summary>The chief of staff starts this long after the others at the latest.</summary>
    internal static readonly TimeSpan ChiefDelay = TimeSpan.FromMinutes(20);
    /// <summary>
    /// No session for an objection starts later than this after the start of the run. The round is then ready after
    /// 40 minutes: a session takes at most five, and the run looks every 30 seconds.
    /// </summary>
    internal static readonly TimeSpan ObjectionsStartWithin = TimeSpan.FromMinutes(34);
    private static readonly string[] Starts = ["06:00", "07:00", "08:00"];

    /// <summary>The settings to store, or null when a field is missing or unknown.</summary>
    internal static StoredRoundSettings? Settings(RoundSettingsInput? input, DateTime now)
        => input is { Enabled: { } enabled, Days: RoundDays.Working or RoundDays.All, Start: { } start } && Starts.Contains(start)
            ? new(enabled, input.Days, start, now) : null;

    internal static string DailyId(DateOnly day) => "daily-" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static DateOnly LocalDay(DateTime utc, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone));

    private static DateTime StartAt(StoredRoundSettings settings, DateOnly day, TimeZoneInfo zone)
        => RoundOccurrence.StartAt(day, TimeOnly.ParseExact(settings.Start, "HH:mm", CultureInfo.InvariantCulture), zone);

    /// <summary>The next start of the schedule after now; null while the round is off.</summary>
    internal static DateTime? NextStart(StoredRoundSettings settings, DateTime now, TimeZoneInfo zone)
        => !settings.Enabled ? null : Enumerable.Range(0, 8).Select(LocalDay(now, zone).AddDays)
            .Where(day => RoundOccurrence.IsRoundDay(day, settings.Days == RoundDays.All))
            .Select(day => StartAt(settings, day, zone)).First(at => at > now);

    /// <summary>
    /// The run of today that has to start now, with its start time. A run that is still open holds it back, and it
    /// starts when that one ends. Null when it is not due, ran already or the round was changed after its start time.
    /// </summary>
    internal static (DateOnly Day, DateTime StartsAt)? Due(StoredRoundSettings settings, IReadOnlyList<StoredRoundRun> runs, DateTime now, TimeZoneInfo zone)
    {
        var day = LocalDay(now, zone);
        if (!settings.Enabled || !RoundOccurrence.IsRoundDay(day, settings.Days == RoundDays.All)
            || runs.Any(run => run.IsOpen || run.Id == DailyId(day))) return null;
        var start = StartAt(settings, day, zone);
        if (start > now || start < settings.ChangedAtUtc) return null;
        return (day, runs.Where(run => run.StartedAtUtc <= start).Select(run => run.FinishedAtUtc!.Value).Append(start).Max());
    }

    /// <summary>A new run. The chief of staff waits for the others, and starts at once when it is alone.</summary>
    internal static StoredRoundRun New(string id, DateOnly day, DateTime startsAt, RoundStartedBy by, bool overLimit,
        IReadOnlyList<TeamMemberActivationV1> members)
    {
        var others = members.Any(member => RoundTeam.RoleOf(member) != RoundTeam.ChiefOfStaff);
        return new(id, day, startsAt, members.Count == 0 ? startsAt : null, by, overLimit, members.Select(member =>
            new StoredRoundMember(RoundTeam.InstanceOf(member), RoundTeam.RoleOf(member),
                others && RoundTeam.RoleOf(member) == RoundTeam.ChiefOfStaff ? null : startsAt)).ToArray());
    }

    /// <summary>Sets the start time of the chief of staff: when the others are finished, at the latest after <see cref="ChiefDelay"/>.</summary>
    internal static StoredRoundRun WithChiefDue(StoredRoundRun run, DateTime now)
    {
        if (run.Members.FirstOrDefault(member => member.DueAtUtc is null) is not { } chief) return run;
        var latest = run.StartedAtUtc + ChiefDelay;
        var others = run.Members.Where(member => member != chief).ToArray();
        var due = others.Any(member => member.IsOpen) ? latest : others.Max(member => member.FinishedAtUtc ?? run.StartedAtUtc);
        if (due > latest) due = latest;
        return due > now ? run : Replace(run, chief with { DueAtUtc = due });
    }

    internal static StoredRoundRun Replace(StoredRoundRun run, StoredRoundMember changed)
    {
        IReadOnlyList<StoredRoundMember> In(IReadOnlyList<StoredRoundMember> sessions)
            => sessions.Select(session => session.InstanceId == changed.InstanceId && session.Step == changed.Step ? changed : session).ToArray();
        return changed.Step is null ? run with { Members = In(run.Members) } : run with { ObjectionSessions = In(run.ObjectionSessions!) };
    }

    /// <summary>Why the sessions of a run that have not started may not start any more; null while they may.</summary>
    internal static string? StopReason(StoredRoundRun run, bool enabled, DateTime now)
        => !enabled ? RoundOccurrence.SwitchedOff
            : run.ObjectionSessions is not null && ObjectionsOver(run, now) ? RoundOccurrence.TimeOver : null;

    /// <summary>
    /// The next step after the texts. Every member with a text of this run is asked once for an objection. When all
    /// have none, the quality lead looks once more for the weakest proof. A run without the chief of staff or
    /// with nobody to object to asks nobody.
    /// </summary>
    internal static StoredRoundRun WithObjections(StoredRoundRun run, RoundObjectionFacts facts, DateTime now)
    {
        if (!run.IsOpen || run.Objections is not null || run.Sessions.Any(session => session.IsOpen)) return run;
        if (run.ObjectionSessions is not { } sessions)
        {
            var asked = facts.Authors.Count < 2 || run.Members.All(member => member.RoleId != RoundTeam.ChiefOfStaff) ? []
                : run.Members.Where(member => member.State == RoundRunMemberStates.Written && facts.Authors.Contains(member.InstanceId)).ToArray();
            if (asked.Length == 0) return run;
            return Held() is { } reason
                ? run with { ObjectionSessions = [], Objections = new(RoundObjectionStates.Skipped, reason) }
                : run with { ObjectionSessions = asked.Select(member => Ask(member, RoundSteps.Objection)).ToArray() };
        }

        if (sessions.Any(session => session.State == RoundRunMemberStates.Objected)) return run with { Objections = new(RoundObjectionStates.Raised) };
        var proof = sessions.FirstOrDefault(session => session.Step == RoundSteps.Proof);
        if (proof is null && sessions.Any(session => session.State == RoundRunMemberStates.None)
            && sessions.FirstOrDefault(session => session.RoleId == RoundTeam.QualityLead) is { } quality && Held() is null)
            return run with { ObjectionSessions = [.. sessions, Ask(quality, RoundSteps.Proof)] };
        var nobody = proof?.State == RoundRunMemberStates.None
            || sessions.Where(session => session.Step == RoundSteps.Objection).All(session => session.State == RoundRunMemberStates.None);
        return run with
        {
            Objections = nobody ? new(RoundObjectionStates.None)
                : new(RoundObjectionStates.Failed, sessions.Last(session => session.State == RoundRunMemberStates.Failed).Reason),
        };

        StoredRoundMember Ask(StoredRoundMember member, string step) => new(member.InstanceId, member.RoleId, now) { Step = step };

        string? Held() => !facts.Enabled ? RoundOccurrence.SwitchedOff
            : ObjectionsOver(run, now) ? RoundOccurrence.TimeOver
            : null;
    }

    /// <summary>Whether nothing of the run is left to do; read it after <see cref="WithObjections"/>.</summary>
    internal static bool IsDone(StoredRoundRun run)
        => !run.Sessions.Any(session => session.IsOpen) && (run.ObjectionSessions is null || run.Objections is not null);

    private static bool ObjectionsOver(StoredRoundRun run, DateTime now) => now >= run.StartedAtUtc + ObjectionsStartWithin;

    /// <summary>Whether a member's session may still start at this time.</summary>
    internal static bool MayStart(StoredRoundMember member, DateTime now)
        => member is { State: RoundRunMemberStates.Waiting, DueAtUtc: { } due } && due <= now && now < due + RoundOccurrence.StartWithin;

    /// <summary>The member after its session; <paramref name="publishing"/> says that the text is accepted but not stored yet.</summary>
    internal static StoredRoundMember Read(StoredRoundMember member, TeamMemberOccurrenceReceipt? session, bool publishing, DateTime now)
    {
        if (!member.IsOpen) return member;
        if (session is null)
            return member.DueAtUtc is { } due && now >= due + RoundOccurrence.StartWithin ? member.Fail(RoundOccurrence.NoHost, now) : member;
        var read = member with { StartedAtUtc = session.ClaimedAtUtc, Tokens = session.Tokens };
        return session.State switch
        {
            TeamMemberOccurrenceStates.Claimed => read with { State = RoundRunMemberStates.Running },
            TeamMemberOccurrenceStates.Completed when publishing => read with { State = RoundRunMemberStates.Running },
            TeamMemberOccurrenceStates.Completed => read with { State = RoundRunMemberStates.Written, FinishedAtUtc = session.FinishedAtUtc ?? now },
            TeamMemberOccurrenceStates.Failed => read.Fail(session.Reason ?? "model-call-failed", session.FinishedAtUtc ?? session.LastNoCallAtUtc ?? now),
            _ => member,
        };
    }

    /// <summary>The own values of a member in its newest written text, and in the ones of an earlier day and of a week ago.</summary>
    internal static RoundPast? LastText(IReadOnlyList<StoredRoundRun> runs, string instanceId, Func<DateOnly, bool> day)
        => runs.Where(run => day(run.Date)).OrderByDescending(run => run.StartedAtUtc)
            .Select(run => (run.Date, Member: run.Members.FirstOrDefault(member => member.InstanceId == instanceId
                && member is { State: RoundRunMemberStates.Written, Values: not null })))
            .Where(row => row.Member is not null).Select(row => new RoundPast(row.Date, row.Member!.Values!)).FirstOrDefault();

    /// <summary>Whether a fact came, went or has another value since the last text; a member without one has news.</summary>
    internal static bool HasNews(IReadOnlyDictionary<string, string> current, RoundPast? last)
        => last is null || current.Count != last.Values.Count
            || current.Any(entry => !last.Values.TryGetValue(entry.Key, out var before) || before != entry.Value);

    /// <summary>When objections are possible, the quality lead may also need a second look if nobody objects.</summary>
    internal static RoundRunPlan Plan(IReadOnlyList<RoundMemberBudget> members, bool hasOtherAuthor = false)
    {
        var objections = (members.Count >= 2 || hasOtherAuthor) && members.Any(member => member.RoleId == RoundTeam.ChiefOfStaff);
        var budgets = members.Select(member =>
        {
            var estimate = RoundOccurrence.SessionTokens;
            if (objections) estimate += RoundOccurrence.ObjectionTokens;
            if (objections && member.RoleId == RoundTeam.QualityLead) estimate += RoundOccurrence.ObjectionTokens;
            return new RoundMemberEstimate(member.InstanceId, member.RoleId, member.TokensLeft, estimate);
        }).ToArray();
        return new(budgets.Select(member => member.InstanceId).ToArray(), budgets.Sum(member => member.EstimatedTokens),
            budgets.Sum(member => member.TokensLeft), budgets, budgets.Any(member => member.TokensLeft < member.EstimatedTokens));
    }
}
