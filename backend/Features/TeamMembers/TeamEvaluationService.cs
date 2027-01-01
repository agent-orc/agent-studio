using AgentStudio.DecisionRecords;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.StudioData;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

public sealed record TeamEvaluationCell(string Figure, double? Value, int Basis, double? PreviousValue, string? Direction);

public sealed record TeamEvaluationVersion(string Version, int? Number, DateTime? KeptAtUtc, bool Current, int Decisions,
    IReadOnlyList<TeamEvaluationCell> Figures);

/// <summary>A team placed from the same template, with the figures of its current version.</summary>
public sealed record TeamEvaluationPlace(string? ProjectId, string Name, string TeamId, int? TemplateVersion,
    string? Version, int? VersionNumber, int Decisions, IReadOnlyList<TeamFigureValue> Figures, bool Self);

public sealed record TeamEvaluation(string TeamId, string WorkspaceId, string? ProjectId, string Name,
    string? TemplateName, int? TemplateVersion, IReadOnlyList<TeamFigureDefinition> Definitions,
    IReadOnlyList<TeamEvaluationVersion> Versions, int DecisionsWithoutTeamVersion,
    IReadOnlyList<TeamEvaluationPlace> SameTemplate, IReadOnlyList<TeamFigurePoint> Series,
    IReadOnlyList<TeamAssessment> Assessments, bool LedgerAvailable, DateTime ComputedAtUtc);

/// <summary>Figures of one team: per version, per version and week, and the decisions they rest on.</summary>
internal sealed record TeamFigureRun(string TeamId, IReadOnlyList<TeamDecisionFacts> Decisions,
    IReadOnlyDictionary<string, IReadOnlyList<TeamFigureValue>> Totals, IReadOnlyList<TeamFigurePoint> Points,
    bool LedgerAvailable, Func<DateTime, DateTime, IReadOnlyList<TeamDepartmentStatus>> Departments);

