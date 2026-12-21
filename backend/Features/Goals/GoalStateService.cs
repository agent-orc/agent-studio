using AgentStudio.DecisionRecords;
using AgentStudio.Docs;
using AgentStudio.Shared;

namespace AgentStudio.Goals;

public sealed record GoalStatusResponse(string Key, string? State, string? Rule, IReadOnlyList<GoalStateReason> Reasons,
    GoalMilestoneForecast? Forecast, string? ContinuesWhen, DateTime? LastTeamLeadRunAtUtc, double? SpendShare,
    DateTime EvaluatedAtUtc);

/// <summary>
/// Collects the facts of <see cref="GoalStatePolicy"/> for the goals of one project: the
/// cards whose goal link names the goal with their lane history and verified integrations,
/// the open decision records that name the goal or hold one of its cards, and the project's
/// recently accepted cards for the forecast median. Reads only; nothing is written.
/// </summary>
public sealed class GoalStateService(GoalService goals, TaskScannerService scanner, ProjectRegistry registry,
    TimelineLog timeline, StudioDecisionStore decisions, TimeProvider? clock = null)
{
    /// <summary>The project sample reads at most this many accepted cards' timelines.</summary>
    private const int ProjectSampleReads = 4 * GoalStateOptions.LeadTimeSample;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The computed state of one goal; null for an unknown project or goal.</summary>
    public GoalStatusResponse? Status(string projectName, string key)
    {
        if (goals.Get(projectName, key) is not { } goal) return null;
        var now = _clock.GetUtcNow().UtcDateTime;
        var context = Context(projectName, [goal]);
        var facts = Facts(goal, context, now);
        var result = GoalStatePolicy.Evaluate(facts);
        return new(goal.Key, result.State, result.Rule, result.Reasons, result.Forecast, result.ContinuesWhen,
            facts.LastTeamLeadRunAtUtc, facts.SpendShare, now);
    }

    /// <summary>The goal list with each active or paused Outcome's computed state.</summary>
    public GoalList WithStates(string projectName, GoalList list)
    {
        var outcomes = list.Items.Where(Steered).ToArray();
        if (outcomes.Length == 0) return list;
        var now = _clock.GetUtcNow().UtcDateTime;
        var context = Context(projectName, outcomes);
        return list with
        {
            Items = list.Items.Select(goal => Steered(goal)
                ? goal with { ComputedState = GoalStatePolicy.Evaluate(Facts(goal, context, now)).State }
                : goal).ToList(),
        };
    }

    private static bool Steered(GoalView goal) => goal.Type == GoalContracts.Outcome && goal.State is "active" or "paused";

    private sealed record ProjectContext(ILookup<string, GoalCardFacts> GoalCards, IReadOnlyList<GoalCardFacts> ProjectCards,
        IReadOnlyList<StudioDecisionRecord> CardDecisions, string? ProjectId);

    private ProjectContext Context(string projectName, IReadOnlyList<GoalView> steered)
    {
        var project = ProjectWikiSourceResolver.ResolveProject(projectName, scanner, registry);
        var storage = project?.StorageLocation;
        var cards = string.IsNullOrWhiteSpace(storage) ? []
            : scanner.ScanAutomationJobsWithArchive(storage).Where(card => !RetiredContainerTask.IsRetired(card)).ToArray();
        var keys = steered.Select(goal => goal.Key).ToHashSet(StringComparer.Ordinal);
        var goalCards = cards.Where(card => card.Goal?.Key is { } goalKey && keys.Contains(goalKey))
            .Select(card => (Goal: card.Goal!.Key, Facts: Card(card))).ToArray();

        // D4: the project median reads the most recently accepted cards, newest lane entry first.
        var projectCards = new List<GoalCardFacts>();
        var reads = 0;
        foreach (var card in cards.Where(card => card.State is TaskStates.Completed or TaskStates.Archive)
                     .OrderByDescending(card => card.EnteredLaneAt))
        {
            if (projectCards.Count >= GoalStateOptions.LeadTimeSample || reads++ >= ProjectSampleReads) break;
            if (Card(card) is { LeadTime: not null } facts) projectCards.Add(facts);
        }

        var cardDecisions = goalCards.Select(card => card.Facts.Key).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(cardKey => decisions.List("card", cardKey))
            .Where(record => record.Status == StudioDecisionStatuses.Open)
            .DistinctBy(record => record.Id).ToArray();
        return new(goalCards.ToLookup(card => card.Goal, card => card.Facts, StringComparer.Ordinal), projectCards,
            cardDecisions, project?.Id);
    }

    private GoalStateFacts Facts(GoalView goal, ProjectContext context, DateTime now)
    {
        var cards = context.GoalCards[goal.Key].ToArray();
        var cardKeys = cards.Select(card => card.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var named = context.ProjectId is { } project
            ? decisions.ListGoal(project, goal.Key).Where(record => record.Status == StudioDecisionStatuses.Open).ToArray()
            : [];
        var open = named.Select(record => Decision(record, namesGoal: true, cardKeys))
            .Concat(context.CardDecisions.Where(record => named.All(other => other.Id != record.Id)
                    && record.Places.CardKeys.Any(cardKeys.Contains))
                .Select(record => Decision(record, namesGoal: false, cardKeys)))
            .ToArray();
        // AGT-5014 T5 and T6 (goal cost account and budget) are not built yet: the spend share is unknown.
        return new(goal.Type, goal.State, goal.PausedUntil, cards, context.ProjectCards, open, goal.Milestones,
            LastTeamLeadRunAtUtc: null, SpendShare: null, now);
    }

    private static GoalOpenDecisionFacts Decision(StudioDecisionRecord record, bool namesGoal, IReadOnlySet<string> cardKeys) =>
        new(record.Id, record.Question, namesGoal, record.Places.CardKeys.Where(cardKeys.Contains).ToArray());

    private GoalCardFacts Card(TaskInfo card)
    {
        var moves = timeline.ReadLaneHistory(card.FolderPath)
            .Where(row => row.Kind == TimelineEventKinds.LaneChanged && row.Ts != default).ToArray();
        return new(card.Key ?? card.Id, card.State, card.Goal?.Milestone,
            Times(moves, LaneChangeCauses.Claimed, TaskStates.Progress),
            Times(moves, LaneChangeCauses.Accepted, TaskStates.Completed),
            card.IntegrationRecords.Where(record => record.RecordedAtUtc != default
                    && record.Classification is IntegrationRecordClasses.IntegratedVerified or IntegrationRecordClasses.CuratedMapping)
                .Select(record => Utc(record.RecordedAtUtc)).ToArray());
    }

    /// <summary>Moves with the cause; a row written before causes existed counts by its target lane.</summary>
    private static DateTime[] Times(IEnumerable<TimelineEvent> moves, string cause, string lane) =>
        moves.Where(row => row.Details?.GetValueOrDefault(LaneChangeCauses.DetailKey) is { } recorded
                ? recorded == cause
                : row.Details?.GetValueOrDefault("to") == lane)
            .Select(row => Utc(row.Ts)).ToArray();

    private static DateTime Utc(DateTime at) => at.Kind switch
    {
        DateTimeKind.Utc => at,
        DateTimeKind.Local => at.ToUniversalTime(),
        _ => DateTime.SpecifyKind(at, DateTimeKind.Utc),
    };
}
