using AgentStudio.Git;
using AgentStudio.Tasks;

namespace AgentStudio.Tokens;

/// <summary>
/// Reads the cost of one card and of the finished cards near it. Sums come from
/// <see cref="ITokenAggregator.WorkspacePerJob"/> and <see cref="RunModelPricing"/>
/// like the board; changed lines come from the published Git facts, never from a
/// Git process.
/// </summary>
public sealed class CardCostService(
    ITokenPricing pricing, ITokenAggregator tokens, ProjectTokenLedger ledger, TaskScannerService scanner,
    TimeProvider clock, GitCardFactReader? gitFacts = null)
{
    public const int ComparedDays = 30;

    /// <param name="subscriptionClis">CLIs that report the limits of a subscription.</param>
    /// <returns>Null when the project has no such card.</returns>
    public CardCostResponse? Read(string projectName, string watchPath, string jobId, IReadOnlySet<string> subscriptionClis)
    {
        var cards = scanner.ScanAllAutomationJobsWithArchive()
            .Where(task => WatchPathComparison.PathsEqual(task.WatchPath, watchPath)).ToList();
        var task = cards.FirstOrDefault(card => Names(card, jobId));
        if (task is null) return null;

        var sums = tokens.WorkspacePerJob(projectName, watchPath);
        var (summary, rows, started) = Usage(projectName, watchPath, task, sums);
        var records = CardCostFold.Records(pricing, rows);
        var cost = summary?.EstimatedApiCostUsd ?? 0m;
        var lines = ChangedLines(task);
        return new CardCostResponse(task.Id, started, cost, summary?.AllModelsPriced ?? true,
            rows.Any(row => row.Run is not null
                && subscriptionClis.Contains(TokenAnalysisFold.Cli(row.Call.CliType, row.Call.ParticipantId, row.Call.Model))),
            rows.Count == 0 ? null : CardCostFold.Per100Lines(cost, lines), lines,
            rows.Count == 0 ? [] : CardCostFold.Parts(rows),
            records.Where(record => record.Part != CardCostParts.Reviews).ToList(),
            records.Where(record => record.Part == CardCostParts.Reviews).ToList(),
            records.Where(record => record.Part == CardCostParts.Reviews).Sum(record => record.CostUsd ?? 0m),
            cost > 0 ? Compared(task, cost, cards, sums) : [], ComparedDays);
    }

    /// <summary>The sum and its coding runs alone, without the finished cards it is compared with.</summary>
    internal CardCostFigure ReadFigure(TaskInfo task)
    {
        var (summary, rows, started) = Usage(task.ProjectName, task.WatchPath, task, tokens.WorkspacePerJob(task.ProjectName, task.WatchPath));
        return new CardCostFigure(started, rows.Count == 0 ? null : summary?.EstimatedApiCostUsd ?? 0m, summary?.AllModelsPriced ?? true,
            CardCostFold.Runs(rows), rows.Where(row => row.Run is null).Sum(row => row.Call.EstimatedApiCostUsd));
    }

    /// <summary>The median of the other cards the project finished in the last <see cref="ComparedDays"/> days; null without one.</summary>
    internal CardCostMedian? ReadMedian(TaskInfo task)
    {
        var cards = scanner.ScanAllAutomationJobsWithArchive()
            .Where(card => WatchPathComparison.PathsEqual(card.WatchPath, task.WatchPath));
        return CardCostFold.Median(Finished(cards, tokens.WorkspacePerJob(task.ProjectName, task.WatchPath))
            .Where(card => card.JobId != task.Id).Select(card => card.CostUsd));
    }

    private (TaskTokenSummary? Summary, IReadOnlyList<CardCostRow> Rows, bool Started) Usage(string projectName, string watchPath,
        TaskInfo task, IReadOnlyDictionary<string, TaskTokenSummary> sums)
    {
        var summary = Summary(sums, task);
        var sessions = string.IsNullOrWhiteSpace(task.FolderPath) ? [] : TaskSessionLog.ReadSessionEventsInFolder(task.FolderPath);
        var rows = Rows(ledger.LoadSnapshot(projectName, watchPath).Entries, task, summary, sessions);
        return (summary, rows, sessions.Count > 0 || rows.Count > 0);
    }

    private IReadOnlyList<CardCostNeighbour> Compared(TaskInfo task, decimal cost, IReadOnlyList<TaskInfo> cards,
        IReadOnlyDictionary<string, TaskTokenSummary> sums)
    {
        var byId = cards.GroupBy(card => card.Id, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        return CardCostFold.Nearest(Candidate(task, cost), Finished(byId.Values, sums))
            .Select(card => new CardCostNeighbour(card.JobId, card.Key, card.Title, card.CostUsd,
                CardCostFold.Per100Lines(card.CostUsd, ChangedLines(byId[card.JobId])), card.JobId == task.Id))
            .ToList();
    }

    /// <summary>The cards finished within <see cref="ComparedDays"/> whose models all have a price.</summary>
    private IEnumerable<CardCostCandidate> Finished(IEnumerable<TaskInfo> cards, IReadOnlyDictionary<string, TaskTokenSummary> sums)
    {
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-ComparedDays);
        return cards.DistinctBy(card => card.Id, StringComparer.Ordinal)
            .Where(card => card.State is TaskStates.Completed or TaskStates.Archive && card.EnteredLaneAt.ToUniversalTime() >= since)
            .Select(card => (Card: card, Summary: Summary(sums, card)))
            .Where(item => item.Summary is { AllModelsPriced: true })
            .Select(item => Candidate(item.Card, item.Summary!.EstimatedApiCostUsd));
    }

    private static CardCostCandidate Candidate(TaskInfo card, decimal cost)
        => new(card.Id, string.IsNullOrWhiteSpace(card.Key) ? card.Id : card.Key!,
            string.IsNullOrWhiteSpace(card.Title) ? card.Id : card.Title, cost);

    private TaskTokenSummary? Summary(IReadOnlyDictionary<string, TaskTokenSummary> sums, TaskInfo task)
        => sums.TryGetValue(task.Id, out var summary) ? new RunModelPricing(pricing).Apply(summary, task.Model) : null;

    /// <summary>The summary lists its calls in the time order of their ledger rows, so both lists pair up.</summary>
    private static IReadOnlyList<CardCostRow> Rows(IReadOnlyList<OrchestratorLogEntry> entries, TaskInfo task,
        TaskTokenSummary? summary, IReadOnlyList<SessionEvent> sessions)
    {
        if (summary is null) return [];
        var own = entries.Where(entry => entry.TokenUsage is not null && string.Equals(entry.JobId, task.Id, StringComparison.Ordinal))
            .OrderBy(entry => entry.Ts).ToList();
        var runs = ContinuedConversationUsage.RunNumbers(own, sessions);
        return own.Zip(summary.Entries, (entry, call) => (entry, call))
            .Select((pair, index) => new CardCostRow(pair.entry, pair.call, runs.TryGetValue(index, out var run) ? run : null))
            .ToList();
    }

    /// <summary>Null when the card has no commit or Studio does not hold the facts of each one.</summary>
    private int? ChangedLines(TaskInfo task)
    {
        var shas = task.Commits.Where(commit => !TaskCommitSupersession.IsSuperseded(commit) && !string.IsNullOrWhiteSpace(commit.Sha))
            .Select(commit => commit.Sha).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (shas.Count == 0 || gitFacts?.Read(task.WatchPath).Facts is not { } facts) return null;
        var commits = shas.Select(facts.Catalog.Commit).ToList();
        return commits.Contains(null) ? null : commits.Sum(commit => commit!.Added + commit.Removed);
    }

    private static bool Names(TaskInfo task, string id)
        => string.Equals(task.Id, id, StringComparison.OrdinalIgnoreCase)
           || string.Equals(task.Key, id, StringComparison.OrdinalIgnoreCase)
           || string.Equals(task.TaskKey, id, StringComparison.OrdinalIgnoreCase);
}
