using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Pipeline;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using AgentStudio.Operator;
using AgentStudio.TaskServer.Contracts.BatchGate;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class OperatorBatchTriageTests
{
    [Fact]
    public async Task Cached_endpoint_reads_are_byte_identical_and_do_not_read_either_store()
    {
        using var factory = BuildFactory();
        using var client = BearerClient(factory, CreateToken(factory, StudioRoles.Operator, ["alpha"]));
        var flights = SeedFlights(factory);
        MarkPush(factory);
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var ledger = factory.Services.GetRequiredService<GateRunLedger>();
        ledger.Append(LedgerRow("before-midnight"));
        Assert.NotNull(store.TryClaimFlight("alpha", flights.AlphaRunning, "fixture-owner", 10, _clock).Claim);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var json = factory.Services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;

        var firstState = await client.GetByteArrayAsync(BatchReadRoutes[0].Route);
        var firstTriage = await client.GetByteArrayAsync(BatchReadRoutes[1].Route);
        var reads = (store.EndpointReads, ledger.RowFileReads);
        Assert.True(reads.EndpointReads > 0);
        Assert.True(reads.RowFileReads > 0);
        Assert.Equal(firstState, await client.GetByteArrayAsync(BatchReadRoutes[0].Route));
        Assert.Equal(firstTriage, await client.GetByteArrayAsync(BatchReadRoutes[1].Route));
        Assert.Equal(reads, (store.EndpointReads, ledger.RowFileReads));

        var direct = pilot.RenderState("alpha", 10, false, new BatchGateReadData(store),
            day => ledger.ReadAll("alpha", day)).State;
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(direct, json), firstState);

        // A date boundary changes the daily window and an older push crosses its alert threshold.
        reads = (store.EndpointReads, ledger.RowFileReads);
        _clock = _clock.AddDays(1);
        var laterState = await client.GetByteArrayAsync(BatchReadRoutes[0].Route);
        var laterTriage = await client.GetByteArrayAsync(BatchReadRoutes[1].Route);
        Assert.Equal(reads, (store.EndpointReads, ledger.RowFileReads));
        using var before = JsonDocument.Parse(firstTriage);
        using var after = JsonDocument.Parse(laterTriage);
        Assert.True(before.RootElement.GetProperty("projects")[0].GetProperty("flights")[0]
            .GetProperty("state").GetProperty("liveFlight").GetBoolean());
        Assert.False(after.RootElement.GetProperty("projects")[0].GetProperty("flights")[0]
            .GetProperty("state").GetProperty("liveFlight").GetBoolean());
        Assert.False(before.RootElement.GetProperty("projects")[0].GetProperty("pendingPushes")[0]
            .GetProperty("overdue").GetBoolean());
        Assert.True(after.RootElement.GetProperty("projects")[0].GetProperty("pendingPushes")[0]
            .GetProperty("overdue").GetBoolean());
        direct = pilot.RenderState("alpha", 10, false, new BatchGateReadData(store),
            day => ledger.ReadAll("alpha", day)).State;
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(direct, json), laterState);

        // Triage occupies one slot in the same budget as state histories.
        for (var history = 11; history < 74; history++)
            pilot.State("alpha", history);
        reads = (store.EndpointReads, ledger.RowFileReads);
        Assert.Equal(laterTriage, await client.GetByteArrayAsync(BatchReadRoutes[1].Route));
        Assert.Equal(reads, (store.EndpointReads, ledger.RowFileReads));
        Assert.Equal(laterState, await client.GetByteArrayAsync(BatchReadRoutes[0].Route));
        Assert.True(store.EndpointReads > reads.EndpointReads);
        Assert.True(ledger.RowFileReads > reads.RowFileReads);

        for (var history = 11; history < 75; history++)
            pilot.State("alpha", history);
        reads = (store.EndpointReads, ledger.RowFileReads);
        Assert.Equal(laterTriage, await client.GetByteArrayAsync(BatchReadRoutes[1].Route));
        Assert.True(store.EndpointReads > reads.EndpointReads);
        Assert.True(ledger.RowFileReads > reads.RowFileReads);
    }

    [Theory]
    [InlineData("formed")]
    [InlineData("member-added")]
    [InlineData("member-ejected")]
    [InlineData("run-recorded")]
    [InlineData("verdict-recorded")]
    [InlineData("ledger-appended")]
    public async Task Durable_writes_rebuild_both_endpoint_entries(string write)
    {
        using var factory = BuildFactory();
        using var client = BearerClient(factory, CreateToken(factory, StudioRoles.Operator, ["alpha"]));
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var ledger = factory.Services.GetRequiredService<GateRunLedger>();
        var manifest = Manifest("alpha", ["ALPHA-1"]);
        const string runId = "fixture-run";
        var evidence = Path.Combine(_workspace, "evidence");
        var run = new BatchGateRunRecord(runId, manifest.BatchId, manifest.MembershipDigest,
            BaseSha, CandidateSha, manifest.Scope.GateProfile, manifest.Scope.GateProfileDigest,
            "fixture", 1, ["echo test"], _clock, evidence);
        if (write is "run-recorded" or "verdict-recorded" or "member-ejected")
        {
            store.CloseManifest(manifest);
            BatchGateStates.Reach(store, new BatchGateState(manifest.BatchId, manifest.MembershipDigest,
                BatchPhase.Assembled, CandidateSha, 1, _clock));
        }
        if (write == "verdict-recorded")
        {
            File.WriteAllText(evidence, "Fixture evidence.");
            store.RecordRun(run);
        }
        var state = await client.GetByteArrayAsync(BatchReadRoutes[0].Route);
        var triage = await client.GetByteArrayAsync(BatchReadRoutes[1].Route);

        switch (write)
        {
            case "formed":
                store.CloseManifest(manifest);
                break;
            case "member-added":
                store.Enqueue(new BatchGatePendingRecord("alpha-review", manifest.Members[0],
                    _workspace, null, _workspace, "strict", "code", _clock));
                break;
            case "member-ejected":
                store.RecordReplay(new BatchGateReplayRecord(manifest.BatchId, manifest.MembershipDigest,
                    "ALPHA-1", ResultSha, BaseSha, null, [], [], "unattributable", _clock));
                break;
            case "run-recorded":
                store.RecordRun(run);
                break;
            case "verdict-recorded":
                store.RecordVerdict(new BatchGateRunVerdict(runId, manifest.BatchId, manifest.MembershipDigest,
                    CandidateSha, manifest.Scope.GateProfileDigest, "pass", "Passed", evidence, _clock));
                break;
            case "ledger-appended":
                ledger.Append(LedgerRow("first-ledger-row"));
                break;
        }

        var reads = store.EndpointReads;
        var nextState = await client.GetByteArrayAsync(BatchReadRoutes[0].Route);
        Assert.NotEqual(state, nextState);
        Assert.True(store.EndpointReads > reads);
        using var body = JsonDocument.Parse(nextState);
        var root = body.RootElement;
        switch (write)
        {
            case "formed": Assert.Single(root.GetProperty("batches").EnumerateArray()); break;
            case "member-added": Assert.Single(root.GetProperty("pending").EnumerateArray()); break;
            case "member-ejected": Assert.Equal("fallback", root.GetProperty("members").GetProperty("ALPHA-1")
                .GetProperty("status").GetString()); break;
            case "run-recorded": Assert.Equal(runId, root.GetProperty("batches")[0].GetProperty("runs")[0].GetProperty("batchRunId").GetString()); break;
            case "verdict-recorded": Assert.Equal("pass", root.GetProperty("batches")[0].GetProperty("runs")[0]
                .GetProperty("outcome").GetString()); break;
            case "ledger-appended": Assert.Equal(1d, root.GetProperty("dailySummary").GetProperty("gateMinutesByType").GetProperty("batch-gate").GetDouble()); break;
        }
        reads = store.EndpointReads;
        var nextTriage = await client.GetByteArrayAsync(BatchReadRoutes[1].Route);
        Assert.True(store.EndpointReads > reads);
        if (write != "ledger-appended") Assert.NotEqual(triage, nextTriage);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Measure_batch_read_endpoints()
    {
        using var factory = BuildFactory();
        using var client = BearerClient(factory, CreateToken(factory, StudioRoles.Operator, ["alpha"]));
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var ledger = factory.Services.GetRequiredService<GateRunLedger>();
        for (var batch = 0; batch < 250; batch++)
        {
            var manifest = Manifest("alpha", [$"ALPHA-{batch}"]) with { ClosedAtUtc = _clock.AddMinutes(-batch) };
            store.CloseManifest(manifest);
            BatchGateStates.Reach(store, new BatchGateState(manifest.BatchId, manifest.MembershipDigest,
                BatchPhase.Abandoned, null, 1, _clock));
        }
        for (var row = 0; row < 2000; row++)
            ledger.Append(LedgerRow($"fixture-{row}"));

        var gateRoot = Path.Combine(_workspace, "batch-gates");
        var ledgerRoot = Path.Combine(_workspace, "gate-run-ledger");
        foreach (var root in new[] { gateRoot, ledgerRoot })
        {
            var files = new DirectoryInfo(root).GetFiles("*", SearchOption.AllDirectories);
            Console.WriteLine($"{Path.GetFileName(root)}: {files.Length} files, {files.Sum(file => file.Length)} bytes");
        }

        foreach (var (name, route) in BatchReadRoutes)
        {
            await client.GetByteArrayAsync(route);
            var samples = new List<double>();
            for (var sample = 0; sample < 11; sample++)
            {
                if (sample == 0) File.WriteAllText(Path.Combine(_workspace, $"measure-{name}-start"), "");
                var timer = Stopwatch.StartNew();
                var body = await client.GetByteArrayAsync(route);
                timer.Stop();
                if (sample == 0)
                {
                    File.WriteAllText(Path.Combine(_workspace, $"measure-{name}-end"), "");
                    Console.WriteLine($"{name}: {timer.Elapsed.TotalMilliseconds:F3} ms, {body.Length} response bytes");
                }
                samples.Add(timer.Elapsed.TotalMilliseconds);
            }
            samples.Sort();
            Console.WriteLine($"{name}: {samples[5]:F3} ms median, {samples[0]:F3} ms minimum, 11 requests");
        }
    }

    private static readonly (string Name, string Route)[] BatchReadRoutes =
    [
        ("state", "/api/projects/alpha/batch-gate/state"),
        ("triage", "/api/operator/batch-triage"),
    ];

    private GateRunLedgerRow LedgerRow(string id) => new(id, "batch-gate", "alpha", ["ALPHA-1"],
        BaseSha, "full", _clock, null, null, _clock, _clock.AddMinutes(1), "Ok",
        60_000, 0, [], null, 0, null, null, null);
}