/// <summary>
/// AGT-4965: computes the fixed figures of every team version from the decision records whose
/// version set names it (AGT-4975), the decision cost ledger (AGT-4958) and the cards the
/// decisions triggered, and keeps them in the team archive per version and week.
/// </summary>
internal sealed class TeamEvaluationService(StudioDecisionStore decisions, StudioDecisionCostService costs,
    TaskScannerService scanner, TimelineLog timeline, ProjectRegistry projects, WorkspaceRegistry workspaces,
    ProjectBugsService bugs, StudioDataRepository data, TeamDefinitionEditor editor,
    TeamMemberActivationStore activations, TeamMemberReportStore reports, TeamArchiveStore archive,
    IConfiguration configuration, TimeProvider clock, ILogger<TeamEvaluationService> logger)
{
    /// <summary>Stored figures of another team younger than this are shown without a new computation.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(1);

    internal async Task<TeamFigureRun> RefreshAsync(TeamScope scope, CancellationToken ct)
    {
        var teamId = StudioVersionIdentity.TeamId(scope);
        var now = clock.GetUtcNow().UtcDateTime;
        var records = decisions.TeamDecisions(teamId).Where(TeamFigures.IsTeamDecision).ToArray();
        var costed = await costs.ReadManyAsync(records, _ => true, ct);
        var cards = CardSignals(records);
        var facts = records.Select(record =>
        {
            var cost = costed?.GetValueOrDefault(record.Id);
            var signals = cards.GetValueOrDefault(record.Id);
            return TeamFigures.Facts(record, TeamFigures.TeamVersions(record, teamId),
                cost is { LedgerAvailable: true } ? Usd(cost.Making.Total) : null,
                cost is { LedgerAvailable: true } ? Usd(cost.Consequences.Total) : null,
                signals.LaterErrors, signals.SkippedChecks);
        }).ToArray();

        var snapshot = data.ReadSnapshot(refreshRemote: false);
        var kept = decisions.KeptVersions(StudioVersionKinds.Team, teamId).ToDictionary(version => version.Version, StringComparer.Ordinal);
        var members = activations.Instances(scope.WorkspaceId);
        var completed = reports.List(scope.WorkspaceId).Where(report => report.IsCompleted && report.Status is not null).ToArray();
        IReadOnlyList<TeamDepartmentStatus> Departments(string version, DateTime from, DateTime to)
        {
            var definition = kept.TryGetValue(version, out var stored) && stored.Content is { } content
                ? TryParse(content) : null;
            var ids = (definition ?? TeamDefinitionEditor.Definition(snapshot, scope))?.Members
                .ToHashSet(StringComparer.Ordinal) ?? [];
            var departments = members.Where(member => member.InstanceId is { } id && ids.Contains(id)
                    && DepartmentReport.AppliesTo(member) && member.RoleId != OrganisationDepartment.RoleId)
                .Select(member => member.InstanceId!).ToHashSet(StringComparer.Ordinal);
            return completed.Where(report => report.InstanceId is { } id && departments.Contains(id)
                    && report.PublishedAtUtc >= from && report.PublishedAtUtc < to)
                .Select(report => new TeamDepartmentStatus(report.InstanceId!, report.PublishedAtUtc, report.Status!)).ToArray();
        }

        var versions = facts.SelectMany(fact => fact.TeamVersions).Distinct(StringComparer.Ordinal).ToArray();
        var totals = new Dictionary<string, IReadOnlyList<TeamFigureValue>>(StringComparer.Ordinal);
        var points = new List<TeamFigurePoint>();
        foreach (var version in versions)
        {
            var own = facts.Where(fact => fact.TeamVersions.Contains(version, StringComparer.Ordinal)).ToArray();
            var first = TeamFigures.Week(own.Min(fact => fact.CreatedAtUtc));
            var last = TeamFigures.Week(own.Max(fact => fact.CreatedAtUtc)).AddDays(7);
            totals[version] = TeamFigures.Compute(own, Departments(version, Start(first), Start(last)));
            foreach (var week in own.GroupBy(fact => TeamFigures.Week(fact.CreatedAtUtc)))
                points.AddRange(TeamFigures.Compute(week.ToArray(),
                        Departments(version, Start(week.Key), Start(week.Key.AddDays(7))))
                    .Select(value => new TeamFigurePoint(value.Figure, teamId, version, week.Key, value.Value, value.Basis)));
        }
        if (archive.Available) archive.Replace(teamId, points, totals, now);
        var ledger = AgentStudio.Host.TaskServerPlaneProxy.ModelCallLedgerClient(configuration) is not null && costed is not null;
        return new(teamId, facts, totals, points, ledger,
            (from, to) => versions.SelectMany(version => Departments(version, from, to))
                .DistinctBy(report => (report.InstanceId, report.AtUtc)).ToArray());
    }

    internal async Task<TeamEvaluation> ReadAsync(TeamScope scope, CancellationToken ct)
    {
        var run = await RefreshAsync(scope, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var snapshot = data.ReadSnapshot(refreshRemote: false);
        var current = editor.Version(snapshot, scope);
        var kept = decisions.KeptVersions(StudioVersionKinds.Team, run.TeamId);
        var firstUse = run.Decisions.SelectMany(fact => fact.TeamVersions.Select(version => (version, fact.CreatedAtUtc)))
            .GroupBy(item => item.version, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Min(item => item.CreatedAtUtc), StringComparer.Ordinal);
        var ordered = kept.Select(version => version.Version)
            .Concat(run.Totals.Keys.Where(version => kept.All(entry => entry.Version != version))
                .OrderBy(version => firstUse.GetValueOrDefault(version)))
            .Where(version => run.Totals.ContainsKey(version) || version == current)
            .Distinct(StringComparer.Ordinal).ToArray();
        var rows = new List<TeamEvaluationVersion>();
        IReadOnlyList<TeamFigureValue>? previous = null;
        foreach (var version in ordered)
        {
            var values = run.Totals.GetValueOrDefault(version) ?? TeamFigures.Compute([], []);
            var stored = kept.FirstOrDefault(entry => entry.Version == version);
            rows.Add(new(version, stored?.Number, stored?.AtUtc, version == current,
                run.Decisions.Count(fact => fact.TeamVersions.Contains(version, StringComparer.Ordinal)),
                values.Select(value =>
                {
                    var before = previous?.FirstOrDefault(item => item.Figure == value.Figure)?.Value;
                    return new TeamEvaluationCell(value.Figure, value.Value, value.Basis, before,
                        TeamFigures.Direction(value.Figure, value.Value, before));
                }).ToArray()));
            if (run.Totals.ContainsKey(version)) previous = values;
        }

        var origin = TeamTemplateCatalog.Origin(snapshot, scope);
        var template = origin is null ? null : TemplateName(snapshot, origin.Template);
        var places = origin is null ? [] : await SameTemplateAsync(scope, origin.Template.Id, run, snapshot, ct);
        var teamProjects = scope.ProjectId is { } project ? [project]
            : projects.List().Where(item => item.WorkspaceId == scope.WorkspaceId && !item.Archived).Select(item => item.Id).ToArray();
        var unattributed = decisions.DecisionsWithoutTeamVersion(teamProjects).Count(TeamFigures.IsTeamDecision);
        return new(run.TeamId, scope.WorkspaceId, scope.ProjectId, PlaceName(scope), template, origin?.Template.Version,
            TeamFigures.All, rows, unattributed, places, run.Points, archive.Assessments(run.TeamId), run.LedgerAvailable, now);
    }

    /// <summary>Teams of the workspace placed from the same template (any version), each with its current version.</summary>
    private async Task<IReadOnlyList<TeamEvaluationPlace>> SameTemplateAsync(TeamScope self, string templateId,
        TeamFigureRun run, StudioDataSnapshot snapshot, CancellationToken ct)
    {
        var scopes = projects.List().Where(project => project.WorkspaceId == self.WorkspaceId && !project.Archived)
            .Select(project => new TeamScope(self.WorkspaceId, project.Id)).Prepend(new TeamScope(self.WorkspaceId));
        var places = new List<TeamEvaluationPlace>();
        foreach (var scope in scopes)
        {
            if (TeamTemplateCatalog.Origin(snapshot, scope) is not { } origin || origin.Template.Id != templateId) continue;
            var teamId = StudioVersionIdentity.TeamId(scope);
            var version = editor.Version(snapshot, scope);
            IReadOnlyDictionary<string, IReadOnlyList<TeamFigureValue>> totals;
            int decisionsOfVersion;
            if (scope == self)
            {
                totals = run.Totals;
                decisionsOfVersion = run.Decisions.Count(fact => version is not null && fact.TeamVersions.Contains(version));
            }
            else
            {
                var stored = archive.Totals(teamId);
                if (stored.ComputedAtUtc is not { } at || clock.GetUtcNow().UtcDateTime - at > Fresh)
                {
                    var other = await RefreshAsync(scope, ct);
                    stored = (other.Totals, clock.GetUtcNow().UtcDateTime);
                }
                totals = stored.Totals;
                decisionsOfVersion = version is null ? 0 : totals.GetValueOrDefault(version)
                    ?.FirstOrDefault(value => value.Figure == TeamFigures.Overrides)?.Basis ?? 0;
            }
            var figures = version is null ? null : totals.GetValueOrDefault(version);
            places.Add(new(scope.ProjectId, PlaceName(scope), teamId, origin.Template.Version, version,
                version is null ? null : decisions.KeptVersion(StudioVersionKinds.Team, teamId, version)?.Number,
                decisionsOfVersion, figures ?? TeamFigures.Compute([], []), scope == self));
        }
        return places;
    }

    /// <summary>
    /// Per decision: cards it triggered that later failed (a bug card, a revoke after acceptance or
    /// a gate regression, each card once), and checks skipped because of errors on its cards.
    /// Live app incidents name no card, so they cannot be attributed to a decision.
    /// </summary>
    internal Dictionary<string, (int LaterErrors, int SkippedChecks)> CardSignals(IReadOnlyList<StudioDecisionRecord> records)
    {
        var result = new Dictionary<string, (int LaterErrors, int SkippedChecks)>(StringComparer.OrdinalIgnoreCase);
        if (records.Count == 0) return result;
        var byId = records.ToDictionary(record => record.Id, StringComparer.OrdinalIgnoreCase);
        var placed = records.SelectMany(record => record.Places.CardKeys.Select(card => (card, record.Id)))
            .ToLookup(item => item.card, item => item.Id, StringComparer.OrdinalIgnoreCase);
        var triggered = new List<(TaskInfo Card, StudioDecisionRecord Decision)>();
        foreach (var card in scanner.ScanAllJobsWithArchive())
        {
            var key = string.IsNullOrWhiteSpace(card.Key) ? card.Id : card.Key;
            var trigger = TaskJsonFile.TryReadStringField(card.FolderPath, "triggeredBy", logger, out var value) ? value : null;
            var named = trigger is not null && byId.TryGetValue(trigger, out var decision) ? decision : null;
            if (named is not null) triggered.Add((card, named));
            var related = placed[key].Append(named?.Id).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (related.Length == 0) continue;
            var unavailable = timeline.ReadHistory(card.FolderPath, row => row.Kind == TimelineEventKinds.BriefCheckUnavailable)
                .ToArray();
            foreach (var id in related)
            {
                var since = byId[id].Timeline[0].AtUtc;
                var skipped = unavailable.Count(row => Utc(row.Ts) >= since);
                var entry = result.GetValueOrDefault(id);
                result[id] = (entry.LaterErrors, entry.SkippedChecks + skipped);
            }
        }
        foreach (var project in triggered.GroupBy(item => projects.FindByStorageLocation(item.Card.WatchPath)?.Id ?? item.Card.ProjectName,
            StringComparer.OrdinalIgnoreCase))
        {
            var from = DateOnly.FromDateTime(project.Min(item => item.Decision.Timeline[0].AtUtc));
            var days = bugs.Read(project.Key, from, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime))?.Days ?? [];
            foreach (var (card, decision) in project)
            {
                var key = string.IsNullOrWhiteSpace(card.Key) ? card.Id : card.Key;
                var after = DateOnly.FromDateTime(decision.Timeline[0].AtUtc);
                bool Signal(Func<ProjectBugDay, BugDailyCount> pick) => days.Any(day => day.Date >= after
                    && pick(day).References.Contains(key, StringComparer.OrdinalIgnoreCase));
                if (card.TaskType != TaskTypes.Bug && !Signal(day => day.RevokesAfterAcceptance)
                    && !Signal(day => day.GateRegressions)) continue;
                var entry = result.GetValueOrDefault(decision.Id);
                result[decision.Id] = (entry.LaterErrors + 1, entry.SkippedChecks);
            }
        }
        return result;
    }

    private string PlaceName(TeamScope scope) => scope.ProjectId is { } project
        ? projects.FindByIdOrDisplayName(project)?.DisplayName ?? project
        : workspaces.Find(scope.WorkspaceId)?.DisplayName ?? scope.WorkspaceId;

    private static string? TemplateName(StudioDataSnapshot snapshot, TeamTemplateRef reference) =>
        snapshot.Files.TryGetValue(TeamTemplate.PathFor(reference), out var content) ? TeamTemplate.Parse(content).Name : null;

    private static TeamDefinition? TryParse(string content)
    {
        try { return TeamDefinition.Parse(content); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static DateTime Utc(DateTime at) =>
        at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);

    private static DateTime Start(DateOnly week) => week.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    /// <summary>List price of the calls; zero when the ledger knows no call, unknown when a call is unpriced.</summary>
    private static decimal? Usd(ModelCallTotals totals) => totals.Calls == 0 ? 0 : totals.ListUsd;
}
