using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class ModelCallLiveEndpointTests : ModelCallEndpointTestBase
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Codex_ingress_burst_and_restore_at_retention_scale()
    {
        if (Environment.GetEnvironmentVariable("STUDIO_CODEX_LEDGER_LOAD") != "1") return;

        const int daily = 50_000;
        const int days = 180;
        var volume = Environment.GetEnvironmentVariable("STUDIO_CODEX_LEDGER_RETAINED_CALLS_PER_DAY");
        var retainedDaily = volume is null ? daily : int.Parse(volume, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(retainedDaily, 1, daily);
        using var directory = new TempDirectory();
        var ownerToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var engineToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 29, 6, 0, 0, TimeSpan.Zero));
        var liveDir = Path.Combine(directory.Path, "live");
        await using var factory = new Factory(liveDir, ownerToken, engineToken, clock);
        var store = factory.Services.GetRequiredService<TaskServerStore>();
        var (claim, runnerToken, _) = await SeedLiveClaimAsync(store);
        var project = await store.RequireProjectAsync(claim.Task!.ProjectId, default);
        using var runner = Client(factory, runnerToken);
        using var owner = Client(factory, ownerToken);
        var start = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var launch = Manifest(claim, start);
        var empty = new CodexCallBatch(1, launch, [], new(start, null, 0, null, null, "open"));
        await SendAsync(runner, empty);

        var seedWatch = Stopwatch.StartNew();
        var dbPath = Path.Combine(liveDir, "model-calls.sqlite");
        await using var source = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await source.OpenAsync();
        await SeedRetainedCallsAsync(source, project, claim.Task.TaskId, start, days, retainedDaily);
        var seedSeconds = seedWatch.Elapsed.TotalSeconds;

        // Replay a full host day queued before reconnect. The rapid burst is
        // intentionally unpaced, above the Dossier's tenfold mean arrival rate.
        clock.Advance(TimeSpan.FromMinutes(10));
        var enqueued = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var acknowledged = new List<double>();
        var windows = new ConcurrentBag<(int Days, double Milliseconds)>();
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await began.Task;
            foreach (var width in new[] { 7, 30, 7, 30 })
            {
                var watch = Stopwatch.StartNew();
                var result = (await owner.GetFromJsonAsync<ModelCallWindow>(Query(project.ProjectId, start, width)))!;
                windows.Add((width, watch.Elapsed.TotalMilliseconds));
                Assert.InRange(result.Totals.Calls, (width - 1L) * retainedDaily, width * (long)retainedDaily + daily);
            }
        })).ToArray();

        var burst = Stopwatch.StartNew();
        var onlineLag = 0L;
        var batch = empty;
        began.SetResult();
        for (var page = 0; page < daily / CodexCallBatch.MaxEvents; page++)
        {
            var events = Enumerable.Range(1 + page * CodexCallBatch.MaxEvents, CodexCallBatch.MaxEvents)
                .Select(n =>
                {
                    var key = Convert.ToHexStringLower(SHA256.HashData(BitConverter.GetBytes(n)));
                    return Response(n, enqueued, 'a') with { EventKey = key, ResponseAlias = key };
                }).ToArray();
            batch = empty with { Events = events, Progress = new(enqueued, enqueued, 0, null, null, "closed") };
            var ackWatch = Stopwatch.StartNew();
            var ack = await SendAsync(runner, batch);
            acknowledged.Add(ackWatch.Elapsed.TotalMilliseconds);
            Assert.Equal(events[^1].Sequence, ack.ThroughSequence);
            onlineLag = Math.Max(onlineLag, burst.ElapsedMilliseconds);
        }
        var burstSeconds = burst.Elapsed.TotalSeconds;
        await Task.WhenAll(reads);

        var restoreDir = Path.Combine(directory.Path, "restored");
        Directory.CreateDirectory(restoreDir);
        var backupPath = Path.Combine(restoreDir, "model-calls.sqlite");
        var backupWatch = Stopwatch.StartNew();
        await using (var snapshot = new SqliteConnection($"Data Source={backupPath};Pooling=False"))
        {
            await snapshot.OpenAsync();
            source.BackupDatabase(snapshot);
        }
        var backupSeconds = backupWatch.Elapsed.TotalSeconds;
        var checkedRestore = Stopwatch.StartNew();
        await using var restored = new Factory(restoreDir, ownerToken, engineToken, clock);
        var recovered = restored.Services.GetRequiredService<ModelCallStore>();
        var totals = await recovered.QueryAsync(project, start - 86_400_000, enqueued + 1, null, null, null, default);
        Assert.Equal(retainedDaily + daily, totals.Totals.Calls);
        Assert.Equal((retainedDaily + daily) * 110L, totals.Totals.Tokens);
        var restoreAck = await recovered.IngestCodexAsync(new(project, claim.Task.TaskId, "AGT-1",
            HostId, RunnerId, start, null), batch, default);
        Assert.Equal(daily, restoreAck.ThroughSequence);
        Assert.Equal(CodexCallBatch.MaxEvents, restoreAck.Duplicate);
        await using var verify = new SqliteConnection($"Data Source={backupPath};Pooling=False;Mode=ReadOnly");
        await verify.OpenAsync();
        await using var verification = verify.CreateCommand();
        verification.CommandText = "PRAGMA quick_check;";
        Assert.Equal("ok", await verification.ExecuteScalarAsync());
        verification.CommandText = "PRAGMA user_version;";
        Assert.Equal((long)ModelCallSchema.Version, await verification.ExecuteScalarAsync());
        verification.CommandText = "SELECT COUNT(*) FROM model_call;";
        Assert.Equal((long)days * retainedDaily + daily, await verification.ExecuteScalarAsync());

        var retirement = Stopwatch.StartNew();
        clock.Advance(TimeSpan.FromDays(2));
        var expiryBatchMs = new List<double>();
        var ledger = factory.Services.GetRequiredService<ModelCallStore>();
        while (true)
        {
            var part = Stopwatch.StartNew();
            var hasMore = await ledger.ExpireAsync(days, default);
            expiryBatchMs.Add(part.Elapsed.TotalMilliseconds);
            if (!hasMore) break;
        }
        var firstDay = (start / 86_400_000 - days) * 86_400_000;
        var expired = await ledger.ReadArchiveAsync(project, firstDay, default);
        Assert.Equal(retainedDaily, expired.Buckets.Sum(row => row.Totals.Responses));
        Assert.Equal(retainedDaily * 110L, expired.Buckets.Sum(row => row.Totals.KnownTokens));

        var evidence = Environment.GetEnvironmentVariable("JOB_RESULTS_DIR");
        if (evidence is not null)
            await File.WriteAllTextAsync(Path.Combine(evidence, "codex-ledger-workload.json"), JsonSerializer.Serialize(new
            {
                seededCalls = days * retainedDaily, retainedDaily, replayCalls = daily, seedSeconds, burstSeconds,
                callsPerSecond = daily / burstSeconds, ackP95Ms = Percentile95(acknowledged),
                backlogDrainLagMs = onlineLag, simulatedOutageMs = enqueued - start,
                query7dP95Ms = Percentile95(windows.Where(x => x.Days == 7).Select(x => x.Milliseconds)),
                query30dP95Ms = Percentile95(windows.Where(x => x.Days == 30).Select(x => x.Milliseconds)),
                backupBytes = new FileInfo(backupPath).Length, backupSeconds, restoreCheckSeconds = checkedRestore.Elapsed.TotalSeconds,
                retentionSeconds = retirement.Elapsed.TotalSeconds, expiryBatchP95Ms = Percentile95(expiryBatchMs),
                expiryDays = 2, expiryBatches = expiryBatchMs.Count, oldestDayResponses = expired.Buckets.Sum(row => row.Totals.Responses),
                schemaVersion = ModelCallSchema.Version, restoredCalls = days * retainedDaily + daily,
                restoredOneDayPlusReplayTokens = totals.Totals.Tokens, ackSequence = restoreAck.ThroughSequence,
            }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string Query(string project, long until, int days) =>
        $"/api/v1/projects/{project}/model-calls/query?fromMs={until - (days - 1L) * 86_400_000}&untilMs={until + 86_400_000}";

    private static double Percentile95(IEnumerable<double> samples)
    {
        var sorted = samples.Order().ToArray();
        return sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1];
    }

    private static async Task SeedRetainedCallsAsync(SqliteConnection source, ProjectDto project,
        string task, long start, int days, int daily)
    {
        await using var command = source.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = """
            CREATE TEMP TABLE seed(n INTEGER PRIMARY KEY);
            WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < $count)
            INSERT INTO seed SELECT n FROM numbers;
            INSERT INTO model_call_import VALUES ($workspace, $project, $fp, $now, 'scale-fixture');
            """;
        command.Parameters.AddWithValue("$count", daily);
        command.Parameters.AddWithValue("$workspace", project.WorkspaceId);
        command.Parameters.AddWithValue("$project", project.ProjectId);
        command.Parameters.AddWithValue("$fp", new string('a', 64));
        command.Parameters.AddWithValue("$task", task);
        command.Parameters.AddWithValue("$now", start);
        command.Parameters.AddWithValue("$day", 0);
        command.Parameters.AddWithValue("$run", 0);
        await command.ExecuteNonQueryAsync();
        command.CommandText = """
            INSERT INTO model_call (id, workspace_id, project_id, fingerprint, task_id, card, run, ordinal, happened_at_ms, current_revision)
            SELECT printf('mc_%064x', ($run - 1) * $count + n), $workspace, $project, $fp, $task,
                printf('AGT-%d', 1 + ((n - 1) % 96)), $run, n, $day + n, 1
              FROM seed;
            INSERT INTO model_call_revision (call_id, revision, received_ms, kind, model, reasoning_level, service_tier,
                prompt_tokens, fresh_input, cached_input, output, reasoning, total_tokens, price_status)
            SELECT printf('mc_%064x', ($run - 1) * $count + n), 1, $now, 'work', 'gpt-6.2-sol', 'high', NULL,
                100, 40, 60, 10, 2, 110, 'unknown-service-tier'
              FROM seed;
            """;
        for (var day = 1; day <= days; day++)
        {
            using var transaction = source.BeginTransaction();
            command.Transaction = transaction;
            command.Parameters["$day"].Value = start - (days - day + 1L) * 86_400_000;
            command.Parameters["$run"].Value = day;
            await command.ExecuteNonQueryAsync();
            transaction.Commit();
        }
    }
}
