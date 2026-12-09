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

// The standalone runner's wire types, aliased so its re-declared WireModels
// (RunLeaseAcquireRequest, LogIngestRequest, ArtifactIngestRequest, ...) never
// collide with the backend's own same-named server records, which this test
// project imports globally. The whole point of the test is that these two
// independently-declared shapes are wire-compatible.
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;
using RAcquire = Runner::AgentRunner.RunLeaseAcquireRequest;
using RHeartbeat = Runner::AgentRunner.RunLeaseHeartbeatRequest;
using RRelease = Runner::AgentRunner.RunLeaseReleaseRequest;
using RClaim = Runner::AgentRunner.RunnerClaimRequest;
using RTelemetry = Runner::AgentRunner.HostTelemetrySample;
using RClaimStatus = Runner::AgentRunner.RunnerClaimStatus;
using RGitCapability = Runner::AgentRunner.RunnerGitCapabilityRequest;
using RLogIngest = Runner::AgentRunner.LogIngestRequest;
using RResultPushOutbox = Runner::AgentRunner.MonolithResultPushOutbox;
using RCliLine = Runner::AgentRunner.CliOutputLine;
using RArtifactIngest = Runner::AgentRunner.ArtifactIngestRequest;
using RArtifact = Runner::AgentRunner.RunnerArtifactUpload;
using RArtifactIssue = Runner::AgentRunner.ArtifactTransferIssue;
using RArtifactReport = Runner::AgentRunner.ArtifactTransferReportRequest;
using RRemoteComplete = Runner::AgentRunner.RemoteRunCompletionRequest;
using ROptions = Runner::AgentRunner.RunnerOptions;
using RTaskRunner = Runner::AgentRunner.RemoteTaskRunner;
using RDurableAgentProcess = Runner::AgentRunner.DurableAgentProcess;
using RRemoteCompletionResponse = Runner::AgentRunner.RemoteRunCompletionResponse;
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
