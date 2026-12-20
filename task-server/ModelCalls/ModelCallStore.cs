using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore(IOptions<TaskServerOptions> options, ITokenPricing pricing, TimeProvider clock)
{
    private const long UsdScale = 1_000_000_000;
    private const int GroupLimit = 100;
    private const int ResponseLimit = 50;
    private readonly SemaphoreSlim writer = new(1);
    private readonly SemaphoreSlim readers = new(4);
    private volatile bool ready;

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var directory = options.Value.ResolveDataDirectory();
        Directory.CreateDirectory(directory);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "model-calls.sqlite"),
            ForeignKeys = true,
            DefaultTimeout = 5,
        }.ToString());
        try
        {
            await connection.OpenAsync(ct);
            if (!ready)
            {
                await using var command = Command(connection, null, "PRAGMA journal_mode = WAL;");
                await command.ExecuteNonQueryAsync(ct);
                using var transaction = connection.BeginTransaction();
                command.Transaction = transaction;
                command.CommandText = "PRAGMA user_version;";
                var version = (long)(await command.ExecuteScalarAsync(ct))!;
                if (version > ModelCallSchema.Version)
                    throw new InvalidDataException("The model call ledger schema requires a newer Task Server.");
                command.CommandText = ModelCallSchema.Create
                    + (version < 3 ? ModelCallSchema.AddPricingFacts : "")
                    + (version < 6 ? ModelCallSchema.AddReconciliation : "")
                    + (version < 7 ? ModelCallSchema.AddExplorer : "")
                    + ModelCallSchema.TeamMemberNames
                    + $"PRAGMA user_version = {ModelCallSchema.Version};";
                await command.ExecuteNonQueryAsync(ct);
                transaction.Commit();
                ready = true;
            }
            await using var durability = Command(connection, null, "PRAGMA synchronous = FULL;");
            await durability.ExecuteNonQueryAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    // An empty ledger can answer without creating a file. Serialize schema setup with the writer.
    private async Task<SqliteConnection?> OpenReadAsync(CancellationToken ct)
    {
        if (!ready && !File.Exists(Path.Combine(options.Value.ResolveDataDirectory(), "model-calls.sqlite")))
            return null;
        if (ready) return await OpenAsync(ct);

        await writer.WaitAsync(ct);
        try { return await OpenAsync(ct); }
        finally { writer.Release(); }
    }

    public static bool IsCard(string? card) => Matches(card, "[A-Z][A-Z0-9]{0,11}-[1-9][0-9]{0,9}");
    private static bool IsReviewPackageKey(string? id) => Matches(id, "rpkg_[0-9a-f]{24}");
    private static bool IsHash(string? id) => Matches(id, "[0-9a-f]{64}");
    private static bool Matches(string? value, string pattern)
        => value is { Length: > 0 and <= 64 } && Regex.IsMatch(value, $"\\A(?:{pattern})\\z", RegexOptions.CultureInvariant);

    public static void Validate(HistoricalModelCallBatch batch)
    {
        if (!IsHash(batch.Fingerprint) || batch.Calls is not { Count: > 0 and <= 25_000 })
            throw new ArgumentException("A SHA-256 dataset fingerprint and between 1 and 25,000 calls are required.");
        var keys = new HashSet<(string, int, int)>();
        foreach (var call in batch.Calls)
        {
            if (call is null || !IsCard(call.Card) || call.Run is < 1 or > 100_000 ||
                call.Ordinal is < 1 or > 100_000 || call.Revision is < 1 or > 10_000 ||
                call.HappenedAtMs is < 0 or > 253402300799999 ||
                call.Kind is not ("work" or "wait" or "status" or "unknown") ||
                (call.Model is not null && !Matches(call.Model, "gpt-[a-z0-9][a-z0-9.-]*")) ||
                call.ReasoningLevel is not (null or "none" or "minimal" or "low" or "medium" or "high" or "xhigh") ||
                !ValidPricingFacts(call.ServiceTier, call.PricingFacts, call.HappenedAtMs, call.PromptTokens, call.CachedInput) ||
                (call.ResponseAlias is not null && !IsHash(call.ResponseAlias)) ||
                (call.WaitEvidence is { } wait && (call.ResponseAlias is null
                    || call.Kind is not ("wait" or "status") || wait.Operation is not ("status" or "log")
                    || !IsHash(wait.ObservedStepDigest) || !IsHash(wait.EvidenceRevisionDigest))) ||
                new[] { call.PromptTokens, call.CachedInput, call.Output, call.Reasoning }
                    .Any(value => value is < 0 or > 100_000_000) ||
                call.CachedInput > call.PromptTokens || call.Reasoning > call.Output ||
                !keys.Add((call.Card, call.Run, call.Ordinal)))
                throw new ArgumentException("A historical call contains invalid or duplicate fields.");
        }
    }

    public async Task<HistoricalModelCallAck> ImportAsync(
        ProjectDto project, HistoricalModelCallBatch batch, IReadOnlyDictionary<string, string> tasks,
        string actor, CancellationToken ct)
    {
        var received = clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (batch.Calls.Any(call => call.HappenedAtMs > received))
            throw new ArgumentException("Historical calls must already have happened.");

        await writer.WaitAsync(ct);
        try
        {
            await using var connection = await OpenAsync(ct);
            using var transaction = connection.BeginTransaction();
            var cutoff = await ReadSealedBeforeAsync(connection, transaction, ct, project);
            await using var import = Command(connection, transaction, """
                INSERT INTO model_call_import (workspace_id, project_id, fingerprint, first_received_ms, actor_id)
                VALUES ($workspace, $project, $fingerprint, $received, $actor)
                ON CONFLICT (workspace_id, project_id, fingerprint) DO NOTHING;
                """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId),
                ("$fingerprint", batch.Fingerprint), ("$received", received), ("$actor", actor));
            if (batch.Calls.Any(call => call.HappenedAtMs >= cutoff))
                await import.ExecuteNonQueryAsync(ct);
            using var write = new ImportCommands(connection, transaction, project, batch.Fingerprint, received);
            int inserted = 0, revised = 0, replayed = 0, aliased = 0, expired = 0;
            foreach (var call in batch.Calls)
            {
                ct.ThrowIfCancellationRequested();
                if (call.HappenedAtMs < cutoff)
                {
                    if (call.Revision > 1)
                        throw Conflict("Correct sealed days through an audited rollup repair.");
                    expired++;
                    continue;
                }
                var id = StableId(project, batch.Fingerprint, call);
                if (await IsSealedAliasAsync(connection, transaction, project, call.ResponseAlias, ct))
                {
                    expired++;
                    continue;
                }
                var taskId = tasks[call.Card];
                write.Bind(id, taskId, call);
                var existing = await write.FindAsync(ct);
                if (existing is null)
                {
                    if (call.Revision != 1) throw Conflict("A revision requires an existing call.");
                    await write.Insert.ExecuteNonQueryAsync(ct);
                    inserted++;
                }
                else if (existing.Value.Task != taskId || existing.Value.At != call.HappenedAtMs)
                    throw Conflict("Immutable historical call fields conflict.");
                else if (call.Revision <= existing.Value.Revision)
                {
                    if (await write.Identical.ExecuteScalarAsync(ct) is null)
                        throw Conflict("A historical call revision conflicts with recorded usage.");
                    replayed++;
                }
                else
                {
                    if (call.Revision != existing.Value.Revision + 1)
                        throw Conflict("Call revisions must be consecutive.");
                    await write.Advance.ExecuteNonQueryAsync(ct);
                    revised++;
                }
                if (existing is null || call.Revision > existing.Value.Revision)
                {
                    write.BindPrice(ResolvePrice(call));
                    await write.Revise.ExecuteNonQueryAsync(ct);
                    if (call.WaitEvidence is not null)
                        await write.WaitEvidence.ExecuteNonQueryAsync(ct);
                }
                if (call.ResponseAlias is not null)
                {
                    aliased += await write.Alias.ExecuteNonQueryAsync(ct);
                    if (await write.AliasMatches.ExecuteScalarAsync(ct) is null)
                        throw Conflict("Response alias already identifies a different historical call.");
                    await LinkHistoricalAliasAsync(connection, transaction, project, call.ResponseAlias, id, taskId, ct);
                }
            }
            transaction.Commit();
            return new HistoricalModelCallAck(inserted, revised, replayed, aliased, expired);
        }
        finally { writer.Release(); }
    }

    private static TaskServerConflictException Conflict(string message)
        => new("model-call-import-conflict", message);

    private static string StableId(ProjectDto project, string fingerprint, HistoricalModelCall call)
    {
        var key = JsonSerializer.Serialize(new object[]
            { "codex-historical-v1", project.WorkspaceId, project.ProjectId, fingerprint, call.Card, call.Run, call.Ordinal });
        return "mc_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Key, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (key, value) in parameters)
            command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command;
    }

    private sealed class ImportCommands : IDisposable
    {
        private readonly SqliteCommand find;
        private readonly SqliteCommand[] commands;
        public SqliteCommand Insert { get; }
        public SqliteCommand Identical { get; }
        public SqliteCommand Advance { get; }
        public SqliteCommand Revise { get; }
        public SqliteCommand WaitEvidence { get; }
        public SqliteCommand Alias { get; }
        public SqliteCommand AliasMatches { get; }

        public ImportCommands(SqliteConnection connection, SqliteTransaction transaction, ProjectDto project,
            string fingerprint, long received)
        {
            find = Prepare("SELECT task_id, happened_at_ms, current_revision FROM model_call WHERE id = $id;");
            Insert = Prepare("""
                INSERT INTO model_call (id, workspace_id, project_id, fingerprint, task_id, card, run, ordinal, happened_at_ms, current_revision)
                VALUES ($id, $workspace, $project, $fingerprint, $task, $card, $run, $ordinal, $at, $revision);
                """);
            Identical = Prepare("""
                SELECT 1 FROM model_call_revision r
                  LEFT JOIN model_call_wait_evidence w USING (call_id, revision)
                 WHERE r.call_id = $id AND r.revision = $revision
                   AND kind = $kind AND model IS $model AND reasoning_level IS $level AND service_tier IS $tier
                   AND prompt_tokens IS $prompt AND cached_input IS $cached AND output IS $output AND reasoning IS $reasoning
                   AND r.pricing_facts IS $facts
                   AND w.operation IS $operation AND w.observed_step_digest IS $step AND w.evidence_revision_digest IS $evidenceversion;
                """);
            Advance = Prepare("UPDATE model_call SET current_revision = $revision WHERE id = $id;");
            Revise = Prepare("""
                INSERT INTO model_call_revision (call_id, revision, received_ms, kind, model, reasoning_level, service_tier,
                    prompt_tokens, fresh_input, cached_input, output, reasoning, total_tokens, price_status, usd_nanos, price_evidence, pricing_facts, catalog_revision)
                VALUES ($id, $revision, $received, $kind, $model, $level, $tier, $prompt, $prompt - $cached,
                    $cached, $output, $reasoning, $prompt + $output, $status, $nanos, $evidence, $facts, $catalog);
                """);
            WaitEvidence = Prepare("""
                INSERT INTO model_call_wait_evidence (call_id, revision, operation, observed_step_digest, evidence_revision_digest)
                VALUES ($id, $revision, $operation, $step, $evidenceversion);
                """);
            Alias = Prepare("""
                INSERT INTO model_call_alias (workspace_id, project_id, provider, response_alias, call_id)
                VALUES ($workspace, $project, 'openai', $alias, $id) ON CONFLICT DO NOTHING;
                """);
            AliasMatches = Prepare("""
                SELECT 1 FROM model_call_alias
                 WHERE workspace_id = $workspace AND project_id = $project AND provider = 'openai'
                   AND response_alias = $alias AND call_id = $id;
                """);
            commands = [find, Insert, Identical, Advance, Revise, WaitEvidence, Alias, AliasMatches];

            SqliteCommand Prepare(string sql)
            {
                var cmd = Command(connection, transaction, sql);
                foreach (Match parameter in Regex.Matches(sql, @"\$[a-z]+"))
                    if (!cmd.Parameters.Contains(parameter.Value))
                        cmd.Parameters.AddWithValue(parameter.Value, DBNull.Value);
                Set(cmd, "$workspace", project.WorkspaceId);
                Set(cmd, "$project", project.ProjectId);
                Set(cmd, "$fingerprint", fingerprint);
                Set(cmd, "$received", received);
                cmd.Prepare();
                return cmd;
            }
        }

        private static void Set(SqliteCommand cmd, string parameter, object? value)
        {
            if (cmd.Parameters.Contains(parameter)) cmd.Parameters[parameter].Value = value ?? DBNull.Value;
        }

        public void Bind(string id, string taskId, HistoricalModelCall call)
        {
            var values = new (string Key, object? Value)[]
            {
                ("$id", id), ("$task", taskId), ("$card", call.Card), ("$run", call.Run), ("$ordinal", call.Ordinal),
                ("$at", call.HappenedAtMs), ("$revision", call.Revision), ("$kind", call.Kind), ("$model", call.Model),
                ("$level", call.ReasoningLevel), ("$tier", call.ServiceTier), ("$prompt", call.PromptTokens),
                ("$cached", call.CachedInput), ("$output", call.Output), ("$reasoning", call.Reasoning),
                ("$alias", call.ResponseAlias), ("$facts", EncodeFacts(call.PricingFacts)),
                ("$operation", call.WaitEvidence?.Operation), ("$step", call.WaitEvidence?.ObservedStepDigest),
                ("$evidenceversion", call.WaitEvidence?.EvidenceRevisionDigest),
            };
            foreach (var cmd in commands)
            foreach (var (key, value) in values)
                Set(cmd, key, value);
        }

        public void BindPrice(StoredPrice price)
        {
            Set(Revise, "$status", price.Status);
            Set(Revise, "$nanos", price.Nanos);
            Set(Revise, "$evidence", price.Evidence);
            Set(Revise, "$catalog", price.Catalog);
        }

        public async Task<(string Task, long At, int Revision)?> FindAsync(CancellationToken ct)
        {
            await using var row = await find.ExecuteReaderAsync(ct);
            return await row.ReadAsync(ct) ? (row.GetString(0), row.GetInt64(1), row.GetInt32(2)) : null;
        }

        public void Dispose()
        {
            foreach (var command in commands) command.Dispose();
        }
    }

    private const string CallRevisions = """
        FROM model_call c
        JOIN model_call_revision r ON r.call_id = c.id AND r.revision = c.current_revision
        """;

    private const string CurrentPrices = """
        LEFT JOIN model_call_price_repair p ON p.call_id = r.call_id AND p.usage_revision = r.revision
          AND p.price_revision = r.current_price_revision
        """;

    private const string PriceStatus = "COALESCE(p.price_status, r.price_status)";
    private const string PriceNanos = "CASE WHEN p.price_revision IS NULL THEN r.usd_nanos ELSE p.usd_nanos END";
    private const string PriceEvidence = "CASE WHEN p.price_revision IS NULL THEN r.price_evidence ELSE p.price_evidence END";

    private const string ProjectFilter = """
        WHERE c.workspace_id = $workspace AND c.project_id = $project
        """;

    private const string ScopedCalls = CallRevisions + " " + CurrentPrices + " " + ProjectFilter;

    private const string WindowFilter = WindowBounds + " " + AliasBounds + " " + """
              AND ($card IS NULL OR canonical.card = $card)
              AND ($run IS NULL OR canonical.run = $run)
        )
        """;

    private const string WindowBounds = """
        AND c.happened_at_ms >= $from AND c.happened_at_ms < $until
        AND ($card IS NULL OR c.card = $card)
        AND ($run IS NULL OR c.run = $run)
        """;

    private const string AliasBounds = """
        AND NOT EXISTS (
            SELECT 1 FROM codex_live_call owner
            JOIN model_call canonical ON canonical.id = owner.call_id
            WHERE owner.historical_id = c.id
              AND canonical.workspace_id = c.workspace_id AND canonical.project_id = c.project_id
              AND canonical.happened_at_ms >= $from AND canonical.happened_at_ms < $until
        """;

    // Cache and reasoning are subsets. Use them as lower bounds when the corresponding totals are absent.
    private const string KnownInput =
        "COALESCE(r.prompt_tokens, r.fresh_input + COALESCE(r.cached_input, 0), r.cached_input)";
    private const string KnownOutput = "COALESCE(r.output, r.reasoning)";
    private const string KnownTokens = $"""
        CASE WHEN COALESCE({KnownInput}, {KnownOutput}) IS NOT NULL
             THEN COALESCE({KnownInput}, 0) + COALESCE({KnownOutput}, 0) END
        """;

    private static readonly string Totals = $"""
        COUNT(*), COALESCE(SUM({KnownTokens}), 0),
        COUNT(CASE WHEN r.kind = 'wait' THEN 1 END), COUNT(CASE WHEN r.kind = 'status' THEN 1 END),
        COALESCE(SUM(r.fresh_input), 0), COALESCE(SUM(r.cached_input), 0), COALESCE(SUM({KnownOutput}), 0),
        COUNT({PriceNanos}), COALESCE(SUM(CASE WHEN ({PriceNanos}) IS NULL THEN {KnownTokens} END), 0),
        COUNT(*) - COUNT(r.total_tokens), SUM({PriceNanos}),
        COALESCE(SUM(CASE WHEN r.cached_input IS NULL THEN r.prompt_tokens END), 0),
        COUNT(CASE WHEN r.kind = 'work' THEN 1 END)
        """;

    public static void ValidateWindow(long fromMs, long untilMs, string? card, int? run, string? cursor)
    {
        if (fromMs < 0 || untilMs > 253402300799999 || fromMs >= untilMs ||
            untilMs - fromMs > TimeSpan.FromDays(31).TotalMilliseconds)
            throw new ArgumentException("Choose a UTC window of at most 31 days.");
        if (card is not null && !IsCard(card) && !IsReviewPackageKey(card) && card != SharedOneShotCard || run is <= 0 || run.HasValue && card is null || cursor is not null && !run.HasValue)
            throw new ArgumentException("Choose a valid card and run for response paging.");
        if (cursor is not null) DecodeCursor(cursor);
    }

    public async Task<ModelCallWindow> QueryAsync(ProjectDto project, long fromMs, long untilMs,
        string? card, int? run, string? cursor, CancellationToken ct, bool includeWaitCounts = false, ExplorerScope? explorer = null)
    {
        var (afterMs, afterId) = cursor is null ? (0L, "") : DecodeCursor(cursor);
        await readers.WaitAsync(ct);
        try
        {
            await using var connection = await OpenReadAsync(ct);
            if (connection is null) return new ModelCallWindow(new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null), [], null, [], null,
                includeWaitCounts ? new(0, 0, []) : null,
                Explorer: explorer is null ? null : EmptyExplorer(explorer, fromMs, untilMs));
            using var transaction = connection.BeginTransaction(deferred: true);
            var filteredCalls = explorer is null ? ScopedCalls + " " + WindowFilter : ExplorerCalls(explorer);
            SqliteCommand WindowCommand(string sql) => BindExplorer(explorer, Command(connection, transaction, sql,
                ("$workspace", project.WorkspaceId), ("$project", project.ProjectId), ("$from", fromMs),
                ("$until", untilMs), ("$card", card), ("$run", run), ("$atom", AtomMs(fromMs, untilMs))));

            var coverageSnapshot = explorer is null ? null
                : await ReadExplorerCoverageAsync(connection, transaction, project, explorer, fromMs, untilMs,
                    filteredCalls, WindowCommand, run is null && explorer.Bucket is null && explorer.Series is true,
                    ct);

            var totals = await ReadWindowTotalsAsync(WindowCommand, filteredCalls, ct);

            if (includeWaitCounts)
            {
                await using var command = WindowCommand(WaitCountsQuery);
                await using var row = await command.ExecuteReaderAsync(ct);
                await row.ReadAsync(ct);
                var evidence = String(row, 2)?.Split(',').Distinct(StringComparer.Ordinal).ToArray() ?? [];
                return new ModelCallWindow(totals, [], null, [], null,
                    new(row.GetInt64(0), row.GetInt64(1), evidence));
            }

            if (run.HasValue)
            {
                var responses = new List<ModelCallRow>();
                await using var command = WindowCommand($"""
                    SELECT c.id, c.ordinal, c.happened_at_ms, r.kind, r.total_tokens, {PriceStatus}, {KnownTokens},
                           r.revision, COALESCE(p.price_revision, 1), {PriceNanos}
                    {filteredCalls}
                    AND (c.happened_at_ms, c.id) > ($after, $afterId)
                    {(explorer?.SelectedResponse is null ? "" : "AND c.id = $selected")}
                    ORDER BY c.happened_at_ms, c.id LIMIT {ResponseLimit + 1};
                    """);
                if (explorer?.SelectedResponse is { } selected) command.Parameters.AddWithValue("$selected", selected);
                command.Parameters.AddWithValue("$after", afterMs);
                command.Parameters.AddWithValue("$afterId", afterId);
                await using var rows = await command.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct))
                    responses.Add(new ModelCallRow(rows.GetString(0), rows.GetInt32(1), rows.GetInt64(2),
                        rows.GetString(3), Long(rows, 4), rows.GetString(5), Long(rows, 6),
                        explorer is null ? null : rows.GetInt32(7), explorer is null ? null : rows.GetInt32(8),
                        explorer is null ? null : Usd(rows, 9)));
                string? next = null;
                if (responses.Count > ResponseLimit)
                {
                    responses.RemoveAt(ResponseLimit);
                    next = Convert.ToBase64String(Encoding.ASCII.GetBytes(
                        FormattableString.Invariant($"{responses[^1].HappenedAtMs}:{responses[^1].Id}")));
                }
                return new ModelCallWindow(totals, [], null, responses, next, Explorer: coverageSnapshot);
            }

            var groupKey = explorer?.Group is { } dimension ? ExplorerDimensions[dimension]
                : card is null ? "c.card" : "c.run";
            var ranking = explorer?.Rank == "usd" ? $"SUM({PriceNanos})" : $"COALESCE(SUM({KnownTokens}), 0)";
            var (groups, other) = await ReadGroupsAsync(WindowCommand, filteredCalls, groupKey, ranking, totals,
                GroupLimit, ct);
            var coverage = explorer is null || !explorer.HasDimensions ? await ReadOneShotCountsAsync(WindowCommand, ct) : null;
            return new ModelCallWindow(totals, groups, other, [], null, OneShotCoverage: coverage, Explorer: coverageSnapshot);
        }
        finally { readers.Release(); }
    }

    private static async Task<ModelCallTotals> ReadWindowTotalsAsync(
        Func<string, SqliteCommand> commandFor, string calls, CancellationToken ct)
    {
        await using var command = commandFor($"SELECT {Totals} {calls};");
        await using var row = await command.ExecuteReaderAsync(ct);
        await row.ReadAsync(ct);
        return ReadTotals(row);
    }

    private static async Task<(IReadOnlyList<ModelCallGroup> Groups, ModelCallTotals? Other)> ReadGroupsAsync(
        Func<string, SqliteCommand> commandFor, string filteredCalls, string groupKey, string ranking,
        ModelCallTotals totals, int limit, CancellationToken ct)
    {
        var groups = new List<ModelCallGroup>();
        var remaining = totals;
        await using (var command = commandFor($"""
            SELECT CAST({groupKey} AS TEXT), {Totals}
            {filteredCalls}
            GROUP BY {groupKey} ORDER BY {ranking} DESC, {groupKey} LIMIT {limit};
            """))
        await using (var rows = await command.ExecuteReaderAsync(ct))
        {
            while (await rows.ReadAsync(ct))
            {
                var group = ReadTotals(rows, 1);
                var key = rows.GetString(0);
                var label = groupKey == "c.card" && key == SharedOneShotCard ? "Shared project work"
                    : groupKey == "c.run" ? InvocationRunLabel(int.Parse(key, CultureInfo.InvariantCulture)) : null;
                groups.Add(new ModelCallGroup(key, group, label));
                remaining = Subtract(remaining, group);
            }
        }
        return (groups, remaining.Calls == 0 ? null : remaining);
    }

    private static async Task<ModelCallOneShotCoverage?> ReadOneShotCountsAsync(
        Func<string, SqliteCommand> commandFor, CancellationToken ct)
    {
        ModelCallOneShotCoverage? coverage = null;
        await using (var command = commandFor($"""
            SELECT COUNT(CASE WHEN granularity = 'turn' THEN 1 END),
                   COUNT(CASE WHEN granularity = 'usage-gap' OR json_extract(source_json, '$.Truncated') = 1 THEN 1 END),
                   COUNT(CASE WHEN granularity = 'session' THEN 1 END)
              FROM one_shot_execution
             WHERE workspace_id = $workspace AND project_id = $project
               AND finished_ms >= $from AND finished_ms < $until
               AND ($card IS NULL OR COALESCE(card, '{SharedOneShotCard}') = $card);
            """))
        await using (var row = await command.ExecuteReaderAsync(ct))
        {
            await row.ReadAsync(ct);
            if (row.GetInt64(0) > 0 || row.GetInt64(1) > 0 || row.GetInt64(2) > 0)
                coverage = new(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2));
        }
        return coverage;
    }

    // Preserve exact historical evidence when a linked live row represents the response.
    // Repeat ordering and evidence links use the rows that supplied the exact evidence.
    private static readonly string WaitCountsQuery = $"""
        WITH waits AS MATERIALIZED (
            SELECT evidence.id, (
                SELECT p.id FROM model_call_wait_evidence prior
                  JOIN model_call p ON p.id = prior.call_id AND p.current_revision = prior.revision
                 WHERE p.workspace_id = c.workspace_id AND p.project_id = c.project_id AND p.task_id = c.task_id
                   AND p.happened_at_ms < evidence.happened_at_ms AND prior.operation = w.operation
                   AND prior.observed_step_digest = w.observed_step_digest
                   AND prior.evidence_revision_digest = w.evidence_revision_digest
                 ORDER BY p.happened_at_ms, p.id LIMIT 1
            ) AS prior_id
              {CallRevisions}
              LEFT JOIN codex_live_call live ON live.call_id = c.id
              JOIN model_call evidence ON evidence.id = COALESCE(live.historical_id, c.id)
              JOIN model_call_wait_evidence w ON w.call_id = evidence.id AND w.revision = evidence.current_revision
              {ProjectFilter} AND r.kind != 'work'
               {WindowFilter}
        )
        SELECT COUNT(*), COUNT(prior_id),
            (SELECT group_concat(id || ',' || prior_id)
                FROM (SELECT id, prior_id FROM waits WHERE prior_id IS NOT NULL ORDER BY id LIMIT 15))
          FROM waits;
        """;

    private static (long, string) DecodeCursor(string cursor)
    {
        if (cursor.Length <= 128)
        {
            Span<byte> bytes = stackalloc byte[96];
            if (Convert.TryFromBase64String(cursor, bytes, out var written))
            {
                var parts = Encoding.ASCII.GetString(bytes[..written]).Split(':');
                if (parts is [var timestamp, var id] && IsCallId(id) &&
                    long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var at))
                    return (at, id);
            }
        }
        throw new ArgumentException("The response cursor is invalid.");
    }

    public static bool IsCallId(string id) => id.StartsWith("mc_", StringComparison.Ordinal) && IsHash(id[3..]);

    private static long? Long(SqliteDataReader row, int i) => row.IsDBNull(i) ? null : row.GetInt64(i);
    private static string? String(SqliteDataReader row, int i) => row.IsDBNull(i) ? null : row.GetString(i);
    private static decimal? Usd(SqliteDataReader row, int i) => Long(row, i) / (decimal)UsdScale;

    private static ModelCallTotals ReadTotals(SqliteDataReader row, int i = 0)
        => new(row.GetInt64(i), row.GetInt64(i + 1), row.GetInt64(i + 2), row.GetInt64(i + 3),
            row.GetInt64(i + 4), row.GetInt64(i + 5), row.GetInt64(i + 6),
            row.GetInt64(i + 7), row.GetInt64(i + 8), row.GetInt64(i + 9), Usd(row, i + 10), row.GetInt64(i + 11), row.GetInt64(i + 12));

    private static ModelCallTotals Subtract(ModelCallTotals a, ModelCallTotals b)
        => new(a.Calls - b.Calls, a.Tokens - b.Tokens, a.Waits - b.Waits, a.StatusChecks - b.StatusChecks,
            a.FreshInput - b.FreshInput, a.CachedInput - b.CachedInput, a.Output - b.Output,
            a.PricedCalls - b.PricedCalls, a.UnpricedTokens - b.UnpricedTokens, a.MissingUsage - b.MissingUsage,
            a.PricedCalls == b.PricedCalls ? null : (a.ListUsd ?? 0) - (b.ListUsd ?? 0),
            a.UnclassifiedInput - b.UnclassifiedInput, a.WorkCalls - b.WorkCalls);

    public async Task<ModelCallDetail?> DetailAsync(ProjectDto project, string id, CancellationToken ct,
        int? usageRevision = null, int? priceRevision = null, string? snapshot = null)
    {
        if (!IsCallId(id)) return null;
        if (snapshot is not null && !Matches(snapshot, "[0-9]+[.][0-9]+"))
            throw new ArgumentException("Choose a valid Model Calls snapshot.");
        await readers.WaitAsync(ct);
        try
        {
            await using var connection = await OpenReadAsync(ct);
            if (connection is null)
            {
                CheckedSnapshot(new() { Snapshot = snapshot }, 0, 0);
                return null;
            }
            using var transaction = snapshot is null ? null : connection.BeginTransaction(deferred: true);
            if (transaction is not null)
                await ReadExplorerSnapshotAsync(connection, transaction, project, new() { Snapshot = snapshot }, ct);
            await using var command = Command(connection, transaction, $"""
                SELECT c.id, c.card, c.task_id, c.run, c.ordinal, c.happened_at_ms,
                       (EXISTS(SELECT 1 FROM model_call_alias a WHERE a.call_id = c.id)
                         OR EXISTS(SELECT 1 FROM codex_live_call l WHERE l.call_id = c.id AND l.response_alias IS NOT NULL)),
                       r.kind, r.model, r.reasoning_level, r.service_tier, r.prompt_tokens,
                       r.fresh_input, r.cached_input, r.output, r.reasoning, {PriceStatus},
                       {PriceNanos}, {PriceEvidence}, r.revision, c.fingerprint,
                       w.operation, w.observed_step_digest, w.evidence_revision_digest,
                       stream.run_id, live.fence, stream.host_id, stream.runner_id, stream.cli_version,
                       stream.cgroup_ref, live.session_ref, live.classification_reason,
                       r.pricing_facts, COALESCE(p.price_revision, 1), COALESCE(p.catalog_revision, r.catalog_revision),
                       provenance.provenance_json, one_shot.source_json
                FROM model_call c
                JOIN model_call_revision r ON r.call_id = c.id AND r.revision = COALESCE($usage, c.current_revision)
                LEFT JOIN model_call_price_repair p ON p.call_id = r.call_id AND p.usage_revision = r.revision
                  AND p.price_revision = COALESCE($price, r.current_price_revision)
                LEFT JOIN model_call_wait_evidence w ON w.call_id = c.id AND w.revision = r.revision
                LEFT JOIN codex_live_call live ON live.call_id = c.id
                LEFT JOIN codex_call_stream stream ON stream.id = live.stream_id
                LEFT JOIN model_call_provenance provenance ON provenance.stream_id = stream.id
                LEFT JOIN one_shot_call_source shot ON shot.call_id = c.id
                LEFT JOIN one_shot_execution one_shot ON one_shot.id = shot.execution_id
                {ProjectFilter} AND c.id = $id AND ($price IS NULL OR $price = COALESCE(p.price_revision, 1));
                """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId), ("$id", id),
                ("$usage", usageRevision), ("$price", priceRevision));
            await using var row = await command.ExecuteReaderAsync(ct);
            if (!await row.ReadAsync(ct)) return null;
            var oneShot = String(row, 36) is { } source ? JsonSerializer.Deserialize<OneShotCallSource>(source, OneShotSourceJson) : null;
            var aliased = row.GetBoolean(6) || oneShot is not null;
            var kind = row.GetString(7);
            var wait = row.IsDBNull(21) ? null : new ModelCallWaitEvidence(row.GetString(21), row.GetString(22), row.GetString(23));
            var live = row.IsDBNull(24) ? null : new CodexCallSource(row.GetString(24), row.GetInt64(25),
                row.GetString(26), row.GetString(27), String(row, 28), String(row, 29), row.GetString(30), row.GetString(31),
                String(row, 35) is { } provenance ? JsonSerializer.Deserialize<ModelCallProvenance>(provenance) : null);
            var facts = DecodeFacts(String(row, 32));
            var price = String(row, 18) is { } evidence ? JsonSerializer.Deserialize<ModelCallPriceEvidence>(evidence) : null;
            return new ModelCallDetail(row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt32(3),
                row.GetInt32(4), row.GetInt64(5), oneShot is null ? "response-time-observed" : "process-end-observed",
                oneShot is not null ? (facts?.RequestStartedAtMs is not null ? "single-request" : "claude-message-response")
                    : live is not null ? "codex-response-record" :
                    row.GetInt32(19) > 1 ? "historical-usage-revision" : aliased ? "codex-response-record" : "codex-export-response",
                oneShot is not null
                    ? (row.GetString(2).Length == 0 ? "shared-scope" : oneShot.CodingProvenance is not null ? "fenced-launch"
                        : oneShot.CreationId is null ? "dispatch-task" : "creation-correlation")
                    : live is not null ? "fenced-launch" : "inferred-export-turn-join", kind,
                oneShot is not null ? null : live is not null ? "codex-tools-v1" : wait is not null ? "exact-process-evidence-v1" : kind == "unknown" ? null : "agt-4375-v1",
                String(row, 8), String(row, 9), String(row, 10), Long(row, 11), Long(row, 12), Long(row, 13),
                Long(row, 14), Long(row, 15), row.GetString(16), Usd(row, 17),
                price,
                aliased, row.GetInt32(19), row.GetString(20), null, WaitEvidence: wait, LiveSource: live,
                PricingFacts: facts, PriceRevision: row.GetInt32(33),
                ProviderPointsStatus: facts?.ProviderPoints is null ? "unknown" : "observed",
                PricingCatalogRevision: String(row, 34) ?? price?.CatalogRevision, OneShotSource: oneShot);
        }
        finally { readers.Release(); }
    }
}
