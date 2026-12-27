extern alias RunnerAssembly;

using System.Net;
using System.Net.Http.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Runner = RunnerAssembly::AgentRunner;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class ModelCallLiveEndpointTests : ModelCallEndpointTestBase
{
    [Fact]
    public async Task Codex_ingress_replays_after_restart_and_accepts_only_the_recorded_claim()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 29, 6, 0, 0, TimeSpan.Zero));
        using var directory = new TempDirectory();
        var ownerToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var engineToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        string runnerToken;
        CodexCallBatch batch;
        string project;
        string query;
        long at;

        await using (var factory = new Factory(directory.Path, ownerToken, engineToken, clock))
        {
            var (claim, token, other) = await SeedLiveClaimAsync(factory.Services.GetRequiredService<TaskServerStore>());
            runnerToken = token;
            project = claim.Task!.ProjectId;
            clock.Advance(TimeSpan.FromSeconds(2));
            at = clock.GetUtcNow().ToUnixTimeMilliseconds();
            query = $"/api/v1/projects/{project}/model-calls/query?fromMs={at - 1000}&untilMs={at + 60000}";
            var launch = Manifest(claim, at);
            var first = Response(1, at + 5, 'a') with { Kind = "wait", ClassificationReason = "wait-operation" };
            var second = Response(2, at + 6, 'b');
            batch = new(1, launch, [first, second], new(at + 7, at + 6, 1, at + 1, at + 2, "interrupted"));
            using var runner = Client(factory, runnerToken);
            using var owner = Client(factory, ownerToken);
            using var anonymous = Client(factory, null);
            using var wrongRole = Client(factory, engineToken);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(Ingress, batch)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await wrongRole.PostAsJsonAsync(Ingress, batch)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await runner.PostAsJsonAsync(Ingress,
                batch with { Launch = launch with { ProjectId = other } })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await runner.PostAsJsonAsync(Ingress,
                batch with { Launch = launch with { Fence = launch.Fence + 1 } })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await runner.PostAsJsonAsync(Ingress,
                batch with { Launch = launch with { InstanceId = "old-instance" } })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await runner.PostAsJsonAsync(Ingress, batch with { Events = [second] })).StatusCode);
            Assert.Equal(0, (await owner.GetFromJsonAsync<ModelCallWindow>(query))!.Totals.Calls);
            var waitEvidence = new ModelCallWaitEvidence("log", new string('a', 64), new string('b', 64));
            var historical = new HistoricalModelCallBatch(new string('d', 64), [
                new("AGT-1", 1, 1, at + 5, 1, "wait", "gpt-6.2-sol", "high", 100, 60, 10, null,
                    first.ResponseAlias, WaitEvidence: waitEvidence),
                new("AGT-1", 1, 2, at + 5, 1, "unknown", "gpt-6.2-sol", "high", 100, 60, 10, null),
            ]);
            clock.Advance(TimeSpan.FromSeconds(1));
            var import = $"/api/v1/management/model-calls/{project}/historical-import";
            using var importer = Client(factory, await ProvisionImporterAsync(owner));
            await ImportAsync(importer, import, historical);
            var historicalRun = query + "&card=AGT-1&run=1";
            var imported = (await owner.GetFromJsonAsync<ModelCallWindow>(historicalRun))!;
            var store = factory.Services.GetRequiredService<TaskServerStore>();
            await store.MoveTaskAsync(project, claim.Task.TaskId, new MoveTaskRequest("0-backlog", RunIntent: "revoke"),
                "human:owner", default);
            using var staleWrite = await runner.PostAsJsonAsync($"/api/v1/runs/{launch.RunId}/lease/renew",
                new LeaseRenewRequest(RunnerId, InstanceId, launch.LeaseId, launch.Fence));
            Assert.Equal(HttpStatusCode.Conflict, staleWrite.StatusCode);
            var openPage = batch with { Events = [], Progress = new(at + 7, null, 0, null, null, "open") };
            await SendAsync(runner, openPage);
            Assert.Equal(new CodexCallAck(launch.StreamId, 2, at + 7, 2, 0, 0), await SendAsync(runner, batch));
            Assert.Equal(3, (await owner.GetFromJsonAsync<ModelCallWindow>(query))!.Totals.Calls);
            var afterLiveLink = (await owner.GetFromJsonAsync<ModelCallWindow>(historicalRun))!;
            Assert.Equal(imported.Totals, afterLiveLink.Totals);
            Assert.Equal(imported.Responses, afterLiveLink.Responses);

            await ImportAsync(importer, import, historical with
            {
                Calls = [historical.Calls[0] with { Ordinal = 3, Kind = "unknown", ResponseAlias = second.ResponseAlias, WaitEvidence = null }],
            });
            var conflictingUsage = first with { Sequence = 3, Output = 11 };
            var later = batch with { Events = [conflictingUsage], Progress = batch.Progress with { ObservedAtMs = at + 8 } };
            Assert.Equal(new CodexCallAck(launch.StreamId, 3, at + 8, 0, 0, 1), await SendAsync(runner, later));
            Assert.Equal("0-backlog", (await store.GetTaskAsync(project, claim.Task.TaskId, default))!.State);
        }

        await using var restarted = new Factory(directory.Path, ownerToken, engineToken, clock);
        using var restartingRunner = Client(restarted, runnerToken);
        using var reader = Client(restarted, ownerToken);
        Assert.Equal(new CodexCallAck(batch.Launch.StreamId, 3, at + 7, 0, 2, 0), await SendAsync(restartingRunner, batch));
        foreach (var observed in new[] { at + 8, at + 9 })
        {
            // An earlier outbox page and its terminal page can share an observation.
            var openReplay = batch with { Progress = new(observed, null, 0, null, null, "open") };
            Assert.Equal(2, (await SendAsync(restartingRunner, openReplay)).Duplicate);
        }
        var rows = (await reader.GetFromJsonAsync<ModelCallWindow>(
            query + $"&card=AGT-1&run={100_000 + batch.Launch.Fence}"))!.Responses;
        Assert.Equal(2, rows.Count);
        var detail = (await reader.GetFromJsonAsync<ModelCallDetail>($"/api/v1/projects/{project}/model-calls/{rows[0].Id}"))!;
        Assert.Equal("fenced-launch", detail.LinkBasis);
        Assert.Equal("unknown-service-tier", detail.PriceStatus);
        Assert.Equal(batch.Launch.RunId, detail.LiveSource?.RunId);
        Assert.Equal(HostId, detail.LiveSource?.HostId);
        Assert.Equal(3, (await reader.GetFromJsonAsync<ModelCallWindow>(query))!.Totals.Calls);
        var waits = (await reader.GetFromJsonAsync<ModelCallWindow>(query + "&waitCounts=true"))!.WaitCounts!;
        Assert.Equal(1, waits.ClassifiedWaits);
        Assert.Equal(0, waits.RepeatedWaits);
        var historicalRows = (await reader.GetFromJsonAsync<ModelCallWindow>(query + "&card=AGT-1&run=1"))!;
        Assert.Equal(3, historicalRows.Totals.Calls);
        Assert.Equal(330, historicalRows.Totals.Tokens);
        Assert.Equal(new[] { 1, 2, 3 }, historicalRows.Responses.Select(row => row.Ordinal).Order());
        var card = (await reader.GetFromJsonAsync<ModelCallWindow>(query + "&card=AGT-1"))!;
        Assert.Equal(3, card.Totals.Calls);
        Assert.Equal(card.Totals.Calls, card.Groups.Sum(group => group.Totals.Calls));
        var narrow = (await reader.GetFromJsonAsync<ModelCallWindow>(
            $"/api/v1/projects/{project}/model-calls/query?fromMs={at + 5}&untilMs={at + 6}"))!;
        Assert.Equal(3, narrow.Totals.Calls);
        var coverage = Assert.Single((await reader.GetFromJsonAsync<CodexCaptureCoverage[]>(
            $"/api/v1/projects/{project}/model-calls/coverage?fromMs={at}&untilMs={at + 60000}"))!);
        Assert.Equal(3, coverage.ThroughSequence);
        Assert.Equal(1, coverage.Quarantined);
        Assert.Equal(1, coverage.Progress.RejectedFrames);
        Assert.Equal(at + 1, coverage.Progress.GapFromMs);
        Assert.Equal(at + 6, coverage.Progress.LastSourceAtMs);
        Assert.Equal(at + 8, coverage.Progress.ObservedAtMs);
        Assert.Equal("interrupted", coverage.Progress.State);
    }

    [Fact]
    public async Task Codex_ingress_keeps_pricing_facts_and_replays_them_idempotently_after_restart()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 29, 6, 0, 0, TimeSpan.Zero));
        using var directory = new TempDirectory();
        var ownerToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var engineToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        string runnerToken, query;
        CodexCallBatch batch;
        ModelCallDetail published;
        await using (var factory = new Factory(directory.Path, ownerToken, engineToken, clock))
        {
            var (claim, token, _) = await SeedLiveClaimAsync(factory.Services.GetRequiredService<TaskServerStore>());
            runnerToken = token;
            clock.Advance(TimeSpan.FromSeconds(2));
            var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
            query = $"/api/v1/projects/{claim.Task!.ProjectId}/model-calls";
            var facts = new ModelCallPricingFacts(at + 1, new ModelCallCacheWrite(5, "30m", "disjoint"),
                new ModelCallProviderPoints(3.5m, "codex-credits"));
            var priced = Response(1, at + 5, 'f') with { ServiceTier = "standard", PricingFacts = facts };
            batch = new(1, Manifest(claim, at), [priced], new(at + 7, at + 6, 0, null, null, "open"));
            using var runner = Client(factory, runnerToken);
            using var owner = Client(factory, ownerToken);
            Assert.Equal(1, (await SendAsync(runner, batch)).Inserted);
            var row = Assert.Single((await owner.GetFromJsonAsync<ModelCallWindow>(
                $"{query}/query?fromMs={at - 1000}&untilMs={at + 60000}&card=AGT-1&run={100_000 + batch.Launch.Fence}"))!.Responses);
            query = $"{query}/{row.Id}";
            published = (await owner.GetFromJsonAsync<ModelCallDetail>(query))!;
            Assert.Equal(facts, published.PricingFacts);
            Assert.Equal("observed", published.ProviderPointsStatus);
            Assert.Equal("priced", published.PriceStatus);
            Assert.Equal("standard", published.Price!.ServiceTier);
            Assert.Equal("30m", published.Price.CacheWritePolicy);
        }

        await using var restarted = new Factory(directory.Path, ownerToken, engineToken, clock);
        using var replayRunner = Client(restarted, runnerToken);
        using var reader = Client(restarted, ownerToken);
        Assert.Equal(1, (await SendAsync(replayRunner, batch)).Duplicate);
        Assert.Equal(published, await reader.GetFromJsonAsync<ModelCallDetail>(query));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Billable_codex_capture_replays_after_a_lost_ack()
    {
        if (Environment.GetEnvironmentVariable("STUDIO_CODEX_LEDGER_BILLABLE") != "1") return;

        using var directory = new TempDirectory();
        var ownerToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        await using var factory = new Factory(Path.Combine(directory.Path, "task-server"), ownerToken,
            Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), null);
        var (claim, token, _) = await SeedLiveClaimAsync(factory.Services.GetRequiredService<TaskServerStore>());
        var localRoot = Path.Combine(directory.Path, "runner");
        var work = Path.Combine(directory.Path, "work");
        var codexHome = Path.Combine(directory.Path, "codex");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(codexHome);
        // CODEX_HOME holds stand-in sign-ins in a test host, so the operator names the real folder.
        var seed = Environment.GetEnvironmentVariable("STUDIO_CODEX_LEDGER_HOME");
        Assert.False(string.IsNullOrWhiteSpace(seed), "Set STUDIO_CODEX_LEDGER_HOME to a signed-in Codex folder.");
        File.CreateSymbolicLink(Path.Combine(codexHome, "auth.json"), Path.Combine(seed, "auth.json"));

        const string promptMarker = "LEDGER_PRIVATE_PROMPT_FIXTURE";
        const string commandMarker = "LEDGER_PRIVATE_COMMAND_FIXTURE";
        var lease = claim.Lease!;
        var spec = new Runner.DetachedJobSpec("codex", [], work,
            $"Run the shell command `printf {commandMarker}` once, then respond with hello. Request marker {promptMarker}.",
            Path.Combine(work, "results"), 90, CliType: "codex", Model: "gpt-6.2-sol", ThinkingLevel: "low",
            ContextMode: "shared", RunId: claim.Run!.RunId,
            ModelCallCapture: new(localRoot, RunnerId, HostId, claim.Task!.ProjectId, claim.Run.RunId, lease.LeaseId,
                lease.InstanceId, lease.Fence));
        var workerLog = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var result = await Runner.CarWorkerExecution.RunAsync(spec, work,
            (stream, text) => { if (stream == "system") workerLog.Enqueue(text); },
            options => options with { EnvironmentOverrides = new Dictionary<string, string> { ["CODEX_HOME"] = codexHome } },
            extraCliArguments: ["--skip-git-repo-check"], unattendedCoding: true);
        Assert.True(result.Result.ExitCode == 0, $"Codex exited {result.Result.ExitCode}. Capture diagnostics: " +
            string.Join(", ", workerLog.Where(line => line.StartsWith("model-call", StringComparison.Ordinal))));
        Assert.True(result.Result.StdOut.Contains(commandMarker, StringComparison.Ordinal),
            "Codex did not emit the probe's shell command evidence.");

        using var runnerHttp = Client(factory, token);
        using var runner = new Runner.TaskServerClient(runnerHttp, RunnerId, authToken: token, usesDurableTaskServer: true);
        var outbox = new Runner.CodexCallOutbox(localRoot);
        var stream = Assert.Single(outbox.PendingStreams(RunnerId));
        var pending = outbox.Batch(stream)!;
        Assert.NotEmpty(pending.Events);
        Assert.Equal("closed", pending.Progress.State);
        Assert.NotNull(pending.Launch.CliVersion);
        var serialized = System.Text.Json.JsonSerializer.Serialize(pending);
        Assert.DoesNotContain(promptMarker, serialized);
        Assert.DoesNotContain(commandMarker, serialized);
        foreach (var path in Directory.GetFiles(Path.Combine(localRoot, "model-call-outbox")))
        {
            var contents = System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path));
            Assert.DoesNotContain(promptMarker, contents);
            Assert.DoesNotContain(commandMarker, contents);
        }

        var query = $"/api/v1/projects/{claim.Task.ProjectId}/model-calls/query?" +
            $"fromMs={pending.Launch.StartedAtMs}&untilMs={pending.Progress.ObservedAtMs + 1}";
        using var reader = Client(factory, ownerToken);
        // The test transport drops the response after a verified server commit.
        // Give the in-process fixture time for its first SQLite schema write on a loaded host.
        using var probeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var losingConnection = new Runner.CodexCallDelivery(localRoot, RunnerId, async (id, batch, _) =>
        {
            await runner.SendCodexCallBatchAsync(id, batch, probeDeadline.Token);
            throw new HttpRequestException("Response dropped after commit.");
        }, _ => { });
        await Assert.ThrowsAsync<HttpRequestException>(() => losingConnection.FlushAsync(default));
        var committed = (await reader.GetFromJsonAsync<ModelCallWindow>(query))!.Totals;
        Assert.Equal(pending.Events.Count, committed.Calls);
        await new Runner.CodexCallDelivery(localRoot, RunnerId,
            (id, batch, _) => runner.SendCodexCallBatchAsync(id, batch, probeDeadline.Token), _ => { }).FlushAsync(default);
        Assert.Equal(committed, (await reader.GetFromJsonAsync<ModelCallWindow>(query))!.Totals);
        Assert.Empty(outbox.PendingStreams(RunnerId));
        foreach (var path in Directory.GetFiles(Path.Combine(directory.Path, "task-server"), "model-calls.sqlite*"))
        {
            var contents = System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path));
            Assert.DoesNotContain(promptMarker, contents);
            Assert.DoesNotContain(commandMarker, contents);
        }
        var evidence = Environment.GetEnvironmentVariable("JOB_RESULTS_DIR");
        if (evidence is not null)
            await File.WriteAllTextAsync(Path.Combine(evidence, "codex-live-probe.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    callsBeforeReplay = committed.Calls, callsAfterReplay = committed.Calls, committed.Tokens,
                    pending.Launch.CliVersion, pending.Progress.RejectedFrames,
                    models = pending.Events.Select(item => item.Model).Distinct(), privateMarkersExcluded = true,
                }));
    }

}

