using System.Text.Json;
using AgentStudio.Host;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.FocusGraph;

internal sealed class FocusGraphMetrics(IConfiguration configuration, IHttpClientFactory clients,
    TimelineLog timeline, TimeProvider clock, ILogger<FocusGraphMetrics> logger)
{
    internal async Task<GraphNeighbourhood> MeasureAsync(string? projectId, FocusGraphProjection graph,
        GraphNeighbourhood selection, FocusGraphQuery query, CancellationToken ct)
    {
        if (query.SizeBy == "none") return selection;
        var relevant = selection.Nodes.SelectMany(node => graph.Rollups.TryGetValue(node.Id, out var cards)
            ? cards.AsEnumerable() : [node.Id]).Distinct(StringComparer.OrdinalIgnoreCase);
        var measured = new Dictionary<string, (decimal Value, bool Partial)>(StringComparer.OrdinalIgnoreCase);
        var metric = selection.Metric;

        if (query.SizeBy == "duration")
        {
            // Read visible cards first and bound timeline I/O for exceptionally large plans.
            var cardIds = selection.Nodes.Where(node => graph.Cards.ContainsKey(node.Id)).Select(node => node.Id)
                .Concat(relevant).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(id => graph.Cards.TryGetValue(id, out var card) && card.State is TaskStates.Completed or TaskStates.Archive)
                .Take(500);
            foreach (var id in cardIds)
            {
                ct.ThrowIfCancellationRequested();
                if (Duration(timeline.ReadAll(graph.Cards[id].FolderPath)) is { } duration)
                    measured[id] = (duration, false);
            }
        }
        else
        {
            var until = clock.GetUtcNow();
            var from = until.AddDays(-30);
            metric = new(query.SizeBy, from.ToUnixTimeMilliseconds(), until.ToUnixTimeMilliseconds());
            var usage = await ReadUsageAsync(projectId, metric, ct);
            foreach (var id in relevant)
            {
                if (!graph.Cards.TryGetValue(id, out var card)
                    || !usage.TryGetValue(card.Key ?? card.Id, out var totals)) continue;
                var partial = card.CreatedAt == default || card.CreatedAt < from.UtcDateTime || totals.MissingUsage > 0;
                if (query.SizeBy == "tokens")
                {
                    if (totals.Tokens > 0 || totals.MissingUsage < totals.Calls)
                        measured[id] = (totals.Tokens, partial);
                }
                else if (totals.ListUsd is { } cost)
                    measured[id] = (cost, partial || totals.PricedCalls < totals.Calls);
            }
        }

        return selection with { Metric = metric, Nodes = selection.Nodes.Select(Measure).ToArray() };

        GraphNode Measure(GraphNode node)
        {
            if (measured.TryGetValue(node.Id, out var own))
                return node with { Value = own.Value, Partial = own.Partial };
            if (!graph.Rollups.TryGetValue(node.Id, out var cards)) return node;
            var known = cards.Where(measured.ContainsKey).Select(id => measured[id]).ToArray();
            return known.Length == 0 ? node : node with
            {
                Value = known.Sum(row => row.Value),
                Partial = known.Length < cards.Count || known.Any(row => row.Partial),
            };
        }
    }

    private static decimal? Duration(IReadOnlyList<TimelineEvent> events)
    {
        var claim = events.Where(row => row.Kind == TimelineEventKinds.LaneChanged
                && row.Details?.GetValueOrDefault("to") == TaskStates.Progress
                && row.Details.GetValueOrDefault(LaneChangeCauses.DetailKey) == LaneChangeCauses.Claimed)
            .Select(row => (DateTime?)row.Ts).Min();
        var done = events.Where(row => row.Kind == TimelineEventKinds.LaneChanged
                && row.Details?.GetValueOrDefault("to") == TaskStates.Completed)
            .Select(row => (DateTime?)row.Ts).Max();
        return claim != null && done >= claim ? (decimal)(done!.Value - claim.Value).TotalSeconds : null;
    }

    private async Task<IReadOnlyDictionary<string, ModelCallTotals>> ReadUsageAsync(
        string? projectId, GraphMetric metric, CancellationToken ct)
    {
        var totals = new Dictionary<string, ModelCallTotals>(StringComparer.OrdinalIgnoreCase);
        if (projectId == null || TaskServerPlaneProxy.ModelCallLedgerClient(configuration) is not { } clientName)
            return totals;
        using var client = clients.CreateClient(clientName);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var route = FormattableString.Invariant(
                $"/api/v1/projects/{Uri.EscapeDataString(projectId)}/model-calls/query?fromMs={metric.FromMs}&untilMs={metric.UntilMs}");
            if (await client.GetFromJsonAsync<ModelCallWindow>(route, deadline.Token) is { } window)
                foreach (var group in window.Groups)
                    totals[group.Key] = group.Totals;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Graph usage is unavailable for project {ProjectId}", projectId);
        }
        return totals;
    }
}
