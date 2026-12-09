extern alias Runner;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Net.Http.Json;
using System.Net;
using System.Diagnostics;
using AgentStudio.TestSupport;
using AgentStudio.Pipeline;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

// Exercise the real runner client against the monolith lease and ingestion routes.
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;
using RAcquire = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseAcquireRequest;
using RHeartbeat = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseHeartbeatRequest;
using RRelease = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseReleaseRequest;
using RClaim = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimRequest;
using RTelemetry = AgentStudio.TaskServer.Contracts.RunnerWire.HostTelemetrySample;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;
using RGitCapability = Runner::AgentRunner.RunnerGitCapabilityRequest;
using RLogIngest = AgentStudio.TaskServer.Contracts.RunnerWire.LogIngestRequest;
using RResultPushOutbox = Runner::AgentRunner.MonolithResultPushOutbox;
using RCliLine = AgentStudio.TaskServer.Contracts.RunnerWire.CliOutputLine;
using RArtifactIngest = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactIngestRequest;
using RArtifact = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerArtifactUpload;
using RArtifactIssue = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactTransferIssue;
using RArtifactReport = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactTransferReportRequest;
using RRemoteComplete = AgentStudio.TaskServer.Contracts.RunnerWire.RemoteRunCompletionRequest;
using ROptions = Runner::AgentRunner.RunnerOptions;
using RTaskRunner = Runner::AgentRunner.RemoteTaskRunner;
using RDurableAgentProcess = Runner::AgentRunner.DurableAgentProcess;
using RRemoteCompletionResponse = AgentStudio.TaskServer.Contracts.RunnerWire.RemoteRunCompletionResponse;
using RReviewDaemon = Runner::AgentRunner.RemoteReviewDaemon;
using RReviewStateStore = Runner::AgentRunner.ReviewStateStore;
using RReviewWorkspace = Runner::AgentRunner.RemoteReviewWorkspace;

namespace AgentStudio.Tests;

public sealed partial class RemoteRunnerEndToEndTests
{
    [Fact]
    public async Task Stop_resolves_public_key_and_card_id_to_the_held_remote_attempt()
    {
        const string cardKey = "AGT-3160";
        const string cardId = "remote-stop-card-slug";
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 6, 31, 0, TimeSpan.Zero));
        SeedTask(TaskStates.Progress, cardId, "Remote stop", "Prompt.", publicKey: cardKey);
        SeedTask(TaskStates.Ready, "idle-card", "Idle", "Prompt.");
        using var factory = BuildFactory(
            authorityNow: () => clock.GetUtcNow().UtcDateTime,
            leaseNow: () => clock.GetUtcNow().UtcDateTime,
            clock: clock);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        var acquired = leases.TryAcquire(new RunLeaseAcquireRequest(
            cardKey, RunnerId, "remote runner", "remote-host", 42, "codex"));
        Assert.True(acquired.Granted);
        Assert.Equal("Held", leases.Peek(cardKey).Outcome);
        Assert.NotEqual(cardKey, factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(cardKey)!.TaskKey);

        using var byKey = await http.PostAsync(
            $"/api/tasks/{cardKey}/stop?project={ProjectName}&reason=user&commandId=stop-by-key", null);
        Assert.Equal(HttpStatusCode.Accepted, byKey.StatusCode);
        var receipt = (await byKey.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("taskKey").GetString();
        Assert.Equal(cardKey, receipt);

        using var byId = await http.PostAsync(
            $"/api/tasks/{cardId}/stop?reason=user&commandId=stop-by-id", null);
        Assert.Equal(HttpStatusCode.Accepted, byId.StatusCode);
        Assert.Equal(cardKey, (await byId.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("taskKey").GetString());
        using var byIdReceipt = await http.GetAsync($"/api/tasks/{cardId}/stop/stop-by-id");
        Assert.Equal(HttpStatusCode.OK, byIdReceipt.StatusCode);

        using var renewal = await http.PostAsJsonAsync("/api/runner/lease/renew",
            new RunLeaseHeartbeatRequest(cardKey, acquired.Lease!.LeaseId,
                acquired.Lease.FencingToken, RunnerId,
                AttemptId: acquired.Lease.AttemptId,
                AuthorityEpoch: acquired.Lease.AuthorityEpoch,
                IdempotencyKey: "stop-renewal"));
        Assert.Equal(HttpStatusCode.OK, renewal.StatusCode);
        var renewed = await renewal.Content.ReadFromJsonAsync<RunLeaseResponse>();
        Assert.True(renewed!.Granted);
        Assert.Equal("stop-by-id", renewed.StopRequest?.CommandId);
        Assert.Equal(cardKey, renewed.StopRequest?.TaskKey);

        using var idle = await http.PostAsync("/api/tasks/idle-card/stop", null);
        Assert.Equal(HttpStatusCode.Conflict, idle.StatusCode);
        Assert.Contains("No running attempt", await idle.Content.ReadAsStringAsync());
        using var missing = await http.PostAsync("/api/tasks/missing-card/stop", null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("Job not found", await missing.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Stop_endpoint_settles_a_local_lease_between_pipeline_steps()
    {
        const string cardKey = "AGT-LOCAL-STOP";
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 6, 31, 0, TimeSpan.Zero));
        SeedTask(TaskStates.Progress, "local-stop-card", "Local stop", "Prompt.", publicKey: cardKey);
        using var factory = BuildFactory(
            authorityNow: () => clock.GetUtcNow().UtcDateTime,
            leaseNow: () => clock.GetUtcNow().UtcDateTime,
            clock: clock);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        var stops = factory.Services.GetRequiredService<RemoteRunStopRequestStore>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var local = new LocalRunClaimAdapter(leases,
            new RunnerIdentity("local-test", "local", "host", "backend", "token", "1"),
            NullLogger.Instance, stops);
        var acquired = local.TryAcquire(cardKey, () => { });
        Assert.True(acquired.Granted);

        using var response = await http.PostAsync(
            $"/api/tasks/{cardKey}/stop?project={ProjectName}&commandId=local-between-steps", null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(local.StopRequested(cardKey));
        local.Release(cardKey);

        Assert.Equal("Free", leases.Peek(cardKey).Outcome);
        Assert.Equal("stopped", authority.GetTaskProjection(cardKey).CurrentRunAttempt?.TerminalOutcome);
        Assert.Equal("settled", stops.GetReceipt("local-between-steps")?.TerminalReason);
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(cardKey)!;
        var feedback = new SteeringFeedbackProjection(authority, stops).Build(card);
        Assert.Contains(feedback.History,
            fact => fact.CommandId == "local-between-steps" && fact.State == "consumed");
    }
}
