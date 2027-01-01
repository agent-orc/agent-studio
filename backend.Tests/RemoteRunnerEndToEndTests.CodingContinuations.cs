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
using AgentStudio.Tasks;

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
    public async Task Red_gate_then_second_continuation_then_late_completion_keeps_second_prompt()
    {
        var clock = new FakeTimeProvider();
        var gate = new DelayedRedGate();
        SeedTask(TaskStates.AutoReview, TaskKey, "Two fix rounds", "Original prompt.",
            enteredLaneAt: clock.GetUtcNow().UtcDateTime);
        using var factory = BuildFactory(clock: clock, gateRunner: gate);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http,
            advertisedAt: clock.GetUtcNow().UtcDateTime);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var oldSha = new string('a', 40);
        var reviewFolder = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        ReviewSubjectStore.Write(reviewFolder, new ReviewSubjectRecord
        {
            TaskKey = TaskKey,
            RunAttemptId = "run-old-delivery",
            Project = ProjectName,
            Repository = "https://example.invalid/agent-studio.git",
            ResultSha = oldSha,
            AttemptChainId = "old-delivery",
            Executor = RunnerId,
            LeaseId = "old-delivery",
            FencingToken = 1,
            CompletedAtUtc = clock.GetUtcNow(),
        });
        File.WriteAllText(Path.Combine(reviewFolder, "status.md"),
            "## Summary\nDone.\n\nResult: Success\n\n## Open Items\nNone\n");
        Directory.CreateDirectory(Path.Combine(reviewFolder, "logs"));
        File.WriteAllText(Path.Combine(reviewFolder, "logs", "cli-output.log"),
            "[12:00:00.000] [stdout] [[TASK_DONE]]\n");

        var orchestrator = factory.Services.GetRequiredService<ReviewDecisionOrchestrator>();
        var gateTask = orchestrator.TickOnceAsync(_workspace, CancellationToken.None);
        var gateRequest = await gate.Started.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(oldSha, gateRequest.ExpectedSha);
        var states = factory.Services.GetRequiredService<TaskStateMachine>();
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        Assert.Equal(MoveJobStatus.Success,
            states.MoveJob(TaskKey, TaskStates.Ready, _watchPath,
                TimelineActors.Human("operator")).Status);
        Assert.NotNull(mutations.SavePendingIntent(TaskKey, ContinueModes.Continue,
            "First fix round", "operator", null, _watchPath));
        var active = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "coding-host", 4242, "codex",
            IdempotencyKey: "first-fix-claim"));
        Assert.Equal(RClaimStatus.Claimed, active.Status);
        Assert.Equal("First fix round", active.RunSpec!.FollowUp!.Prompt);
        gate.Release();
        await gateTask;
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));
        Assert.Contains(ReadTimelineAt(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)),
            item => item.GetProperty("kind").GetString() == "gate-result-superseded");

        Assert.Equal(MoveJobStatus.Success,
            states.MoveJob(TaskKey, TaskStates.Ready, _watchPath,
                TimelineActors.Human("operator")).Status);
        Assert.NotNull(mutations.SavePendingIntent(TaskKey, ContinueModes.Continue,
            "Second fix round", "operator", null, _watchPath));
        var reviewedRef = Contract.FencedGitRefs.ImmutableResult("run-old-delivery", 1, oldSha);
        // The base belongs to the queued second round, so it is younger than the
        // running lease. AGT-4472: a completion may replace only an older base.
        var activeLease = factory.Services.GetRequiredService<AttemptAuthorityService>()
            .GetRun(active.Lease!.AttemptId!)!.Lease!;
        Assert.True(AgentStudio.Runner.ContinuationBaseStore.Save(
            Path.Combine(_watchPath, TaskStates.Ready, TaskKey),
            AgentStudio.Runner.ReviewFixRoundBase.Decide(
                "rev-old-delivery", reviewedRef, oldSha, activeLease.AcquiredAt.AddSeconds(1))!));
        var newSha = new string('b', 40);
        var lateCompletion = await client.CompleteRunAsync(new RRemoteComplete(
            active.TaskKey!, active.Lease!.LeaseId, active.Lease.FencingToken,
            RunnerId, "Done", ResultSha: newSha, AttemptChainId: active.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: active.Lease.AttemptId, AuthorityEpoch: active.Lease.AuthorityEpoch,
            IdempotencyKey: "late-first-fix-completion", BaseSha: oldSha,
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                active.Lease.AttemptId!, active.Lease.FencingToken, newSha),
            ArtifactManifestDigest: new string('d', 64)), CancellationToken.None);
        Assert.Equal(TaskStates.Ready, lateCompletion!.TargetState);
        Assert.Contains("Second fix round", File.ReadAllText(Path.Combine(
            _watchPath, TaskStates.Ready, TaskKey, "pending-intent.json")));
        Assert.Equal(reviewedRef, AgentStudio.Runner.ContinuationBaseStore.Read(
            Path.Combine(_watchPath, TaskStates.Ready, TaskKey))?.Ref);
        await client.ReleaseLeaseAsync(new RRelease(
            active.TaskKey!, active.Lease.LeaseId, active.Lease.FencingToken, RunnerId,
            active.Lease.AttemptId, active.Lease.AuthorityEpoch,
            "first-fix-release"), CancellationToken.None);
        var next = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "coding-host", 4242, "codex",
            IdempotencyKey: "second-fix-claim"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, next.Status);
        Assert.Equal("Second fix round", next.RunSpec!.FollowUp!.Prompt);
        Assert.Equal(reviewedRef, next.ContinuationBaseRef);
        Assert.Equal(oldSha, next.ContinuationBaseSha);
    }

    [Theory]
    [InlineData("Stopped")]
    [InlineData("MechanicalFallback")]
    [InlineData("EnvironmentFailure")]
    public async Task Ready_completion_preserves_the_review_base_for_the_next_claim(string outcome)
    {
        SeedTask(TaskStates.Ready, TaskKey, "Fix round retry", "Prompt.");
        var resultRef = Contract.FencedGitRefs.ImmutableResult("run_reviewed", 4, new string('a', 40));
        // clock-independent: SavedAtUtc is persisted metadata, never compared with the clock.
        var record = AgentStudio.Runner.ReviewFixRoundBase.Decide(
            "rev_reviewed", resultRef, new string('a', 40), new DateTime(2026, 10, 13, 8, 0, 0, DateTimeKind.Utc))!;
        Assert.True(AgentStudio.Runner.ContinuationBaseStore.Save(
            Path.Combine(_watchPath, TaskStates.Ready, TaskKey), record));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/fix-round.git");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId, outcome,
            Source: ProjectName, AttemptId: claim.Lease.AttemptId,
            AuthorityEpoch: claim.Lease.AuthorityEpoch, IdempotencyKey: "fix-round-complete"), CancellationToken.None);
        Assert.Equal(TaskStates.Ready, completion!.TargetState);
        await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!, claim.Lease.LeaseId, claim.Lease.FencingToken, RunnerId,
            claim.Lease.AttemptId, claim.Lease.AuthorityEpoch, "fix-round-release"), CancellationToken.None);
        var next = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", IdempotencyKey: "next-fix-round"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, next.Status);
        Assert.Equal(resultRef, next.ContinuationBaseRef);
        Assert.Equal(record.CommitSha, next.ContinuationBaseSha);
    }

    [Theory]
    [InlineData("continuation-base-missing")]
    [InlineData("continuation-base-moved")]
    public async Task Unavailable_review_base_escalates_without_another_claim(string reason)
    {
        SeedTask(TaskStates.Ready, TaskKey, "Missing reviewed delivery", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/fix-round.git");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));
        await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
            claim.Lease.AttemptId, claim.Lease.AuthorityEpoch, "base-unavailable-release",
            Outcome: reason, Detail: "The reviewed ref is unavailable."), CancellationToken.None);
        var folder = Path.Combine(_watchPath, TaskStates.Escalated, TaskKey);
        Assert.True(Directory.Exists(folder));
        Assert.Contains(reason, File.ReadAllText(Path.Combine(folder, "status.md")));
        var next = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, next.Status);
    }

    [Fact]
    public async Task Remote_claim_stashes_follow_up_and_start_hash_consumes_it_into_run_history()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Remote follow-up", "Original prompt.");
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        DeliveryFailureEvidence.RecordGate(readyFolder,
            new(BuildTestGateVerdict.Fail, 1, 10, "", "red", false, false));
        var prompt = DeliveryFailureEvidence.Append(readyFolder, "Continue with the operator-approved recovery.");
        Assert.Contains(DeliveryFailureEvidence.RelativePath, prompt);
        File.WriteAllText(
            Path.Combine(readyFolder, "pending-intent.json"),
            JsonSerializer.Serialize(new PendingIntent
            {
                Prompt = prompt,
                Mode = ContinueModes.Steer,
                SavedAt = DateTime.UtcNow.AddMinutes(-1),
                SavedReason = FollowUpQueueReasons.RemoteExecution,
                Author = "human:owner",
            }));
        DeliveryFailureEvidence.RecordGate(readyFolder,
            new(BuildTestGateVerdict.Ok, 0, 10, "", "green", true, false));
        Assert.True(File.Exists(Path.Combine(readyFolder, DeliveryFailureEvidence.RelativePath)));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/follow-up.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal("Remote follow-up", claim.RunSpec?.TaskTitle);
        var evidence = await client.ReadTaskAttachmentAsync(TaskKey, "gate-failure.md", 4096, CancellationToken.None);
        Assert.Contains("red", Encoding.UTF8.GetString(evidence));
        Assert.Equal(prompt, claim.RunSpec!.FollowUp!.Prompt);
        Assert.Equal(claim.Lease!.AttemptId, claim.RunSpec.FollowUp.ClaimId);
        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, TaskKey);
        Assert.False(File.Exists(Path.Combine(progressFolder, "pending-intent.json")));
        Assert.True(File.Exists(Path.Combine(progressFolder, "pending-intent.consumed.json")));

        var renew = await client.RenewLeaseAsync(new RHeartbeat(
            claim.TaskKey!,
            claim.Lease!.LeaseId,
            claim.Lease.FencingToken,
            RunnerId,
            AttemptId: claim.Lease.AttemptId,
            AuthorityEpoch: claim.Lease.AuthorityEpoch,
            IdempotencyKey: $"worker-start:{claim.Lease.AttemptId}",
            StartedPromptSha256: claim.RunSpec.FollowUp.PromptSha256), CancellationToken.None);

        Assert.True(renew.Granted, renew.Message);
        Assert.False(File.Exists(Path.Combine(progressFolder, "pending-intent.consumed.json")));
        Assert.False(File.Exists(Path.Combine(progressFolder, DeliveryFailureEvidence.RelativePath)));
        var startedRun = Assert.Single(
            factory.Services.GetRequiredService<TaskSessionLog>()
                .ReadSessionEvents(TaskKey, _watchPath),
            row => row.RunAttemptId == claim.Lease.AttemptId);
        Assert.Equal(claim.RunSpec.FollowUp.PromptSha256, startedRun.StartedPromptSha256);
        var timeline = factory.Services.GetRequiredService<TimelineLog>().ReadAll(progressFolder);
        var delivered = Assert.Single(
            timeline,
            row => row.Kind == TimelineEventKinds.FollowUpConsumed);
        Assert.Equal(claim.Lease.AttemptId, delivered.RunId);
        Assert.Equal("steer", delivered.Details!["mode"]);
        Assert.Equal("human:owner", delivered.Details["author"]);
    }

    [Fact]
    public async Task Rejected_worker_start_hash_does_not_renew_backend_lease()
    {
        const string prompt = "Deliver the exact queued follow-up.";
        SeedTask(TaskStates.Ready, TaskKey, "Rejected start hash", "Original prompt.");
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        File.WriteAllText(Path.Combine(readyFolder, "pending-intent.json"),
            JsonSerializer.Serialize(new PendingIntent
            {
                Prompt = prompt,
                Mode = ContinueModes.Steer,
                SavedAt = DateTime.UtcNow.AddMinutes(-1),
                SavedReason = FollowUpQueueReasons.RemoteExecution,
            }));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/rejected-start.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        var lease = claim.Lease!;
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        var originalExpiry = leases.Peek(lease.TaskKey).Lease!.ExpiresAt;
        var heartbeat = new RHeartbeat(
            claim.TaskKey!, lease.LeaseId, lease.FencingToken, RunnerId,
            RequestedTtlSeconds: 600,
            AttemptId: lease.AttemptId,
            AuthorityEpoch: lease.AuthorityEpoch,
            IdempotencyKey: $"worker-start:{lease.AttemptId}",
            StartedPromptSha256: new string('0', 64));

        using var rejected = await http.PostAsJsonAsync(
            "/api/runner/lease/renew", heartbeat, ApiJson);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal(originalExpiry, leases.Peek(lease.TaskKey).Lease!.ExpiresAt);
        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, TaskKey);
        Assert.True(File.Exists(Path.Combine(progressFolder, "pending-intent.consumed.json")));

        var timelinePath = TaskPaths.TimelineLog(progressFolder);
        var originalTimeline = File.Exists(timelinePath) ? File.ReadAllText(timelinePath) : string.Empty;
        if (File.Exists(timelinePath)) File.Delete(timelinePath);
        Directory.CreateDirectory(timelinePath);
        using (var unpersistable = await http.PostAsJsonAsync(
                   "/api/runner/lease/renew", heartbeat with
                   {
                       StartedPromptSha256 = claim.RunSpec!.FollowUp!.PromptSha256,
                   }, ApiJson))
        {
            Assert.Equal(HttpStatusCode.Conflict, unpersistable.StatusCode);
        }
        Assert.Equal(originalExpiry, leases.Peek(lease.TaskKey).Lease!.ExpiresAt);
        Directory.Delete(timelinePath);
        File.WriteAllText(timelinePath, originalTimeline);

        var accepted = await client.RenewLeaseAsync(heartbeat with
        {
            StartedPromptSha256 = claim.RunSpec!.FollowUp!.PromptSha256,
        }, CancellationToken.None);
        Assert.True(accepted.Granted, accepted.Message);
        Assert.True(leases.Peek(lease.TaskKey).Lease!.ExpiresAt > originalExpiry);
        Assert.False(File.Exists(Path.Combine(progressFolder, "pending-intent.consumed.json")));
    }

    [Fact]
    public async Task Remote_claim_transition_failure_rolls_follow_up_back_for_retry()
    {
        const string prompt = "Do not lose this failed claim prompt.";
        SeedTask(TaskStates.Ready, TaskKey, "Failed remote claim", "Original prompt.");
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        File.WriteAllText(
            Path.Combine(readyFolder, "pending-intent.json"),
            JsonSerializer.Serialize(new PendingIntent
            {
                Prompt = prompt,
                Mode = ContinueModes.Continue,
                SavedAt = DateTime.UtcNow,
                SavedReason = FollowUpQueueReasons.RemoteExecution,
            }));
        // A non-directory target is the state machine's explicit, recoverable
        // lane-transition refusal. It occurs after lease acquisition and intent
        // reservation, which exercises the claim rollback boundary.
        File.WriteAllText(Path.Combine(_watchPath, TaskStates.Progress, TaskKey), "blocked");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/follow-up-rollback.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.Contains("claim move refused", claim.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(readyFolder, "pending-intent.json")));
        Assert.False(File.Exists(Path.Combine(readyFolder, "pending-intent.consumed.json")));
    }

    [Fact]
    public async Task Lost_remote_worker_before_start_restores_follow_up_for_the_next_claim()
    {
        const string prompt = "Retry after the lost worker.";
        SeedTask(TaskStates.Ready, TaskKey, "Lost remote worker", "Original prompt.");
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        File.WriteAllText(
            Path.Combine(readyFolder, "pending-intent.json"),
            JsonSerializer.Serialize(new PendingIntent
            {
                Prompt = prompt,
                Mode = ContinueModes.Continue,
                SavedAt = DateTime.UtcNow,
                SavedReason = FollowUpQueueReasons.RemoteExecution,
            }));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/follow-up-retry.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal(claim.Lease!.AttemptId, claim.RunSpec!.FollowUp!.ClaimId);

        var release = await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!,
            claim.Lease.LeaseId,
            claim.Lease.FencingToken,
            RunnerId,
            claim.Lease.AttemptId,
            claim.Lease.AuthorityEpoch,
            $"lost-before-start:{claim.Lease.AttemptId}"), CancellationToken.None);

        Assert.Equal("Released", release.Outcome);
        var task = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(TaskKey, _watchPath);
        Assert.NotNull(task);
        Assert.Equal(prompt, task!.PendingIntent!.Prompt);
        Assert.True(File.Exists(Path.Combine(task.FolderPath, "pending-intent.json")));
        Assert.False(File.Exists(Path.Combine(task.FolderPath, "pending-intent.consumed.json")));

    }
}
