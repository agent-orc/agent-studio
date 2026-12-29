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
    public async Task Remote_blocked_without_reason_goes_to_escalated_with_a_stated_diagnostic()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        const string baseSha = "4136f00d4136f00d4136f00d4136f00d4136f00d";
        SeedTask(TaskStates.Progress, TaskKey, "Remote blocked", "Try the requested operation.", publicKey: TaskKey);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(ProjectName, "service", CancellationToken.None);
        StartInProgress(factory, TaskKey);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"),
            CancellationToken.None);
        Assert.True(lease.Granted);

        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease!.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Blocked",
            Reason: null,
            Source: ProjectName,
            ResultSha: resultSha,
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "blocked-without-reason",
            BaseSha: baseSha,
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), CancellationToken.None);

        Assert.NotNull(completion);
        Assert.Equal(TaskStates.Escalated, completion!.TargetState);
        Assert.Contains("reported that it could not continue", completion.Message, StringComparison.OrdinalIgnoreCase);
        var folder = Path.Combine(_watchPath, TaskStates.Escalated, TaskKey);
        Assert.True(Directory.Exists(folder));
        var status = File.ReadAllText(Path.Combine(folder, "status.md"));
        Assert.Contains("agent-blocked", status);
        Assert.Contains("reported that it could not continue", status, StringComparison.OrdinalIgnoreCase);
        var decision = Assert.Single(ReviewDecisionLog.ReadAll(_workspace, ProjectName));
        Assert.Equal(ReviewDecisionKind.Escalate, decision.Kind);
        Assert.Contains("[agent-blocked]", decision.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repository_preparation_failures_hold_only_the_failed_host(bool legacyCompletion)
    {
        SeedTask(TaskStates.Ready, TaskKey, "Repository preparation failed", "Implement the task.");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 11, 18, 0, TimeSpan.Zero));
        using var factory = BuildFactory(clock: clock);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, advertisedAt: clock.GetUtcNow().UtcDateTime);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/preparation.git");

        var ct = CancellationToken.None;
        var request = new RClaim(RunnerId, ProjectName, "failing-host", 1, "remote-runner", ActiveTaskKeys: []);
        var ready = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        Task RefreshCapabilitiesAsync() => AdvertiseCodingCapabilitiesAsync(http,
            new Dictionary<string, string> { ["claude"] = "ready", ["codex"] = "ready" },
            advertisedAt: clock.GetUtcNow().UtcDateTime, ct: ct);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var claim = attempt == 1
                ? await ClaimWithSuccessfulPreflightAsync(client, request)
                : await client.ClaimAsync(request, ct);
            Assert.Equal(RClaimStatus.Claimed, claim.Status);
            var lease = claim.Lease!;
            var reason = $"Repository preparation failed (command:1:attempt-{attempt}): restore failed.";
            if (legacyCompletion)
            {
                var completion = new RRemoteComplete(claim.TaskKey!, lease.LeaseId, lease.FencingToken, RunnerId,
                    "EnvironmentFailure", Reason: reason, Source: "failing-host", AttemptId: lease.AttemptId,
                    AuthorityEpoch: lease.AuthorityEpoch, IdempotencyKey: $"prepare-completion:{attempt}");
                Assert.Equal(TaskStates.Ready, (await client.CompleteRunAsync(completion, ct))!.TargetState);
                Assert.Equal(TaskStates.Ready, (await client.CompleteRunAsync(completion, ct))!.TargetState);
            }
            else
            {
                var release = new RRelease(claim.TaskKey!, lease.LeaseId, lease.FencingToken, RunnerId, lease.AttemptId,
                    lease.AuthorityEpoch, $"prepare-release:{attempt}", Outcome: "runner-environment-preparation-failed",
                    Detail: reason);
                Assert.Equal("Released", (await client.ReleaseLeaseAsync(release, ct)).Outcome);
                Assert.Equal("Released", (await client.ReleaseLeaseAsync(release, ct)).Outcome);
            }
            Assert.True(Directory.Exists(ready));
            Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(request, ct)).Status);

            clock.Advance(TimeSpan.FromSeconds(attempt == 1 ? 59 : 299));
            await RefreshCapabilitiesAsync();
            Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(request, ct)).Status);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        clock.Advance(TimeSpan.FromDays(1));
        await RefreshCapabilitiesAsync();
        Assert.Equal(RClaimStatus.Empty, (await client.ClaimAsync(request, ct)).Status);
        var held = Assert.Single(ReadTimelineAt(ready), evt =>
            evt.GetProperty("kind").GetString() == TimelineEventKinds.CodingPreparationHeld);
        Assert.Equal("failing-host", held.GetProperty("details").GetProperty("host").GetString());
        Assert.Equal("3", held.GetProperty("details").GetProperty("attempts").GetString());

        var alternate = await client.ClaimAsync(request with { Hostname = "healthy-host" }, ct);
        Assert.Equal(RClaimStatus.Claimed, alternate.Status);
    }

    [Fact]
    public async Task Remote_claim_environment_failure_retries_twice_then_escalates_with_last_reason()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Clone failure budget", "Implement the task.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/website.git");

        for (var attempt = 1; attempt <= RemoteClaimFailureBudget.MaxAttempts; attempt++)
        {
            var request = new RClaim(
                RunnerId,
                ProjectName,
                "hetzner-test",
                4242,
                "remote-runner",
                IdempotencyKey: $"environment-claim-{attempt}");
            var claim = attempt == 1
                ? await ClaimWithSuccessfulPreflightAsync(client, request)
                : await client.ClaimAsync(request, CancellationToken.None);
            Assert.Equal(RClaimStatus.Claimed, claim.Status);

            var completion = await client.CompleteRunAsync(new RRemoteComplete(
                claim.TaskKey!,
                claim.Lease!.LeaseId,
                claim.Lease.FencingToken,
                RunnerId,
                "EnvironmentFailure",
                Reason: "clone failed: 403 agent-orc/website",
                Source: ProjectName,
                AttemptId: claim.Lease.AttemptId,
                AuthorityEpoch: claim.Lease.AuthorityEpoch,
                IdempotencyKey: $"environment-completion-{attempt}"), CancellationToken.None);
            await client.ReleaseLeaseAsync(new RRelease(
                claim.TaskKey!,
                claim.Lease.LeaseId,
                claim.Lease.FencingToken,
                RunnerId,
                claim.Lease.AttemptId,
                claim.Lease.AuthorityEpoch,
                $"environment-release-{attempt}"), CancellationToken.None);

            var expectedState = attempt < RemoteClaimFailureBudget.MaxAttempts
                ? TaskStates.Ready
                : TaskStates.Escalated;
            Assert.Equal(expectedState, completion!.TargetState);
            Assert.True(Directory.Exists(Path.Combine(_watchPath, expectedState, TaskKey)));
        }

        var escalated = Path.Combine(_watchPath, TaskStates.Escalated, TaskKey);
        var status = File.ReadAllText(Path.Combine(escalated, "status.md"));
        Assert.Contains("runner-environment-broken", status);
        Assert.Contains("3/3", status);
        Assert.Contains("clone failed: 403 agent-orc/website", status);

        var noFourthClaim = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"),
            CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, noFourthClaim.Status);
    }

    [Fact]
    public async Task Infrastructure_release_retries_immediately_then_escalates_without_grace()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Broken worktree", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var claim = attempt == 1
                ? await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
                    RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []))
                : await client.ClaimAsync(new RClaim(
                    RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []), CancellationToken.None);
            Assert.Equal(RClaimStatus.Claimed, claim.Status);
            await client.ReleaseLeaseAsync(new RRelease(
                claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
                claim.Lease.AttemptId, claim.Lease.AuthorityEpoch,
                $"release:broken-worktree:{attempt}",
                Outcome: "runner-environment-preparation-failed",
                Detail: "fatal: not a git repository"), CancellationToken.None);
            var lane = attempt == 3 ? TaskStates.Escalated : TaskStates.Ready;
            Assert.True(Directory.Exists(Path.Combine(_watchPath, lane, TaskKey)));
            var card = await http.GetFromJsonAsync<JsonElement>($"/api/tasks/{TaskKey}?project={ProjectName}");
            var info = card.GetProperty("info");
            Assert.Equal(lane, info.GetProperty("state").GetString());
            var failedClaim = info.GetProperty("remoteClaimFailure");
            Assert.Equal(attempt, failedClaim.GetProperty("attempts").GetInt32());
            Assert.Contains("fatal: not a git repository", failedClaim.GetProperty("reason").GetString());
        }

        var status = File.ReadAllText(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey, "status.md"));
        Assert.Contains("runner-environment-broken", status);
        Assert.Contains("fingerprint=", status);
        using var management = factory.CreateClient();
        management.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var visible = await management.GetFromJsonAsync<Contract.RunnerInfrastructureFailureDto[]>(
            "/api/v1/management/runner-infrastructure-failures", ApiJson);
        var failure = Assert.Single(visible!);
        Assert.Equal(3, failure.Attempts);
        Assert.Equal("host", failure.Host);
        Assert.Equal(16, failure.Fingerprint.Length);
        var next = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, next.Status);
    }

    /// <summary>
    /// AGT-4822: an invalid definition on the card's own branch is a delivery
    /// defect of the card. The first release parks it with its own cause and a
    /// continue-round recovery, and the host's environment budget stays empty.
    /// </summary>
    [Fact]
    public async Task Card_definition_invalid_release_escalates_once_as_a_card_fault_not_a_runner_environment()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Invalid definition", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        const string detail = "Card branch at 495a07522f: Repository execution definition is invalid "
            + "(.agent-studio/project.yml): stages[4] (line 254) [stage-invalid] Each stage must bind a distinct command "
            + "from its declared command list. The integration target refs/heads/develop at abc123 is invalid too.";
        await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
            claim.Lease.AttemptId, claim.Lease.AuthorityEpoch,
            "release:card-definition-invalid:1",
            Outcome: Contract.ProjectDefinitionIssueText.CardDefinitionInvalid,
            Detail: detail), CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));
        var status = File.ReadAllText(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey, "status.md"));
        Assert.Contains("card-definition-invalid", status);
        Assert.Contains("[stage-invalid]", status);
        Assert.Contains("send a continue round", status);
        Assert.DoesNotContain("runner-environment-broken", status);
        Assert.DoesNotContain("repair the runner environment", status);
        using var management = factory.CreateClient();
        management.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var visible = await management.GetFromJsonAsync<Contract.RunnerInfrastructureFailureDto[]>(
            "/api/v1/management/runner-infrastructure-failures", ApiJson);
        Assert.Empty(visible!);
    }

    /// <summary>
    /// AGT-2932 review finding: Execution Hosts lists a card escalated under a
    /// configured failure budget below the default of three.
    /// </summary>
    [Fact]
    public async Task Configured_budget_below_three_escalates_and_stays_visible_on_execution_hosts()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Broken worktree", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900, remoteClaimFailureBudget: 1);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
            claim.Lease.AttemptId, claim.Lease.AuthorityEpoch,
            "release:broken-worktree:1",
            Outcome: "runner-environment-preparation-failed",
            Detail: "fatal: not a git repository"), CancellationToken.None);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));

        using var management = factory.CreateClient();
        management.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var visible = await management.GetFromJsonAsync<Contract.RunnerInfrastructureFailureDto[]>(
            "/api/v1/management/runner-infrastructure-failures", ApiJson);
        var failure = Assert.Single(visible!);
        Assert.Equal(1, failure.Attempts);
    }

    [Fact]
    public async Task Escalated_infrastructure_failure_remains_visible_after_budget_increases()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Broken worktree", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900, remoteClaimFailureBudget: 2);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var claimRequest = new RClaim(
                RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []);
            var claim = attempt == 1
                ? await ClaimWithSuccessfulPreflightAsync(client, claimRequest)
                : await client.ClaimAsync(claimRequest, CancellationToken.None);
            Assert.Equal(RClaimStatus.Claimed, claim.Status);
            await client.ReleaseLeaseAsync(new RRelease(
                claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
                claim.Lease.AttemptId, claim.Lease.AuthorityEpoch,
                $"release:broken-worktree:{attempt}",
                Outcome: "runner-environment-preparation-failed",
                Detail: "fatal: not a git repository"), CancellationToken.None);
        }

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));
        factory.Services.GetRequiredService<IConfiguration>()["Runner:RemoteClaimFailureBudget"] = "3";

        using var management = factory.CreateClient();
        management.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var visible = await management.GetFromJsonAsync<Contract.RunnerInfrastructureFailureDto[]>(
            "/api/v1/management/runner-infrastructure-failures", ApiJson);
        var failure = Assert.Single(visible!);
        Assert.Equal(2, failure.Attempts);
        Assert.Equal("host", failure.Host);
    }

    /// <summary>
    /// AGT-2932 review finding: a typed prelaunch release must not enter the
    /// AGT-2870 lost-worker continuation even when it names a salvage ref (the
    /// runner lists the salvage it found in a failed salvage). The lost-worker
    /// release with the same salvage is the control proving the probe can see a
    /// continuation.
    /// </summary>
    [Theory]
    [InlineData("runner-salvage-failed", false)]
    [InlineData("worker-lost", true)]
    public async Task Typed_prelaunch_release_bypasses_the_lost_worker_continuation(
        string outcome, bool expectContinuation)
    {
        SeedTask(TaskStates.Ready, TaskKey, "Salvage failed before launch", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []));
        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
            claim.Lease.AttemptId, claim.Lease.AuthorityEpoch,
            $"release:{outcome}",
            Outcome: outcome,
            SalvageBranch: $"agent-studio/salvage/{RunnerId}/{TaskKey}/fence-1",
            SalvageCommitSha: "5a1a5a1a5a1a5a1a5a1a5a1a5a1a5a1a5a1a5a1a",
            Detail: "fatal: not a git repository"), CancellationToken.None);

        var ready = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        Assert.True(Directory.Exists(ready));
        var traces = string.Join('\n', Directory
            .EnumerateFiles(ready, "*", SearchOption.AllDirectories)
            .Select(File.ReadAllText));
        Assert.Equal(expectContinuation, traces.Contains(AgentStudio.Runner.LostWorkerContinuationPolicy.ContinuationReason));
        var budget = AgentStudio.Runner.RemoteClaimFailureBudget.Read(ready);
        if (expectContinuation)
            Assert.Null(budget);
        else
        {
            Assert.Equal(1, budget!.Attempts);
            Assert.Equal("runner-salvage-failed", budget.Cause);
        }
    }

    /// <summary>
    /// AGT-2932 review round 10: a lost worker had started an agent process, so
    /// its release keeps the AGT-2870 continuation and ends the chain of
    /// consecutive prelaunch failures on this plane, as it does on the Task
    /// Server. The next prelaunch failure starts again at attempt one.
    /// </summary>
    [Fact]
    public async Task Lost_worker_release_keeps_its_continuation_and_resets_the_prelaunch_failure_chain()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Lost after two broken worktrees", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");
        var claimRequest = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []);
        var ready = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);

        async Task ReleaseAsync(int attempt, string outcome, bool salvage)
        {
            var claim = attempt == 1
                ? await ClaimWithSuccessfulPreflightAsync(client, claimRequest)
                : await client.ClaimAsync(claimRequest, CancellationToken.None);
            Assert.Equal(RClaimStatus.Claimed, claim.Status);
            await client.ReleaseLeaseAsync(new RRelease(
                claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId,
                claim.Lease.AttemptId, claim.Lease.AuthorityEpoch,
                $"release:{outcome}:{attempt}",
                Outcome: outcome,
                SalvageBranch: salvage ? $"agent-studio/salvage/{RunnerId}/{TaskKey}/fence-{attempt}" : null,
                SalvageCommitSha: salvage ? "5a1a5a1a5a1a5a1a5a1a5a1a5a1a5a1a5a1a5a1a" : null,
                Detail: "fatal: not a git repository"), CancellationToken.None);
            Assert.True(Directory.Exists(ready));
        }

        await ReleaseAsync(1, "runner-environment-preparation-failed", salvage: false);
        await ReleaseAsync(2, "runner-environment-preparation-failed", salvage: false);
        Assert.Equal(2, AgentStudio.Runner.RemoteClaimFailureBudget.Read(ready)!.Attempts);

        await ReleaseAsync(3, "worker-lost", salvage: true);
        var traces = string.Join('\n', Directory
            .EnumerateFiles(ready, "*", SearchOption.AllDirectories)
            .Select(File.ReadAllText));
        Assert.Contains(AgentStudio.Runner.LostWorkerContinuationPolicy.ContinuationReason, traces);
        Assert.Null(AgentStudio.Runner.RemoteClaimFailureBudget.Read(ready));

        await ReleaseAsync(4, "runner-environment-preparation-failed", salvage: false);
        Assert.Equal(1, AgentStudio.Runner.RemoteClaimFailureBudget.Read(ready)!.Attempts);
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));
    }

    /// <summary>
    /// AGT-2932 review finding: a delayed release from an older attempt is
    /// rejected by the fence, and must leave the stop request recorded for the
    /// newer attempt of the same card deliverable on that attempt's heartbeat.
    /// </summary>
    [Fact]
    public async Task Stale_lease_release_keeps_the_stop_request_of_the_newer_attempt()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Stop survives a stale release", "Prompt.");
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var first = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []));
        Assert.Equal(RClaimStatus.Claimed, first.Status);
        var firstRelease = new RRelease(
            first.TaskKey!, first.Lease!.LeaseId, first.Lease.FencingToken, RunnerId,
            first.Lease.AttemptId, first.Lease.AuthorityEpoch,
            "release:first",
            Outcome: "runner-environment-preparation-failed",
            Detail: "fatal: not a git repository");
        Assert.Equal("Released", (await client.ReleaseLeaseAsync(firstRelease, CancellationToken.None)).Outcome);

        var second = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner", ActiveTaskKeys: []), CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, second.Status);
        Assert.NotEqual(first.Lease.AttemptId, second.Lease!.AttemptId);
        var taskKey = second.TaskKey!;
        var stops = factory.Services.GetRequiredService<AgentStudio.Runner.RemoteRunStopRequestStore>();
        var stop = stops.Record(
            taskKey, AgentStudio.Runner.RemoteRunStopReasons.User, second.Lease.AttemptId,
            "operator", second.Lease.FencingToken);

        // Posted directly: the runner client forgets a released lease locally,
        // so only a delayed or replayed request reaches the endpoint this way.
        using var staleResponse = await http.PostAsJsonAsync(
            "/api/runner/lease/release",
            firstRelease with { IdempotencyKey = "release:first-delayed" });
        Assert.Equal(HttpStatusCode.OK, staleResponse.StatusCode);
        var stale = await staleResponse.Content.ReadFromJsonAsync<RunLeaseResponse>();

        Assert.NotEqual("Released", stale!.Outcome);
        Assert.Equal(stop.CommandId, stops.Peek(taskKey)?.CommandId);
        var renew = await client.RenewLeaseAsync(new RHeartbeat(
            taskKey,
            second.Lease.LeaseId,
            second.Lease.FencingToken,
            RunnerId,
            AttemptId: second.Lease.AttemptId,
            AuthorityEpoch: second.Lease.AuthorityEpoch,
            IdempotencyKey: $"renew:{second.Lease.AttemptId}"), CancellationToken.None);
        Assert.True(renew.Granted, renew.Message);
        Assert.Equal(stop.CommandId, renew.StopRequest?.CommandId);
    }

    [Fact]
    public async Task Remote_runner_reports_clone_failure_instead_of_releasing_an_unexplained_claim()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Clone failure handoff", "Implement the task.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/website.git");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"));

        var options = RunnerOptions("unused-after-clone-failure");
        var logs = new List<string>();
        var runner = new RTaskRunner(options, client, logs.Add);
        var missingOrigin = Path.Combine(_workspace, "missing-origin.git");

        var exit = await runner.RunClaimedAsync(
            claim.TaskKey!,
            claim.Lease!,
            CancellationToken.None,
            claim.ProjectId,
            missingOrigin,
            "main",
            claim.TaskKind);

        Assert.Equal(1, exit);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));
        Assert.Contains(logs, line =>
            line.Contains("EnvironmentFailure", StringComparison.OrdinalIgnoreCase)
            || line.Contains("clone failed", StringComparison.OrdinalIgnoreCase));
        var taskJson = File.ReadAllText(Path.Combine(_watchPath, TaskStates.Ready, TaskKey, "task.json"));
        Assert.Contains("\"attempts\": 1", taskJson, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("continuation-base-missing", "refs/heads/retired")]
    [InlineData("continuation-base-moved", "refs/heads/main")]
    public async Task Remote_runner_releases_an_unavailable_review_base_with_its_typed_reason(string reason, string reference)
    {
        SeedTask(TaskStates.Ready, TaskKey, "Unavailable review base", "Prompt.");
        var origin = await SeedOriginAsync();
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/fix-round.git");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner"));
        var logs = new List<string>();
        var runner = new RTaskRunner(RunnerOptions("must-not-start"), client, logs.Add);
        var exit = await runner.RunClaimedAsync(
            claim.TaskKey!, claim.Lease!, CancellationToken.None,
            claim.ProjectId, origin, "main", claim.TaskKind,
            continuationBaseRef: reference, continuationBaseSha: new string('a', 40),
            continuationBaseReason: Contract.ContinuationBaseReasons.ReviewFixRound);
        Assert.Equal(1, exit);
        Assert.DoesNotContain(logs, line => line.Contains("remote-environment-preparation-failed", StringComparison.Ordinal));
        Assert.Contains(reason, File.ReadAllText(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey, "status.md")));
    }

    [Fact]
    public async Task Remote_runner_counts_unstartable_cli_as_pre_agent_environment_failure()
    {
        SeedTask(TaskStates.Ready, TaskKey, "CLI environment failure", "Implement the task.");
        var origin = await SeedOriginAsync();

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/cli-environment.git");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"));

        var logs = new List<string>();
        var runner = new RTaskRunner(
            RunnerOptions(Path.Combine(_workspace, "missing-cli")),
            client,
            logs.Add);

        var exit = await runner.RunClaimedAsync(
            claim.TaskKey!,
            claim.Lease!,
            CancellationToken.None,
            claim.ProjectId,
            origin,
            "main",
            claim.TaskKind);

        Assert.Equal(1, exit);
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        Assert.True(
            Directory.Exists(readyFolder),
            $"Expected Ready after CLI launch failure. Existing lanes: " +
            $"{string.Join(", ", Directory.EnumerateDirectories(_watchPath).Select(Path.GetFileName))}. " +
            $"Runner log: {string.Join(" | ", logs)}");
        var taskJson = File.ReadAllText(Path.Combine(readyFolder, "task.json"));
        Assert.Contains("\"attempts\": 1", taskJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("environment preparation failed", taskJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(logs, line =>
            line.Contains("EnvironmentFailure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Remote_done_without_fenced_result_sha_fails_closed_before_review()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote done", "Make a trivial change.", publicKey: TaskKey);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        StartInProgress(factory, TaskKey);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);

        var error = await Assert.ThrowsAsync<Runner::AgentRunner.TaskServerException>(() =>
            client.CompleteRunAsync(new RRemoteComplete(
                TaskKey,
                lease.Lease!.LeaseId,
                lease.Lease.FencingToken,
                RunnerId,
                "Done",
                Source: ProjectName,
                ExitCode: 0,
                AttemptId: lease.Lease!.AttemptId,
                AuthorityEpoch: lease.Lease.AuthorityEpoch,
                IdempotencyKey: "missing-result"), ct));

        Assert.Equal(400, error.StatusCode);
        var retainedTask = Assert.Single(Directory.GetDirectories(
            _watchPath, TaskKey, SearchOption.AllDirectories));
        Assert.NotEqual(TaskStates.AutoReview, Directory.GetParent(retainedTask)!.Name);
        Assert.False(File.Exists(ReviewSubjectStore.PathFor(retainedTask)));
    }
}
