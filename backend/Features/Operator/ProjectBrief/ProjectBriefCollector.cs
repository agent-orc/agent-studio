using AgentStudio.Deploy;
using AgentStudio.Host;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

/// <summary>
/// Measures Build, Release and Run of every project outside a request and stores one value per number
/// and day (AGT-5589). Each source fails on its own: its stage is then marked as unread, the other
/// stages and projects keep their values, and the next pass repeats it.
/// </summary>
internal sealed class ProjectBriefCollector(ProjectRegistry projects, TaskScannerService scanner,
    ProjectCycleTimeService cycleTime, DecisionBriefList decisions, DeployStore deployments, DeployRecordStore records,
    InstanceDeployService instance, EnvironmentHealthService health, HealthCheckStore samples, ProjectBriefStore store,
    TimeProvider clock, ILogger<ProjectBriefCollector> logger)
{
    /// <summary>The days before today that the eight weekly values can use.</summary>
    private const int PastDays = ProjectBriefRules.Weeks * 7 - 1;
    private static readonly AccessViewer Everything = new(null, null, false);

    private delegate void AddDay(DateOnly day, IEnumerable<BriefMeasurement> numbers);

    /// <returns>False while the task board is not loaded after a start; nothing was measured then.</returns>
    internal async Task<bool> RefreshAsync(CancellationToken ct)
    {
        IReadOnlyDictionary<string, int>? waiting = null;
        try
        {
            if (await decisions.ReadFor(Everything, ct) is not { } open) return false;
            waiting = open.Items.Where(item => item is { SubjectKind: "card", Project: not null })
                .GroupBy(item => item.Project!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Select(item => item.SubjectKey)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count(), StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "project-brief could not read the attention list; the next pass repeats it");
        }
        foreach (var project in projects.List().Where(project => !project.Archived))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Refresh(project, waiting);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "project-brief failed project={Project}; the next pass repeats it", project.Id);
            }
        }
        return true;
    }

    private void Refresh(ProjectRecord project, IReadOnlyDictionary<string, int>? waiting)
    {
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var previous = store.Load(project.Id);
        var watch = ProjectCycleTimeService.ResolveWatchPath(scanner, projects, project.Id);
        var numbers = new List<BriefMeasurement>();
        var unread = new HashSet<string>(StringComparer.Ordinal);
        var filled = (previous?.Filled ?? []).ToHashSet(StringComparer.Ordinal);
        var oldest = ProjectBriefRules.Day(today.AddDays(-PastDays - 7));
        var days = (previous?.Days ?? new Dictionary<string, IReadOnlyDictionary<string, double>>())
            .Where(day => string.CompareOrdinal(day.Key, oldest) >= 0)
            .ToDictionary(day => day.Key, day => new Dictionary<string, double>(day.Value, StringComparer.Ordinal), StringComparer.Ordinal);

        void Store(DateOnly day, IEnumerable<BriefMeasurement> measured, bool replace)
        {
            var key = ProjectBriefRules.Day(day);
            foreach (var number in measured)
            {
                if (number.Value is not { } value) continue;
                if (!days.TryGetValue(key, out var values)) days[key] = values = new(StringComparer.Ordinal);
                if (replace || !values.ContainsKey(number.Id)) values[number.Id] = value;
            }
        }

        void Source(string stage, Func<string, AddDay?, IReadOnlyList<BriefMeasurement>> read)
        {
            try
            {
                if (watch is null) throw new InvalidOperationException("The project has no watched task folder.");
                // The past is read once and only counts when the whole source could be read.
                var past = new List<(DateOnly Day, BriefMeasurement[] Numbers)>();
                AddDay? add = filled.Contains(stage) ? null : (day, measured) => past.Add((day, measured.ToArray()));
                numbers.AddRange(read(watch.Name, add));
                foreach (var (day, measured) in past) Store(day, measured, replace: false);
                if (!unread.Contains(stage)) filled.Add(stage);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                unread.Add(stage);
                logger.LogWarning(exception, "project-brief source failed project={Project} stage={Stage}", project.Id, stage);
            }
        }

        Source(BriefStages.Build, (_, past) =>
        {
            if (waiting is null) unread.Add(BriefStages.Build);
            return Build(project, waiting?.GetValueOrDefault(project.Id), now, past);
        });
        Source(BriefStages.Release, (name, past) => Release(project, name, now, past));
        Source(BriefStages.Run, (name, past) =>
        {
            var (measured, complete) = Run(name, now, past);
            if (!complete) unread.Add(BriefStages.Run);
            return measured;
        });

        Store(today, numbers, replace: true);
        store.Save(project.Id, new(now, numbers, BriefStages.Measured.Where(unread.Contains).ToArray(),
            BriefStages.Measured.Where(filled.Contains).ToArray(),
            days.OrderBy(day => day.Key, StringComparer.Ordinal)
                .ToDictionary(day => day.Key, day => (IReadOnlyDictionary<string, double>)day.Value, StringComparer.Ordinal)));
    }

    private IReadOnlyList<BriefMeasurement> Build(ProjectRecord project, int? waiting, DateTimeOffset now, AddDay? past)
    {
        ProjectCycleTimeResponse Read(string window, DateTime? until = null)
            => cycleTime.Build(project.Id, window, now.UtcDateTime, untilUtc: until)
                ?? throw new InvalidOperationException("The cycle time of the project cannot be read.");
        var current = Read(ProjectCycleTimeService.DefaultWindow);
        if (current.Coverage.TasksInProject == 0) return [];
        if (past is not null)
        {
            var midnight = Midnight(now);
            var history = Read($"{PastDays + 7}d", midnight.UtcDateTime);
            var finishedToday = current.Tasks.Count(card => card.CompletedAt >= midnight.UtcDateTime);
            var older = history.Coverage.TasksTerminal - history.Tasks.Count - finishedToday > 0;
            foreach (var (day, measured) in ProjectBriefMeasures.PastCards(history.Tasks,
                         history.Coverage.ExcludedNoCompletionTimestamp, older, Past(now)))
                past(day, measured);
        }
        // Who waited on a past day is not recorded, so that history starts today.
        return [.. ProjectBriefMeasures.Cards(current.Tasks), new(BriefNumbers.WaitingCards, waiting)];
    }

    private IReadOnlyList<BriefMeasurement> Release(ProjectRecord project, string name, DateTimeOffset now, AddDay? past)
    {
        var events = instance.IsSource(name) || instance.IsSource(project.Id)
            ? ProjectBriefMeasures.Events(records.Records())
            : ProjectBriefMeasures.Events(deployments.ReadReleaseRecords(name), deployments.ReadDeployments(name));
        if (past is not null)
            foreach (var (day, end) in Past(now))
                past(day, ProjectBriefMeasures.Release(events, end.AddTicks(-1)));
        return ProjectBriefMeasures.Release(events, now);
    }

    private (IReadOnlyList<BriefMeasurement> Numbers, bool Complete) Run(string name, DateTimeOffset now, AddDay? past)
    {
        var all = health.Read(name)?.Environments ?? [];
        var (production, complete) = ProjectBriefMeasures.Production(all);
        if (production.Count == 0) return ([], complete);
        if (past is not null) PastAnswers(name, production, now, past);

        var incidents = production.Select(environment => (environment.EnvironmentId, environment.Name,
                Since: environment.CurrentIncident is not null ? now
                    : environment.LastIncident?.EndedAt ?? FirstCheck(name, environment, now)))
            .OrderByDescending(item => item.Since ?? DateTimeOffset.MinValue).ThenBy(item => item.EnvironmentId, StringComparer.Ordinal)
            .Select(item => new BriefMeasurement(BriefNumbers.LastIncidentPrefix + item.EnvironmentId,
                item.Since is { } since ? Math.Floor(Math.Max(0, (now - since).TotalDays)) : null) { Environment = item.Name });
        return ([
            new(BriefNumbers.Answers, ProjectBriefMeasures.Share(production.SelectMany(ProjectBriefMeasures.Probes)
                .Select(check => check.Uptime7d))) { Alarm = ProjectBriefMeasures.Silent(production) },
            new(BriefNumbers.AnswerTime, production.Select(environment => (double?)environment.Latency24h.P50Ms).Max()),
            .. incidents,
        ], complete);
    }

    private DateTimeOffset? FirstCheck(string name, EnvironmentHealthView environment, DateTimeOffset now)
        => environment.Checks.Select(check => samples.Hourly(name, environment.EnvironmentId, check.Id) is { Count: > 0 } hours
                ? hours.Min(hour => hour.Hour)
                : samples.Samples(name, environment.EnvironmentId, check.Id, now - HealthSeries.RawRetention)
                    .Select(sample => (DateTimeOffset?)sample.At).FirstOrDefault())
            .Min();

    private void PastAnswers(string name, IEnumerable<EnvironmentHealthView> production, DateTimeOffset now, AddDay past)
    {
        var series = production.SelectMany(environment =>
        {
            var checks = ProjectBriefMeasures.Probes(environment).ToArray();
            var primary = checks.FirstOrDefault(check => check.Kind == "http") ?? checks.FirstOrDefault();
            return checks.Select(check => new ProbeHistory(check == primary,
                samples.Hourly(name, environment.EnvironmentId, check.Id),
                samples.Samples(name, environment.EnvironmentId, check.Id, now - HealthSeries.RawRetention)));
        }).ToArray();
        foreach (var (day, measured) in ProjectBriefMeasures.PastAnswers(series, Past(now), now)) past(day, measured);
    }

    private static DateTimeOffset Midnight(DateTimeOffset now) => new(now.UtcDateTime.Date, TimeSpan.Zero);

    /// <summary>The finished days the series can use, each with the instant it ended.</summary>
    private static IEnumerable<(DateOnly Day, DateTimeOffset End)> Past(DateTimeOffset now)
        => Enumerable.Range(0, PastDays).Select(back => Midnight(now).AddDays(-back))
            .Select(end => (DateOnly.FromDateTime(end.UtcDateTime).AddDays(-1), end));
}

/// <summary>Repeats <see cref="ProjectBriefCollector.RefreshAsync"/> every five minutes.</summary>
internal sealed class ProjectBriefWorker(ProjectBriefCollector collector, IConfiguration configuration, TimeProvider clock,
    ILogger<ProjectBriefWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BoardWait = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // With a separate Task Server the cards live there and this server does not serve the brief.
        if (TaskServerPlaneProxy.IsConfigured(configuration)) return;
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = Interval;
            try
            {
                if (!await collector.RefreshAsync(stoppingToken)) wait = BoardWait;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "project-brief pass failed; the next pass repeats it");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                await Task.Delay(wait, clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
