using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore
{
    private const int ScenarioLimit = 50_000;
    private static readonly string[] ScenarioAssumptions =
    [
        "Follow-on work and quality are held fixed.",
        "Waiting removal includes responses classified as wait or status check. Linked round removal includes observed calls with the same recorded finding decision and round inside the selected scope.",
        "Model and level changes hold recorded token counters, request date, service tier and cache policy fixed. A level change assumes no change in token use.",
        "The USD delta uses priced removals and retained calls priced in both cases. Unsplit receipts, expired details and provider points are outside the model.",
    ];

    public async Task<ModelCallScenarioResult> RunScenarioAsync(ProjectDto project, ModelCallScenarioRequest request,
        ExplorerScope scope, CancellationToken ct)
    {
        if (request.LinkedResponse is { } id && !IsCallId(id)
            || request.TargetModel is { } model && !Matches(model, "[a-zA-Z0-9][a-zA-Z0-9._:/-]*")
            || request.TargetLevel is not (null or "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max")
            || !request.RemoveWaiting && request.LinkedResponse is null && request.TargetModel is null && request.TargetLevel is null)
            throw new ArgumentException("Choose a waiting, linked round, model or level scenario.");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await readers.WaitAsync(budget.Token);
            try { return await ReadScenarioAsync(project, request, scope, budget.Token); }
            finally { readers.Release(); }
        }
        catch (Exception error) when (budget.IsCancellationRequested && !ct.IsCancellationRequested &&
            error is OperationCanceledException or SqliteException { SqliteErrorCode: 9 })
        {
            throw new ArgumentException("The scenario exceeded its time budget. Choose a narrower scope.");
        }
    }

    private async Task<ModelCallScenarioResult> ReadScenarioAsync(ProjectDto project, ModelCallScenarioRequest request,
        ExplorerScope scope, CancellationToken ct)
    {
        var baseline = new ScenarioSample();
        var scenario = new ScenarioSample();
        var shared = 0L;
        var waiting = 0L;
        var rounds = 0L;
        var comparable = 0L;
        var delta = 0m;
        await using var connection = await OpenReadAsync(ct);
        if (connection is null)
        {
            if (request.LinkedResponse is not null) throw UnlinkedRound();
            return new(CheckedSnapshot(scope, 0, 0), baseline.Result(), scenario.Result(), 0, 0, 0, 0, 0, null,
                0, ScenarioAssumptions);
        }

        var handle = connection.Handle!;
        using var interrupt = ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(handle));
        using var transaction = connection.BeginTransaction(deferred: true);
        var (snapshot, cutoff) = await ReadExplorerSnapshotAsync(connection, transaction, project, scope, ct);
        var source = ExplorerCalls(scope);
        SqliteCommand Scoped(string sql) => BindExplorer(scope, Command(connection, transaction, sql,
            ("$workspace", project.WorkspaceId), ("$project", project.ProjectId),
            ("$from", request.FromMs), ("$until", request.UntilMs), ("$card", request.Card), ("$run", request.Run),
            ("$atom", AtomMs(request.FromMs, request.UntilMs))));

        // Use the actually consumed decision, including explicitly linked verification and retry calls.
        // Never reconstruct a round from timestamps or a historical export's run ordinal.
        var trigger = $"CASE WHEN json_extract({Provenance}, '$.Trigger.Cause') = 'TechnicalRetry' " +
                      $"THEN json_extract({Provenance}, '$.ParentTrigger') ELSE json_extract({Provenance}, '$.Trigger') END";
        var decision = $"json_extract({trigger}, '$.DecisionId')";
        var ordinal = $"json_extract({trigger}, '$.Round')";
        var cause = $"json_extract({trigger}, '$.Cause')";
        (string Task, string Decision, long Round)? linked = null;
        if (request.LinkedResponse is { } id)
        {
            await using var anchor = Scoped($"""
                SELECT c.task_id, {decision}, {ordinal}
                {source} AND c.id = $id AND c.task_id != ''
                  AND {decision} IS NOT NULL AND {ordinal} > 0 AND {cause} IN ('BlockingFinding', 'Concern');
                """);
            anchor.Parameters.AddWithValue("$id", id);
            await using var anchorRow = await anchor.ExecuteReaderAsync(ct);
            if (!await anchorRow.ReadAsync(ct)) throw UnlinkedRound();
            linked = (anchorRow.GetString(0), anchorRow.GetString(1), anchorRow.GetInt64(2));
        }

        await using var command = Scoped($"""
            SELECT c.task_id, {decision}, {ordinal}, r.kind, {KnownTokens}, r.total_tokens IS NULL, {PriceNanos},
                   c.card, c.run, c.ordinal, c.happened_at_ms, r.model, r.reasoning_level, r.service_tier,
                   r.prompt_tokens, r.cached_input, r.output, r.pricing_facts
            {source} LIMIT {ScenarioLimit + 1};
            """);
        await using var rows = await command.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (baseline.Calls == ScenarioLimit)
                throw new ArgumentException($"A scenario can contain at most {ScenarioLimit:N0} responses. Choose a narrower scope.");
            var tokens = Long(rows, 4) ?? 0;
            var missing = rows.GetBoolean(5);
            var originalPrice = Usd(rows, 6);
            baseline.Add(tokens, missing, originalPrice);
            var removeWait = request.RemoveWaiting && rows.GetString(3) is "wait" or "status";
            var removeRound = linked is { } key && rows.GetString(0) == key.Task &&
                String(rows, 1) == key.Decision && Long(rows, 2) == key.Round;
            if (removeWait) waiting++;
            if (removeRound) rounds++;
            if (removeWait && removeRound) shared++;
            if (removeWait || removeRound)
            {
                if (originalPrice is { } removed)
                {
                    comparable++;
                    delta -= removed;
                }
                continue;
            }

            var target = request.TargetModel;
            var newPrice = originalPrice;
            if (target is not null && target != String(rows, 11))
            {
                var call = new HistoricalModelCall(rows.GetString(7), rows.GetInt32(8), rows.GetInt32(9),
                    rows.GetInt64(10), 1, rows.GetString(3), target, request.TargetLevel ?? String(rows, 12),
                    Long(rows, 14), Long(rows, 15), Long(rows, 16), null,
                    ServiceTier: String(rows, 13), PricingFacts: DecodeFacts(String(rows, 17)));
                newPrice = ResolvePrice(call).Nanos / (decimal)UsdScale;
            }
            scenario.Add(tokens, missing, newPrice);
            if (originalPrice is { } before && newPrice is { } after)
            {
                comparable++;
                delta += after - before;
            }
        }
        return new(snapshot, baseline.Result(), scenario.Result(), waiting + rounds - shared, waiting, rounds, shared,
            comparable, comparable == 0 ? null : delta, cutoff, ScenarioAssumptions);
    }

    private static ArgumentException UnlinkedRound() =>
        new("Choose a response in this scope with a recorded blocking-finding or concern round.");

    private sealed class ScenarioSample
    {
        public long Calls { get; private set; }
        private long tokens, priced, missing, unpriced;
        private decimal usd;

        public void Add(long knownTokens, bool missingUsage, decimal? price)
        {
            Calls++;
            tokens += knownTokens;
            if (missingUsage) missing++;
            if (price is { } amount)
            {
                priced++;
                usd += amount;
            }
            else unpriced += knownTokens;
        }

        public ModelCallScenarioSample Result() => new(Calls, tokens, priced, unpriced, missing, priced > 0 ? usd : null);
    }
}
