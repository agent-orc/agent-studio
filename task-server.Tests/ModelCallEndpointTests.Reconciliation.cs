using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class ModelCallReconciliationEndpointTests : ModelCallEndpointTestBase
{
    [Fact]
    public async Task Backfill_replays_without_moving_watermarks_or_counting_unproven_residuals()
    {
        using var directory = new TempDirectory();
        var key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero));
        var end = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var start = end - 30 * 86_400_000L;
        await using var factory = new Factory(directory.Path, key, Guid.NewGuid().ToString("N"), clock);
        using var owner = Client(factory, key);
        await PostAsync(owner, "/api/v1/workspaces", new CreateWorkspaceRequest("Ledger", "workspace"));
        await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("workspace", "Ledger", "AGT", "project"));
        await PostAsync(owner, "/api/v1/projects/project/tasks", new CreateTaskRequest("Coding card", TaskKey: "AGT-1"));
        using var importer = Client(factory, await ProvisionImporterAsync(owner));
        const string prefix = "/api/v1/management/model-calls/project";
        await ImportAsync(importer, prefix + "/historical-import", new(new string('f', 64), [
            new("AGT-1", 1, 1, start + 1, 1, "work", "gpt-5", null, 30, null, 7, null),
        ]));

        ModelCallBackfillFact Fact(string source, char keyChar, char? partition, string evidence, string unit, long? fresh)
            => new(source, new string(keyChar, 64), start + (keyChar - 'a') * 86_400_000L,
                fresh is null ? null : "gpt-5", partition is { } p ? new string(p, 64) : null,
                evidence, unit, fresh, fresh is null ? null : 0, fresh is null ? null : 0, fresh is null ? null : 2);
        var batch = new ModelCallBackfillBatch([
            Fact("card", 'a', 'a', "covering", "run", 30),
            Fact("session", 'b', 'a', "partial", "response", 10),
            Fact("team-member", 'c', 'b', "disjoint", "receipt", 7),
            Fact("chat", 'd', null, "unlinked", "turn", null),
            Fact("one-shot", 'e', null, "unlinked", "turn", 10),
            Fact("review", 'f', null, "unlinked", "process-span", null),
            Fact("bus", 'a', 'a', "unlinked", "receipt", 30),
            Fact("selection", 'b', null, "routing", "selection", null),
            Fact("legacy-report", 'a', null, "comparison", "report", 30),
        ]);
        var route = prefix + "/backfill";
        var unauthorized = await owner.PostAsJsonAsync(route, batch);
        Assert.Equal(HttpStatusCode.Forbidden, unauthorized.StatusCode);
        var first = await Stage(batch);
        Assert.Equal(new(batch.Facts.Count, 0, 0), first);
        var auditRoute = $"{route}?fromMs={start}&untilMs={end}";
        var before = await importer.GetStringAsync(auditRoute);
        Assert.Equal(new(0, batch.Facts.Count, 0), await Stage(batch));
        Assert.Equal(before, await importer.GetStringAsync(auditRoute));
        var audit = (await importer.GetFromJsonAsync<ModelCallBackfillAudit>(auditRoute))!;
        Assert.Contains(audit.Partitions, row => row.Comparison == "partial-residual-unpriced" && row.ResidualFresh == 20);
        Assert.Contains(audit.Partitions, row => row.Comparison == "disjoint-unpriced" && row.ResidualFresh == 7);
        Assert.Contains(audit.Sources, row => row.Source == "chat" && row.Facts == 1 && row.Fresh is null && row.Unlinked == 1);
        Assert.Equal("gpt-5", Assert.Single(audit.PriceGaps).Model);
        var cut = (await importer.GetFromJsonAsync<ModelCallBackfillAudit>($"{route}?fromMs={start + 1}&untilMs={end}"))!;
        Assert.Contains(cut.Partitions, row => row.Comparison == "window-crosses-partition" && row.ResidualFresh is null);

        using var conflict = await importer.PostAsJsonAsync(route,
            new ModelCallBackfillBatch([Fact("card", '0', null, "unlinked", "receipt", 1) with { AtMs = start },
                batch.Facts[0] with { Fresh = 31 }]));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(before, await importer.GetStringAsync(auditRoute));

        async Task<ModelCallBackfillAck> Stage(ModelCallBackfillBatch payload)
        {
            using var response = await importer.PostAsJsonAsync(route, payload);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<ModelCallBackfillAck>())!;
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Retained_backfill_inputs_replay_twice()
    {
        if (Environment.GetEnvironmentVariable("STUDIO_MODEL_CALL_BACKFILL_EVIDENCE") is not { } inputs) return;
        var start = DateTimeOffset.Parse("2026-11-04T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
        var end = DateTimeOffset.Parse("2026-12-04T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        using var directory = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(end));
        await using var factory = new Factory(directory.Path, credential, Guid.NewGuid().ToString("N"), clock);
        using var owner = Client(factory, credential);
        await PostAsync(owner, "/api/v1/workspaces", new CreateWorkspaceRequest("Ledger", "workspace"));
        await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("workspace", "Ledger", "AGT", "project"));
        using var importer = Client(factory, await ProvisionImporterAsync(owner));

        var night = JsonSerializer.Deserialize<HistoricalModelCallBatch>(await File.ReadAllTextAsync(Path.Combine(inputs, "night.json")), json)!;
        foreach (var card in night.Calls.Select(call => call.Card).Distinct())
            await PostAsync(owner, "/api/v1/projects/project/tasks", new CreateTaskRequest("Source card", TaskKey: card));
        const string prefix = "/api/v1/management/model-calls/project";
        Assert.Equal(night.Calls.Count, (await ImportAsync(importer, prefix + "/historical-import", night)).Inserted);

        var facts = File.ReadLines(Path.Combine(inputs, "source.jsonl"))
            .Select(line => JsonSerializer.Deserialize<ModelCallBackfillFact>(line, json)!).ToArray();
        Assert.NotEmpty(facts);
        string? baseline = null;
        var receipts = new List<ModelCallBackfillAck>();
        for (var pass = 0; pass < 2; pass++)
        {
            var inserted = 0;
            var replayed = 0;
            var expired = 0;
            foreach (var batch in facts.Chunk(1000))
            {
                using var posted = await importer.PostAsJsonAsync(prefix + "/backfill", new ModelCallBackfillBatch(batch));
                posted.EnsureSuccessStatusCode();
                var ack = (await posted.Content.ReadFromJsonAsync<ModelCallBackfillAck>())!;
                inserted += ack.Inserted;
                replayed += ack.Replayed;
                expired += ack.Expired;
            }
            receipts.Add(new(inserted, replayed, expired));
            var audit = await importer.GetStringAsync($"{prefix}/backfill?fromMs={start}&untilMs={end}");
            if (baseline is not null) Assert.Equal(baseline, audit);
            baseline = audit;
        }
        Assert.Equal(new(facts.Length, 0, 0), receipts[0]);
        Assert.Equal(new(0, facts.Length, 0), receipts[1]);
        var destination = Environment.GetEnvironmentVariable("JOB_RESULTS_DIR") ?? inputs;
        await File.WriteAllTextAsync(Path.Combine(destination, "backfill-replay.json"), JsonSerializer.Serialize(new
        {
            inventory = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(inputs, "inventory.json"))).RootElement,
            receipts,
            unchanged = true,
            audit = JsonDocument.Parse(baseline!).RootElement,
        }, new JsonSerializerOptions(json) { WriteIndented = true }));
    }

    [Fact]
    public async Task Cross_day_alias_keeps_one_archive_owner_after_each_side_expires()
    {
        using var directory = new TempDirectory();
        var key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 23, 59, 59, TimeSpan.Zero));
        var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
        const long dayMs = 86_400_000;
        var day = at / dayMs * dayMs;
        await using var factory = new Factory(directory.Path, key, Guid.NewGuid().ToString("N"), clock);
        var tasks = factory.Services.GetRequiredService<TaskServerStore>();
        var (claim, runnerToken, _) = await SeedLiveClaimAsync(tasks);
        using var runner = Client(factory, runnerToken);
        using var owner = Client(factory, key);
        using var importer = Client(factory, await ProvisionImporterAsync(owner));
        var project = await tasks.RequireProjectAsync(claim.Task!.ProjectId, default);
        var launch = Manifest(claim, at);
        var response = Response(1, at + 1_000, 'a');
        var live = new CodexCallBatch(1, launch, [response],
            new(at + 1_001, response.HappenedAtMs, 0, null, null, "closed"));
        var history = new HistoricalModelCallBatch(new string('f', 64), [
            new("AGT-1", 1, 1, at, 1, "work", "gpt-6.2-sol", null, 100, 60, 10, null, ResponseAlias: response.ResponseAlias),
        ]);
        clock.Advance(TimeSpan.FromSeconds(2));
        await ImportAsync(importer, $"/api/v1/management/model-calls/{project.ProjectId}/historical-import", history);
        Assert.Equal(1, (await SendAsync(runner, live)).Inserted);

        var store = factory.Services.GetRequiredService<ModelCallStore>();
        clock.Advance(TimeSpan.FromDays(180));
        await store.ExpireAsync(180, default);
        Assert.Empty((await store.ReadArchiveAsync(project, day, default)).Buckets);
        clock.Advance(TimeSpan.FromDays(1));
        await store.ExpireAsync(180, default);
        var archive = await store.ReadArchiveAsync(project, day + dayMs, default);
        Assert.Equal(1, Assert.Single(archive.Buckets).Totals.Responses);
        Assert.Equal("closed", Assert.Single(archive.Coverage).Granularity);
        Assert.Equal(0, (await store.IngestCodexAsync(new(project, claim.Task.TaskId, "AGT-1",
            HostId, RunnerId, at, at + 10_000), live, default)).Inserted);
        Assert.Equal(1, Assert.Single((await store.ReadArchiveAsync(project, day + dayMs, default)).Buckets).Totals.Responses);
    }

    [Fact]
    public async Task A_sealed_stream_checkpoints_the_prefix_of_a_mixed_age_replay()
    {
        using var directory = new TempDirectory();
        var key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 23, 59, 59, TimeSpan.Zero));
        var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
        await using var factory = new Factory(directory.Path, key, Guid.NewGuid().ToString("N"), clock);
        var tasks = factory.Services.GetRequiredService<TaskServerStore>();
        var (claim, _, _) = await SeedLiveClaimAsync(tasks);
        var project = await tasks.RequireProjectAsync(claim.Task!.ProjectId, default);
        var authority = new CodexCallAuthority(project, claim.Task.TaskId, "AGT-1", HostId, RunnerId, at, null);
        var store = factory.Services.GetRequiredService<ModelCallStore>();
        var batch = new CodexCallBatch(1, Manifest(claim, at), [Response(1, at, 'a')],
            new(at, at, 0, null, null, "open"));
        Assert.Equal(1, (await store.IngestCodexAsync(authority, batch, default)).ThroughSequence);
        clock.Advance(TimeSpan.FromDays(180) + TimeSpan.FromSeconds(2));
        await store.ExpireAsync(180, default);
        var mixed = batch with
        {
            Events = [Response(2, at + 1_000, 'b')],
            Progress = new(at + 1_001, at + 1_000, 0, null, null, "closed"),
        };
        var accepted = await store.IngestCodexAsync(authority, mixed, default);
        Assert.Equal(2, accepted.ThroughSequence);
        Assert.Equal(1, accepted.Inserted);
        Assert.Equal(1, (await store.IngestCodexAsync(authority, mixed, default)).Duplicate);
    }

    [Fact]
    public async Task Folded_details_cannot_replay_and_price_repair_has_a_stable_audit_trail()
    {
        using var directory = new TempDirectory();
        var key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var day = at / 86_400_000 * 86_400_000;
        await using var factory = new Factory(directory.Path, key, Guid.NewGuid().ToString("N"), clock);
        using var owner = Client(factory, key);
        await PostAsync(owner, "/api/v1/workspaces", new CreateWorkspaceRequest("Ledger", "workspace"));
        await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("workspace", "Ledger", "AGT", "project"));
        await PostAsync(owner, "/api/v1/projects/project/tasks", new CreateTaskRequest("Coding card", TaskKey: "AGT-1"));
        using var importer = Client(factory, await ProvisionImporterAsync(owner));
        const string management = "/api/v1/management/model-calls/project";
        const string read = "/api/v1/projects/project/model-calls";
        var batch = new HistoricalModelCallBatch(new string('f', 64), [
            new("AGT-1", 1, 1, at, 1, "work", "gpt-5", null, 30, 10, 7, null, ResponseAlias: new string('b', 64)),
        ]);
        await ImportAsync(importer, management + "/historical-import", batch);
        var detailRoute = $"{read}/query?fromMs={at}&untilMs={at + 1}&card=AGT-1&run=1";
        var before = await owner.GetFromJsonAsync<ModelCallWindow>(detailRoute);
        var id = Assert.Single(before!.Responses).Id;

        clock.Advance(TimeSpan.FromDays(180));
        var store = factory.Services.GetRequiredService<ModelCallStore>();
        Assert.False(await store.ExpireAsync(180, default));
        clock.Advance(TimeSpan.FromDays(1));
        await store.ExpireAsync(180, default);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{read}/{id}")).StatusCode);
        Assert.Equal(1, (await ImportAsync(importer, management + "/historical-import", batch)).Expired);
        Assert.Equal(0, (await owner.GetFromJsonAsync<ModelCallWindow>(detailRoute))!.Totals.Calls);
        var archiveRoute = $"{read}/archive?dayMs={day}";
        var archive = (await owner.GetFromJsonAsync<ModelCallArchive>(archiveRoute))!;
        var bucket = Assert.Single(archive.Buckets);
        Assert.Equal(1, bucket.Totals.Responses);
        Assert.Equal(37, bucket.Totals.UnpricedTokens);
        Assert.Null(bucket.Totals.ListUsd);

        var correction = new ModelCallRollupPriceRepair(bucket.Bucket, new string('c', 64), "dated-catalog-v2",
            0, 37, 0, 1, 0, 500);
        const string repairRoute = management + "/archive/repair-price";
        using var first = await importer.PostAsJsonAsync(repairRoute, correction);
        first.EnsureSuccessStatusCode();
        using var replay = await importer.PostAsJsonAsync(repairRoute, correction);
        replay.EnsureSuccessStatusCode();
        using var stale = await importer.PostAsJsonAsync(repairRoute, correction with { RepairId = new string('d', 64) });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        await store.ExpireAsync(180, default);
        archive = (await owner.GetFromJsonAsync<ModelCallArchive>(archiveRoute))!;
        Assert.Equal(0.0000005m, Assert.Single(archive.Buckets).Totals.ListUsd);
        Assert.Equal(500, Assert.Single(archive.PriceRepairs).UsdNanos);
        Assert.Equal(37, Assert.Single(archive.PriceRepairs).PreviousUnpricedTokens);

        var tasks = factory.Services.GetRequiredService<TaskServerStore>();
        await store.EraseProjectAsync(await tasks.RequireProjectAsync("project", default), new(at + 1), default);
        archive = (await owner.GetFromJsonAsync<ModelCallArchive>(archiveRoute))!;
        Assert.Empty(archive.Buckets);
        Assert.Empty(archive.PriceRepairs);
    }
}
