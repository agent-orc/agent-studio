using AgentStudio.Goals;
using AgentStudio.Milestones;
using AgentStudio.Registry;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5418: what the Work tab of the Team page shows beside the list: the sessions that run and come next,
/// who works on a goal and what they said last, and what came of every result. A session that started and
/// failed is part of this activity; one that never started is not.
/// </summary>
internal sealed partial class TeamBriefReadModel
{
    internal const int NextLimit = 8;
    private static readonly TimeSpan NextWithin = TimeSpan.FromDays(7);

    internal TeamBriefResponse ReadWork(HttpContext context, string workspaceId)
    {
        var view = View(context, workspaceId);
        var zone = TeamMemberSchedulingService.WorkspaceZone(settings, view.WorkspaceId);
        var results = Results(view, view.Members);
        var planned = view.Members.ToDictionary(member => member.InstanceId!, member => Planned(view, member, zone), StringComparer.Ordinal);
        var proposals = items.List(view.WorkspaceId)
            .Where(item => item.Kind is TeamMemberItemKinds.Proposal or TeamMemberItemKinds.DecisionRequest).ToArray();
        var byRun = proposals.SelectMany(item => item.History.Select(change => change.OccurrenceKey).Distinct()
            .Select(run => (Run: run, Item: item))).ToLookup(pair => pair.Run, pair => pair.Item, StringComparer.Ordinal);
        var goalViews = view.Projects.SelectMany(project => view.GoalList(project).Select(goal => (Project: project, Goal: goal)))
            .ToDictionary(pair => (pair.Project.Id, pair.Goal.Key));
        var budget = scheduling.Budget(view.WorkspaceId, view.Now, quota.Snapshot(view.WorkspaceId).Limits?.ModelTokensPerWeek, view.Members);
        var answer = Read(context, view, results);
        return answer with
        {
            Goals = answer.Goals.Select(row => row.Kind == TeamBriefGoalKinds.Goal
                ? WithWork(view, row, goalViews[(row.Project, row.Key)].Goal) : row).ToArray(),
            // The running sessions stand in Next here, and this view starts no chat.
            Members = answer.Members.Select(member => member with { Session = null, Chat = null }).ToArray(),
            Activity = results.Select(result => (result.Result.At, result.Result.Member, Read: (Func<TeamBriefResult>)(() =>
                    WithDocument(view, result.Resolve()) with { Result = Outcome(result, byRun) })))
                .Concat(Failed(view, planned))
                .OrderByDescending(row => row.At).ThenBy(row => row.Member, StringComparer.Ordinal)
                .Take(ActivityLimit).Select(row => row.Read()).ToArray(),
            Today = FinishedToday(view, zone),
            ProposalsOpen = proposals.Count(item => TeamMemberItemStates.IsDecidable(item.State) && CanRead(view, item)
                && view.Members.Any(member => member.OwnsRecord(item.TeamMemberId, item.InstanceId))),
            Week = new(budget.UsedTokens, budget.PoolTokens),
            Next = Next(view, planned),
        };
    }

    private static TeamBriefResult WithDocument(TeamView view, TeamBriefResult result)
        => result.Target is { Kind: TeamBriefTargets.Document } target
            ? result with { Target = target with { Id = view.Document(target.Project, target.Key)?.Id } } : result;

    /// <summary>The goal with its people, its steps and its last report.</summary>
    private TeamBriefGoal WithWork(TeamView view, TeamBriefGoal row, GoalView goal)
    {
        var leadHandle = goal.TeamLeadInstance ?? goal.Owner;
        var lead = Person(view, leadHandle, goal.OwnerName);
        var leadMember = view.Members.FirstOrDefault(member => TeamView.Answers(member, leadHandle))?.InstanceId;
        var report = journalStore.List(row.Project, goal.Key).Where(entry => entry.Kind == GoalJournalKinds.TeamLeadReport)
            .MaxBy(entry => entry.At);
        var text = view.Text.Sentence(report?.Text.Split('\n')[0], TeamBriefText.ReportLimit);
        return row with
        {
            Lead = lead is null ? null : lead with { Member = leadMember },
            // Only the phone reads these; Lead names the person here.
            Responsible = null,
            WaitsForKeys = null,
            // An unresolved contributor has its stored id as name, which says nothing to a person.
            Contributors = goal.Contributors.Select((handle, index) => Person(view, handle,
                    goal.ContributorNames.ElementAtOrDefault(index) is { } name && name != handle ? name : null))
                .OfType<TeamBriefPerson>().Where(person => person != lead).Distinct().ToArray(),
            Due = goal.TargetDate,
            StepList = goal.Milestones.OrderBy(step => step.Due, StringComparer.Ordinal)
                .Select(step => new TeamBriefStep(view.Text.Title(step.Title), step.Due, step.DisplayState)).ToArray(),
            LastReport = report is not null && text.Length > 0 ? new(report.At, By(view, report), text) : null,
        };
    }

