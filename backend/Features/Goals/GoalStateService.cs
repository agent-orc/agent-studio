using System.Globalization;
using AgentStudio.DecisionRecords;
using AgentStudio.Docs;
using AgentStudio.Gates;
using AgentStudio.Shared;

namespace AgentStudio.Goals;

public sealed record GoalStatusResponse(string Key, string? State, string? Rule, IReadOnlyList<GoalStateReason> Reasons,
    GoalMilestoneForecast? Forecast, string? ContinuesWhen, DateTime? LastTeamLeadRunAtUtc, double? SpendShare,
    DateTime EvaluatedAtUtc)
{
    /// <summary>AGT-5283: the goal's problems, collected at read time and sorted by <c>since</c>.</summary>
    public IReadOnlyList<GoalProblem> Problems { get; init; } = [];
}

/// <summary>One open wait of a goal: a question or the title of a card in review.</summary>
internal sealed record GoalWait(string? Title, DateTime SinceUtc)
{
    /// <summary>What the list of open decisions can name the wait by: the decision record, then its cards, or the card in review.</summary>
    internal IReadOnlyList<string> Keys { get; init; } = [];
}

/// <summary>Where a goal stands: its computed or stored state, since when, and what it waits for.</summary>
internal sealed record GoalStanding(string State, DateTime? SinceUtc, IReadOnlyList<GoalWait> Waits)
{
    /// <summary>A time as a goal file stores it; null when the text is not a time.</summary>
    internal static DateTime? Date(string? text) => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var at) ? at.UtcDateTime : null;
}

