using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore
{
    internal async Task<DecisionCostLedgerResult> ReadDecisionCostAsync(ProjectDto scope,
        DecisionCostLedgerRequest request, CancellationToken ct)
    {
        if (!IsReference(request.DecisionId) || request.Targets is null ||
            request.Targets.Any(target => target is null || !IsReference(target.Id) ||
                target.Kind is not ("card" or "round" or "deploy") ||
                target.Card is not null && !IsCard(target.Card) ||
                target.Run is not null && !IsReference(target.Run)))
            throw new ArgumentException("Choose a decision ID and valid cost targets.");

        var zero = new ModelCallTotals(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null);
        await readers.WaitAsync(ct);
        try
        {
            await using var connection = await OpenReadAsync(ct);
            if (connection is null) return new([], [], zero);
            using var transaction = connection.BeginTransaction(deferred: true);
            var cutoff = await ReadSealedBeforeAsync(connection, transaction, ct, scope);
            const string invocationTrigger = "json_extract(one_shot.source_json, '$.DecisionTrigger')";
            var directDecision = $"COALESCE(json_extract({invocationTrigger}, '$.DecisionId'), json_extract({Provenance}, '$.Trigger.DecisionId'))";
            var decider = $"COALESCE(json_extract({invocationTrigger}, '$.Decider'), json_extract({Provenance}, '$.Trigger.Decider'), 'review')";
            const string run = "COALESCE(stream.run_id, json_extract(one_shot.source_json, '$.Invocation.Correlation'))";
            string Calls(string join = "") => $"""
                {CallRevisions} {CurrentPrices} {ExplorerContext} {join} {ProjectFilter}
                AND c.happened_at_ms >= $from AND c.happened_at_ms < $until
                {AliasBounds})
                """;
            var match = $"""
                (target.kind = 'card' AND c.card = target.card COLLATE NOCASE)
                OR (target.kind = 'round' AND c.card = target.card COLLATE NOCASE AND {run} = target.run)
                OR (target.kind = 'deploy' AND {run} = target.run)
                """;

            await using var command = Command(connection, transaction, $"""
                WITH targets AS (
                    SELECT json_extract(value, '$.Kind') AS kind, json_extract(value, '$.Id') AS id,
                        json_extract(value, '$.Card') AS card, json_extract(value, '$.Run') AS run
                    FROM json_each($targets)
                )
                SELECT 'making', {decider}, {Totals} {Calls()}
                    AND {directDecision} = $decision COLLATE NOCASE GROUP BY {decider}
                UNION ALL
                SELECT 'target', target.kind || ':' || target.id, {Totals} {Calls("JOIN targets target ON (" + match + ")")}
                    GROUP BY target.kind, target.id
                UNION ALL
                SELECT 'total', '', {Totals} {Calls()}
                    AND EXISTS (SELECT 1 FROM targets target WHERE {match});
                """,
                ("$workspace", scope.WorkspaceId), ("$project", scope.ProjectId), ("$decision", request.DecisionId),
                ("$targets", JsonSerializer.Serialize(request.Targets)), ("$from", cutoff), ("$until", long.MaxValue));
            var making = new List<ModelCallGroup>();
            var targets = new List<ModelCallGroup>();
            var total = zero;
            await using var row = await command.ExecuteReaderAsync(ct);
            while (await row.ReadAsync(ct))
            {
                var usage = ReadTotals(row, 2);
                switch (row.GetString(0))
                {
                    case "making": making.Add(new(row.GetString(1), usage)); break;
                    case "target": targets.Add(new(row.GetString(1), usage)); break;
                    default: total = usage; break;
                }
            }
            return new(making, targets, total);
        }
        finally { readers.Release(); }
    }
}
