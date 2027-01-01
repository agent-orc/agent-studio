using System.Globalization;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

/// <summary>
/// The Organisation department (owner decision E32, AGT-4965). A team includes it like any other
/// department. It works on no card and calls no model: once a month it reads the figures of its
/// team and writes an assessment into the team archive, which is also its department report.
/// Each wake is also a run of the department for its team's change records (AGT-4980): events
/// queued since the last wake wait for it (owner decision E23).
/// </summary>
internal sealed class OrganisationDepartment(TeamEvaluationService evaluation, TeamArchiveStore archive,
    TeamMemberActivationStore activations, TeamMemberReportStore reports, StudioDataRepository data,
    TeamDefinitionEditor editor, StudioDecisionStore decisions, ProjectRegistry projects, WorkspaceRegistry workspaces,
    ChangeEffectService effects, OrganisationChangeWatch watch, TeamMemberNotesService notes, TimeProvider clock,
    ILogger<OrganisationDepartment> logger)
{
    internal const string RoleId = "organisation";

    /// <summary>Priority of the figures an assessment shows after the decision count.</summary>
    private static readonly string[] Shown =
    [
        TeamFigures.Overrides, TeamFigures.LaterErrors, TeamFigures.EffectP50, TeamFigures.Cost, TeamFigures.FollowUpCost,
        TeamFigures.SkippedChecks, TeamFigures.Disagreement, TeamFigures.EscalatedToOwner, TeamFigures.EscalatedUpward,
        TeamFigures.DepartmentStatus,
    ];

    internal static bool Is(TeamMemberActivationV1 activation) => (activation.RoleId ?? activation.Descriptor.Id) == RoleId;

    /// <summary>One wake: every team with an Organisation member gets the assessment of the last closed month.</summary>
    internal async Task<int> WakeAsync(CancellationToken ct)
    {
        if (!archive.Available) return 0;
        var written = 0;
        var snapshot = data.ReadSnapshot(refreshRemote: false);
        foreach (var workspace in workspaces.List())
        {
            var scopes = projects.List().Where(project => project.WorkspaceId == workspace.Id && !project.Archived)
                .Select(project => new TeamScope(workspace.Id, project.Id)).Prepend(new TeamScope(workspace.Id));
            foreach (var scope in scopes)
            {
                ct.ThrowIfCancellationRequested();
                if (Member(scope, snapshot) is not { } member) continue;
                try
                {
                    watch.Run(scope, member, snapshot, clock.GetUtcNow().UtcDateTime);
                    if (await AssessAsync(scope, member, ct) is not null) written++;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                    or Microsoft.Data.Sqlite.SqliteException or ArgumentException)
                {
                    logger.LogWarning(error, "Organisation could not assess the team {Team}.", StudioVersionIdentity.TeamId(scope));
                }
            }
        }
        return written;
    }

    /// <summary>The active or shadow Organisation member of the team, if the team includes one.</summary>
    internal TeamMemberActivationV1? Member(TeamScope scope, StudioDataSnapshot snapshot)
    {
        var members = TeamDefinitionEditor.Definition(snapshot, scope)?.Members.ToHashSet(StringComparer.Ordinal);
        if (members is null) return null;
        return activations.Instances(scope.WorkspaceId).FirstOrDefault(member => Is(member)
            && member.State is TeamMemberStates.Active or TeamMemberStates.Shadow
            && member.InstanceId is { } id && members.Contains(id));
    }

    /// <summary>
    /// Writes the assessment of the last closed month once. A month the member was not yet
    /// active in is not assessed. Returns the assessment written in this call, or null.
    /// </summary>
    internal async Task<TeamAssessment?> AssessAsync(TeamScope scope, TeamMemberActivationV1 member, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-1);
        var monthEnd = monthStart.AddMonths(1);
        if (member.ActivatedAt >= monthEnd) return null;
        var teamId = StudioVersionIdentity.TeamId(scope);
        var month = monthStart.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        TeamAssessment? written = null;
        var assessment = archive.Assessments(teamId).FirstOrDefault(entry => entry.Month == month);
        if (assessment is null)
        {
            var run = await evaluation.RefreshAsync(scope, ct);
            assessment = Assess(scope, run, member.InstanceId!, monthStart, now);
            if (archive.WriteAssessment(assessment)) written = assessment;
            else assessment = archive.Assessments(teamId).First(entry => entry.Month == month);
        }
        Publish(scope, member, assessment);
        return written;
    }

    private TeamAssessment Assess(TeamScope scope, TeamFigureRun run, string author, DateTime monthStart, DateTime now)
    {
        var monthEnd = monthStart.AddMonths(1);
        var previousStart = monthStart.AddMonths(-1);
        var inMonth = run.Decisions.Where(fact => fact.CreatedAtUtc >= monthStart && fact.CreatedAtUtc < monthEnd).ToArray();
        var before = run.Decisions.Where(fact => fact.CreatedAtUtc >= previousStart && fact.CreatedAtUtc < monthStart).ToArray();
        var values = TeamFigures.Compute(inMonth, run.Departments(monthStart, monthEnd))
            .ToDictionary(value => value.Figure, value => value.Value);
        var previous = TeamFigures.Compute(before, run.Departments(previousStart, monthStart))
            .ToDictionary(value => value.Figure, value => value.Value);

        var snapshot = data.ReadSnapshot(refreshRemote: false);
        var version = editor.Version(snapshot, scope);
        var kept = decisions.KeptVersions(StudioVersionKinds.Team, run.TeamId);
        var number = kept.FirstOrDefault(entry => entry.Version == version)?.Number;
        var figures = new List<TeamAssessmentFigure>
        {
            Neutral("decisions", "Team decisions", "decisions", inMonth.Length, before.Length),
        };
        foreach (var id in Shown)
        {
            if (figures.Count == 5) break;
            if (values.GetValueOrDefault(id) is not { } value) continue;
            var definition = TeamFigures.Find(id)!;
            var prior = previous.GetValueOrDefault(id);
            figures.Add(new(id, $"{definition.Code} {definition.Label}", definition.Unit, value, prior,
                TeamFigures.Direction(id, value, prior)));
        }
        if (figures.Count < 3)
            figures.Add(Neutral("versions", "Team versions published", "versions",
                kept.Count(entry => entry.AtUtc >= monthStart && entry.AtUtc < monthEnd),
                kept.Count(entry => entry.AtUtc >= previousStart && entry.AtUtc < monthStart)));
        if (figures.Count < 3)
            figures.Add(Neutral("members", "Team members", "members",
                TeamDefinitionEditor.Definition(snapshot, scope)?.Members.Count ?? 0, null));

        var overrides = values.GetValueOrDefault(TeamFigures.Overrides);
        var errors = values.GetValueOrDefault(TeamFigures.LaterErrors);
        var skipped = values.GetValueOrDefault(TeamFigures.SkippedChecks);
        var department = values.GetValueOrDefault(TeamFigures.DepartmentStatus);
        var worse = figures.Count(figure => figure.Direction == "worse");
        var (status, reason) = inMonth.Length == 0
            ? ("watch", "The team made no decision this month, so its figures cannot be judged")
            : overrides >= 20 || errors >= 20
                ? ("bad", $"Per 100 decisions the owner overrode {Rate(overrides)} and {Rate(errors)} led to later errors")
                : department == 0
                    ? ("bad", "A department of the team reported bad this month")
                    : overrides >= 10 || errors >= 10
                        ? ("watch", $"Per 100 decisions the owner overrode {Rate(overrides)} and {Rate(errors)} led to later errors")
                        : skipped > 0
                            ? ("watch", $"{Rate(skipped)} checks per 100 decisions were skipped because of errors")
                            : department == 1 || worse >= 2
                                ? ("watch", $"{worse} of {figures.Count} figures got worse than last month or a department reported watch")
                                : ("good", $"Overrides stay at {Rate(overrides)} and later errors at {Rate(errors)} per 100 decisions");

        var label = number is { } n ? n.ToString(CultureInfo.InvariantCulture) : "current";
        var totals = run.Totals;
        double? Sum(IReadOnlyList<TeamFigureValue> figuresOf) =>
            figuresOf.Where(value => value.Figure is TeamFigures.Overrides or TeamFigures.LaterErrors).Sum(value => value.Value);
        var currentTotals = version is null ? null : totals.GetValueOrDefault(version);
        var better = kept.Where(entry => entry.Version != version && totals.ContainsKey(entry.Version)
                && totals[entry.Version].FirstOrDefault(value => value.Figure == TeamFigures.Overrides)?.Basis >= 5)
            .OrderBy(entry => Sum(totals[entry.Version])).FirstOrDefault();
        var previousVersion = kept.Where(entry => entry.Version != version && number is { } current && entry.Number < current
            && totals.ContainsKey(entry.Version)).OrderByDescending(entry => entry.Number).FirstOrDefault();
        string recommendation;
        if (status == "bad" && better is not null && currentTotals is not null && Sum(totals[better.Version]) < Sum(currentTotals))
            recommendation = $"Return to version {better.Number}, which had fewer overrides and later errors per 100 decisions.";
        else if (skipped > 0)
            recommendation = $"Find why checks were skipped because of errors ({Rate(skipped)} per 100 decisions) before changing the team.";
        else if (status == "good" && currentTotals?.FirstOrDefault(value => value.Figure == TeamFigures.Overrides)?.Basis >= 5
            && (previousVersion is null || Sum(currentTotals) <= Sum(totals[previousVersion.Version])))
            recommendation = $"Save version {label} as template.";
        else if (inMonth.Length == 0)
            recommendation = $"Keep version {label}; there was no team decision to measure this month.";
        else
            recommendation = $"Keep version {label} and compare it again next month.";

        var members = TeamDefinitionEditor.Definition(snapshot, scope)?.Members.ToHashSet(StringComparer.Ordinal) ?? [];
        return new(run.TeamId, monthStart.ToString("yyyy-MM", CultureInfo.InvariantCulture), status, reason, figures,
            recommendation, version, number, author, now)
        {
            Changes = MonthChanges(scope, run.TeamId, members, monthStart, monthEnd),
            StillMeasuring = effects.StillMeasuring(run.TeamId, members)
                .Select(effect => new TeamStillMeasuring(effect.DecisionId, effect.ChangedAtUtc, effect.After.Runs, effect.Reason))
                .ToArray(),
        };
    }

    /// <summary>
    /// The section "Changes this month" (AGT-4980 Do 5): the changes the department watched in the
    /// month per kind and outcome, the team's open revert proposals, and the notes its members wrote.
    /// </summary>
    private TeamMonthChanges MonthChanges(TeamScope scope, string teamId, IReadOnlySet<string> members,
        DateTime monthStart, DateTime monthEnd)
    {
        var summaries = decisions.EffectSummaries();
        var changes = decisions.WatchedChanges(teamId).Select(StudioDecisionStore.Entry).OfType<StudioChangeEntry>()
            .Where(entry => entry.AtUtc >= monthStart && entry.AtUtc < monthEnd).ToArray();
        var kinds = changes.GroupBy(entry => entry.Change?.ObjectKind ?? StudioVersionKinds.Team)
            .Select(group => new TeamMonthCount(group.Key, StudioChanges.Label(group.Key), group.Count()))
            .OrderByDescending(count => count.Count).ThenBy(count => count.Id, StringComparer.Ordinal).ToArray();
        var outcomes = changes.GroupBy(entry => summaries.GetValueOrDefault(entry.DecisionId) is { } effect
                ? effect.Outcome ?? effect.State : StudioChangeEffectStates.Measuring)
            .Select(group => new TeamMonthCount(group.Key, OutcomeLabel(group.Key), group.Count()))
            .OrderByDescending(count => count.Count).ThenBy(count => count.Id, StringComparer.Ordinal).ToArray();
        var reverts = decisions.RevertProposals()
            .Where(record => record.Status == StudioDecisionStatuses.Open && record.Timeline[0].RevertProposal?.Team == teamId)
            .Select(record => record.Timeline[0].RevertProposal is { } proposal
                ? new TeamOpenRevert(record.Id, record.Question, proposal.ChangeDecisionId, proposal.AddresseeKind, proposal.Addressee)
                : null)
            .OfType<TeamOpenRevert>().ToArray();
        return new(changes.Length, kinds, outcomes, reverts, MonthNotes(scope, members, monthStart, monthEnd));
    }

    /// <summary>Notes are not watched one by one (E54); the month looks at them as a whole.</summary>
    private TeamMonthNotes MonthNotes(TeamScope scope, IReadOnlySet<string> members, DateTime monthStart, DateTime monthEnd)
    {
        var (from, to) = (DateOnly.FromDateTime(monthStart), DateOnly.FromDateTime(monthEnd));
        var written = new List<(string Member, string Kind)>();
        var readable = false;
        foreach (var member in activations.Instances(scope.WorkspaceId)
            .Where(member => member.InstanceId is { } id && members.Contains(id) && !Is(member)))
        {
            try
            {
                if (!notes.IsAvailable(member)) continue;
                readable = true;
                written.AddRange(notes.Read(member)
                    .Where(view => view.Note.Created >= from && view.Note.Created < to
                        && view.Note.Kind != TeamMemberNote.OwnerPreference)
                    .Select(view => (member.InstanceId!, view.Note.Kind)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or AgentStudio.Security.SecurityOperationException or InvalidOperationException)
            {
                logger.LogInformation(error, "Organisation could not read the notes of {Member}.", member.InstanceId);
            }
        }
        if (!readable) return new(false, 0, 0, [], "The notes of this team could not be read.");
        var kinds = written.GroupBy(note => note.Kind)
            .Select(group => new TeamMonthCount(group.Key, group.Key.Replace('-', ' '), group.Count()))
            .OrderByDescending(count => count.Count).ThenBy(count => count.Id, StringComparer.Ordinal).ToArray();
        var writers = written.Select(note => note.Member).Distinct(StringComparer.Ordinal).Count();
        var summary = written.Count == 0
            ? "Team members wrote no notes this month."
            : string.Create(CultureInfo.InvariantCulture,
                $"{writers} of {members.Count} team members wrote {written.Count} notes, most of kind {kinds[0].Label}.");
        return new(true, written.Count, writers, kinds, summary);
    }

    private static string OutcomeLabel(string outcome) => outcome switch
    {
        StudioChangeOutcomes.Better => "Better",
        StudioChangeOutcomes.Worse => "Worse",
        StudioChangeOutcomes.NoVisibleEffect => "No visible effect",
        StudioChangeOutcomes.NotAttributable => "Not attributable",
        StudioChangeEffectStates.StillMeasuring => "Still measuring",
        _ => "Measuring",
    };

    /// <summary>The assessment is also the member's department report, once per month.</summary>
    private void Publish(TeamScope scope, TeamMemberActivationV1 member, TeamAssessment assessment)
    {
        reports.SaveCompleted(scope.WorkspaceId, new TeamMemberReportRecordV1("prp_" + Guid.CreateVersion7().ToString("N"),
            member.TeamMemberId, RoleId, $"organisation:{assessment.Team}:{assessment.Month}", DepartmentReport.Template,
            "published", "completed", assessment.WrittenAtUtc,
            [new TeamMemberReportItemV1("recommendation", assessment.Recommendation, 50),
                .. assessment.StillMeasuring.Select(open => new TeamMemberReportItemV1("still-measuring:" + open.DecisionId,
                    $"Still measuring {open.DecisionId}, changed {open.ChangedAtUtc:yyyy-MM-dd}", 20) { Body = open.Reason }),
                .. (assessment.Changes?.OpenReverts ?? []).Select(open => new TeamMemberReportItemV1("revert-proposal:" + open.DecisionId,
                    $"Revert proposal {open.DecisionId} waits for the {(open.AddresseeKind == StudioChangeActorKinds.Owner ? "owner" : "team top")}", 40)
                    { Body = open.Question })],
            [$"team-archive:{assessment.Team}:{assessment.Month}"], [], 0, 0)
        {
            InstanceId = member.InstanceId,
            Status = assessment.Status,
            StatusReason = assessment.StatusReason,
            Figures = assessment.Figures.Select(figure => new TeamMemberFigure(figure.Label, figure.Value, figure.Unit,
                $"team-archive:{assessment.Team}:{assessment.Month}", null)).ToArray(),
        });
    }

    private static TeamAssessmentFigure Neutral(string id, string label, string unit, double value, double? previous) =>
        new(id, label, unit, value, previous, previous is not { } before ? null
            : value > before ? "up" : value < before ? "down" : "same");

    private static string Rate(double? value) => value is { } number ? TeamFigures.Format(number) : "0";
}

/// <summary>Wakes the Organisation departments on their own monthly rhythm; the hourly tick only finds the new month.</summary>
internal sealed class OrganisationWorker(OrganisationDepartment organisation, TimeProvider clock,
    ILogger<OrganisationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), clock);
        do
        {
            try { await organisation.WakeAsync(stoppingToken); }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Organisation departments could not write their monthly assessments.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