/// <summary>
/// Collects the facts of <see cref="GoalStatePolicy"/> for the goals of one project: the
/// cards whose goal link names the goal with their lane history and verified integrations,
/// the open decision records that name the goal or hold one of its cards, and the project's
/// recently accepted cards for the forecast median. It also collects the problems of
/// <see cref="GoalProblems"/> from the goal cards, the red pre-checks of the batch gate and
/// the project's Guardrails. Reads only; nothing is written.
/// </summary>
public sealed class GoalStateService(GoalService goals, TaskScannerService scanner, ProjectRegistry registry,
    TimelineLog timeline, StudioDecisionStore decisions, TimeProvider? clock = null, IBatchGateStateRecords? gates = null,
    GoalJournalStore? journal = null)
{
    /// <summary>The project sample reads at most this many accepted cards' timelines.</summary>
    private const int ProjectSampleReads = 4 * GoalStateOptions.LeadTimeSample;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The computed state of one goal; null for an unknown project or goal.</summary>
    public GoalStatusResponse? Status(string projectName, string key)
    {
        if (goals.Get(projectName, key) is not { } goal) return null;
        var now = _clock.GetUtcNow().UtcDateTime;
        var context = Context(projectName, [goal], new HashSet<string>([goal.Key], StringComparer.Ordinal));
        var facts = Facts(goal, context, now, out var latestReport);
        var result = GoalStatePolicy.Evaluate(facts);
        var guardrails = goals.List(projectName)?.Items.Where(item => item.Type == GoalContracts.Guardrail).ToArray() ?? [];
        return new(goal.Key, result.State, result.Rule, result.Reasons, result.Forecast, result.ContinuesWhen,
            latestReport, facts.SpendShare, now)
        {
            Problems = Problems(goal, context, guardrails, now),
        };
    }

    /// <summary>The goal list with each active or paused Outcome's computed state and each goal's problem count.</summary>
    public GoalList WithStates(string projectName, GoalList list)
    {
        if (list.Items.Count == 0) return list;
        var now = _clock.GetUtcNow().UtcDateTime;
        var context = Context(projectName, list.Items, list.Items.Where(Steered).Select(goal => goal.Key).ToHashSet(StringComparer.Ordinal));
        var guardrails = list.Items.Where(item => item.Type == GoalContracts.Guardrail).ToArray();
        return list with
        {
            Items = list.Items.Select(goal => goal with
            {
                ComputedState = Steered(goal) ? GoalStatePolicy.Evaluate(Facts(goal, context, now, out _)).State : goal.ComputedState,
                ProblemCount = Problems(goal, context, guardrails, now).Count,
            }).ToList(),
        };
    }

    /// <summary>
    /// AGT-5397: where each goal stands, in values a page can put into words: the state, its start when
    /// the facts name one, and the question or card title an open wait names. Another goal than an active
    /// or paused Outcome keeps its stored state.
    /// </summary>
    internal IReadOnlyDictionary<string, GoalStanding> Standings(string projectName, IReadOnlyList<GoalView> items,
        Func<StudioDecisionRecord, bool> canRead)
    {
        if (items.Count == 0) return new Dictionary<string, GoalStanding>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var steered = items.Where(Steered).ToArray();
        var context = steered.Length == 0 ? null
            : Context(projectName, steered, steered.Select(goal => goal.Key).ToHashSet(StringComparer.Ordinal));
        return items.ToDictionary(goal => goal.Key, goal =>
        {
            var changed = GoalStanding.Date(goal.LastStateChange?.At);
            if (context is null || !Steered(goal)) return new GoalStanding(goal.State, changed, []);
            var facts = Facts(goal, context, now, out _);
            var state = GoalStatePolicy.Evaluate(facts).State ?? goal.State;
            var waits = state == GoalSteeringStates.WaitingForOwner ? Waits(goal, context, facts, canRead) : [];
            return new GoalStanding(state, GoalStatePolicy.Since(state, facts, changed,
                waits.Min(wait => (DateTime?)wait.SinceUtc)), waits);
        }, StringComparer.Ordinal);
    }

    /// <summary>What the goal waits for, longest wait first; a decision the caller may not read has no title.</summary>
    private static IReadOnlyList<GoalWait> Waits(GoalView goal, ProjectContext context, GoalStateFacts facts,
        Func<StudioDecisionRecord, bool> canRead) =>
        facts.OpenDecisions.Select(open => context.Decisions[open.Id])
            .Select(record => canRead(record)
                ? new GoalWait(record.Question, Utc(record.Timeline[0].AtUtc)) { Keys = [record.Id, .. record.Places.CardKeys] }
                : new GoalWait(null, Utc(record.Timeline[0].AtUtc)))
            .Concat(context.GoalTasks[goal.Key].Where(card => card.State == TaskStates.HumanReview)
                .Select(card => new GoalWait(card.Title, Utc(card.EnteredLaneAt)) { Keys = [card.Key ?? card.Id] }))
            .OrderBy(wait => wait.SinceUtc).ToArray();

    private static IReadOnlyList<GoalProblem> Problems(GoalView goal, ProjectContext context,
        IReadOnlyList<GoalView> guardrails, DateTime now) =>
        GoalProblems.Collect(new(goal, context.GoalTasks[goal.Key].ToArray(), context.RedPreChecks, guardrails, now));

    private static bool Steered(GoalView goal) => goal.Type == GoalContracts.Outcome && goal.State is "active" or "paused";

    private sealed record ProjectContext(ILookup<string, GoalCardFacts> GoalCards, IReadOnlyList<GoalCardFacts> ProjectCards,
        IReadOnlyList<StudioDecisionRecord> CardDecisions, string? ProjectId,
        ILookup<string, TaskInfo> GoalTasks, IReadOnlyList<GoalRedPreCheck> RedPreChecks)
    {
        /// <summary>The open decision records the facts of the goals name, by id.</summary>
        public Dictionary<string, StudioDecisionRecord> Decisions { get; } =
            CardDecisions.ToDictionary(record => record.Id, StringComparer.Ordinal);
    }

    /// <summary>The cards of <paramref name="listed"/>; card facts and decisions only for the goals of <paramref name="evaluated"/>.</summary>
    private ProjectContext Context(string projectName, IReadOnlyList<GoalView> listed, IReadOnlySet<string> evaluated)
    {
        var project = ProjectWikiSourceResolver.ResolveProject(projectName, scanner, registry);
        var storage = project?.StorageLocation;
        var cards = string.IsNullOrWhiteSpace(storage) ? []
            : scanner.ScanAutomationJobsWithArchive(storage).Where(card => !RetiredContainerTask.IsRetired(card)).ToArray();
        var keys = listed.Select(goal => goal.Key).ToHashSet(StringComparer.Ordinal);
        var goalTasks = cards.Where(card => card.Goal?.Key is { } goalKey && keys.Contains(goalKey)).ToArray();
        var goalCards = goalTasks.Where(card => evaluated.Contains(card.Goal!.Key)).Select(card => (Goal: card.Goal!.Key, Facts: Card(card))).ToArray();

        // D4: the project median reads the most recently accepted cards, newest lane entry first.
        var projectCards = new List<GoalCardFacts>();
        var reads = 0;
        foreach (var card in cards.Where(card => evaluated.Count > 0 && card.State is TaskStates.Completed or TaskStates.Archive)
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
            cardDecisions, project?.Id, goalTasks.ToLookup(card => card.Goal!.Key, StringComparer.Ordinal), RedPreChecks(goalTasks));
    }

    /// <summary>The cards whose latest pre-check verdict is red, in the projects of the goal cards.</summary>
    private IReadOnlyList<GoalRedPreCheck> RedPreChecks(IReadOnlyList<TaskInfo> goalTasks)
    {
        if (gates is null || goalTasks.Count == 0) return [];
        return goalTasks.Select(card => card.ProjectName).Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(gates.ListPreChecks)
            .GroupBy(check => check.TaskKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.MaxBy(check => check.CompletedAtUtc)!)
            .Where(check => check.Outcome == "red")
            .Select(check => new GoalRedPreCheck(check.TaskKey, check.CompletedAtUtc.UtcDateTime))
            .ToArray();
    }

    private GoalStateFacts Facts(GoalView goal, ProjectContext context, DateTime now, out DateTime? latestReport)
    {
        var cards = context.GoalCards[goal.Key].ToArray();
        var cardKeys = cards.Select(card => card.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var named = context.ProjectId is { } project
            ? decisions.ListGoal(project, goal.Key).Where(record => record.Status == StudioDecisionStatuses.Open).ToArray()
            : [];
        foreach (var record in named) context.Decisions[record.Id] = record;
        var open = named.Select(record => Decision(record, namesGoal: true, cardKeys))
            .Concat(context.CardDecisions.Where(record => named.All(other => other.Id != record.Id)
                    && record.Places.CardKeys.Any(cardKeys.Contains))
                .Select(record => Decision(record, namesGoal: false, cardKeys)))
            .ToArray();
        // Status exposes the newest stored report. A fast clock must not hide an earlier run in the current window.
        var reports = context.ProjectId is { } id ? journal?.List(id, goal.Key)
            .Where(entry => entry.Kind == GoalJournalKinds.TeamLeadReport) : null;
        latestReport = reports?.FirstOrDefault()?.At;
        var lastRun = latestReport > now ? reports?.FirstOrDefault(entry => entry.At <= now)?.At : latestReport;
        // AGT-5014 T5 and T6 (goal cost account and budget) are not built yet: the spend share is unknown.
        return new(goal.Type, goal.State, goal.PausedUntil, cards, context.ProjectCards, open, goal.Milestones,
            LastTeamLeadRunAtUtc: lastRun, SpendShare: null, now);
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
