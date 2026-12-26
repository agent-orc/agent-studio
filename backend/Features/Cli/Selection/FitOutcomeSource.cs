using AgentStudio.DecisionRecords;
using AgentStudio.Dispatch;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Cli;

/// <summary>Collects the finished coding cards of a period with their fit rules, provider, moves and outcomes.</summary>
public interface IFitOutcomeSource
{
    IReadOnlyList<FitOutcomeCard> Collect(DateTime from, DateTime to);
}

/// <summary>
/// AGT-5249: joins the cycle-time rows of finished coding cards (review rounds and bounces), the
/// <c>distribution_move</c> events on each card, the round decision records those moves name and the
/// points the card's runs drew (AGT-5240 brackets). A card's provider is the CLI of its first run.
/// </summary>
public sealed class FitOutcomeSource(TaskScannerService scanner, ProjectCycleTimeService cycles, TimelineLog timeline,
    StudioDecisionStore decisions, ProviderFitRegistry fit, DispatchStore dispatch, QuotaHistoryStore history,
    QuotaService quota, TimeProvider clock, ILogger<FitOutcomeSource> logger) : IFitOutcomeSource
{
    public IReadOnlyList<FitOutcomeCard> Collect(DateTime from, DateTime to)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var end = to < now ? to : now;
        if (end <= from) return [];
        var days = (int)Math.Ceiling((end - from).TotalDays) + 1;
        var window = days > 9999 ? ProjectCycleTimeService.AllWindow : $"{days}d";
        var tasks = scanner.ScanAllAutomationJobsWithArchive();
        var runs = new Dictionary<string, IReadOnlyList<RunRecord>>(StringComparer.Ordinal);
        IReadOnlyList<RunRecord> Runs(TaskInfo task)
        {
            if (runs.TryGetValue(task.FolderPath, out var list)) return list;
            try
            {
                list = TaskGitFactReads.Runs(task).OrderBy(run => run.StartedAt).ToArray();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A card whose run log cannot be read has no provider and stays out of the report.
                logger.LogWarning(error, "Fit outcomes could not read the runs of {Card}", task.Key ?? task.TaskKey);
                list = [];
            }
            return runs[task.FolderPath] = list;
        }

        var finished = new List<(TaskInfo Task, TaskCycleTime Row)>();
        foreach (var entry in scanner.GetWatchPaths())
        {
            ProjectCycleTimeResponse? report;
            try
            {
                report = cycles.Build(entry.Name, window, end);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // One unreadable project leaves the others in the report.
                logger.LogWarning(error, "Fit outcomes skipped project {Project}", entry.Name);
                continue;
            }
            var byId = tasks.Where(task => WatchPathComparison.PathsEqual(task.WatchPath, entry.Path))
                .GroupBy(task => task.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var row in report?.Tasks ?? [])
                if (row.Stages is not null && row.CompletedAt >= from && row.CompletedAt < end
                    && byId.TryGetValue(row.TaskId, out var task) && task.Mode == TaskModes.Coding)
                    finished.Add((task, row));
        }
        if (finished.Count == 0) return [];

        var draws = Draws(finished.Select(card => card.Task).ToArray(), tasks, Runs, now);
        var rounds = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var cards = new List<FitOutcomeCard>();
        foreach (var (task, row) in finished)
        {
            var cardRuns = Runs(task);
            var provider = cardRuns.Select(run => run.Cli).FirstOrDefault(cli => !string.IsNullOrWhiteSpace(cli));
            if (provider is null) continue;
            var moves = timeline.ReadAll(task.FolderPath).Where(e => e.Kind == TimelineEventKinds.DistributionMove
                && e.Details?.GetValueOrDefault("operation") == "apply").ToArray();
            var roundIds = moves.Select(e => e.Details!.GetValueOrDefault("decisionRecordId"))
                .OfType<string>().Where(id => id.Length > 0)
                .Select(id => rounds.TryGetValue(id, out var round) ? round : rounds[id] = RoundOf(id))
                .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            double? points = cardRuns.Count > 0 && cardRuns.All(draws.ContainsKey) ? cardRuns.Sum(run => draws[run]) : null;
            cards.Add(new(task.Key ?? task.TaskKey, task.ProjectName, fit.Classify(task, dispatch).RuleIds, provider.ToLowerInvariant(),
                row.CompletedAt, moves.Length > 0, roundIds, FirstRoundAccepted(row), row.ReviewRounds, points));
        }
        return cards;
    }

    /// <summary>Accepted after one review round and never sent back to work.</summary>
    internal static bool FirstRoundAccepted(TaskCycleTime row) => row.ReviewRounds <= 1 && row.BounceRounds == 0;

    /// <summary>
    /// The measured draw of each run of the finished cards. Quota readings are kept for two weeks, so a
    /// period that ended before them has no draws.
    /// </summary>
    private IReadOnlyDictionary<RunRecord, double> Draws(IReadOnlyList<TaskInfo> finished, IReadOnlyList<TaskInfo> tasks,
        Func<TaskInfo, IReadOnlyList<RunRecord>> runs, DateTime now)
    {
        var result = new Dictionary<RunRecord, double>(ReferenceEqualityComparer.Instance);
        var cutoff = now - QuotaHistoryStore.Retention;
        if (finished.All(task => task.LastActivity < cutoff)) return result;
        // Every run of the sample period takes part, so a bracket shared with another card is not attributed.
        var sample = tasks.Where(task => task.LastActivity >= cutoff)
            .SelectMany(task => runs(task).Select(run => (Run: run, Coding: task.Mode == TaskModes.Coding))).ToArray();
        var ttl = TimeSpan.FromSeconds(quota.GetCached().TtlSeconds);
        var providers = finished.SelectMany(runs).Select(run => run.Cli).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
            foreach (var (run, draw) in QuotaOutlookHistory.RunDraws(history, provider, sample, now, ttl))
                result[run] = draw;
        return result;
    }

    private string? RoundOf(string decisionRecordId)
    {
        try
        {
            return decisions.Read(decisionRecordId)?.Timeline.Select(step => step.DistributionRound?.Id).OfType<string>().FirstOrDefault();
        }
        catch (Microsoft.Data.Sqlite.SqliteException error)
        {
            // The card still counts as moved; only its round is unknown.
            logger.LogWarning(error, "Fit outcomes could not read decision record {DecisionRecordId}", decisionRecordId);
            return null;
        }
    }
}