    private static TeamBriefPerson? Person(TeamView view, string handle, string? name)
        => view.Members.FirstOrDefault(member => TeamView.Answers(member, handle)) is { } member
            ? new(TeamView.Name(member))
            : string.IsNullOrWhiteSpace(name) ? null : new(name);

    private static bool CanRead(TeamView view, TeamMemberItemV1 item)
        => item.Project is null || view.Projects.Any(project => string.Equals(project.Id, item.Project, StringComparison.OrdinalIgnoreCase)
            || string.Equals(project.DisplayName, item.Project, StringComparison.OrdinalIgnoreCase));

    private static string Outcome(PendingResult result, ILookup<string, TeamMemberItemV1> byRun)
        => result.MilestoneState is { } milestone ? TeamBriefWorkPolicy.MilestoneOutcome(milestone)
            : TeamBriefWorkPolicy.ProposalOutcome(result.Run is { } run ? byRun[run].Select(item => item.State).ToArray() : []);

    private static bool Ran(TeamMemberOccurrenceReceipt receipt)
        => receipt is { ClaimedAtUtc: not null, FinishedAtUtc: not null,
            State: TeamMemberOccurrenceStates.Completed or TeamMemberOccurrenceStates.Failed };

    /// <summary>The checks of a Card steward run outside the scheduler and stand only in the member's log.</summary>
    private IEnumerable<(TeamMemberActivationV1 Member, TeamMemberLogEventV1 Run)> CardChecks(TeamView view)
        => view.Members.Where(CardStewardRole.Is).SelectMany(member => scheduling.ProfileRecords(view.WorkspaceId, member).Log
            .Where(entry => entry.Event is { Kind: "run-end", TriggerRefs.Count: > 0 }).Select(entry => (member, entry.Event)));

    private int FinishedToday(TeamView view, TimeZoneInfo zone)
    {
        DateTime Day(DateTime at) => TimeZoneInfo.ConvertTimeFromUtc(at, zone).Date;
        var today = Day(view.Now);
        return view.Receipts(scheduling).Count(receipt => Ran(receipt) && Day(receipt.FinishedAtUtc!.Value) == today
                && view.Members.Any(member => member.OwnsRecord(receipt.TeamMemberId, receipt.InstanceId)))
            + CardChecks(view).Count(check => Day(check.Run.AtUtc) == today);
    }

    private IEnumerable<(DateTime At, string Member, Func<TeamBriefResult> Read)> Failed(TeamView view,
        IReadOnlyDictionary<string, IReadOnlyList<TeamMemberPlannedSession>> planned)
    {
        foreach (var member in view.Members)
        {
            var own = view.Receipts(scheduling).Where(receipt => Ran(receipt)
                && member.OwnsRecord(receipt.TeamMemberId, receipt.InstanceId)).ToArray();
            foreach (var receipt in own.Where(receipt => receipt.State == TeamMemberOccurrenceStates.Failed))
            {
                var (at, goal) = (receipt.FinishedAtUtc!.Value, GoalOccurrence.Target(receipt));
                var round = RoundOccurrence.IsRound(receipt.WakeCause);
                yield return (at, member.InstanceId!, () => new(at, member.InstanceId!, goal is not null
                    ? "Could not finish the goal check."
                    : RoundOccurrence.Target(receipt) is { Step: not null } ? "Could not finish the objection for the morning round."
                    : round ? "Could not finish the text for the morning round."
                    : TeamMemberSchedulingService.SessionCause(receipt) == TeamMemberSchedulingService.ManualRunTrigger
                        ? "Could not finish the session a person asked for." : "Could not finish the regular look.")
                {
                    Target = goal is null ? null : GoalTarget(view, goal),
                    Result = TeamBriefOutcomes.Failed,
                    Reason = TeamBriefWorkPolicy.FailureReason(receipt.Reason),
                    // The next round is a text for another day, so it is no second try.
                    NextTryAt = round ? null : TeamBriefWorkPolicy.NextTry(at, goal, own, planned[member.InstanceId!]),
                });
            }
        }
        foreach (var (member, run) in CardChecks(view).Where(check => check.Run.State == TeamMemberOccurrenceStates.Failed))
            yield return (run.AtUtc, member.InstanceId!, () => new(run.AtUtc, member.InstanceId!, "Could not finish the check of a card.")
            {
                Target = view.Target(run.TriggerRefs[0]),
                Result = TeamBriefOutcomes.Failed,
                Reason = TeamBriefWorkPolicy.FailureReason(run.Reason),
            });
    }

