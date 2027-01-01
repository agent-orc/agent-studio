using AgentStudio.Bus;
using AgentStudio.Cli;
using AgentStudio.Host;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;
using System.Text.Json;

namespace AgentStudio.TeamMembers;

public sealed class InstallationSpendSources(ProjectTokenLedger ledger, AgentMessageBusStore bus,
    TaskScannerService scanner, TimelineLog timeline, PipelineExecutionLog pipeline, ITokenPricing prices,
    ModelSelectionLedger selection, IConfiguration config, IHttpClientFactory clients, ILogger<InstallationSpendSources> logger)
{
    internal async Task<InstallationSpend> ReadAsync(IReadOnlyList<ProjectRecord> projects,
        IReadOnlyList<TaskInfo> tasks, DateTime from, DateTime to, IReadOnlyList<MeasurementPeriod> callWindows,
        List<string> gaps, CancellationToken ct)
    {
        var usage = new List<EfficiencyUsage>();
        var cards = new List<EfficiencyCard>();
        var rounds = new List<EfficiencyAttempt>();
        var reviews = new List<EfficiencyReview>();
        var usageComplete = true;
        var routes = ReadSelection(from, to);
        foreach (var input in UsageCostInputReader.Read(projects, projects, ledger, bus, scanner, config, from,
                     includeUnattributed: true))
        {
            ct.ThrowIfCancellationRequested();
            if (input.Freshness.Status != "complete")
            {
                usageComplete = false;
                gaps.Add($"usage/{input.ProjectId ?? "workspace"}");
            }
            var project = projects.FirstOrDefault(item => item.Id == input.ProjectId);
            TaskInfo[] projectTasks = project is null ? [] : tasks.Where(task =>
                WatchPathComparison.PathsEqual(task.WatchPath, project.StorageLocation)).ToArray();
            var byAlias = projectTasks.SelectMany(task => new[] { task.Id, task.Key, task.TaskKey }
                    .OfType<string>().Where(alias => alias.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(alias => (alias, task)))
                .ToLookup(pair => pair.alias, pair => pair.task, StringComparer.OrdinalIgnoreCase);
            var cardIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var task in projectTasks)
            {
                if (task.CreatedAt >= to) continue;
                var id = Key(project!.Id, task.Id);
                if (task.State is TaskStates.Completed or TaskStates.Archive)
                {
                    var completed = timeline.ReadAll(task.FolderPath)
                        .Where(row => row.Kind == TimelineEventKinds.LaneChanged && row.Details?.GetValueOrDefault("to") == TaskStates.Completed
                            && row.Ts < to)
                        .Select(row => (DateTime?)row.Ts.ToUniversalTime()).Max();
                    if (completed >= from)
                    {
                        cards.Add(new(id, task.Mode, completed.Value));
                        cardIds.Add(id);
                    }
                    else if (completed is null && task.EnteredLaneAt >= from)
                    {
                        usageComplete = false;
                        gaps.Add($"completion/{id}");
                    }
                }

                if (task.LastActivity < from && !cardIds.Contains(id)) continue;
                if (cardIds.Contains(id))
                {
                    foreach (var run in TaskSessionLog.ReadSessionEventsInFolder(task.FolderPath)
                                 .Where(run => run.Ts < to && !string.IsNullOrWhiteSpace(run.RunAttemptId)))
                        rounds.Add(new(id, run.RunAttemptId!, RunTriggers.IsKnown(run.Trigger) ? run.Trigger : null));
                }

                var observations = ReviewObservationStore.Read(task.FolderPath).Reviews.ToList();
                if (pipeline.Read(task.FolderPath) is { } execution)
                    foreach (var run in execution.PreviousAttempts.Append(execution))
                        ReviewObservationStore.AddPipelineReviews(observations, task.Id, run, prices);
                foreach (var review in observations.Where(row => row.ReviewedAt < to))
                {
                    var dimension = string.IsNullOrWhiteSpace(review.Aspect) ? null : $"{review.Level}/{review.Aspect}";
                    reviews.Add(new(Key(project!.Id, review.Id), id, dimension, review.ReviewRoundId,
                        ReviewObservationStore.ValidSha(review.ResultSha), review.ReviewedAt, review.CostUsd));
                }
            }

            foreach (var row in input.Entries.Where(row => row.TokenUsage is not null && row.Ts < to))
            {
                TaskInfo[] matched = row.JobId is null ? [] : byAlias[row.JobId].Take(2).ToArray();
                var task = matched.Length == 1 ? matched[0] : null;
                var card = task is null ? null : Key(project!.Id, task.Id);
                if (row.Ts < from && (card is null || !cardIds.Contains(card))) continue;
                var attempt = Attempt(row.ParticipantId);
                var tokens = row.TokenUsage!;
                var model = ModelIdentity.StoredId(tokens.Model);
                var price = prices.EstimateReceipt(tokens, row.Ts);
                // The merged ledger owns overlap handling. The ordinal preserves
                // different calls with identical legacy counters and timestamps.
                var identity = $"{input.ProjectId}/{usage.Count}";
                var reason = task is null || attempt is null ? null : SelectionReason(routes, task, attempt, model, tokens.ThinkingLevel);
                usage.Add(new(identity, row.Ts.ToUniversalTime(), card, attempt,
                    (long)tokens.InputTokens + tokens.OutputTokens + tokens.CacheReadTokens + tokens.CacheCreationTokens,
                    price.ModelKnown ? (decimal)price.Total : null, model, tokens.ThinkingLevel, reason));
            }
        }

        // The model-call ledger owns response deduplication. Turn and session
        // usage totals cannot establish how many provider requests were made.
        var calls = await ReadCallWindowsAsync(projects, callWindows, gaps, ct);
        gaps.Add("invocation-universe");
        return new(usage, rounds, cards, reviews, usageComplete, calls);
    }

    private ILookup<string, ModelSelectionEvent> ReadSelection(DateTime from, DateTime to)
    {
        var rows = new List<ModelSelectionEvent>();
        string? cursor = null;
        do
        {
            var page = selection.Query(cursor: cursor, limit: 200, since: from, until: to);
            rows.AddRange(page.Events.Where(row => row.TaskKey is not null && row.AttemptId is not null
                && row.Kind is "selected" or "switched" or "executed"));
            cursor = page.NextCursor;
        } while (cursor is not null);
        return rows.ToLookup(row => row.TaskKey!, StringComparer.OrdinalIgnoreCase);
    }

    private static string? SelectionReason(ILookup<string, ModelSelectionEvent> routes, TaskInfo task,
        string attempt, string? model, string? effort)
    {
        var rules = routes[task.TaskKey].Where(route => route.AttemptId == attempt
                && ModelIdentity.StoredId(route.To?.Model) == model && route.To?.ThinkingLevel == effort)
            .Select(route => route.Rule).Where(rule => !string.IsNullOrWhiteSpace(rule)).Distinct().Take(2).ToArray();
        return rules.Length == 1 ? rules[0] : null;
    }

    internal static string? Attempt(string? participant)
    {
        const string prefix = TokenUsageHost.RemoteRunnerParticipantPrefix;
        if (participant?.StartsWith(prefix, StringComparison.Ordinal) != true) return null;
        var end = participant.IndexOf(":usage:", prefix.Length, StringComparison.Ordinal);
        return end > prefix.Length ? participant[prefix.Length..end] : null;
    }

    private async Task<Dictionary<MeasurementPeriod, EfficiencyCalls>> ReadCallWindowsAsync(
        IReadOnlyList<ProjectRecord> projects, IReadOnlyList<MeasurementPeriod> windows, List<string> gaps,
        CancellationToken ct)
    {
        var totals = new Dictionary<MeasurementPeriod, EfficiencyCalls>();
        if (TaskServerPlaneProxy.ModelCallLedgerClient(config) is not { } clientName)
        {
            gaps.Add("model-call-ledger");
            return totals;
        }
        using var client = clients.CreateClient(clientName);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            foreach (var window in windows.Distinct().Where(window => window.CutoffUtc > window.StartUtc))
            foreach (var project in projects)
            {
                var from = new DateTimeOffset(window.StartUtc).ToUnixTimeMilliseconds();
                var until = new DateTimeOffset(window.CutoffUtc).ToUnixTimeMilliseconds();
                var root = $"/api/v1/projects/{Uri.EscapeDataString(project.Id)}/model-calls";
                var route = FormattableString.Invariant($"{root}/query?fromMs={from}&untilMs={until}&waitCounts=true");
                ModelCallWindow? result;
                try { result = await client.GetFromJsonAsync<ModelCallWindow>(route, deadline.Token); }
                catch (Exception ex) when (ex is HttpRequestException or JsonException)
                {
                    logger.LogDebug(ex, "Could not read model-call window for project {ProjectId}", project.Id);
                    result = null;
                }
                if (result is null)
                {
                    gaps.Add($"model-call-ledger/{project.Id}");
                    continue;
                }
                var waits = result.WaitCounts;
                if ((waits?.ClassifiedWaits ?? 0) < result.Totals.Waits + result.Totals.StatusChecks)
                    gaps.Add($"repeat-process-links/{project.Id}");
                var prior = totals.GetValueOrDefault(window) ?? EfficiencyCalls.Empty;
                totals[window] = new(
                    checked(prior.All + (int)result.Totals.Calls),
                    checked(prior.Known + (int)((result.Totals.WorkCalls ?? 0) + (waits?.ClassifiedWaits ?? 0))),
                    checked(prior.Repeats + (int)(waits?.RepeatedWaits ?? 0)),
                    prior.Evidence.Concat(waits?.Evidence.Select(id => $"{root}/{id}") ?? [])
                        .Order(StringComparer.Ordinal).Take(30).ToArray());
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            gaps.Add("model-call-ledger");
            logger.LogWarning(ex, "Could not read all model-call windows for the efficiency duty");
        }
        return totals;
    }

    private static string Key(string project, string id) => $"{project}/{id}";
}
