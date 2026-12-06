using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore
{
    internal const int StandingLimit = 500;
    private static readonly ModelCallTotals EmptyTotals = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, WorkCalls: 0);

    internal async Task<ModelCallStandingView> ReadStandingAsync(ProjectDto project, long from, long until,
        string? card, ExplorerScope scope, CancellationToken ct)
    {
        await readers.WaitAsync(ct);
        try
        {
            await using var connection = await OpenReadAsync(ct);
            if (connection is null)
                return new(CheckedSnapshot(scope, 0, 0), 0, EmptyTotals, [], [], null, false);

            using var transaction = connection.BeginTransaction(deferred: true);
            SqliteCommand Read(string sql) => BindExplorer(scope, Command(connection, transaction, sql,
                ("$workspace", project.WorkspaceId), ("$project", project.ProjectId), ("$from", from),
                ("$until", until), ("$card", card), ("$run", null), ("$atom", AtomMs(from, until))));
            var calls = ExplorerCalls(scope);
            var coverage = await ReadExplorerCoverageAsync(connection, transaction, project, scope, from, until,
                calls, Read, false, ct);
            ModelCallTotals totals;
            await using (var command = Read($"SELECT {Totals} {calls};"))
            await using (var row = await command.ExecuteReaderAsync(ct))
            {
                await row.ReadAsync(ct);
                totals = ReadTotals(row);
            }

            var host = ExplorerDimensions["host"];
            var step = ExplorerDimensions["step"];
            var group = card is null ? "1, 2" : $"1, 2, c.run, {Provenance}";
            var rows = new List<ModelCallStandingRow>();
            var contexts = new List<string?>();
            var other = totals;
            await using (var command = Read($"""
                SELECT {host}, {step}, MIN(c.happened_at_ms), MAX(c.happened_at_ms),
                    MIN(c.id) AS example_id, {Totals}, {(card is null ? "NULL" : Provenance)}
                {calls}
                GROUP BY {group} ORDER BY 3, 1, 2, example_id LIMIT {StandingLimit};
                """))
            await using (var row = await command.ExecuteReaderAsync(ct))
                while (await row.ReadAsync(ct))
                {
                    var amounts = ReadTotals(row, 5);
                    var context = String(row, 18);
                    contexts.Add(context);
                    rows.Add(new(row.GetString(0), row.GetString(1), row.GetInt64(2), row.GetInt64(3), amounts,
                        Example: new("", 0, row.GetString(4), ""),
                        Provenance: context is null ? null : JsonSerializer.Deserialize<ModelCallProvenance>(context)));
                    other = Subtract(other, amounts);
                }

            var examples = await ReadStandingExamplesAsync(Read, rows, ct);
            var waiting = await ReadStandingWaitingAsync(Read, calls, host, step, card, ct);
            for (var index = 0; index < rows.Count; index++)
            {
                var item = rows[index];
                var (example, attempt) = examples[item.Example!.Response];
                var key = (item.Host, item.Step, card is null ? 0 : example.Run, contexts[index]);
                rows[index] = item with { Example = example, Attempt = attempt, Waiting = waiting.GetValueOrDefault(key) };
            }

            var controls = await ReadStandingExecutionsAsync(Read, scope, card, from, until, ct);
            rows.AddRange(controls.Take(StandingLimit));
            var gaps = await ReadStandingGapsAsync(Read, scope, coverage.DetailFromMs, ct);
            return new(coverage.Snapshot, coverage.DetailFromMs, totals, coverage.ProviderPoints, rows,
                other.Calls == 0 ? null : other, controls.Count > StandingLimit || gaps.Count > StandingLimit, gaps.Take(StandingLimit).ToArray());
        }
        finally { readers.Release(); }
    }

    private static async Task<Dictionary<string, (ModelCallExample Example, string? Attempt)>> ReadStandingExamplesAsync(
        Func<string, SqliteCommand> read, List<ModelCallStandingRow> rows, CancellationToken ct)
    {
        await using var command = read($"""
            SELECT c.id, c.card, c.run, r.kind, stream.run_id {CallRevisions} {ExplorerContext}
            WHERE c.id IN (SELECT value FROM json_each($ids));
            """);
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(rows.Select(item => item.Example!.Response)));
        var examples = new Dictionary<string, (ModelCallExample Example, string? Attempt)>(StringComparer.Ordinal);
        await using var row = await command.ExecuteReaderAsync(ct);
        while (await row.ReadAsync(ct))
            examples.Add(row.GetString(0), (new(row.GetString(1), row.GetInt32(2), row.GetString(0), row.GetString(3)), String(row, 4)));
        return examples;
    }

    private static async Task<Dictionary<(string, string, int, string?), List<ModelCallWaiting>>> ReadStandingWaitingAsync(
        Func<string, SqliteCommand> read, string calls, string host, string step, string? card, CancellationToken ct)
    {
        await using var command = read($"""
            WITH waits AS (
                SELECT {host} AS host, {step} AS step, {(card is null ? "0" : "c.run")} AS run_key,
                    c.card, c.run, c.id, r.kind, {KnownTokens} AS tokens,
                    {(card is null ? "NULL" : Provenance)} AS provenance,
                    CASE WHEN EXISTS (
                        SELECT 1 FROM model_call_wait_evidence w
                        JOIN model_call evidence ON evidence.id = w.call_id AND evidence.current_revision = w.revision
                        WHERE evidence.id = c.id OR evidence.id = live.historical_id
                    ) THEN 'exact wait evidence'
                    WHEN stream.id IS NOT NULL THEN 'live classifier'
                    WHEN c.fingerprint = '{MeasuredNight}' THEN 'AGT-4375 research classifier'
                    ELSE 'unverified wait label' END AS classifier
                {calls} AND r.kind IN ('wait', 'status')
            ), grouped AS (
                SELECT host, step, run_key, classifier, provenance, COUNT(*) AS responses, COALESCE(SUM(tokens), 0) AS tokens,
                    MIN(id) AS example
                FROM waits GROUP BY host, step, run_key, classifier, provenance
                ORDER BY responses DESC, example LIMIT {StandingLimit}
            )
            SELECT g.host, g.step, g.run_key, g.classifier, g.responses, g.tokens, c.card, c.run, c.id, r.kind, g.provenance
            FROM grouped g JOIN model_call c ON c.id = g.example
            JOIN model_call_revision r ON r.call_id = c.id AND r.revision = c.current_revision;
            """);
        var result = new Dictionary<(string, string, int, string?), List<ModelCallWaiting>>();
        await using var row = await command.ExecuteReaderAsync(ct);
        while (await row.ReadAsync(ct))
        {
            var key = (row.GetString(0), row.GetString(1), row.GetInt32(2), String(row, 10));
            if (!result.TryGetValue(key, out var matches)) result.Add(key, matches = []);
            matches.Add(new(row.GetString(3), row.GetInt64(4), row.GetInt64(5),
                new(row.GetString(6), row.GetInt32(7), row.GetString(8), row.GetString(9))));
        }
        return result;
    }

    private static async Task<List<ModelCallStandingGap>> ReadStandingGapsAsync(Func<string, SqliteCommand> read,
        ExplorerScope scope, long detailFrom, CancellationToken ct)
    {
        if (scope.Bucket is not null || scope.Filters.Any(filter => filter.Key != "host" && filter.Value is not null))
            return [];

        var host = scope.Host is null ? "" : "AND stream.host_id = $host";
        await using var command = read($"""
            SELECT stream.host_id, MAX(stream.gap_from_ms, $from, $detail),
                   MIN(COALESCE(stream.gap_until_ms, $until), $until)
              FROM codex_call_stream stream
             WHERE stream.workspace_id = $workspace AND stream.project_id = $project
               AND stream.gap_from_ms < $until AND COALESCE(stream.gap_until_ms, $until) > MAX($from, $detail)
               AND ($card IS NULL OR EXISTS (
                   SELECT 1 FROM codex_live_call live JOIN model_call c ON c.id = live.call_id
                   WHERE live.stream_id = stream.id AND c.card = $card
               ))
               {host}
             ORDER BY 2, 1, 3 LIMIT {StandingLimit + 1};
            """);
        command.Parameters.AddWithValue("$detail", detailFrom);
        var gaps = new List<ModelCallStandingGap>();
        await using var row = await command.ExecuteReaderAsync(ct);
        while (await row.ReadAsync(ct))
            gaps.Add(new(row.GetString(0), row.GetInt64(1), Long(row, 2)));
        return gaps;
    }

    private static async Task<List<ModelCallStandingRow>> ReadStandingExecutionsAsync(Func<string, SqliteCommand> read,
        ExplorerScope scope, string? card, long from, long until, CancellationToken ct)
    {
        var result = new List<ModelCallStandingRow>();
        // These dimensions describe a response. An unsplit execution has no matching response evidence.
        if (scope.Kind is not null) return result;
        var sourceFields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = "HostId", ["step"] = "Step", ["model"] = "RequestedModel", ["level"] = "RequestedThinkingLevel",
            ["cause"] = "CodingProvenance.Trigger.Cause", ["cardClass"] = "CardClass",
        };
        var predicates = string.Concat(scope.Filters.Where(filter => filter.Value is not null)
            .Select(filter => $" AND COALESCE(json_extract(source_json, '$.{sourceFields[filter.Key]}'), " +
                $"'{(filter.Key == "cause" ? "Unknown" : "unknown")}') = ${filter.Key}"));
        var start = scope.Bucket is { } offset ? from + offset : from;
        var end = scope.Bucket.HasValue ? Math.Min(until, start + AtomMs(from, until)) : until;
        await using var command = read($"""
            SELECT COALESCE(json_extract(source_json, '$.HostId'), 'unknown'),
                   COALESCE(json_extract(source_json, '$.Step'), 'unknown'),
                   MIN(finished_ms), MAX(finished_ms), COUNT(*),
                   COUNT(CASE WHEN granularity = 'usage-gap' OR json_extract(source_json, '$.Truncated') = 1 THEN 1 END),
                   COUNT(CASE WHEN granularity IN ('turn', 'session') THEN 1 END),
                   {(card is null ? "NULL" : "json_extract(source_json, '$.Outcome')")}
              FROM one_shot_execution
             WHERE workspace_id = $workspace AND project_id = $project
               AND finished_ms >= $start AND finished_ms < $end AND granularity != 'no-process'
               AND ($card IS NULL OR COALESCE(card, '{SharedOneShotCard}') = $card)
               {predicates}
             GROUP BY {(card is null ? "1, 2" : "1, 2, finished_ms, id")} ORDER BY 3, 1, 2, 8
             LIMIT {StandingLimit + 1};
            """);
        command.Parameters.AddWithValue("$start", start);
        command.Parameters.AddWithValue("$end", end);
        await using var row = await command.ExecuteReaderAsync(ct);
        while (await row.ReadAsync(ct))
            result.Add(new(row.GetString(0), row.GetString(1), row.GetInt64(2), row.GetInt64(3),
                Source: "Invocation ledger", Executions: row.GetInt64(4), UsageGaps: row.GetInt64(5),
                UnsplitReceipts: row.GetInt64(6), Outcome: String(row, 7)));
        return result;
    }
}
