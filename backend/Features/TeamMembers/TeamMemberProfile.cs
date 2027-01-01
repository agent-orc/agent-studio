using AgentStudio.DecisionRecords;
using AgentStudio.Tokens;

namespace AgentStudio.TeamMembers;

internal sealed record TeamMemberProfile(DateTime MemberSinceUtc, int Runs, int ActiveDays, int Notes, int Lessons,
    ProfileDecisions Decisions, IReadOnlyList<ProfileWeek> Weeks, IReadOnlyList<ProfileModel> Models,
    ProfileContext? LastContext, ProfileCosts Costs, IReadOnlyList<ProfileName> Names)
{
    /// <summary>The model a run of a member without a recorded model would use now; null without a route.</summary>
    public ProfilePlannedModel? PlannedModel { get; init; }

    internal static TeamMemberProfile Build(TeamMemberActivationV1 member, IReadOnlyList<TeamMemberLogEntryV1> log,
        IReadOnlyList<TeamMemberNote> notes, IReadOnlyList<TeamMemberDecisionV1> items,
        IReadOnlyList<StudioDecisionRecord> decisions, IReadOnlyList<TeamMemberOccurrenceReceipt> ledger,
        TeamMemberBudgetTeamMember? budget, DateTime now, ITokenPricing? pricing)
    {
        var history = member.History.OrderBy(change => change.At).ToArray();
        var since = history.FirstOrDefault()?.At ?? member.ActivatedAt;
        var entries = log.Select(row => row.Event).Where(evt => evt.AtUtc <= now).ToArray();
        var starts = entries.Where(evt => evt.Kind == "run-start").ToArray();
        var activeDays = starts.Where(run => (history.LastOrDefault(change => change.At <= run.AtUtc)?.State ??
                (member.PausedAt <= run.AtUtc ? member.State : TeamMemberStates.Active))
                is TeamMemberStates.Active or TeamMemberStates.Shadow)
            .Select(run => run.AtUtc.Date).Distinct().Count();

        var outcomes = DecisionsFor(items, decisions).ToArray();
        var weekStart = TeamMemberSchedulingService.WeekStart(now);
        var noteDates = NoteDates(entries, notes);
        var sessions = ReadSessions(entries, ledger, pricing).ToArray();
        var weeks = Enumerable.Range(0, 4).Select(index =>
        {
            var start = weekStart.AddDays(7 * (index - 3));
            var end = start.AddDays(7);
            var cost = sessions.Where(session => InWeek(session.At, start, end)).ToArray();
            return new ProfileWeek(start, noteDates.Count(date => InWeek(date, start, end)),
                OutcomeCounts(outcomes, start, end).AcceptancePercent, cost.Sum(session => session.Usd ?? 0),
                cost.Count(session => session.Usd is null));
        }).ToArray();

        var priced = sessions.Where(session => session.Usd is not null).ToArray();
        var costs = new ProfileCosts(sessions.LastOrDefault()?.Usd,
            priced.Length == 0 ? null : priced.Average(session => session.Usd),
            weeks[^1].PricedUsd, weeks[^1].UnknownPriceSessions, budget?.UsedTokens ?? 0,
            budget?.AllowanceTokens ?? member.Allowance.TokensPerWeek);

        return new(since, starts.Length, activeDays, notes.Count, notes.Count(note => note.Kind == "lesson"),
            OutcomeCounts(outcomes, now.AddDays(-28), now.AddTicks(1)), weeks, ModelHistory(member, entries, decisions),
            ReadLastContext(entries), costs, NameHistory(member, since, history.FirstOrDefault()?.Actor ?? member.ActivatedBy));
    }

    /// <summary>
    /// The profile of one member as the profile route and the People partner monthly review
    /// read it (AGT-4984): its log, current notes, decisions, ledger and this week's budget.
    /// </summary>
    internal static TeamMemberProfile Read(string workspace, TeamMemberActivationV1 member, TeamMemberSchedulingService scheduling,
        TeamMemberNotesService notes, TeamMemberItemStore items, TeamMemberGoalDecisionStore goals, StudioDecisionStore decisions,
        ITokenPricing pricing, DateTime now, bool projectNotes = true)
    {
        var id = member.InstanceId!;
        var currentNotes = projectNotes && notes.IsAvailable(member)
            ? notes.ReadForOwner(member).Select(row => row.Note).ToArray() : [];
        var (log, ledger) = scheduling.ProfileRecords(workspace, member);
        var budget = scheduling.Budget(workspace, now, null, [member]).TeamMembers.GetValueOrDefault(id);
        return Build(member, log, currentNotes, MemberDecisions(workspace, id, items, goals),
            decisions.List(StudioVersionKinds.TeamMember, id), ledger, budget, now, pricing);
    }

    /// <summary>The member's own decisions: its decision items and goal draft decisions.</summary>
    internal static TeamMemberDecisionV1[] MemberDecisions(string workspace, string id, TeamMemberItemStore items,
        TeamMemberGoalDecisionStore goals) =>
        items.List(workspace).Where(item => item.InstanceId == id && TeamMemberDecisionV1.Includes(item))
            .Select(TeamMemberDecisionV1.FromItem).Concat(goals.Read(id)).ToArray();

    private static bool InWeek(DateTime at, DateTime start, DateTime end) => at >= start && at < end;

    private static IEnumerable<DateTime> NoteDates(IEnumerable<TeamMemberLogEventV1> log, IReadOnlyList<TeamMemberNote> notes)
    {
        var additions = log.Where(evt => evt.Kind == "notes").SelectMany(evt => evt.MemoryWrites
            .Where(write => write.StartsWith("added ", StringComparison.Ordinal) || write.StartsWith("copied ", StringComparison.Ordinal))
            .Select(write => (Id: write[(write.IndexOf(' ') + 1)..], evt.AtUtc))).ToArray();
        var logged = additions.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        return additions.Select(row => row.AtUtc).Concat(notes.Where(note => !logged.Contains(note.Id))
            .Select(note => note.Created.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)));
    }

    private sealed record DecisionFact(DateTime CreatedAt, DateTime OutcomeAt, string? Outcome);

    private static IEnumerable<DecisionFact> DecisionsFor(IReadOnlyList<TeamMemberDecisionV1> items,
        IReadOnlyList<StudioDecisionRecord> decisions)
    {
        var linked = items.Where(item => item.DecisionId is not null)
            .ToLookup(item => item.DecisionId, StringComparer.OrdinalIgnoreCase);
        var ids = decisions.Select(record => record.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.Where(item => item.DecisionId is null || !ids.Contains(item.DecisionId)))
            yield return FromItem(item);
        // AGT-4984: a People partner proposal about the member is not one of its decisions.
        foreach (var record in decisions.Where(record => record.Timeline[0].MemberProposal is null))
        {
            var last = record.Timeline[^1];
            if (record.Status == StudioDecisionStatuses.Overridden)
                yield return new(record.Timeline[0].AtUtc, last.AtUtc, "overridden");
            else if (linked[record.Id].FirstOrDefault() is { } item)
                yield return FromItem(item);
            else
                yield return new(record.Timeline[0].AtUtc, last.AtUtc,
                    last.Deciders.Any(actor => actor.Kind is "owner" or "operator") ? last.Choice : null);
        }
    }

    private static DecisionFact FromItem(TeamMemberDecisionV1 item) =>
        new(item.CreatedAtUtc, item.OwnerDecision?.AtUtc ?? item.CreatedAtUtc, item.OwnerDecision?.Outcome);

    private static ProfileDecisions OutcomeCounts(IReadOnlyList<DecisionFact> decisions, DateTime from, DateTime to)
    {
        var resolved = decisions.Where(row => InWeek(row.OutcomeAt, from, to)).ToArray();
        var accepted = resolved.Count(row => row.Outcome == "accepted");
        var overridden = resolved.Count(row => row.Outcome is "rejected" or "changed" or "overridden");
        return new(decisions.Count(row => InWeek(row.CreatedAt, from, to) ||
            InWeek(row.OutcomeAt, from, to) && row.Outcome is "accepted" or "rejected" or "changed" or "overridden"),
            accepted, overridden,
            accepted + overridden == 0 ? null : Math.Round(100d * accepted / (accepted + overridden), 1));
    }

    private static IReadOnlyList<ProfileModel> ModelHistory(TeamMemberActivationV1 member,
        IReadOnlyList<TeamMemberLogEventV1> log, IReadOnlyList<StudioDecisionRecord> decisions)
    {
        var instance = member.InstanceId ?? member.TeamMemberId;
        var attributed = decisions.SelectMany(record => record.Deciders
            .Where(decider => decider.Kind == "team-member" && decider.Model is not null && decider.Identity == instance)
            .Select(decider => (record.Id, Decider: decider))).ToArray();
        var periods = new List<ProfileModel>();
        var observations = log.Where(evt => evt.Kind == "model-change" || TeamMemberSchedulingService.IsModelRun(evt))
            .Select(evt => (Model: evt.Model!, evt.ThinkingLevel, At: evt.AtUtc))
            .Concat(attributed.Select(row => (Model: row.Decider.Model!, row.Decider.ThinkingLevel, At: row.Decider.AtUtc)))
            .OrderBy(row => row.At);
        foreach (var (model, level, at) in observations)
        {
            if (periods.LastOrDefault() is { } prior)
            {
                if (prior.Model == model && prior.ThinkingLevel == level) continue;
                periods[^1] = prior with { ToUtc = at };
            }
            periods.Add(new(model, level, at, null, 0));
        }

        return periods.Select(period => period with
        {
            Decisions = attributed.Where(row => row.Decider.Model == period.Model &&
                row.Decider.ThinkingLevel == period.ThinkingLevel && row.Decider.AtUtc >= period.FromUtc &&
                (period.ToUtc is null || row.Decider.AtUtc < period.ToUtc))
                .Select(row => row.Id).Distinct().Count(),
        }).Reverse().ToArray();
    }

    private static ProfileContext? ReadLastContext(IReadOnlyList<TeamMemberLogEventV1> log)
    {
        var index = log.Count - 1;
        while (index >= 0 && log[index].Kind != "run-start") index--;
        if (index < 0) return null;
        var start = log[index];
        var sources = start.ReadSources ?? start.SourceIds.Select(reference =>
            new StudioDecisionSource("source", reference, "")).ToArray();
        return new(start.AtUtc, [.. sources, .. log.Skip(index + 1)
            .Where(evt => evt.OccurrenceKey == start.OccurrenceKey && evt.Kind == "context-read")
            .SelectMany(evt => evt.ReadSources ?? [])], start.OmittedSources);
    }

    private sealed record SessionCost(DateTime At, double? Usd);

    private static IEnumerable<SessionCost> ReadSessions(IReadOnlyList<TeamMemberLogEventV1> log,
        IReadOnlyList<TeamMemberOccurrenceReceipt> ledger, ITokenPricing? pricing)
    {
        var starts = log.Where(evt => evt.Kind == "run-start").ToLookup(evt => evt.OccurrenceKey);
        var billed = ledger.Where(row => row.State is TeamMemberOccurrenceStates.Completed or TeamMemberOccurrenceStates.Failed &&
            (row.FinishedAtUtc is not null || row.Tokens > 0 || row.CostUsd is not null)).ToArray();
        var billedKeys = billed.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        var endEvents = log.Where(evt => evt.Kind == "run-end").ToLookup(evt => evt.OccurrenceKey);
        return billed.Select(row => new SessionCost(row.ClaimedAtUtc ?? starts[row.Key].LastOrDefault()?.AtUtc ?? row.CreatedAtUtc,
                row.CostUsd ?? (row.UsageMetered == false || row.Tokens == 0 ? null : TeamMemberStatsProjection.Price(row, pricing))))
            .Concat(endEvents.Where(group => !billedKeys.Contains(group.Key) && starts.Contains(group.Key))
                .Select(group => new SessionCost(starts[group.Key].Last().AtUtc,
                    group.Last().CostUsd ?? (group.Last().Model is null && group.Last().State == TeamMemberOccurrenceStates.Completed
                        ? 0 : null))))
            .OrderBy(session => session.At);
    }

    private static IReadOnlyList<ProfileName> NameHistory(TeamMemberActivationV1 member, DateTime since, string actor)
    {
        var changes = member.NameHistory.Where(change => change.OldName != change.NewName || change.OldHandle != change.NewHandle)
            .OrderBy(change => change.At).ToArray();
        if (changes.Length == 0)
            return [new(member.Name ?? member.DisplayName ?? member.TeamMemberId, member.Handle, since, null, actor)];
        var rows = new List<ProfileName> { new(changes[0].OldName, changes[0].OldHandle, since, changes[0].At, actor) };
        for (var index = 0; index < changes.Length; index++)
        {
            var change = changes[index];
            rows.Add(new(change.NewName, change.NewHandle, change.At,
                index + 1 < changes.Length ? changes[index + 1].At : null, change.Actor));
        }
        rows.Reverse();
        return rows;
    }
}

internal sealed record ProfileDecisions(int Count, int Accepted, int Overridden, double? AcceptancePercent);
internal sealed record ProfileWeek(DateTime StartUtc, int Notes, double? AcceptancePercent, double PricedUsd, int UnknownPriceSessions);
internal sealed record ProfileModel(string Model, string? ThinkingLevel, DateTime FromUtc, DateTime? ToUtc, int Decisions);
internal sealed record ProfilePlannedModel(string Model, string? ThinkingLevel);
internal sealed record ProfileContext(DateTime AtUtc, IReadOnlyList<StudioDecisionSource> Sources, IReadOnlyList<string>? Omitted);
internal sealed record ProfileCosts(double? LastSessionUsd, double? AverageSessionUsd, double ThisWeekPricedUsd,
    int ThisWeekUnknownPriceSessions, long ThisWeekTokens, long WeeklyBudgetTokens);
internal sealed record ProfileName(string Name, string? Handle, DateTime FromUtc, DateTime? ToUtc, string Actor);