    private static TeamBriefTarget? GoalTarget(TeamView view, string reference)
        => GoalOccurrence.ParseReference(reference) is { } goal ? view.Target(goal.Key) : null;

    /// <summary>The sessions of a member that works, until the end of the week ahead; none for a member that stands still.</summary>
    private IReadOnlyList<TeamMemberPlannedSession> Planned(TeamView view, TeamMemberActivationV1 member, TimeZoneInfo zone)
    {
        if (!view.Standing.Members.First(row => row.InstanceId == member.InstanceId).Works) return [];
        var until = view.Now + NextWithin;
        var sessions = TeamMemberSchedulingService.PlannedSessions(member, view.Receipts(scheduling), view.Now, until, zone).ToList();
        if (scheduling.RunRequest(view.WorkspaceId, member.InstanceId!) is { } asked)
            sessions.Add(new(asked.At, TeamMemberSchedulingService.ManualRunTrigger, null, false));
        if (!TeamMemberSchedulingService.KeepsRhythm(member)) return sessions;
        var today = TimeZoneInfo.ConvertTimeFromUtc(view.Now, zone).Date;
        var days = Enumerable.Range(0, NextWithin.Days + 1).Select(day => GoalOccurrence.DailyAt(today.AddDays(day), zone))
            .OfType<DateTime>().Where(at => at > view.Now && at <= until).ToArray();
        foreach (var project in view.Projects.Where(project => TeamMemberGroundsPolicy.AllowsProject(member, project.Id, project.DisplayName)))
            foreach (var goal in view.GoalList(project).Where(goal => GoalOccurrence.Leads(goal, member)))
                sessions.AddRange(days.Select(at => new TeamMemberPlannedSession(at, GoalOccurrence.Daily,
                    GoalOccurrence.Reference(project.Id, goal.Key), false)));
        return sessions;
    }

    private TeamBriefSession Session(TeamView view, TeamMemberActivationV1 member, DateTime at, bool running, string? cause, string? goal, bool retry)
        => new(member.InstanceId!, at, running,
            TeamBriefWorkPolicy.Kind(cause, retry, TeamMemberDescriptorValidator.ReportPeriod(member.Descriptor.Cadence)))
        {
            Target = goal is not null ? GoalTarget(view, goal)?.Title
                : member.Place is { Kind: TeamMemberPlaces.Project } place
                    ? view.Projects.FirstOrDefault(project => project.Id == place.Id)?.DisplayName : null,
        };

    /// <summary>The sessions that run now, the longest running first.</summary>
    private IEnumerable<TeamBriefSession> Running(TeamView view)
        => view.Receipts(scheduling).Where(receipt => TeamMemberSchedulingService.IsActiveClaim(receipt, view.Now))
            .OrderBy(receipt => receipt.ClaimedAtUtc)
            .Select(receipt => (Receipt: receipt, Member: view.Members.FirstOrDefault(member => member.OwnsRecord(receipt.TeamMemberId, receipt.InstanceId))))
            .Where(row => row.Member is not null)
            .Select(row => Session(view, row.Member!, row.Receipt.ClaimedAtUtc!.Value, true, TeamMemberSchedulingService.SessionCause(row.Receipt),
                GoalOccurrence.Target(row.Receipt), row.Receipt.RefusedAnswers is { Count: > 0 }));

    private TeamBriefSession? Running(TeamView view, TeamMemberActivationV1 member)
        => Running(view).FirstOrDefault(session => session.Member == member.InstanceId);

    private IReadOnlyList<TeamBriefSession> Next(TeamView view, IReadOnlyDictionary<string, IReadOnlyList<TeamMemberPlannedSession>> planned)
    {
        var coming = view.Members.SelectMany(member => planned[member.InstanceId!].Select(session => (Member: member, Session: session)))
            .OrderBy(row => row.Session.AtUtc).ThenBy(row => TeamView.Name(row.Member), StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Session.Target, StringComparer.Ordinal)
            .Select(row => Session(view, row.Member, row.Session.AtUtc, false, row.Session.Cause, row.Session.Target, row.Session.Retry));
        return Running(view).Concat(coming).Take(NextLimit).ToArray();
    }
}
