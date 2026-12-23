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

// clock-independent: The fixed timestamp is host report data. The server stamps its own receipt time.

public sealed partial class RemoteRunnerEndToEndTests
{
    [Fact]
    public async Task Second_runner_is_refused_while_the_lease_is_held()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Contended", "Prompt.", publicKey: TaskKey);

        using var factory = BuildFactory();
        using var httpA = factory.CreateClient();
        using var httpB = factory.CreateClient();
        using var runnerA = new RClient(httpA, "runner-a");
        using var runnerB = new RClient(httpB, "runner-b");
        var ct = CancellationToken.None;

        await runnerA.RegisterAsync("runner-a remote", "service", ct);
        await runnerB.RegisterAsync("runner-b remote", "service", ct);

        StartInProgress(factory, TaskKey);
        var a = await runnerA.AcquireLeaseAsync(
            new RAcquire(TaskKey, "runner-a", ProjectName, "host-a", 1, "claude"), ct);
        Assert.True(a.Granted);

        // §8.2C: the contender that loses the race is told the task is Held and
        // does not proceed — the split-brain guard the runner branches on.
        var b = await runnerB.AcquireLeaseAsync(
            new RAcquire(TaskKey, "runner-b", ProjectName, "host-b", 2, "claude"), ct);
        Assert.False(b.Granted);
        Assert.Equal("Held", b.Outcome);
    }

    [Theory]
    [InlineData("provider-crash", RunTriggers.RecoveryAfterCrash)]
    [InlineData("gate-failure", RunTriggers.GateFailure)]
    public async Task Daemon_claim_records_queued_recovery_trigger_without_a_cli_session(
        string savedReason, string expectedTrigger)
    {
        SeedTask(TaskStates.Ready, TaskKey, "Queued recovery", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        Assert.NotNull(mutations.SavePendingIntent(
            TaskKey, ContinueModes.Continue, "Resume the saved work.", savedReason,
            activeJobId: null, watchPath: _watchPath));

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "coding-host", 4242, "codex",
            IdempotencyKey: "queued-recovery-claim"));

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        var session = Assert.Single(File.ReadLines(Path.Combine(
                _watchPath, TaskStates.Progress, TaskKey, "logs", "session-events.jsonl"))
            .Select(line => JsonSerializer.Deserialize<SessionEvent>(line, ApiJson))
            .OfType<SessionEvent>());
        Assert.Equal("start", session.Kind);
        Assert.Equal(expectedTrigger, session.Trigger);
        Assert.Equal("pipeline", session.TriggeredBy);
        Assert.Contains(savedReason, session.TriggerReason, StringComparison.Ordinal);
        Assert.Contains($"reason={savedReason}", session.TriggerSource, StringComparison.Ordinal);
        Assert.Contains("Resume the saved work.", session.TriggerSource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Daemon_claim_only_returns_server_assigned_remote_capable_project()
    {
        SeedTask(
            TaskStates.Ready,
            TaskKey,
            "Daemon pickup",
            "Prompt.",
            cliType: "codex",
            model: "gpt-5.6-sol",
            thinkingLevel: "xhigh");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(
            http,
            RunnerId,
            options: RunnerOptions("claude", hostMaxParallelism: 20));
        await RegisterCodingRunnerAsync(client, http);

        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true });
        assignment.EnsureSuccessStatusCode();
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");
        // Since the blank-integration-branch semantics changed to "derive from
        // the checkout's origin/HEAD" (there is no checkout here), the claim
        // only carries a deterministic branch when the project declares one.
        (await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/integration-branch",
            new { branch = "develop" })).EnsureSuccessStatusCode();

        var wrongRunner = await client.ClaimAsync(new RClaim(
            "runner-other", "runner-other", "other-host", 1, "remote-runner"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, wrongRunner.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));

        var request = new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner", Telemetry: new RTelemetry(
                DateTime.UtcNow, 54, 6.4, 6, 5, 34_000_000_000, 64_000_000_000,
                0, 0, 6.2, 2.1, 12, 6),
            AvailableSlots: 20,
            ActiveSlots: 0,
            IdempotencyKey: "daemon-claim-1");
        var claim = await ClaimWithSuccessfulPreflightAsync(client, request);

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.False(string.IsNullOrWhiteSpace(claim.TaskKey));
        Assert.Equal("Daemon pickup", claim.RunSpec?.TaskTitle);
        Assert.Equal(TaskKey, claim.JobId);
        Assert.Equal(ProjectName, claim.ProjectName);
        Assert.NotNull(claim.Lease);
        Assert.Equal("PROJ-001", claim.ProjectId);
        Assert.Equal("https://github.com/agent-orc/agent-studio.git", claim.RepositoryUrl);
        Assert.Equal("develop", claim.DefaultBranch);
        Assert.Equal(TaskKinds.Task, claim.TaskKind);
        var attemptProjection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{claim.TaskKey}", ApiJson, CancellationToken.None);
        Assert.Equal(
            Contract.RepositoryIdentityContract.FromUrl(claim.RepositoryUrl),
            attemptProjection!.CurrentRunAttempt!.RepositoryId);
        Assert.Equal("Prompt.", await client.ReadTaskFileAsync(claim.TaskKey!, "prompt.md", CancellationToken.None));
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));
        var laneTimeline = File.ReadAllText(Path.Combine(
            _watchPath, TaskStates.Progress, TaskKey, "logs", "timeline.jsonl"));
        Assert.Contains($"\"runId\":\"{claim.Lease.AttemptId}\"", laneTimeline, StringComparison.Ordinal);
        Assert.Contains($"\"attemptId\":\"{claim.Lease.AttemptId}\"", laneTimeline, StringComparison.Ordinal);
        Assert.Contains($"\"fence\":\"{claim.Lease.FencingToken}\"", laneTimeline, StringComparison.Ordinal);
        Assert.Contains($"\"authorityEpoch\":\"{claim.Lease.AuthorityEpoch}\"", laneTimeline, StringComparison.Ordinal);
        Assert.Contains("\"idempotencyKey\":\"lane-claim:daemon-claim-1\"", laneTimeline, StringComparison.Ordinal);
        var sessionEvent = Assert.Single(
            File.ReadLines(Path.Combine(
                    _watchPath,
                    TaskStates.Progress,
                    TaskKey,
                    "logs",
                    "session-events.jsonl"))
                .Select(line => JsonSerializer.Deserialize<SessionEvent>(line, ApiJson))
                .OfType<SessionEvent>());
        Assert.Equal("gpt-5.6-sol", sessionEvent.Model);
        Assert.Equal("xhigh", sessionEvent.ThinkingLevel);
        Assert.Equal(RunTriggers.Initial, sessionEvent.Trigger);
        Assert.Equal($"runner {RunnerId}", sessionEvent.TriggeredBy);
        Assert.Equal("Remote runner claimed the initial task run.", sessionEvent.TriggerReason);
        Assert.Contains(claim.Lease.AttemptId, sessionEvent.TriggerSource, StringComparison.Ordinal);

        await AdvertiseCodingCapabilitiesAsync(
            http,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["claude"] = "unavailable",
            });
        var replay = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, replay.Status);
        Assert.Equal(claim.TaskKey, replay.TaskKey);
        Assert.Equal(claim.Lease.LeaseId, replay.Lease!.LeaseId);
        Assert.Equal(claim.Lease.AttemptId, replay.Lease.AttemptId);
        Assert.Equal(claim.Lease.FencingToken, replay.Lease.FencingToken);
        Assert.Equal("Daemon pickup", replay.RunSpec?.TaskTitle);

        var telemetry = await http.GetFromJsonAsync<HostTelemetryResponse>(
            $"/api/clients/{Uri.EscapeDataString(client.ClientId)}/telemetry?window=1h");
        Assert.NotNull(telemetry);
        Assert.Single(telemetry!.Points);
        Assert.Equal(6.4, telemetry.Points[0].Load1);
        Assert.Equal(6, telemetry.Points[0].ActiveSlots);
        var clients = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        var runner = Assert.Single(clients!, item => item.Id == client.ClientId);
        Assert.Equal(1, runner.RunnerActiveSlots);
        Assert.Equal(19, runner.RunnerAvailableSlots);

        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            claim.TaskKey!,
            claim.Lease.LeaseId,
            claim.Lease.FencingToken,
            RunnerId,
            "Done",
            ResultSha: resultSha,
            AttemptChainId: claim.Lease.LeaseId,
            Repository: claim.RepositoryUrl,
            AttemptId: claim.Lease.AttemptId,
            AuthorityEpoch: claim.Lease.AuthorityEpoch,
            IdempotencyKey: "daemon-claim-completion",
            BaseSha: "4136f00d4136f00d4136f00d4136f00d4136f00d",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                claim.Lease.AttemptId!,
                claim.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), CancellationToken.None);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var completedProjection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{claim.TaskKey}", ApiJson, CancellationToken.None);
        Assert.Equal(
            attemptProjection.CurrentRunAttempt.RepositoryId,
            completedProjection!.CurrentReviewSubject!.RepositoryId);
    }

    [Fact]
    public async Task Daemon_claim_replay_repairs_ready_task_to_progress_before_returning_claimed()
    {
        const string claimKey = "daemon-claim-ready-replay";
        const string repositoryUrl = "https://github.com/agent-orc/agent-studio.git";
        SeedTask(TaskStates.Ready, TaskKey, "Interrupted claim", "Prompt.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(
            http,
            RunnerId,
            options: RunnerOptions("claude", hostMaxParallelism: 20));
        await RegisterCodingRunnerAsync(client, http);

        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true });
        assignment.EnsureSuccessStatusCode();
        await AddRepositoryUrlAsync(http, repositoryUrl);

        // Reproduce the crash boundary: acquire authority is durable, but the
        // endpoint has not yet moved the card out of Ready or returned a body.
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var acquired = authority.AcquireRun(
            TaskKey,
            Contract.RepositoryIdentityContract.FromUrl(repositoryUrl)!,
            null,
            RunnerId,
            "hetzner-test",
            120,
            claimKey,
            ProjectName,
            "remote-runner",
            4242,
            client.ClientId);
        Assert.Equal(AttemptWriteStatus.Accepted, acquired.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));

        var request = new RClaim(
            RunnerId,
            ProjectName,
            "hetzner-test",
            4242,
            "remote-runner",
            AvailableSlots: 20,
            ActiveSlots: 0,
            IdempotencyKey: claimKey);
        var replay = await client.ClaimAsync(request, CancellationToken.None);

        Assert.Equal(RClaimStatus.Claimed, replay.Status);
        Assert.Equal(acquired.RunAttempt!.AttemptId, replay.Lease!.AttemptId);
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));
        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, TaskKey);
        Assert.True(Directory.Exists(progressFolder));
        using (var taskJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(progressFolder, "task.json"))))
            Assert.Equal(TaskStates.Progress, taskJson.RootElement.GetProperty("state").GetString());
        var laneTimeline = File.ReadAllText(Path.Combine(progressFolder, "logs", "timeline.jsonl"));
        Assert.Contains($"\"attemptId\":\"{acquired.RunAttempt.AttemptId}\"", laneTimeline, StringComparison.Ordinal);
        Assert.Contains($"\"idempotencyKey\":\"lane-claim:{claimKey}\"", laneTimeline, StringComparison.Ordinal);

        var contender = await client.ClaimAsync(
            request with { IdempotencyKey = "daemon-claim-ready-contender" },
            CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, contender.Status);
        var projection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{TaskKey}", ApiJson, CancellationToken.None);
        Assert.Single(projection!.RunAttempts);
    }

    [Fact]
    public async Task Codex_only_runner_leaves_claude_card_ready_until_claude_is_advertised()
    {
        SeedTask(
            TaskStates.Ready,
            "AGT-CLI-CLAUDE",
            "Claude-only card",
            "Prompt.",
            cliType: "claude");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(
            client,
            http,
            cliStatuses: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["codex"] = "ready",
            });
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var request = new RClaim(
            RunnerId,
            ProjectName,
            "hetzner-test",
            4242,
            "remote-runner",
            IdempotencyKey: "cli-capability-claude");
        var incompatible = await client.ClaimAsync(request, CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, incompatible.Status);
        Assert.Contains("cli-execution:claude", incompatible.Message);
        Assert.True(Directory.Exists(Path.Combine(
            _watchPath,
            TaskStates.Ready,
            "AGT-CLI-CLAUDE")));
        Assert.Null(factory.Services.GetRequiredService<RunLeaseService>().Peek("AGT-CLI-CLAUDE").Lease);

        await AdvertiseCodingCapabilitiesAsync(
            http,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["claude"] = "ready",
            });
        var claimed = await ClaimWithSuccessfulPreflightAsync(client, request);

        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal("AGT-CLI-CLAUDE", claimed.JobId);
    }

    [Fact]
    public async Task Mixed_runner_claims_cards_for_each_advertised_cli()
    {
        SeedTask(
            TaskStates.Ready,
            "AGT-CLI-MIXED-CLAUDE",
            "Claude card",
            "Prompt.",
            cliType: "claude",
            order: 1);
        SeedTask(
            TaskStates.Ready,
            "AGT-CLI-MIXED-CODEX",
            "Codex card",
            "Prompt.",
            cliType: "codex",
            order: 2);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var claudeBinary = await StubCli.WriteAsync(
            _workspace,
            "claude",
            "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"5b1c9f70-2f4a-4c31-9f0e-2f0c9c4a1e77\"}",
            "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"Claude fixture completed.\"}]}}",
            "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"[[TASK_DONE]]\",\"session_id\":\"5b1c9f70-2f4a-4c31-9f0e-2f0c9c4a1e77\"}");
        var runnerOptions = RunnerOptions(
            "codex",
            hostMaxParallelism: 2,
            claudeCliBin: claudeBinary);
        using var client = new RClient(
            http,
            RunnerId,
            options: runnerOptions);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claude = await ClaimWithSuccessfulPreflightAsync(
            client,
            new RClaim(
                RunnerId,
                ProjectName,
                "hetzner-test",
                4242,
                "remote-runner",
                IdempotencyKey: "cli-mixed-claude"));
        var codex = await client.ClaimAsync(
            new RClaim(
                RunnerId,
                ProjectName,
                "hetzner-test",
                4242,
                "remote-runner",
                IdempotencyKey: "cli-mixed-codex"),
            CancellationToken.None);

        Assert.Equal("claude", claude.RunSpec!.CliType);
        Assert.Equal("codex", codex.RunSpec!.CliType);
        var claimedClaudeSpec = claude.RunSpec with { ContextMode = "shared" };

        var invocation = Runner::AgentRunner.CliSelection.Resolve(
            runnerOptions,
            claimedClaudeSpec);
        Assert.Equal(claudeBinary, invocation.FileName);
        Assert.Equal("claude", invocation.CliType);

        var workerDirectory = Path.Combine(_workspace, "mixed-cli-claude-worker");
        var worktree = Path.Combine(_workspace, "mixed-cli-claude-worktree");
        var results = Path.Combine(_workspace, "mixed-cli-claude-results");
        Directory.CreateDirectory(workerDirectory);
        Directory.CreateDirectory(worktree);
        Directory.CreateDirectory(results);
        var persistedSpec = RDurableAgentProcess.BuildSpec(
            runnerOptions,
            worktree,
            "Run the claimed Claude fixture.",
            results,
            runSpec: claimedClaudeSpec,
            runId: claude.RunId);
        Assert.Equal("claude", persistedSpec.CliType);
        Assert.Equal(claudeBinary, persistedSpec.FileName);

        var carRun = await Runner::AgentRunner.CarWorkerExecution.RunAsync(
            persistedSpec,
            workerDirectory,
            (_, _) => { });
        Assert.True(
            carRun.Result.ExitCode == 0,
            $"CAR Claude fixture failed with exit {carRun.Result.ExitCode}: " +
            $"stdout={carRun.Result.StdOut}; stderr={carRun.Result.StdErr}");
        Assert.False(carRun.TimedOut);
        Assert.False(carRun.LaunchFailed);
        Assert.Contains("[[TASK_DONE]]", carRun.Result.StdOut, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unavailable_or_stale_cli_capability_leaves_card_unclaimed(bool stale)
    {
        SeedTask(
            TaskStates.Ready,
            "AGT-CLI-BLOCKED",
            "Capability-blocked card",
            "Prompt.",
            cliType: "claude");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(
            client,
            http,
            cliStatuses: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["claude"] = stale ? "ready" : "unavailable",
            },
            advertisedAt: stale ? DateTime.UtcNow.AddMinutes(-10) : null);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claim = await client.ClaimAsync(
            new RClaim(
                RunnerId,
                ProjectName,
                "hetzner-test",
                4242,
                "remote-runner",
                IdempotencyKey: $"cli-blocked-{stale}"),
            CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.Contains(stale ? "stale" : "unavailable", claim.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(Path.Combine(
            _watchPath,
            TaskStates.Ready,
            "AGT-CLI-BLOCKED")));
        Assert.Null(factory.Services.GetRequiredService<RunLeaseService>().Peek("AGT-CLI-BLOCKED").Lease);
    }

    [Fact]
    public async Task Unsupported_pinned_Claude_model_leaves_card_ready_with_visible_rejection()
    {
        const string taskKey = "AGT-MODEL-UNSUPPORTED";
        SeedTask(
            TaskStates.Ready,
            taskKey,
            "Unsupported pinned model",
            "Prompt.",
            cliType: CliTypes.Claude,
            model: "claude-opus-5-5");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(
            client,
            http,
            cliVersions: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CliTypes.Claude] = "2.1.270",
            });
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claim = await client.ClaimAsync(
            new RClaim(
                RunnerId,
                ProjectName,
                "hetzner-test",
                4242,
                "remote-runner",
                IdempotencyKey: "unsupported-claude-pin"),
            CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, taskKey)));
        Assert.Null(factory.Services.GetRequiredService<RunLeaseService>().Peek(taskKey).Lease);

        using var rejectionPublication = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await factory.Services.GetRequiredService<TaskIndexCache>()
            .WaitForCurrentMutationPublicationAsync(rejectionPublication.Token);
        using var grouped = await http.GetAsync("/api/tasks/grouped");
        grouped.EnsureSuccessStatusCode();
        using var groupedJson = JsonDocument.Parse(await grouped.Content.ReadAsStringAsync());
        var card = Assert.Single(
            groupedJson.RootElement.GetProperty("ready").EnumerateArray(),
            item => item.GetProperty("id").GetString() == taskKey);
        var rejection = card.GetProperty("executionLocation").GetProperty("lastRejection");
        Assert.Equal(ModelPinAdmissionPolicy.RejectionCode, rejection.GetProperty("code").GetString());
        Assert.Equal(
            "model unsupported by installed CLI 2.1.270 (minimum 2.1.281)",
            rejection.GetProperty("reason").GetString());
    }

    /// <summary>
    /// T0b (CAR migration plan §3 T0b / §7 AP3): the claim carries the card's
    /// execution specification, and the runner turns it into the CLI invocation.
    /// Before this, a remote run took its CLI, model and reasoning level from the
    /// host's <c>RUNNER_CLI_*</c> environment — the card's choice was honoured
    /// locally and silently dropped remotely.
    ///
    /// <para>
    /// Two cards in one claim sequence prove both halves: a claude card whose
    /// pinned rung is supported travels through verbatim, and a codex card whose
    /// rung the model does not offer is resolved server-side to a supported one
    /// instead of reaching the CLI as an invalid flag value.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Daemon_claim_carries_the_cards_execution_spec_and_the_runner_builds_its_cli_args()
    {
        SeedTask(TaskStates.Ready, "AGT-SPEC-CLAUDE", "Spec on the wire", "Prompt.",
            cliType: "claude", model: "claude-opus-4-8", thinkingLevel: "max", order: 1);
        SeedTask(TaskStates.Ready, "AGT-SPEC-CODEX", "Spec on the wire, other CLI", "Prompt.",
            cliType: "codex", model: "gpt-5.6-codex", thinkingLevel: "max", order: 2);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(
            http,
            RunnerId,
            options: RunnerOptions("claude", hostMaxParallelism: 2));
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        var claim = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner",
            IdempotencyKey: "spec-claim-claude"));

        Assert.Equal(RClaimStatus.Claimed, claim.Status);
        Assert.Equal("AGT-SPEC-CLAUDE", claim.JobId);
        Assert.NotNull(claim.RunSpec);
        Assert.Equal("claude", claim.RunSpec!.CliType);
        Assert.Equal("claude-opus-4-8", claim.RunSpec.Model);
        Assert.Equal("max", claim.RunSpec.ThinkingLevel);
        Assert.Contains("### Waiting for builds and tests", claim.RunSpec.ModeFraming);
        Assert.Contains("### Check your own diff before you deliver", claim.RunSpec.ModeFraming);
        Assert.DoesNotContain("### Waiting inside the tool script", claim.RunSpec.ModeFraming);
        Assert.DoesNotContain("repo-instructions-source", claim.RunSpec.ModeFraming);
        // Both modes resolve from live project settings, so they are always
        // stated; the runner transports them but does not yet build flags.
        Assert.False(string.IsNullOrWhiteSpace(claim.RunSpec.PermissionMode));
        Assert.False(string.IsNullOrWhiteSpace(claim.RunSpec.ContextMode));

        var claudeInvocation = Runner::AgentRunner.CliSelection.Resolve(
            RunnerOptions("claude"), claim.RunSpec);
        Assert.Equal("claude", claudeInvocation.FileName);
        Assert.Equal("claude-opus-4-8", claudeInvocation.Model);
        Assert.Equal("max", claudeInvocation.ThinkingLevel);

        // The host-capacity contract admits one slot for this fixture. Release
        // the first lease before probing the second card's independent RunSpec.
        await client.ReleaseLeaseAsync(new RRelease(
            claim.TaskKey!,
            claim.Lease!.LeaseId,
            claim.Lease.FencingToken,
            RunnerId,
            claim.Lease.AttemptId,
            claim.Lease.AuthorityEpoch,
            $"release:{claim.Lease.AttemptId}"), CancellationToken.None);

        var codexClaim = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner",
            IdempotencyKey: "spec-claim-codex"), CancellationToken.None);

        Assert.True(
            codexClaim.Status == RClaimStatus.Claimed,
            $"Expected the second card to be claimed, got {codexClaim.Status}: {codexClaim.Message}; admission={codexClaim.AdmissionReason}");
        Assert.Equal("AGT-SPEC-CODEX", codexClaim.JobId);
        Assert.Equal("codex", codexClaim.RunSpec!.CliType);
        Assert.Equal("gpt-5.6-codex", codexClaim.RunSpec.Model);
        Assert.Contains("### Waiting for builds and tests", codexClaim.RunSpec.ModeFraming);
        Assert.Contains("### Check your own diff before you deliver", codexClaim.RunSpec.ModeFraming);
        Assert.Contains("### Waiting inside the tool script", codexClaim.RunSpec.ModeFraming);
        // This model's ladder tops out at xhigh, so the max pin resolves down.
        Assert.Equal("xhigh", codexClaim.RunSpec.ThinkingLevel);

        // The card routes to the other provider-specific binary. CAR owns argv.
        var codexInvocation = Runner::AgentRunner.CliSelection.Resolve(
            RunnerOptions("claude"), codexClaim.RunSpec);
        Assert.Equal("codex", codexInvocation.FileName);
        Assert.Equal("gpt-5.6-codex", codexInvocation.Model);
        Assert.Equal("xhigh", codexInvocation.ThinkingLevel);
    }

    [Fact]
    // This exercises the production endpoint against persisted lease timestamps
    // and real host time. The class-level MachineBound trait keeps this test
    // out of the card gate; the pure boundary decisions remain covered by
    // RemoteRunRequeuePolicyTests in the deterministic gate suite.
    public async Task Remote_claim_requeues_only_after_grace_and_runner_confirms_inactive()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Restart recovery", "Prompt.");
        // Start with a grace so wide that no host can walk out of it. The endpoint
        // re-reads the value from IConfiguration on every claim, so the test can
        // narrow it later instead of racing the wall clock: with a 1s grace the
        // "inside grace" assertions below simply lost on a slow-spawn host, which
        // is what made both theory cases permanently red on Windows.
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 900);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");
        var first = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "host", 1, "remote-runner",
            ActiveTaskKeys: []));
        await client.ReleaseLeaseAsync(new RRelease(
            first.TaskKey!, first.Lease!.LeaseId, first.Lease.FencingToken, RunnerId,
            first.Lease.AttemptId, first.Lease.AuthorityEpoch,
            $"release:{first.Lease.AttemptId}"), CancellationToken.None);

        var insideGrace = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 2, "remote-runner",
            ActiveTaskKeys: []), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, insideGrace.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));

        // Narrow the grace to its minimum (the endpoint clamps to 1..900) and let
        // it elapse. From here the remaining claims turn on the runner's own
        // active-key report, not on timing.
        factory.Services.GetRequiredService<IConfiguration>()["Runner:RemoteRequeue:GraceSeconds"] = "1";
        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        var runnerStillActive = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 2, "remote-runner",
            ActiveTaskKeys: [first.TaskKey!]), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, runnerStillActive.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));

        var recovered = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "host", 2, "remote-runner",
            ActiveTaskKeys: []), CancellationToken.None);

        Assert.Equal(RClaimStatus.Claimed, recovered.Status);
        Assert.Equal(TaskKey, recovered.JobId);
        Assert.Equal(TaskKinds.Task, recovered.TaskKind);
        Assert.True(recovered.Lease!.FencingToken > first.Lease.FencingToken);
        var projection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{first.TaskKey}", ApiJson, CancellationToken.None);
        Assert.Equal(first.Lease.AttemptId, projection!.CurrentRunAttempt!.SourceAttemptId);
    }

    [Fact]
    public async Task Fallback_remote_failure_does_not_override_a_successful_project_preflight()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Push-gated pickup", "Prompt.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var clientId = await RegisterCodingRunnerAsync(client, http);

        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true });
        assignment.EnsureSuccessStatusCode();
        await AddRepositoryUrlAsync(http, "https://github.com/agent-orc/agent-studio.git");

        await client.ReportGitCapabilityAsync(clientId, new RGitCapability(
            "read-only", "push-dry-run failed (128): permission denied", DateTime.UtcNow), CancellationToken.None);

        var admitted = await ClaimWithSuccessfulPreflightAsync(client, new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"));

        Assert.True(
            admitted.Status == RClaimStatus.Claimed,
            $"Expected project-scoped admission, got {admitted.Status}: {admitted.Message}");
        Assert.Equal(TaskKey, admitted.JobId);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));
    }

    [Fact]
    public async Task Project_without_write_permission_is_refused_and_card_stays_ready()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Project delivery denied", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/read-only-project.git");

        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner");
        var offered = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, offered.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));

        const string githubReason = "Unable to determine if workflow can be created or updated due to timeout; `workflows` scope may be required";
        const string gitError = "error: failed to push some refs to 'https://github.com/o/r.git'";
        var result = Runner::AgentRunner.GitWorkspace.Failed("write probe", new Runner::AgentRunner.ProcessResult(
                1, "", $"To https://github.com/o/r.git\n ! [remote rejected] runner/x -> runner/x ({githubReason}) \n{gitError}"),
            offered.RepositoryUrl!, offered.RepositoryUrl!);
        var refused = await client.ClaimAsync(request with
        {
            ProjectPreflight = new AgentStudio.TaskServer.Contracts.RunnerWire.RunnerProjectPreflightReport(
                offered.ProjectId!, offered.RegistrationFingerprint!, false,
                result.Detail,
                DateTime.UtcNow, offered.RepositoryUrl!, offered.RepositoryUrl!),
        }, CancellationToken.None);

        Assert.Equal(RClaimStatus.PreflightFailed, refused.Status);
        Assert.Contains(githubReason, refused.Message);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));
        using (var taskJson = JsonDocument.Parse(File.ReadAllText(
                   Path.Combine(_watchPath, TaskStates.Ready, TaskKey, "task.json"))))
        {
            Assert.False(taskJson.RootElement.TryGetProperty("remoteClaimFailure", out _));
        }

        var identities = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        var host = Assert.Single(identities!, identity => identity.Id == client.ClientId);
        var failure = Assert.Single(host.RunnerProjectPreflights);
        Assert.Equal("failed", failure.Status);
        Assert.Contains(githubReason, failure.Detail);
        Assert.EndsWith(gitError, failure.Detail);
    }

    [Fact]
    public async Task A_failed_preflight_is_probed_again_at_once_after_the_hosts_credentials_change()
    {
        // 1 November 2026: a cached write-probe failure kept refusing claims after
        // the host's credentials had been repaired.
        SeedTask(TaskStates.Ready, TaskKey, "Credential repaired", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/repaired-project.git");
        // The server stamps its own receipt time; the host's report time is not read.
        var reportedAt = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner",
            RepositoryCredentialGeneration: "generation-read");

        var offered = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, offered.Status);
        var refused = await client.ClaimAsync(request with
        {
            ProjectPreflight = new AgentStudio.TaskServer.Contracts.RunnerWire.RunnerProjectPreflightReport(
                offered.ProjectId!, offered.RegistrationFingerprint!, false,
                "write probe failed (128): The requested URL returned error: 403",
                reportedAt, offered.RepositoryUrl!, offered.RepositoryUrl!),
        }, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightFailed, refused.Status);

        var unchanged = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightFailed, unchanged.Status);

        var identities = factory.Services.GetRequiredService<AgentStudio.Clients.ClientIdentityStore>();
        var firstFailure = identities.FindRunnerProjectPreflight(client.ClientId!, offered.ProjectId!);
        Assert.NotNull(firstFailure?.FirstFailedAt);

        var stillDenied = request with { RepositoryCredentialGeneration = "generation-still-denied" };
        var secondOffer = await client.ClaimAsync(stillDenied, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, secondOffer.Status);
        var refusedAgain = await client.ClaimAsync(stillDenied with
        {
            ProjectPreflight = new Contract.RunnerWire.RunnerProjectPreflightReport(
                secondOffer.ProjectId!, secondOffer.RegistrationFingerprint!, false,
                "write probe failed (1): ! [remote rejected] runner/new (permission denied)",
                reportedAt, secondOffer.RepositoryUrl!, secondOffer.RepositoryUrl!),
        }, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightFailed, refusedAgain.Status);
        var secondFailure = identities.FindRunnerProjectPreflight(client.ClientId!, offered.ProjectId!);
        Assert.Equal(firstFailure!.FirstFailedAt, secondFailure?.FirstFailedAt);
        Assert.Contains("runner/new", secondFailure!.Detail);

        var repaired = request with { RepositoryCredentialGeneration = "generation-write" };
        var reprobe = await client.ClaimAsync(repaired, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, reprobe.Status);
        var admitted = await client.ClaimAsync(repaired with
        {
            ProjectPreflight = new AgentStudio.TaskServer.Contracts.RunnerWire.RunnerProjectPreflightReport(
                reprobe.ProjectId!, reprobe.RegistrationFingerprint!, true,
                "clone/fetch URLs match registration; target branch exists; write probe succeeded",
                reportedAt, reprobe.RepositoryUrl!, reprobe.RepositoryUrl!),
        }, CancellationToken.None);

        Assert.True(
            admitted.Status == RClaimStatus.Claimed,
            $"Expected the claim after a fresh preflight, got {admitted.Status}: {admitted.Message}");
        Assert.Equal(TaskKey, admitted.JobId);
    }

    [Fact]
    public async Task Failed_project_preflight_does_not_block_another_assigned_project()
    {
        const string deliverableProjectName = "deliverable-project";
        var deliverableWatchPath = Path.Combine(_workspace, "projects", deliverableProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(deliverableWatchPath, state));
        SeedTask(TaskStates.Ready, "AGT-BLOCKED-REPO", "Blocked repository", "Prompt.");
        SeedTask(
            TaskStates.Ready,
            "DVP-001",
            "Deliverable repository",
            "Prompt.",
            watchPath: deliverableWatchPath,
            order: 2);
        using var factory = BuildFactory(
            additionalProjectName: deliverableProjectName,
            additionalWatchPath: deliverableWatchPath);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/blocked-project.git");
        await AssignRemoteAsync(http, deliverableProjectName);
        var projects = await http.GetFromJsonAsync<List<ProjectSummary>>("/api/projects");
        var deliverableProject = Assert.Single(
            projects!,
            project => string.Equals(project.DisplayName, deliverableProjectName, StringComparison.Ordinal));
        await AddRepositoryUrlAsync(
            http,
            "https://github.com/example/deliverable-project.git",
            deliverableProject.Id);

        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner");
        var blockedOffer = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, blockedOffer.Status);
        var blocked = await client.ClaimAsync(request with
        {
            ProjectPreflight = new AgentStudio.TaskServer.Contracts.RunnerWire.RunnerProjectPreflightReport(
                blockedOffer.ProjectId!, blockedOffer.RegistrationFingerprint!, false,
                "write probe failed (128): repository-specific permission denied",
                DateTime.UtcNow, blockedOffer.RepositoryUrl!, blockedOffer.RepositoryUrl!),
        }, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightFailed, blocked.Status);

        var deliverableOffer = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, deliverableOffer.Status);
        Assert.Equal(deliverableProject.Id, deliverableOffer.ProjectId);

        var admitted = await client.ClaimAsync(request with
        {
            ProjectPreflight = new AgentStudio.TaskServer.Contracts.RunnerWire.RunnerProjectPreflightReport(
                deliverableOffer.ProjectId!, deliverableOffer.RegistrationFingerprint!, true,
                "clone/fetch URLs match registration; target branch exists; write probe succeeded",
                DateTime.UtcNow, deliverableOffer.RepositoryUrl!, deliverableOffer.RepositoryUrl!),
        }, CancellationToken.None);

        Assert.True(
            admitted.Status == RClaimStatus.Claimed,
            $"Expected second project claim, got {admitted.Status}: {admitted.Message}");
        Assert.Equal(deliverableProject.Id, admitted.ProjectId);
        Assert.True(Directory.Exists(Path.Combine(
            _watchPath, TaskStates.Ready, "AGT-BLOCKED-REPO")));
    }

    /// <summary>
    /// AGT-2302 / AGT-2376: capacity is a host fact. The daemon's bootstrap
    /// value seeds the central ceiling on first contact, the ceiling then holds
    /// further claims, the slot ledger is derived from it (never "active + 1"),
    /// and an operator raise takes effect on the next poll.
    /// </summary>
    [Fact]
    public async Task Host_ceiling_admits_up_to_its_capacity_and_holds_further_claims()
    {
        SeedTask(TaskStates.Ready, "AGT-CAP-A", "First", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-CAP-B", "Second", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-CAP-C", "Third", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/writable-project.git");

        // The daemon reports RUNNER_MAX_PARALLELISM=2; the server adopts it as
        // the host's central ceiling and echoes the policy back on every poll.
        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner")
        {
            BootstrapMaxParallelism = 2,
        };
        var first = await ClaimWithSuccessfulPreflightAsync(client, request);
        Assert.Equal(RClaimStatus.Claimed, first.Status);
        Assert.Equal(2, first.DesiredMaxParallelism);
        Assert.Equal(RunnerRampStrategies.Balanced, first.RampStrategy);

        var second = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, second.Status);
        Assert.NotEqual(first.TaskKey, second.TaskKey);

        // Ceiling reached: the third poll is held, and says why.
        var held = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, held.Status);
        Assert.Equal(HostAdmissionReasons.CeilingReached, held.AdmissionReason);
        Assert.Contains("2/2", held.Message);

        // The ledger describes a capacity, not the daemon's breathing headroom.
        var clients = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        var host = Assert.Single(clients!, item => item.Id == client.ClientId);
        Assert.Equal(2, host.RunnerDesiredMaxParallelism);
        Assert.Equal(2, host.RunnerActiveSlots);
        Assert.Equal(0, host.RunnerAvailableSlots);

        // Raising the central ceiling frees a slot on the very next poll.
        var raised = await http.PutAsJsonAsync(
            $"/api/clients/{Uri.EscapeDataString(client.ClientId)}/runner-capacity",
            new { maxParallelism = 3, targetLoadPercent = 85, rampStrategy = "aggressive" });
        raised.EnsureSuccessStatusCode();

        var third = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, third.Status);
        Assert.Equal(3, third.DesiredMaxParallelism);
        Assert.Equal(RunnerRampStrategies.Aggressive, third.RampStrategy);
    }

    /// <summary>
    /// Review fix (AGT-2302 / AGT-2376): the deprecated per-project
    /// <c>maxParallelism</c> may narrow the seeded host ceiling, never raise it.
    /// Seeding a project cap of 6 onto a daemon that runs 2 would let the server
    /// hand out three times the slots the host actually has. The editing route is
    /// back because local execution still limits itself by the same value.
    /// </summary>
    [Fact]
    public async Task Project_max_parallelism_narrows_the_host_seed_but_never_raises_it()
    {
        SeedTask(TaskStates.Ready, "AGT-SEED-A", "First", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-SEED-B", "Second", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-SEED-C", "Third", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/seed-clamp.git");

        var projectCap = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/max-parallelism", new { maxParallelism = 6 });
        projectCap.EnsureSuccessStatusCode();

        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner")
        {
            BootstrapMaxParallelism = 2,
        };
        var first = await ClaimWithSuccessfulPreflightAsync(client, request);
        Assert.Equal(RClaimStatus.Claimed, first.Status);
        Assert.Equal(2, first.DesiredMaxParallelism);

        var second = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, second.Status);

        // The project asked for 6, the daemon can run 2: the third poll is held.
        var held = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, held.Status);
        Assert.Equal(HostAdmissionReasons.CeilingReached, held.AdmissionReason);

        var clients = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        Assert.Equal(2, Assert.Single(clients!, item => item.Id == client.ClientId)
            .RunnerDesiredMaxParallelism);
    }

    /// <summary>
    /// Review fix (AGT-2302 / AGT-2376): a daemon that declares no capacity of
    /// its own is not capped from a project value alone. Without a declaration
    /// the server enforces nothing - the fleet keeps behaving exactly as before.
    /// </summary>
    [Fact]
    public async Task Host_that_declares_no_capacity_is_not_capped_by_a_project_value()
    {
        SeedTask(TaskStates.Ready, "AGT-NOCAP-A", "First", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(ProjectName, "service", CancellationToken.None);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/no-declared-capacity.git");

        var projectCap = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/max-parallelism", new { maxParallelism = 6 });
        projectCap.EnsureSuccessStatusCode();

        // Posted raw: an old daemon sends neither its bootstrap value nor an
        // adopted one, and the runner client would otherwise fill both in.
        var response = await http.PostAsJsonAsync("/api/runner/claim", new
        {
            runnerId = RunnerId,
            runnerName = ProjectName,
            hostname = "host",
            pid = 1,
            backendName = "remote-runner",
            availableSlots = 1,
        });
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(
            !body.RootElement.TryGetProperty("desiredMaxParallelism", out var ceiling)
            || ceiling.ValueKind == JsonValueKind.Null,
            "A project value alone must not become a server-enforced host ceiling.");

        var clients = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        Assert.Null(Assert.Single(clients!, item => item.Id == client.ClientId)
            .RunnerDesiredMaxParallelism);
    }

    [Fact]
    public async Task Green_project_preflight_is_cached_for_the_following_card()
    {
        SeedTask(TaskStates.Ready, "AGT-PREFLIGHT-A", "First", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-PREFLIGHT-B", "Second", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-PREFLIGHT-C", "Third", "Prompt.");
        SeedTask(TaskStates.Ready, "AGT-PREFLIGHT-D", "Fourth", "Prompt.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(
            http,
            RunnerId,
            options: RunnerOptions("claude", hostMaxParallelism: 4));
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://github.com/example/writable-project.git");

        var request = new RClaim(RunnerId, ProjectName, "host", 1, "remote-runner");
        var first = await ClaimWithSuccessfulPreflightAsync(client, request);
        Assert.Equal(RClaimStatus.Claimed, first.Status);

        // One direct poll claims the following card. A PreflightRequired reply
        // here would force the daemon into an additional request roundtrip.
        var following = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, following.Status);
        Assert.NotEqual(first.TaskKey, following.TaskKey);

        var branchChange = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/integration-branch",
            new { branch = "release" });
        branchChange.EnsureSuccessStatusCode();
        var branchInvalidated = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, branchInvalidated.Status);
        Assert.Equal("release", branchInvalidated.DefaultBranch);

        var afterBranchChange = await client.ClaimAsync(request with
        {
            ProjectPreflight = new AgentStudio.TaskServer.Contracts.RunnerWire.RunnerProjectPreflightReport(
                branchInvalidated.ProjectId!, branchInvalidated.RegistrationFingerprint!, true,
                "clone/fetch URLs match registration; write probe succeeded",
                DateTime.UtcNow, branchInvalidated.RepositoryUrl!, branchInvalidated.RepositoryUrl!),
        }, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, afterBranchChange.Status);

        var registrationChange = await http.PutAsJsonAsync(
            "/api/projects/PROJ-001/urls/url-1",
            new { label = "repo", url = "https://github.com/example/re-registered-project.git" });
        registrationChange.EnsureSuccessStatusCode();
        var invalidated = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, invalidated.Status);
        Assert.Equal("https://github.com/example/re-registered-project.git", invalidated.RepositoryUrl);
    }

    [Fact]
    public async Task Daemon_claim_skips_assigned_project_without_repository_url()
    {
        SeedTask(TaskStates.Ready, TaskKey, "No remote repository", "Prompt.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);

        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true });
        assignment.EnsureSuccessStatusCode();
        // Declared so the preflight row can report the delivery target; blank
        // would mean "derive from the checkout's origin/HEAD", and this fixture
        // deliberately has no checkout.
        (await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/integration-branch",
            new { branch = "develop" })).EnsureSuccessStatusCode();

        // The registry invariant is visible in Remote Hosts before the Runner
        // ever polls. Operators do not need a failed claim to discover the
        // missing repository registration.
        var beforeClaim = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        var registeredHost = Assert.Single(beforeClaim!, identity => identity.Id == client.ClientId);
        var registryWarning = Assert.Single(registeredHost.RunnerProjectPreflights);
        Assert.Equal("failed", registryWarning.Status);
        Assert.Contains("repositoryUrl is missing", registryWarning.Detail, StringComparison.Ordinal);

        var claim = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"), CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.Null(claim.RepositoryUrl);
        Assert.Contains("not remote-capable", claim.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("repository URL is not configured", claim.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));

        var identities = await http.GetFromJsonAsync<List<ClientSummary>>("/api/clients");
        var host = Assert.Single(identities!, identity => identity.Id == client.ClientId);
        var projectFailure = Assert.Single(host.RunnerProjectPreflights);
        Assert.Equal("failed", projectFailure.Status);
        Assert.Equal("develop", projectFailure.TargetBranch);
        Assert.Contains("repository URL is not configured", projectFailure.Detail, StringComparison.OrdinalIgnoreCase);

        using var rejectionPublication = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await factory.Services.GetRequiredService<TaskIndexCache>()
            .WaitForCurrentMutationPublicationAsync(rejectionPublication.Token);
        using var grouped = await http.GetAsync("/api/tasks/grouped");
        grouped.EnsureSuccessStatusCode();
        using var groupedJson = JsonDocument.Parse(await grouped.Content.ReadAsStringAsync());
        var card = Assert.Single(groupedJson.RootElement.GetProperty("ready").EnumerateArray());
        var rejection = card.GetProperty("executionLocation").GetProperty("lastRejection");
        Assert.Equal("repository-url-missing", rejection.GetProperty("code").GetString());
        Assert.Equal(RunnerId, rejection.GetProperty("runnerId").GetString());
        Assert.Equal("project has no repositoryUrl", rejection.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Daemon_claim_records_build_profile_gate_on_every_ready_card_before_filtering()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Profile validation blocks pickup", "Prompt.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);

        (await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true })).EnsureSuccessStatusCode();
        (await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/build-profile",
            new { stack = "dotnet", buildCmds = new[] { "dotnet build" } })).EnsureSuccessStatusCode();

        var claim = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"), CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));
        using var rejectionPublication = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await factory.Services.GetRequiredService<TaskIndexCache>()
            .WaitForCurrentMutationPublicationAsync(rejectionPublication.Token);
        using var grouped = await http.GetAsync("/api/tasks/grouped");
        grouped.EnsureSuccessStatusCode();
        using var groupedJson = JsonDocument.Parse(await grouped.Content.ReadAsStringAsync());
        var card = Assert.Single(groupedJson.RootElement.GetProperty("ready").EnumerateArray());
        var rejection = card.GetProperty("executionLocation").GetProperty("lastRejection");
        Assert.Equal("build-profile-gate", rejection.GetProperty("code").GetString());
        Assert.Equal(RunnerId, rejection.GetProperty("runnerId").GetString());
        Assert.Contains(
            "not yet validated",
            rejection.GetProperty("reason").GetString(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Daemon_claim_skips_project_that_opts_out_of_remote_execution()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Machine-bound", "Prompt.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);

        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = false });
        assignment.EnsureSuccessStatusCode();

        var claim = await client.ClaimAsync(new RClaim(
            RunnerId, ProjectName, "hetzner-test", 4242, "remote-runner"), CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, claim.Status);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, TaskKey)));
    }
}
