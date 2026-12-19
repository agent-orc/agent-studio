using AgentStudio.Deploy;

namespace AgentStudio.Projects;

public sealed record BugDailyCount(int Count, IReadOnlyList<string> References);

public sealed record ProjectBugDay(DateOnly Date, BugDailyCount OpenBugCards, BugDailyCount BugCardsOpened,
    BugDailyCount BugCardsCompleted, BugDailyCount LiveAppIncidentsOpened, BugDailyCount RevokesAfterAcceptance,
    BugDailyCount GateRegressions);

public sealed record ProjectBugsResponse(string Project, DateOnly From, DateOnly To, IReadOnlyList<ProjectBugDay> Days);

public sealed class ProjectBugsService(TaskScannerService scanner, ProjectRegistry projects, TimelineLog timeline,
    HealthCheckStore health, PostMergeRunStore postMerge)
{
    private sealed class DayEvidence
    {
        public List<string> Open { get; } = [];
        public List<string> Opened { get; } = [];
        public List<string> Completed { get; } = [];
        public List<string> Incidents { get; } = [];
        public List<string> Revokes { get; } = [];
        public List<string> Regressions { get; } = [];
    }

    public ProjectBugsResponse? Read(string handle, DateOnly from, DateOnly to)
    {
        var project = projects.FindByIdOrDisplayName(handle) ?? projects.FindByShortCode(handle);
        var entry = scanner.GetWatchPaths().FirstOrDefault(watch => project is null
            ? string.Equals(watch.Name, handle, StringComparison.OrdinalIgnoreCase)
            : WatchPathComparison.PathsEqual(watch.Path, project.StorageLocation));
        if (entry is null || project?.Archived == true) return null;
        project ??= projects.FindByStorageLocation(entry.Path);
        var cards = scanner.ScanAutomationJobsWithArchive(entry.Path)
            .Where(card => !RetiredContainerTask.IsRetired(card)).ToArray();
        var evidence = new Dictionary<DateOnly, DayEvidence>();

        DayEvidence? Evidence(DateOnly day)
        {
            if (day < from || day > to) return null;
            if (!evidence.TryGetValue(day, out var row))
                evidence[day] = row = new();
            return row;
        }

        foreach (var card in cards)
            ReadCard(card, from, to, Evidence);

        foreach (var incident in ProductionIncidents(entry.Name))
            Evidence(Day(incident.StartedAt.UtcDateTime))?.Incidents.Add(incident.Id);

        var regressions = project is not null ? postMerge.ReadReceiptEvidence(project.Id).Incidents ?? [] : [];
        // OriginalTaskId comes from the attributed integration's commit message.
        // Resolve older storage IDs to the board key when the card is still present.
        var keys = cards.SelectMany(card => new[] { (Id: card.Id, Key: CardKey(card)),
                (Id: card.TaskKey, Key: CardKey(card)) })
            .ToLookup(item => item.Id, item => item.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var incident in regressions)
            if (!string.IsNullOrWhiteSpace(incident.AttributedMerge) && incident.OriginalTaskId is { Length: > 0 } id)
                Evidence(Day(incident.FirstRedAtUtc.UtcDateTime))?.Regressions.Add(keys[id].FirstOrDefault() ?? id);

        var days = new List<ProjectBugDay>();
        for (var number = from.DayNumber; number <= to.DayNumber; number++)
        {
            var date = DateOnly.FromDayNumber(number);
            var row = evidence.GetValueOrDefault(date);
            days.Add(new(date, Count(row?.Open), Count(row?.Opened), Count(row?.Completed),
                Count(row?.Incidents), Count(row?.Revokes, distinct: false), Count(row?.Regressions, distinct: false)));
        }

        return new(entry.Name, from, to, days);
    }

    private void ReadCard(TaskInfo card, DateOnly from, DateOnly to, Func<DateOnly, DayEvidence?> evidence)
    {
        var created = Utc(card.CreatedAt);
        if (Day(created) > to) return;
        var key = CardKey(card);
        var bug = card.TaskType == PipelineTypes.Bug;
        var history = timeline.ReadLaneHistory(card.FolderPath).Where(row => row.Ts != default).ToArray();
        var moves = history.Where(row => row.Kind == TimelineEventKinds.LaneChanged
                && LaneChangeCauses.Level(row.Details?.GetValueOrDefault("to")) >= 0)
            .OrderBy(row => Utc(row.Ts)).ToArray();
        var creationLane = history.FirstOrDefault(row => row.Kind == TimelineEventKinds.PromptCreated)
            ?.Details?.GetValueOrDefault("targetState");
        var initial = LaneChangeCauses.Level(creationLane) >= 0
            ? creationLane
            : moves.FirstOrDefault()?.Details?.GetValueOrDefault("from");

        if (bug)
            evidence(Day(created))?.Opened.Add(key);

        var laneEntry = Utc(card.EnteredLaneAt);
        var current = initial ?? (IsOpen(card.State) || laneEntry > created ? TaskStates.Backlog : card.State);
        var spanStart = Day(created);
        if (bug && creationLane == TaskStates.Completed)
            evidence(spanStart)?.Completed.Add(key);

        foreach (var move in moves)
        {
            var at = Utc(move.Ts);
            var day = Day(at < created ? created : at);
            if (day > to) break;
            var target = move.Details!["to"];
            var source = move.Details.GetValueOrDefault("from") ?? current;
            if (source == TaskStates.Completed && IsOpen(target))
                evidence(day)?.Revokes.Add(key);
            if (bug && IsOpen(source) && target == TaskStates.Completed)
                evidence(day)?.Completed.Add(key);
            ChangeLane(target, day);
        }

        // Older cards can lack the final move in the ledger. The current lane's
        // persisted entry time supplies that boundary, including legacy archives.
        if (current != card.State && laneEntry >= created && Day(laneEntry) <= to
            && (moves.Length == 0 || laneEntry > Utc(moves[^1].Ts)))
        {
            var day = Day(laneEntry);
            if (bug && card.State == TaskStates.Completed && current != TaskStates.Archive)
                evidence(day)?.Completed.Add(key);
            ChangeLane(card.State, day);
        }

        AddOpenDays(to.DayNumber + 1);

        void ChangeLane(string target, DateOnly day)
        {
            if (IsOpen(current) == IsOpen(target))
            {
                current = target;
                return;
            }

            AddOpenDays(day.DayNumber);
            spanStart = day;
            current = target;
        }

        void AddOpenDays(int endExclusive)
        {
            if (!bug || !IsOpen(current)) return;
            for (var number = Math.Max(from.DayNumber, spanStart.DayNumber); number < endExclusive; number++)
                evidence(DateOnly.FromDayNumber(number))?.Open.Add(key);
        }
    }

    private IEnumerable<EnvironmentIncident> ProductionIncidents(string project) =>
        health.Load(project).Environments.Values.SelectMany(state =>
                state.IncidentHistory.Concat(new[] { state.OpenIncident, state.LastIncident }.OfType<EnvironmentIncident>()))
            .Where(incident => incident.EnvironmentKind == EnvironmentKinds.Production);

    private static bool IsOpen(string lane) => lane is not (TaskStates.Completed or TaskStates.Archive);

    private static string CardKey(TaskInfo card) => string.IsNullOrWhiteSpace(card.Key) ? card.Id : card.Key;

    private static DateOnly Day(DateTime utc) => DateOnly.FromDateTime(utc);

    private static DateTime Utc(DateTime at) =>
        at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);

    private static BugDailyCount Count(List<string>? references, bool distinct = true)
    {
        if (references is null) return new(0, []);
        var values = (distinct ? references.Distinct(StringComparer.OrdinalIgnoreCase) : references)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(values.Length, values);
    }
}
