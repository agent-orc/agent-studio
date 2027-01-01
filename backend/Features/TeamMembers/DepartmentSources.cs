using AgentStudio.Deploy;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

internal sealed record DepartmentMeasurements(TeamMemberGroundsSourceV1 Source,
    IReadOnlyList<TeamMemberFigureDraft> Figures, string? WatchReason = null)
{
    /// <summary>More sources behind the figures, most important first.</summary>
    internal IReadOnlyList<TeamMemberGroundsSourceV1> Details { get; init; } = [];
    /// <summary>The first sentence of a good report, when the platform writes it.</summary>
    internal string? GoodReason { get; init; }
}

/// <summary>Project evidence shared by the department prompt and report publisher.</summary>
public sealed class DepartmentSources(EnvironmentHealthService environmentHealth, HealthCheckStore health,
    ProjectBugsService bugs, TaskScannerService cards, TimelineLog timeline, PerformanceEngineerSources pageSpeed)
{
    internal const string ProductionRole = "production-lead";
    internal const string ReviewRole = "review-lead";
    internal const string IncidentOpened = "environment.incident-opened";
    private const string HealthArea = "environments.health";
    private const string BugsArea = "quality.bugs";
    private const string ReviewArea = "review.decisions";

    internal DepartmentMeasurements? Read(TeamMemberActivationV1 activation, IReadOnlyList<ProjectRecord> projects,
        DateTimeOffset from, DateTimeOffset to)
    {
        if (activation.Place is { Kind: TeamMemberPlaces.Project } place)
            projects = projects.Where(project => project.Id == place.Id).ToArray();

        var role = activation.RoleId ?? activation.Descriptor.Id;
        if (role == "quality-lead" && TeamMemberGroundsPolicy.AllowsArea(activation, BugsArea))
            return Quality(projects, to);
        if (role == PerformanceEngineerRole.Id && TeamMemberGroundsPolicy.AllowsArea(activation, PerformanceEngineerRole.Area))
            return pageSpeed.Read(projects);
        if (projects.Count != 1) return null;
        var project = projects[0];
        return role switch
        {
            ProductionRole when TeamMemberGroundsPolicy.AllowsArea(activation, HealthArea) => Production(project),
            ReviewRole when TeamMemberGroundsPolicy.AllowsArea(activation, ReviewArea) => Review(project, from, to),
            _ => null,
        };
    }

    /// <summary>The deploy of Studio that wakes the Performance engineer, once its pages are measured.</summary>
    internal TeamMemberTrigger? PageDeploy(TeamMemberActivationV1 activation, IReadOnlyList<ProjectRecord> projects, DateTime now)
        => TeamMemberGroundsPolicy.AllowsArea(activation, PerformanceEngineerRole.Area)
            ? pageSpeed.DeployTrigger(projects.Where(project => activation.Place is not { Kind: TeamMemberPlaces.Project } place
                || project.Id == place.Id).ToArray(), now) : null;

    internal IEnumerable<TeamMemberTrigger> Alarms(TeamMemberActivationV1 activation, ProjectRecord project)
    {
        if ((activation.RoleId ?? activation.Descriptor.Id) != ProductionRole ||
            activation.Place is not { Kind: TeamMemberPlaces.Project } place || place.Id != project.Id ||
            activation.Descriptor.Alarms?.Contains(IncidentOpened, StringComparer.Ordinal) != true ||
            !TeamMemberGroundsPolicy.AllowsArea(activation, HealthArea)) yield break;

        foreach (var incident in health.Load(project.DisplayName).Environments.Values
                     .SelectMany(state => state.IncidentHistory
                         .Concat(new[] { state.OpenIncident, state.LastIncident }.OfType<EnvironmentIncident>()))
                     .Where(incident => incident.EnvironmentKind == EnvironmentKinds.Production)
                     .DistinctBy(incident => incident.Id))
            yield return new((incident.OpenedAt ?? incident.StartedAt).UtcDateTime, IncidentOpened,
                $"environment-incident:{project.Id}/{incident.Id}", 90, project.DisplayName);
    }

    private DepartmentMeasurements Production(ProjectRecord project)
    {
        var overview = environmentHealth.Read(project.DisplayName);
        var environments = overview?.Environments ?? [];
        var live = environments.Where(environment => environment.Kind == EnvironmentKinds.Production).ToArray();
        var source = $"environment-health:{project.Id}";
        var observed = live.Where(environment => environment.Status != EnvironmentHealthService.NotDeployed).ToArray();
        var figures = new List<TeamMemberFigureDraft>
        {
            new("Declared production environments", live.Length, "environments", source),
            new("Production environments with uptime data", observed.Count(environment => environment.Uptime7d is not null), "environments", source),
            new("Open production incidents", live.Count(environment => environment.CurrentIncident is not null), "incidents", source),
        };
        var uptime = observed.Select(environment => environment.Uptime7d).Min();
        var latency = observed.Select(environment => environment.Latency24h.P95Ms).Max();
        if (uptime is { } knownUptime)
            figures.Add(new("Lowest seven-day uptime", knownUptime * 100, "percent", source));
        if (latency is { } knownLatency)
            figures.Add(new("Highest 24-hour p95 latency", knownLatency, "ms", source));

        var gap = overview is null ? "Project environment health is unavailable."
            : live.Length > 0 ? null
            : environments.Any(environment => environment.Status == "invalid")
                ? "No valid production environment declaration is available."
                : "No production environment is declared for this project.";
        var summary = gap ?? $"Production environments by status: {string.Join(", ",
            live.GroupBy(environment => environment.Status).Select(group => $"{group.Key} ({group.Count()})"))}.";
        return new(new(source, "environment-health", project.DisplayName, 100, summary, gap is null) { Area = HealthArea },
            figures, gap);
    }

    private DepartmentMeasurements? Quality(IReadOnlyList<ProjectRecord> projects, DateTimeOffset to)
    {
        var lastDay = DateOnly.FromDateTime(to.UtcDateTime);
        var firstDay = lastDay.AddDays(-6);
        var readings = projects.Select(project => bugs.Read(project.Id, firstDay, lastDay))
            .OfType<ProjectBugsResponse>().ToArray();
        if (readings.Length == 0) return null;

        var days = readings.SelectMany(reading => reading.Days).ToArray();
        var project = projects.Count == 1 ? projects[0] : null;
        var source = $"project-bugs:{project?.Id ?? "workspace"}";
        var complete = readings.Length == projects.Count;
        return new(new(source, "project-bugs", project?.DisplayName, 100,
            $"Daily bug counts for {firstDay:yyyy-MM-dd} through {lastDay:yyyy-MM-dd} UTC, covering {readings.Length} of {projects.Count} projects.",
            complete) { Area = BugsArea },
        [
            new("Open bugs", days.Where(day => day.Date == lastDay).Sum(day => day.OpenBugCards.Count), "cards", source),
            new("New bugs per week", days.Sum(day => day.BugCardsOpened.Count), "cards", source),
            new("Live app incidents", days.Sum(day => day.LiveAppIncidentsOpened.Count), "incidents", source),
            new("Revokes after acceptance", days.Sum(day => day.RevokesAfterAcceptance.Count), "revokes", source),
            new("Gate regressions", days.Sum(day => day.GateRegressions.Count), "regressions", source),
        ], complete ? null : "Bug counts cover only part of the project scope.");
    }

    private DepartmentMeasurements Review(ProjectRecord project, DateTimeOffset from, DateTimeOffset to)
    {
        var roundsPerCard = new List<int>();
        var durations = new List<double>();
        var humanChanges = 0;
        var laterChanges = 0;
        var parkedFindings = 0;

        foreach (var card in cards.ScanAutomationJobsWithArchive(project.StorageLocation)
                     .Where(card => !RetiredContainerTask.IsRetired(card)))
        {
            var events = timeline.ReadAll(card.FolderPath).Where(row => row.Ts <= to.UtcDateTime)
                .OrderBy(row => row.Ts).ToArray();
            var projection = ReviewProjectionReader.Read(card, events, parkedBlocker: null);
            var attempts = projection.Attempts.Where(attempt => attempt.ReceivedAt <= to.UtcDateTime)
                .DistinctBy(attempt => (attempt.Plane, attempt.AttemptId)).ToArray();
            var recent = attempts.Where(attempt => attempt.ReceivedAt > from.UtcDateTime).ToArray();
            if (recent.Length > 0) roundsPerCard.Add(recent.Length);
            if (card.State is TaskStates.HumanReview or TaskStates.Escalated)
                parkedFindings += projection.BlockingAspects.Count;

            foreach (var group in attempts.Where(attempt => !string.IsNullOrWhiteSpace(attempt.SubjectSha)
                         && ComparableVerdict(attempt) is not null)
                         .GroupBy(attempt => (attempt.Plane, attempt.SubjectSha!.ToLowerInvariant())))
            {
                ReviewAttempt? prior = null;
                foreach (var current in group.OrderBy(attempt => attempt.ReceivedAt))
                {
                    if (prior is not null && current.ReceivedAt > from.UtcDateTime &&
                        ComparableVerdict(prior) != ComparableVerdict(current)) laterChanges++;
                    prior = current;
                }
            }

            var accepted = false;
            foreach (var row in events)
            {
                if (row.Kind == TimelineEventKinds.OrchestratorVerdictAccepted) accepted = true;
                if (row.Kind == TimelineEventKinds.LaneChanged &&
                    row.Details?.GetValueOrDefault("to") == TaskStates.AutoReview) accepted = false;
                if (row.Kind != TimelineEventKinds.HumanReviewDecided) continue;
                if (accepted && row.Ts > from.UtcDateTime && TimelineActors.IsHuman(row.Actor) &&
                    row.Details?.GetValueOrDefault("decision") == "send-back") humanChanges++;
                accepted = false;
            }

            var claims = events.Where(row => row.Kind == TimelineEventKinds.ReviewAttemptClaimed && row.RunId is not null)
                .ToLookup(row => row.RunId, StringComparer.Ordinal);
            foreach (var attempt in recent.Where(attempt => attempt.Plane == ReviewPlane.Remote &&
                         ComparableVerdict(attempt) is not null))
            {
                var verdictAt = attempt.ReceivedAt!.Value;
                var claim = claims[attempt.AttemptId].LastOrDefault(row => row.Ts <= verdictAt);
                if (claim is not null) durations.Add((verdictAt - claim.Ts).TotalMinutes);
            }
        }

        var source = $"review-decisions:{project.Id}";
        var figures = new List<TeamMemberFigureDraft>
        {
            new("Human reversals of auto accept", humanChanges, "verdicts", source),
            new("Later verdict changes on the same delivery", laterChanges, "verdicts", source),
            new("Parked blocking aspects", parkedFindings, "aspects", source),
        };
        if (roundsPerCard.Count > 0)
            figures.Add(new("Review rounds per reviewed card", roundsPerCard.Average(), "rounds/card", source));
        durations.Sort();
        if (durations.Count > 0)
            figures.Add(new("Median time to remote verdict",
                (durations[(durations.Count - 1) / 2] + durations[durations.Count / 2]) / 2, "minutes", source));

        return new(new(source, "review-decisions", project.DisplayName, 100,
            $"Review rounds and reversals in the occurrence window, with {roundsPerCard.Count} reviewed cards and {durations.Count} matched remote claims.",
            true) { Area = ReviewArea }, figures);
    }

    private static bool? ComparableVerdict(ReviewAttempt attempt) => attempt.Outcome?.ToLowerInvariant() switch
    {
        "pass" or "concerns" => true,
        "productfailure" or "block" => false,
        _ => null,
    };
}