public abstract partial class ModelCallEndpointTestBase
{
    private protected const string RunnerId = "ledger-runner";
    private protected const string HostId = "ledger-host";
    private protected const string InstanceId = "ledger-host:1";
    private protected const string Ingress = "/api/v1/runners/" + RunnerId + "/model-calls/codex";

    private protected static async Task<(ClaimResponse Claim, string Token, string Other)> SeedLiveClaimAsync(TaskServerStore store)
    {
        var workspace = await store.CreateWorkspaceAsync(new CreateWorkspaceRequest("Ledger"), "test", default);
        var project = await store.CreateProjectAsync(new CreateProjectRequest(workspace.WorkspaceId, "Ledger", "AGT"), "test", default);
        var other = await store.CreateProjectAsync(new CreateProjectRequest(workspace.WorkspaceId, "Other", "OTH"), "test", default);
        var card = await store.CreateTaskAsync(project.ProjectId,
            new CreateTaskRequest("Ledger probe", State: "2-ready", TaskKey: "AGT-1"), "test", default);
        const string principalId = "runner:" + RunnerId;
        // A coding-role grant needs an owner step-up session; a bootstrap runner principal does not.
        var credential = "ledger-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        await store.EnsureBootstrapPrincipalAsync(principalId, TaskServerPrincipalKinds.Runner, credential, RunnerId, default);
        await store.RegisterRunnerAsync(RunnerId,
            new RegisterRunnerRequest(RunnerId, HostId, InstanceId, "1.0.0", TaskServerProtocol.Current,
                [ReviewCapabilities.CodingExecutor, CapabilityProtocol.CliExecution("codex"),
                    CapabilityProtocol.ProviderAuthentication("codex")]), "test", default);
        await store.UpdateHostProjectPolicyAsync(HostId, new(false, [project.ProjectId], 0), "test", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, card.CreatedAt, RunnerId, InstanceId);
        var claim = await store.ClaimAsync(new ClaimRequest(RunnerId, InstanceId), "test", default, principalId);
        Assert.True(claim.Status == "claimed", $"{claim.Status} {claim.PlacementReason}: {claim.Message}");
        return (claim, credential, other.ProjectId);
    }

    private protected static CodexCallLaunch Manifest(ClaimResponse claim, long at) =>
        new(new string('e', 64), claim.Task!.ProjectId, claim.Run!.RunId, claim.Lease!.LeaseId,
            claim.Lease.InstanceId, HostId, claim.Lease.Fence, at, "0.166.0", new string('f', 64));

    private protected static CodexCallEvent Response(int sequence, long at, char id) =>
        new(sequence, new string(id, 64), new string(id, 64), new string('c', 64), at,
            "work", "work-item", "gpt-6.2-sol", "high", 100, 60, 10, 2);

    private protected static async Task<CodexCallAck> SendAsync(HttpClient runner, CodexCallBatch batch)
    {
        using var result = await runner.PostAsJsonAsync(Ingress, batch);
        result.EnsureSuccessStatusCode();
        return (await result.Content.ReadFromJsonAsync<CodexCallAck>())!;
    }
}
