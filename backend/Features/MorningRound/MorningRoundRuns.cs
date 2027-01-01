using System.Threading.Channels;
using AgentStudio.TeamMembers;

namespace AgentStudio.MorningRound;

/// <summary>What a request for a run led to: a run id, or the reason why none started.</summary>
internal sealed record RoundStart(string? RunId, string? Refusal = null, RoundRunPlan? Plan = null);

/// <summary>
/// Carries the runs of the morning round (AGT-5544). A run is stored before its sessions are planned, the
/// sessions are receipts of the scheduler, and every step reads both again, so a restart continues the run.
/// </summary>
internal sealed class MorningRoundRuns(RoundRunStore store, MorningRoundService rounds, RoundSessions sessions, RoundGrounds grounds,
    RoundSkills skills, TeamMemberActivationStore activations, TeamMemberSchedulingService scheduling, TeamMemberSweepCoordinator sweeps,
    TeamMemberOccurrenceService occurrences, ITeamMemberPresentations presentations, ProjectRegistry projects, TimeProvider clock, ILogger<MorningRoundRuns> logger)
{
    internal const string OverLimit = "over-limit";
    internal const string InvalidScope = "invalid-scope";
    internal const string UnknownMember = "unknown-member";
    internal const string RunActive = "run-active";
    internal const string SwitchedOff = "switched-off";
    internal const string NothingToRun = "nothing-to-run";
    internal const string NotReady = "studio-starting";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Channel<bool> _started = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>Signals that a person started a run.</summary>
    internal ChannelReader<bool> Started => _started.Reader;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    internal RoundSettings Settings(ProjectRecord project) => View(project, store.Settings(project));

    /// <summary>Stores the settings. Switching the round off ends the sessions that have not started.</summary>
    internal async Task<RoundSettings?> SaveSettingsAsync(ProjectRecord project, RoundSettingsInput? input, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (RoundRunPolicy.Settings(input, Now) is not { } settings) return null;
            store.SaveSettings(project, settings);
            if (!settings.Enabled && store.Runs(project, rounds.Today(project)).FirstOrDefault(run => run.IsOpen) is { } open)
                await AdvanceAsync(project, open, settings, ct);
            return View(project, settings);
        }
        finally { _gate.Release(); }
    }

    internal IReadOnlyList<RoundRun> List(ProjectRecord project, int limit)
        => store.Runs(project, rounds.Today(project)).Take(limit).Select(run => WithSessions(project, run).View()).ToArray();

    /// <summary>Who would write in a run of this scope and what it would use. It starts nothing.</summary>
    internal async Task<RoundStart> PlanAsync(ProjectRecord project, RoundRunRequest? request, CancellationToken ct)
    {
        var (members, refusal) = await SelectAsync(project, request, ct);
        return refusal is not null ? new(null, refusal) : new(null, null, Plan(project, members, rounds.Today(project)));
    }

    internal async Task<RoundStart> StartAsync(ProjectRecord project, RoundRunRequest? request, string person, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var today = rounds.Today(project);
            if (!store.Settings(project).Enabled) return new(null, SwitchedOff);
            if (store.Runs(project, today).FirstOrDefault(run => run.IsOpen) is { } open) return new(open.Id, RunActive);
            var (members, refusal) = await SelectAsync(project, request, ct);
            if (refusal is not null) return new(null, refusal);
            if (members.Count == 0) return new(null, NothingToRun);
            var plan = Plan(project, members, today);
            var overLimit = request!.AllowOverLimit == true;
            if (plan.RequiresConfirmation && !overLimit) return new(null, OverLimit, plan);
            var run = RoundRunPolicy.New("manual-" + Guid.NewGuid().ToString("N")[..12], today, Now, RoundStartedBy.Person(person), overLimit, members);
            store.Save(project, run, today);
            _started.Writer.TryWrite(true);
            return new(run.Id);
        }
        finally { _gate.Release(); }
    }

    /// <summary>One step of every project: starts the run that is due and carries on the one that is open.</summary>
    internal async Task StepAsync(CancellationToken ct)
    {
        foreach (var project in projects.List().Where(project => !project.Archived))
        {
            await _gate.WaitAsync(ct);
            try
            {
                var settings = store.Settings(project);
                var runs = store.Runs(project, rounds.Today(project));
                var run = runs.FirstOrDefault(run => run.IsOpen);
                if (run is null && RoundRunPolicy.Due(settings, runs, Now, rounds.Zone(project)) is { } due) run = StartDaily(project, due.Day, due.StartsAt);
                if (run is { IsOpen: true }) await AdvanceAsync(project, run, settings, ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogError(exception, "morning-round-step-failed project={Project}; the next step repeats it", project.Id);
            }
            finally { _gate.Release(); }
        }
    }

    private StoredRoundRun StartDaily(ProjectRecord project, DateOnly day, DateTime startsAt)
    {
        var members = RoundTeam.Members(project.Id, activations.Instances(project.WorkspaceId));
        foreach (var role in RoundTeam.Roles.Except(members.Select(RoundTeam.RoleOf)))
            rounds.WriteState(project, day, role, null, RoundMemberStates.NotStaffed);
        var run = RoundRunPolicy.New(RoundRunPolicy.DailyId(day), day, startsAt, RoundStartedBy.Schedule, overLimit: false, members);
        store.Save(project, run, day);
        return run;
    }

    private async Task AdvanceAsync(ProjectRecord project, StoredRoundRun stored, StoredRoundSettings settings, CancellationToken ct)
    {
        var run = WithSessions(project, stored);
        if (RoundRunPolicy.StopReason(run, settings.Enabled, Now) is { } stop)
        {
            scheduling.EndUnstartedRounds(project.WorkspaceId, project.Id, stop, Now);
            run = WithSessions(project, run);
            foreach (var member in run.Sessions.Where(member => member.State == RoundRunMemberStates.Waiting).ToArray())
                run = RoundRunPolicy.Replace(run, member.Fail(stop, Now));
        }
        run = RoundRunPolicy.WithChiefDue(run, Now);
        // Before the chief of staff reads the round of the day: a failure of another member belongs to it.
        Save(project, stored, run);
        stored = run;

        var triggers = new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(StringComparer.Ordinal);
        foreach (var member in run.Sessions.Where(member => RoundRunPolicy.MayStart(member, Now)).ToArray())
        {
            var (prepared, ready) = await PrepareAsync(project, run, member, ct);
            run = RoundRunPolicy.Replace(run, prepared);
            if (ready && Session(project, run, prepared) is null or { State: TeamMemberOccurrenceStates.Waiting })
                triggers[member.InstanceId] = [new(member.DueAtUtc!.Value, Cause(run), Reference(project, run, prepared.Step).ToString())];
        }
        // Stored before a session can start, so the values and skills of a started session are known after a restart.
        Save(project, stored, run);
        stored = run;
        if (triggers.Count > 0 || run.Sessions.Any(member => Session(project, run, member) is { } session && IsOver(session)))
            await sweeps.SweepRoundsAsync(project.WorkspaceId, Now, triggers, ct);
        if (run.Sessions.Any(member => Session(project, run, member) is { State: TeamMemberOccurrenceStates.Completed } session && IsPublishing(session)))
            await occurrences.ResumeReportPublicationsAsync(ct);

        run = WithSessions(project, run);
        if (!run.Sessions.Any(member => member.IsOpen))
            run = RoundRunPolicy.WithObjections(run, new(settings.Enabled,
                Texts(project, run.Date).Select(member => member.InstanceId!).ToArray()), Now);
        if (RoundRunPolicy.IsDone(run))
        {
            if (run.Objections is { } objections) rounds.WriteObjections(project, run.Date, objections);
            run = run with { FinishedAtUtc = run.Sessions.Select(member => member.FinishedAtUtc).Append(run.StartedAtUtc).Max() };
            sessions.Drop(run.Id);
        }
        Save(project, stored, run);
    }

    /// <summary>Collects the grounds of a member's session. A member that may not write fails with its reason.</summary>
    private async Task<(StoredRoundMember Member, bool Ready)> PrepareAsync(ProjectRecord project, StoredRoundRun run, StoredRoundMember member, CancellationToken ct)
    {
        var activation = activations.FindInstance(project.WorkspaceId, member.InstanceId);
        if (activation is null || !RoundTeam.Works(activation)) return (member.Fail(TeamMemberRunReasons.MemberNotRunning, Now), false);
        if (!TeamMemberGroundsPolicy.AllowsProject(activation, project.Id, project.DisplayName))
            return (member.Fail(TeamMemberClaimSkip.NoProjectInScope, Now), false);
        var reference = Reference(project, run, member.Step);
        if (sessions.Has(member.InstanceId, reference)) return (member, true);
        var style = presentations.For(project.WorkspaceId, project.Id).StyleNote(member.InstanceId, TeamMemberPlaceOfAnswer.Round);
        if (member.Step is { } step)
        {
            var others = Texts(project, run.Date).Where(other => other.InstanceId != member.InstanceId).ToArray();
            if (await grounds.CollectForObjectionAsync(project, activation, others, ct) is not { } read) return (member, false);
            sessions.Offer(member.InstanceId, reference, new(project.Id, project.DisplayName, run.Date, read.Facts, read.Material)
            {
                Prompt = RoundSessions.ObjectionPrompt(step, read.Material.Language, style),
            });
            return (member, true);
        }

        var runs = store.Runs(project, run.Date);
        if (await grounds.CollectAsync(project, activation, run.Date,
                RoundRunPolicy.LastText(runs, member.InstanceId, day => day < run.Date),
                RoundRunPolicy.LastText(runs, member.InstanceId, day => day == run.Date.AddDays(-7)), ct) is not { } collected) return (member, false);
        var own = skills.For(project, member.RoleId);
        sessions.Offer(member.InstanceId, reference, new(project.Id, project.DisplayName, run.Date, collected.Facts, collected.Material)
        {
            Prompt = RoundSessions.Prompt(own, collected.Material.Language, style),
        });
        return (member with { Skills = own.Select(skill => skill.Name).ToArray(), Values = collected.Values }, true);
    }

    /// <summary>The texts of a day by members who still belong to the round; only these can be objected to.</summary>
    private IReadOnlyList<RoundMember> Texts(ProjectRecord project, DateOnly date)
    {
        var team = RoundTeam.Members(project.Id, activations.Instances(project.WorkspaceId)).Select(RoundTeam.InstanceOf).ToHashSet(StringComparer.Ordinal);
        return (rounds.Read(project, date)?.Members ?? []).Where(member => member.Text is not null && team.Contains(member.InstanceId!)).ToArray();
    }

    private async Task<(IReadOnlyList<TeamMemberActivationV1> Members, string? Refusal)> SelectAsync(ProjectRecord project,
        RoundRunRequest? request, CancellationToken ct)
    {
        var members = RoundTeam.Members(project.Id, activations.Instances(project.WorkspaceId));
        switch (request?.Scope)
        {
            case RoundScopes.All:
                return (members, null);
            case RoundScopes.Members when request.InstanceIds is { Count: > 0 } ids:
                return ids.All(id => members.Any(member => RoundTeam.InstanceOf(member) == id))
                    ? (members.Where(member => ids.Contains(RoundTeam.InstanceOf(member))).ToArray(), null) : ([], UnknownMember);
            case RoundScopes.Changed:
                var today = rounds.Today(project);
                var runs = store.Runs(project, today);
                var news = new List<TeamMemberActivationV1>();
                foreach (var member in members.Where(member => TeamMemberGroundsPolicy.AllowsProject(member, project.Id, project.DisplayName)))
                {
                    if (await grounds.CollectAsync(project, member, today, null, null, ct) is not { } collected) return ([], NotReady);
                    if (RoundRunPolicy.HasNews(collected.Values, RoundRunPolicy.LastText(runs, RoundTeam.InstanceOf(member), _ => true))) news.Add(member);
                }
                // The chief of staff reads the texts of the others, so a new one of them is news for this member too.
                return (news.Count == 0 ? [] : members.Where(member => news.Contains(member) || RoundTeam.RoleOf(member) == RoundTeam.ChiefOfStaff).ToArray(), null);
            default:
                return ([], InvalidScope);
        }
    }

    private RoundRunPlan Plan(ProjectRecord project, IReadOnlyList<TeamMemberActivationV1> members, DateOnly day)
    {
        var balances = Balances(project, members);
        var hasOtherAuthor = balances is [{ RoleId: RoundTeam.ChiefOfStaff } chief]
            && Texts(project, day).Any(author => author.InstanceId != chief.InstanceId);
        return RoundRunPolicy.Plan(balances, hasOtherAuthor);
    }

    private RoundMemberBudget[] Balances(ProjectRecord project, IReadOnlyList<TeamMemberActivationV1> members)
    {
        var week = scheduling.Budget(project.WorkspaceId, Now, null, members);
        return members.Select(member =>
        {
            var id = RoundTeam.InstanceOf(member);
            return new RoundMemberBudget(id, RoundTeam.RoleOf(member), week.TeamMembers[id].TokensLeft);
        }).ToArray();
    }

    private RoundSettings View(ProjectRecord project, StoredRoundSettings settings) => new(settings.Enabled, settings.Days, settings.Start,
        Balances(project, RoundTeam.Members(project.Id, activations.Instances(project.WorkspaceId))),
        RoundRunPolicy.NextStart(settings, Now, rounds.Zone(project)));

    private StoredRoundRun WithSessions(ProjectRecord project, StoredRoundRun run) => !run.IsOpen ? run : run with
    {
        Members = run.Members.Select(member => WithSession(project, run, member)).ToArray(),
        ObjectionSessions = run.ObjectionSessions?.Select(member =>
        {
            var read = WithSession(project, run, member);
            return read.State != RoundRunMemberStates.Written ? read
                : read with { State = Objects(project, run, member) ? RoundRunMemberStates.Objected : RoundRunMemberStates.None };
        }).ToArray(),
    };

    private StoredRoundMember WithSession(ProjectRecord project, StoredRoundRun run, StoredRoundMember member)
    {
        var session = Session(project, run, member);
        return RoundRunPolicy.Read(member, session, session is not null && IsPublishing(session), Now);
    }

    /// <summary>The answer of an objection session is stored in the text of its member before the session counts as completed.</summary>
    private bool Objects(ProjectRecord project, StoredRoundRun run, StoredRoundMember member)
        => rounds.Read(project, run.Date)?.Members.FirstOrDefault(row => row.InstanceId == member.InstanceId)?.Text?.Objection is not null;

    private void WriteState(ProjectRecord project, StoredRoundRun run, StoredRoundMember member)
    {
        // The text itself is stored by the session. A stored text of the day stays, whatever a later run does.
        if (member.State is RoundRunMemberStates.Running)
            rounds.WriteState(project, run.Date, member.RoleId, member.InstanceId, RoundMemberStates.Running);
        else if (member.State is RoundRunMemberStates.Failed)
            rounds.WriteState(project, run.Date, member.RoleId, member.InstanceId, RoundMemberStates.Failed, member.Reason);
    }

    /// <summary>Stores a changed run, and before it the new states of its members in the round of the day.</summary>
    private void Save(ProjectRecord project, StoredRoundRun before, StoredRoundRun after)
    {
        foreach (var (member, _) in after.Members.Zip(before.Members).Where(pair => pair.First.State != pair.Second.State)) WriteState(project, after, member);
        if (before.FinishedAtUtc != after.FinishedAtUtc || before.Objections != after.Objections || !before.Sessions.SequenceEqual(after.Sessions))
            store.Save(project, after, rounds.Today(project));
    }

    private static string Cause(StoredRoundRun run) => run.StartedBy == RoundStartedBy.Schedule ? RoundOccurrence.Daily : RoundOccurrence.Manual;

    private static RoundReference Reference(ProjectRecord project, StoredRoundRun run, string? step)
        => new(project.Id, run.Date, run.Id, run.OverLimit, step);

    private TeamMemberOccurrenceReceipt? Session(ProjectRecord project, StoredRoundRun run, StoredRoundMember member)
    {
        var key = RoundOccurrence.Key(project.WorkspaceId, member.InstanceId, Cause(run), Reference(project, run, member.Step).ToString());
        return scheduling.Receipts(project.WorkspaceId).FirstOrDefault(row => row.Key == key);
    }

    private bool IsPublishing(TeamMemberOccurrenceReceipt session) => scheduling.PendingReports(session.WorkspaceId).ContainsKey(session.Key);

    /// <summary>A session whose start time or lease has passed; the sweep ends it.</summary>
    private bool IsOver(TeamMemberOccurrenceReceipt session) => session.State switch
    {
        TeamMemberOccurrenceStates.Waiting or TeamMemberOccurrenceStates.Admitted => RoundOccurrence.StartsBefore(session) <= Now,
        TeamMemberOccurrenceStates.Claimed => !TeamMemberSchedulingService.IsActiveClaim(session, Now),
        _ => false,
    };
}
