using System.Text.RegularExpressions;
using AgentStudio.Goals;
using AgentStudio.MorningRound;
using AgentStudio.Operator;
using AgentStudio.Security;
using AgentStudio.TeamMembers;

namespace AgentStudio.DailyUpdate;

/// <summary>
/// Reads what the server already knows for the episodes of a day: the attention brief, the answer of the phone's
/// Now page, the last brief of the fleet operator, and the goals. A source that cannot be read stays unknown.
/// </summary>
internal sealed partial class EpisodeFactReader(DecisionBriefList decisions, OperatorNowReader nowReader, TeamMemberReportStore reports,
    GoalService goals, GoalStateService goalStates, TeamMemberActivationStore activations, WorkspaceRegistry workspaces,
    WorkspaceSettingsService workspaceSettings, ProjectRegistry projects, TaskScannerService scanner, TimeProvider clock,
    ILogger<EpisodeFactReader> logger)
{
    private const int MostRunningTitles = 2;
    private static readonly AccessViewer Everything = new(null, null, false);

    internal TimeZoneInfo Zone => OperatorNowReader.Zone(workspaces, workspaceSettings);

    /// <summary>The facts of these projects since a time; null while the task board is not loaded after a start.</summary>
    internal async Task<EpisodeFacts?> ReadAsync(IReadOnlyList<ProjectRecord> scope, DateTime sinceUtc, CancellationToken ct)
    {
        if (await decisions.ReadFor(Everything, ct) is not { } waiting) return null;
        bool InScope(string? project) => project is not null && scope.Any(row => ProjectAccessAuthorization.SameProject(row.Id, project, projects));
        var now = clock.GetUtcNow().UtcDateTime;
        var text = new TeamBriefText(key => NameOf(key, InScope));
        // An installation fact such as a full disk concerns every listener, whichever projects speak.
        var state = await nowReader.ReadAsync(Everything, installation: true, InScope, ct);
        var known = Read("goals", () => Goals(scope, sinceUtc, now, text), new([], null, null));
        return new(now, Zone)
        {
            // "Good" counts only when every check answered; a known problem counts always.
            Health = state.Health is { State: NowHealthStates.Good } && state.Unavailable.Contains("health") ? null : state.Health?.State,
            FinishedYesterday = state.Days is [.., var yesterday, _] ? new("now.days." + yesterday.Date, yesterday.Finished) : null,
            Running = state.Counts is { } counts ? new("now.counts.running", counts.Running) : null,
            RunningCards = [.. (state.Running ?? []).Take(MostRunningTitles).Select(card => Text(text.Title(card.Title), EpisodeSource.Card, card.Key))
                .Where(card => card.Text.Length > 0)],
            Version = state.Version is { Name: { } name, SwitchedAt: { } switched } version && switched > sinceUtc
                ? new(Text(name, EpisodeSource.Version, name), switched, version.Healthy) : null,
            Steps = known.Steps,
            Goals = known.Open,
            GoalsOnTrack = known.OnTrack,
            Night = Read("operator brief", () => Night(scope, sinceUtc, text), null),
            Decisions = EpisodeOrder.MostImportant([.. waiting.Items.Where(item => InScope(item.Project))], now, Zone),
            DecisionsIncomplete = waiting.UnreadProjects.Any(InScope),
            Names = Read("members", () => Names(scope), new Dictionary<string, string>()),
        };
    }

    private sealed record GoalFacts(IReadOnlyList<EpisodeStep> Steps, EpisodeFigure? Open, EpisodeFigure? OnTrack);

    /// <summary>The steps reached since a time, the newest first, and how many of the running goals are on track.</summary>
    private GoalFacts Goals(IReadOnlyList<ProjectRecord> scope, DateTime sinceUtc, DateTime nowUtc, TeamBriefText text)
    {
        var steps = new List<(DateTime At, EpisodeStep Step)>();
        var states = new List<string>();
        foreach (var project in scope)
        {
            if (goals.ListPublished(project.Id)?.Items.Where(goal => !GoalService.IsProposalOnly(goal)).ToArray() is not { } list) continue;
            steps.AddRange(from goal in list
                from step in goal.Milestones
                where step.State == "reached" && GoalStanding.Date(step.ReachedAt) is { } at && at > sinceUtc && at <= nowUtc
                select (GoalStanding.Date(step.ReachedAt)!.Value, new EpisodeStep(
                    Text(text.Title(step.Title), EpisodeSource.Goal, $"{goal.Key}/{step.Id}"), Text(text.Title(goal.Title), EpisodeSource.Goal, goal.Key))));
            states.AddRange(goalStates.Standings(project.Id, list, _ => true).Values.Select(standing => standing.State)
                .Where(state => state is GoalSteeringStates.Running or GoalSteeringStates.WaitingForOwner or GoalSteeringStates.AtRisk or GoalSteeringStates.Stalled));
        }
        return new([.. steps.OrderByDescending(row => row.At).Select(row => row.Step)], new("goals.running", states.Count),
            new("goals.on-track", states.Count(state => state == GoalSteeringStates.Running)));
    }

    /// <summary>
    /// The newest brief of the fleet operator since a time. Its items name no project, so the brief is used only
    /// when the episode covers every open project of its workspace.
    /// </summary>
    private EpisodeNight? Night(IReadOnlyList<ProjectRecord> scope, DateTime sinceUtc, TeamBriefText text)
    {
        var covered = projects.List().Where(project => !project.Archived).GroupBy(project => project.WorkspaceId)
            .Where(group => group.All(project => scope.Any(row => row.Id == project.Id)));
        var brief = covered.SelectMany(group => reports.List(group.Key))
            .Where(report => report.Template == FleetOperatorPolicy.ReportTemplate && report.IsCompleted && report.PublishedAtUtc > sinceUtc)
            .MaxBy(report => report.PublishedAtUtc);
        if (brief is null) return null;
        var recorded = brief.OpenItems.Select(item => (Item: item, Decision: Decision().Match(item.Body ?? ""))).Where(row => row.Decision.Success).ToArray();
        var applied = recorded.Where(row => row.Decision.Groups["status"].Value == "applied").MaxBy(row => row.Item.Importance);
        return new(new($"report:{brief.Id}:decisions", recorded.Length),
            applied.Item is { } item && text.Title(item.Title) is { Length: > 0 } title
                ? new(title, new(EpisodeSource.OperatorBrief, $"{brief.Id}/{item.ItemId}", applied.Decision.Groups["change"].Value)) : null);
    }

    /// <summary>The members that hold the roles of the round, from the first project that has one.</summary>
    private IReadOnlyDictionary<string, string> Names(IReadOnlyList<ProjectRecord> scope)
    {
        var instances = scope.Select(project => project.WorkspaceId).Distinct().ToDictionary(id => id, activations.Instances);
        var names = new Dictionary<string, string>();
        foreach (var role in RoundTeam.Roles)
            if (scope.Select(project => RoundTeam.MemberOf(role, project.Id, instances[project.WorkspaceId])).FirstOrDefault(member => member is not null) is { } member)
                names[role] = TeamStandingReader.Name(member);
        return names;
    }

    /// <summary>The title a key gives way to. A card of another project keeps its title for itself.</summary>
    private TeamBriefName? NameOf(string key, Func<string?, bool> inScope)
    {
        if (projects.FindByShortCode(key[..key.IndexOf('-')]) is null) return null;
        return new("card", scanner.FindPublishedJob(key) is { } card
            && inScope(projects.FindByStorageLocation(card.WatchPath)?.Id ?? card.ProjectName) ? card.Title : null);
    }

    private static EpisodeText Text(string text, string kind, string reference) => new(text, new(kind, reference, text));

    private T Read<T>(string source, Func<T> read, T missing)
    {
        try { return read(); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "daily-update-source-unreadable source={Source}", source);
            return missing;
        }
    }

    /// <summary>The body of a recorded decision, as <c>OperatorDecisionBrief</c> writes it: status, before and after, and the receipt.</summary>
    [GeneratedRegex(@"\A(?<status>applied|proposed): (?<change>.* → .*) \([^()]*\)\z", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Decision();
}
