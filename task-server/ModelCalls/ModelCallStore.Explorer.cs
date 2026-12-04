using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore
{
    // Validated AGT-4375 import fingerprint and its documented runner placement.
    internal const string MeasuredNight = "236ded960a101c9583169583df5059996e28b222c8a25f6cd52a461406400b9a";
    private const long HourMs = 3_600_000;
    private const string Provenance = "COALESCE(provenance.provenance_json, json_extract(one_shot.source_json, '$.CodingProvenance'))";

    private static readonly IReadOnlyDictionary<string, string> ExplorerDimensions =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["card"] = "c.card",
            ["host"] = $"""
                COALESCE(stream.host_id, json_extract(one_shot.source_json, '$.HostId'),
                    CASE WHEN c.fingerprint = '{MeasuredNight}' THEN 'agent-runner-01' END, 'unknown')
                """,
            ["model"] = "COALESCE(r.model, 'unknown')",
            ["level"] = "COALESCE(r.reasoning_level, 'unknown')",
            ["step"] = $"""
                COALESCE(json_extract({Provenance}, '$.StepId'), json_extract(one_shot.source_json, '$.Step'),
                    CASE WHEN stream.id IS NOT NULL OR c.fingerprint = '{MeasuredNight}' THEN 'coding' END, 'unknown')
                """,
            ["cause"] = $"COALESCE(json_extract({Provenance}, '$.Trigger.Cause'), 'Unknown')",
            ["kind"] = "r.kind",
            ["cardClass"] = "COALESCE(json_extract(one_shot.source_json, '$.CardClass'), 'unknown')",
        };

    private const string ExplorerContext = """
        LEFT JOIN codex_live_call live ON live.call_id = c.id
        LEFT JOIN codex_call_stream stream ON stream.id = live.stream_id
        LEFT JOIN model_call_provenance provenance ON provenance.stream_id = stream.id
        LEFT JOIN one_shot_call_source shot ON shot.call_id = c.id
        LEFT JOIN one_shot_execution one_shot ON one_shot.id = shot.execution_id
        """;

    public static void ValidateExplorer(ExplorerScope scope, long from, long until, int? run)
    {
        if (scope.Group is { } group && (!ExplorerDimensions.ContainsKey(group) || run.HasValue)
            || scope.SelectedResponse is { } id && (!run.HasValue || !IsCallId(id))
            || scope.Rank is not (null or "usd" or "tokens")
            || scope.Filters.Any(filter => filter.Value is { } value && !ValidExplorerValue(value))
            || scope.Snapshot is { } revision && !Matches(revision, "[0-9]+[.][0-9]+")
            || scope.Bucket is { } bucket && (bucket < 0 || bucket >= until - from || bucket % AtomMs(from, until) != 0))
            throw new ArgumentException("Choose a supported Model Calls dimension, filter, ranking and time bucket.");
    }

    private static bool ValidExplorerValue(string value) =>
        value.Length is > 0 and <= 128 && !value.Any(char.IsControl);

    internal static long AtomMs(long from, long until) => Math.Max(1, (until - from + 48 * HourMs - 1) / (48 * HourMs)) * HourMs;

    private static string ExplorerCalls(ExplorerScope scope)
    {
        var predicates = string.Concat(scope.Filters.Where(filter => filter.Value is not null)
            .Select(filter => $" AND ({ExplorerDimensions[filter.Key]}) = ${filter.Key}"));
        return $"{CallRevisions} {CurrentPrices} {ExplorerContext} {ProjectFilter} {WindowBounds} {AliasBounds}) {predicates}"
            + (scope.Bucket.HasValue ? " AND c.happened_at_ms >= $from + $bucket AND c.happened_at_ms < $from + $bucket + $atom" : "");
    }

    private static SqliteCommand BindExplorer(ExplorerScope? scope, SqliteCommand command)
    {
        if (scope is null) return command;
        foreach (var (key, value) in scope.Filters)
            if (value is not null) command.Parameters.AddWithValue("$" + key, value);
        if (scope.Bucket is { } bucket) command.Parameters.AddWithValue("$bucket", bucket);
        return command;
    }

    private static string CheckedSnapshot(ExplorerScope scope, long revision, long cutoff)
    {
        var snapshot = FormattableString.Invariant($"{revision}.{cutoff}");
        if (scope.Snapshot is { } expected && snapshot != expected)
            throw new TaskServerConflictException("model-call-snapshot-changed", "Ledger data changed. Refresh the Model Calls scope.");
        return snapshot;
    }

    private static ModelCallExplorerCoverage EmptyExplorer(ExplorerScope scope, long from, long until)
        => new(CheckedSnapshot(scope, 0, 0), 0, AtomMs(from, until), [], [], 0);

    private static async Task<(string Snapshot, long Cutoff)> ReadExplorerSnapshotAsync(SqliteConnection connection,
        SqliteTransaction transaction, ProjectDto project, ExplorerScope scope, CancellationToken ct)
    {
        var cutoff = await ReadSealedBeforeAsync(connection, transaction, ct, project);
        await using var find = Command(connection, transaction, """
            SELECT revision FROM model_call_explorer_revision WHERE workspace_id = $workspace AND project_id = $project;
            """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId));
        var revision = (long?)await find.ExecuteScalarAsync(ct) ?? 0;
        return (CheckedSnapshot(scope, revision, cutoff), cutoff);
    }

    private static async Task<ModelCallExplorerCoverage> ReadExplorerCoverageAsync(SqliteConnection connection,
        SqliteTransaction transaction, ProjectDto project, ExplorerScope scope, long from, long until,
        string filteredCalls, Func<string, SqliteCommand> command, bool series, CancellationToken ct)
    {
        var (snapshot, cutoff) = await ReadExplorerSnapshotAsync(connection, transaction, project, scope, ct);
        var atom = AtomMs(from, until);
        var points = new List<ModelCallSeriesPoint>();
        if (series)
        {
            const string bucket = "(c.happened_at_ms - $from) / $atom * $atom";
            await using var timeline = command($"SELECT {bucket}, {Totals} {filteredCalls} GROUP BY 1 ORDER BY 1;");
            await using var rows = await timeline.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
            {
                var offset = rows.GetInt64(0);
                points.Add(new(offset, from + offset, Math.Min(until, from + offset + atom), ReadTotals(rows, 1)));
            }
        }

        // Sum attributable amounts by native unit using decimal, preserving zero observations.
        var providerPoints = new Dictionary<string, ModelCallPointTotal>(StringComparer.Ordinal);
        await using var pointQuery = command($"""
            SELECT r.pricing_facts {filteredCalls}
            AND json_type(r.pricing_facts, '$.ProviderPoints') = 'object';
            """);
        await using var pointRows = await pointQuery.ExecuteReaderAsync(ct);
        while (await pointRows.ReadAsync(ct))
        {
            if (DecodeFacts(pointRows.GetString(0))?.ProviderPoints is not { } point) continue;
            var prior = providerPoints.GetValueOrDefault(point.Unit);
            providerPoints[point.Unit] = new(point.Unit, (prior?.Amount ?? 0) + point.Amount, (prior?.Calls ?? 0) + 1);
        }
        return new(snapshot, cutoff, atom, points, providerPoints.Values.OrderBy(point => point.Unit, StringComparer.Ordinal).ToArray(),
            providerPoints.Values.Sum(point => point.Calls));
    }
}
