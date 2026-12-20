using System.Net;
using System.Net.Http.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class ModelCallOneShotEndpointTests : ModelCallEndpointTestBase
{
    [Fact]
    public async Task One_shot_creation_links_only_after_registration_and_counts_responses_once()
    {
        using var directory = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N");
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        await using var factory = new Factory(directory.Path, credential, Guid.NewGuid().ToString("N"), clock);
        using var owner = Client(factory, credential);
        await PostAsync(owner, "/api/v1/workspaces", new CreateWorkspaceRequest("Ledger", "ledger-workspace"));
        await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("ledger-workspace", "Ledger", "AGT", "project-a"));
        var store = factory.Services.GetRequiredService<TaskServerStore>();
        var runnerCredential = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        await store.EnsureBootstrapPrincipalAsync("runner-principal", TaskServerPrincipalKinds.Runner,
            runnerCredential, "runner-a", default);
        using var runner = Client(factory, runnerCredential);
        const string usagePath = "/api/v1/one-shot-jobs/usage";
        await store.RegisterRunnerAsync("runner-a", new RegisterRunnerRequest("runner", "host-a",
            "instance-a", "1.0.0", TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]), "fixture", default);
        const string model = "claude-sonnet-4-5";
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest("runner-a", "instance-a",
            CapabilityProtocol.CurrentSchemaVersion, now.UtcDateTime, 300, 1,
            [new(CapabilityProtocol.ModelAcceptance("claude", model), "model-acceptance", "ready",
                CredentialGeneration: "login-1", CredentialObservedAt: now.UtcDateTime, ProbeSequence: 1)]),
            "fixture", default);
        var creation = Guid.NewGuid().ToString("N");
        var failedCreation = Guid.NewGuid().ToString("N");
        var observed = new OneShotResponseUsage(new string('a', 64), model, 1000, 0, 0, 100, ServiceTier: "standard");
        var at = now.ToUnixTimeMilliseconds();
        var window = $"fromMs={at}&untilMs={at + 1}";
        const string reads = "/api/v1/projects/project-a/model-calls";

        async Task<OneShotLedgerDelivery> Run(string step, string? correlation, OneShotResponseUsage[] responses, bool success)
        {
            var request = new OneShotJobRequest("claude", model, "Private card prompt.", "low", 30, 4096,
                Ledger: new(step, "project-a", null, correlation, "auto-tag.md", "one-shot-tags", Actor: "initiator"));
            using var submission = await owner.PostAsJsonAsync("/api/v1/one-shot-jobs", request);
            submission.EnsureSuccessStatusCode();
            var job = (await submission.Content.ReadFromJsonAsync<OneShotJobDto>())!;
            using var claimed = await runner.PostAsJsonAsync("/api/v1/one-shot-jobs/claim",
                new OneShotJobClaimRequest("runner-a", "instance-a"));
            claimed.EnsureSuccessStatusCode();
            var claim = await claimed.Content.ReadFromJsonAsync<OneShotJobWork>();
            Assert.NotNull(claim);
            Assert.True(claim.CaptureUsage);
            Assert.Null(claim.Request.Ledger);
            Assert.Equal(job.JobId, claim.JobId);
            var turn = new OneShotJobUsage(1000, 100, 0, 0, model);
            using var completed = await runner.PostAsJsonAsync("/api/v1/one-shot-jobs/complete",
                new OneShotJobCompletion("runner-a", "instance-a", claim.JobId, claim.ClaimToken,
                    success, success ? "done" : null, null, turn));
            completed.EnsureSuccessStatusCode();
            Assert.True(await completed.Content.ReadFromJsonAsync<bool>());
            return new("runner-a", "instance-a", claim.JobId, claim.ClaimToken, at,
                success ? "completed" : "failed", true, new(1000, 1000, 0, 0, 100, null, model), responses);
        }

        async Task<string> Upload(OneShotLedgerDelivery receipt)
        {
            using var response = await runner.PostAsJsonAsync(usagePath, receipt);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<OneShotLedgerAck>())!.Disposition;
        }

        var preCreate = await Run("auto-tag", creation, [observed], false);
        using var wrongInstance = await runner.PostAsJsonAsync(usagePath, preCreate with { InstanceId = "other-instance" });
        Assert.Equal(HttpStatusCode.Forbidden, wrongInstance.StatusCode);
        using var wrongPrincipal = await owner.PostAsJsonAsync(usagePath, preCreate);
        Assert.Equal(HttpStatusCode.Forbidden, wrongPrincipal.StatusCode);
        Assert.Equal("committed", await Upload(preCreate));
        Assert.Equal("replayed", await Upload(preCreate));
        Assert.Equal("quarantined", await Upload(preCreate with { Outcome = "completed" }));
        var retry = await Run("auto-tag", creation, [observed with { Alias = new string('b', 64) }], true);
        Assert.Equal("committed", await Upload(retry));
        Assert.Equal("committed", await Upload(await Run("auto-tag", failedCreation,
            [observed with { Alias = new string('c', 64) }], true)));
        Assert.Equal("committed", await Upload(await Run("periodic-tag-maintenance", null, [], true)));
        var repeatedMessage = await Run("summary-generation", null, [observed, observed with
        {
            Alias = new string('b', 64), Output = 99,
        }], true);
        Assert.Equal("committed", await Upload(repeatedMessage));

        using var failed = await owner.PostAsJsonAsync("/api/v1/projects/project-a/tasks",
            new CreateTaskRequest("") { CreationCorrelationId = failedCreation });
        Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);

        var before = (await owner.GetFromJsonAsync<ModelCallWindow>($"{reads}/query?{window}"))!;
        Assert.Equal(3, before.Totals.Calls);
        Assert.Equal("PROJECT-SHARED", Assert.Single(before.Groups).Key);

        using var created = await owner.PostAsJsonAsync("/api/v1/studio/tasks",
            new StudioCreateTaskRequest("project-a", "Created card") { CreationCorrelationId = creation });
        created.EnsureSuccessStatusCode();
        var task = (await created.Content.ReadFromJsonAsync<TaskDto>())!;
        using var collision = await owner.PostAsJsonAsync("/api/v1/projects/project-a/tasks",
            new CreateTaskRequest("Tried to relink") { CreationCorrelationId = creation });
        Assert.Equal(HttpStatusCode.Conflict, collision.StatusCode);

        var linked = (await owner.GetFromJsonAsync<ModelCallWindow>($"{reads}/query?{window}&card={task.TaskKey}"))!;
        Assert.Equal(2, linked.Totals.Calls);
        Assert.Equal(new ModelCallOneShotCoverage(2, 0), linked.OneShotCoverage);
        Assert.Equal(2, linked.Totals.PricedCalls);
        Assert.True(linked.Totals.ListUsd > 0);
        var group = Assert.Single(linked.Groups);
        var rows = (await owner.GetFromJsonAsync<ModelCallWindow>(
            $"{reads}/query?{window}&card={task.TaskKey}&run={group.Key}"))!.Responses;
        var detail = (await owner.GetFromJsonAsync<ModelCallDetail>($"{reads}/{rows[0].Id}"))!;
        Assert.Equal(task.TaskId, detail.TaskId);
        Assert.Equal("creation-correlation", detail.LinkBasis);
        Assert.Equal("host-a", detail.OneShotSource!.HostId);
        Assert.Equal("initiator", detail.OneShotSource.Actor);
        Assert.StartsWith("launch-hmac-v1:", detail.OneShotSource.PromptHash);
        Assert.Equal("unknown", detail.ProviderPointsStatus);

        var coverage = (await owner.GetFromJsonAsync<OneShotCoverageRow[]>($"{reads}/one-shot-usage?{window}"))!;
        Assert.Equal(5, coverage.Length);
        Assert.Equal(2, coverage.Count(row => row.TaskId == task.TaskId));
        Assert.Null(Assert.Single(coverage, row => row.Source.CreationId == failedCreation).TaskId);
        var maintenance = Assert.Single(coverage, row => row.Source.Step == "periodic-tag-maintenance");
        Assert.Null(maintenance.TaskId);
        Assert.Equal("turn", maintenance.Granularity);
        Assert.Equal(0, maintenance.ObservedResponses);
        Assert.Equal(1, Assert.Single(coverage, row => row.Source.JobId == preCreate.JobId).Quarantined);
        var duplicate = Assert.Single(coverage, row => row.Source.JobId == repeatedMessage.JobId);
        Assert.Equal(0, duplicate.ObservedResponses);
        Assert.Equal(1, duplicate.Quarantined);
    }
}
