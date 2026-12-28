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
    public async Task Runner_drives_one_task_end_to_end_through_the_server_api()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote runner smoke",
            "Do the remote thing and stop.", publicKey: TaskKey);
        Assert.True(TaskJsonFile.UpdateField(
            Path.Combine(_watchPath, TaskStates.Progress, TaskKey),
            "requiresIntegration", false, NullLogger.Instance));
        Directory.CreateDirectory(Path.Combine(_watchPath, "docs", "concepts"));
        File.WriteAllText(
            Path.Combine(_watchPath, "docs", "concepts", "remote-runner.md"),
            "# Remote runner\n");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;

        // 0a. Register the runner identity. The server's X-Client-Id boundary
        //     rejects every write from an unregistered id with 401, so the runner
        //     adopts the server-assigned id before it touches the lease.
        var clientId = await client.RegisterAsync("agent-runner-01 remote", "service", ct);
        Assert.False(string.IsNullOrWhiteSpace(clientId));
        Assert.Equal(clientId, client.ClientId);

        // 0b. Prompt fetch. The runner reads prompt.md over the API (code itself
        //     arrives via git origin, out of scope for an in-process test).
        var prompt = await client.ReadTaskFileAsync(TaskKey, "prompt.md", ct);
        Assert.Equal("Do the remote thing and stop.", prompt);

        // 1. Acquire the fenced lease → this runner may proceed, with a token.
        StartInProgress(factory, TaskKey);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "claude"), ct);
        Assert.True(lease.Granted, $"lease not granted: {lease.Outcome} {lease.Message}");
        Assert.NotNull(lease.Lease);
        Assert.True(lease.Lease!.FencingToken > 0);
        var leaseId = lease.Lease.LeaseId;
        var token = lease.Lease.FencingToken;
        var noveltyMarker = new Contract.ProtocolNoveltyTelemetry(
            "codex",
            "0.7.0",
            "future.frame",
            1,
            1,
            new string('a', 64)).ToMarker();

        // 2. Heartbeat renews the lease with the fencing token.
        var renew = await client.RenewLeaseAsync(new RHeartbeat(
            TaskKey, leaseId, token, RunnerId, null,
            lease.Lease.AttemptId, lease.Lease.AuthorityEpoch, "e2e-renew-1"), ct);
        Assert.True(renew.Granted, $"renew not granted: {renew.Outcome} {renew.Message}");

        // 3. Ship CLI output — appended to the task's durable logs/cli-output.log.
        var logResp = await client.IngestLogsAsync(new RLogIngest(TaskKey,
        [
            new RCliLine(DateTime.UtcNow, "stdout", "remote runner: starting task"),
            new RCliLine(DateTime.UtcNow, "stdout", "● Read docs/concepts/remote-runner.md"),
            new RCliLine(DateTime.UtcNow, "system", noveltyMarker),
            new RCliLine(DateTime.UtcNow, "stdout", "remote runner: [[TASK_DONE]]"),
        ],
            RunnerId: lease.Lease.RunnerId,
            LeaseId: leaseId,
            FencingToken: token,
            AttemptId: lease.Lease.AttemptId,
            Fence: token,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "e2e-logs-1"), ct);
        Assert.NotNull(logResp);
        Assert.Equal(4, logResp!.Appended);

        // 4. Upload evidence — decoded under the task's results/ folder.
        var content = Convert.ToBase64String(Encoding.UTF8.GetBytes("evidence bytes"));
        var artResp = await client.UploadArtifactsAsync(new RArtifactIngest(TaskKey,
        [
            new RArtifact("runner-evidence--real.txt", content),
        ],
            RunnerId: lease.Lease.RunnerId,
            LeaseId: leaseId,
            FencingToken: token,
            AttemptId: lease.Lease.AttemptId,
            Fence: token,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "e2e-artifacts-1"), ct);
        Assert.NotNull(artResp);
        Assert.Equal(1, artResp!.Uploaded);
        Assert.Contains("results/runner-evidence--real.txt", artResp.Files);

        // 5. Reconcile out-of-band: the card re-enters the local board. AGT-2820
        //    retired the runner-side client for this endpoint - a delivered run
        //    without a terminal sentinel now completes as a delivery bound for
        //    review instead - so the transport is exercised directly here, where
        //    operator chat and external agents still use it.
        var completionResponse = await http.PostAsJsonAsync(
            $"/api/tasks/{TaskKey}/external-completion",
            new ExternalCompletionRequest
            {
                Summary = "Ran on the remote runner; evidence uploaded.",
                Deliverables =
                [
                    new ExternalDeliverable
                    {
                        Path = "results/runner-evidence--real.txt",
                        Note = "runner evidence",
                    },
                ],
                Source = ProjectName,
            },
            ct);
        completionResponse.EnsureSuccessStatusCode();
        var completion = await completionResponse.Content
            .ReadFromJsonAsync<ExternalCompletionResponse>(ct);
        Assert.NotNull(completion);
        Assert.Equal(TaskStates.HumanReview, completion!.TargetState);

        // 6. Release the lease so the slot is free for the next run.
        var release = await client.ReleaseLeaseAsync(new RRelease(
            TaskKey, leaseId, token, RunnerId, lease.Lease.AttemptId, lease.Lease.AuthorityEpoch, "e2e-release-1"), ct);
        Assert.Equal("Released", release.Outcome);

        // The board now shows the finished card in 5-human-review, carrying the
        // runner's shipped logs and uploaded evidence — RM-5 acceptance, proven
        // against the real API rather than asserted from the diff.
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)));
        var moved = Path.Combine(_watchPath, TaskStates.HumanReview, TaskKey);
        Assert.True(Directory.Exists(moved), "card did not move to 5-human-review");

        var cliLog = File.ReadAllText(Path.Combine(moved, "logs", "cli-output.log"));
        Assert.Contains("remote runner: starting task", cliLog);
        Assert.Contains("[[TASK_DONE]]", cliLog);
        var protocolDiagnostic = Assert.Single(
            RunnerEventSource.ReadRecords(new TaskInfo { Id = TaskKey, FolderPath = moved }),
            recorded => recorded.Code == "cli-frame-unknown");
        Assert.Equal("diagnostic", protocolDiagnostic.Kind);
        Assert.Equal("codex", protocolDiagnostic.Cli);
        Assert.Equal("warning", protocolDiagnostic.Severity);
        Assert.Contains("future.frame", protocolDiagnostic.Message, StringComparison.Ordinal);

        using var agentReadState = JsonDocument.Parse(File.ReadAllText(WikiAgentReadStore.StatePathFor(
            Path.Combine(_watchPath, "docs"), "concepts/remote-runner.md")));
        var agentReads = agentReadState.RootElement;
        using var movedTask = JsonDocument.Parse(File.ReadAllText(Path.Combine(moved, "task.json")));
        var displayTaskKey = movedTask.RootElement.GetProperty("key").GetString();
        Assert.Equal(1, agentReads.GetProperty("total").GetInt32());
        Assert.Equal(displayTaskKey, agentReads.GetProperty("recent")[0].GetProperty("taskKey").GetString());

        var evidence = File.ReadAllText(Path.Combine(moved, "results", "runner-evidence--real.txt"));
        Assert.Equal("evidence bytes", evidence);

        var status = File.ReadAllText(Path.Combine(moved, "status.md"));
        Assert.Contains(ProjectName, status);
    }

    [Fact]
    public async Task Health_probe_reports_reachable_against_the_live_server()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);

        // The connectivity preflight hits the server's open /healthz route. A live
        // server returns a null reason (reachable); the runbook's readiness check
        // (agent-host --health-check) and the run preflight both branch on this.
        var reason = await client.ProbeHealthAsync(CancellationToken.None);

        Assert.Null(reason);
    }

    [Fact]
    public async Task Recognized_remote_task_done_uses_regular_runner_completion_not_external_completion()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        SeedTask(TaskStates.Progress, TaskKey, "Remote done", "Make a trivial change.", publicKey: TaskKey);
        File.Delete(Path.Combine(_watchPath, TaskStates.Progress, TaskKey, "status.md"));

        ReviewRepositoryCompatibilityFixture.Write(_watchPath, "futureCompletionField");
        var summaryOneShot = new StubSummaryOneShot(false, true);
        var writer = new ControllableAtomicJsonFileWriter();
        using var factory = BuildFactory(writer: writer, summaryOneShot: summaryOneShot);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);

        StartInProgress(factory, TaskKey);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);
        var commandCounts = new Contract.StatusCommandSummary(20, 4, 5);

        var loggedAt = DateTime.UtcNow;
        await client.IngestLogsAsync(new RLogIngest(TaskKey,
        [
            new RCliLine(loggedAt, "stdout", "Implemented and verified."),
            new RCliLine(loggedAt, "stdout", "[[TASK_DONE]]"),
            new RCliLine(loggedAt, "system",
                new Contract.StatusCommandRunSummary(lease.Lease!.AttemptId!, commandCounts).ToLogLine()),
        ],
            RunnerId: lease.Lease!.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-done-logs"), ct);

        var upload = new RArtifactIngest(TaskKey,
        [
            new RArtifact(
                "deliverables.md",
                Convert.ToBase64String(Encoding.UTF8.GetBytes("# Remote deliverables\n"))),
            new RArtifact(
                "nested/proof.txt",
                Convert.ToBase64String(Encoding.UTF8.GetBytes("remote proof"))),
        ],
            RunnerId: lease.Lease.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-done-artifacts",
            FinalizeResult: true,
            ResultSha: resultSha);
        var artifactUpload = await client.UploadArtifactsAsync(upload, ct);
        Assert.NotNull(artifactUpload);
        Assert.Equal(2, artifactUpload!.Uploaded);
        Assert.True(artifactUpload.ResultDocumentGenerated, artifactUpload.ResultDocumentStatus);
        Assert.Equal("generated", artifactUpload.ResultDocumentStatus);
        Assert.Equal(2, summaryOneShot.Calls);
        Assert.Equal(
            ["results/deliverables.md", "results/nested/proof.txt"],
            artifactUpload.Files);
        var activeFolder = Assert.Single(Directory.GetDirectories(
            _watchPath, TaskKey, SearchOption.AllDirectories));
        var progressStatus = File.ReadAllText(Path.Combine(activeFolder, "status.md"));
        Assert.Contains("Done and verified by the remote result fixture.", progressStatus);
        Assert.DoesNotContain(TaskTransitionService.ResultScaffoldMarker, progressStatus);
        Assert.Equal(resultSha, SummaryAssessmentStore.ReadFor(activeFolder, progressStatus)?.EvidenceVersion?.ResultSha);

        var acknowledgement = await client.UploadArtifactsAsync(upload, ct);
        Assert.True(acknowledgement!.ResultDocumentGenerated, acknowledgement.ResultDocumentStatus);
        Assert.Equal(2, summaryOneShot.Calls);

        var completionRequest = new RRemoteComplete(
            TaskKey,
            lease.Lease!.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            ExitCode: 0,
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-done-completion",
            BaseSha: "4136f00d4136f00d4136f00d4136f00d4136f00d",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            IntegrationBranch: "refs/heads/main");

        var missingAuthority = await http.PostAsJsonAsync(
            "/api/runner/completion", completionRequest with { AttemptId = null }, ct);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, missingAuthority.StatusCode);
        var wrongLease = await http.PostAsJsonAsync(
            "/api/runner/completion", completionRequest with
            {
                LeaseId = "lease-from-another-holder",
                AttemptChainId = "lease-from-another-holder",
                IdempotencyKey = "remote-done-wrong-lease",
            }, ct);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, wrongLease.StatusCode);
        var wrongLeaseResult = await wrongLease.Content.ReadFromJsonAsync<RRemoteCompletionResponse>(ApiJson, ct);
        Assert.Equal(AttemptWriteStatus.StaleFence.ToString(), wrongLeaseResult!.FailureClassification);

        var salvageIsNotResultAuthority = await http.PostAsJsonAsync(
            "/api/runner/completion", completionRequest with
            {
                ResultSha = null,
                SalvageCommitSha = "salvage-is-evidence-only",
                IdempotencyKey = "remote-done-missing-result-sha",
            }, ct);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, salvageIsNotResultAuthority.StatusCode);
        var missingResult = await salvageIsNotResultAuthority.Content.ReadFromJsonAsync<RRemoteCompletionResponse>(ApiJson, ct);
        Assert.Equal(AttemptWriteStatus.Invalid.ToString(), missingResult!.FailureClassification);

        var cardPath = Path.Combine(activeFolder, "task.json");
        var beforeReceipt = File.ReadAllText(cardPath);
        writer.ShouldFail = (path, _) => path == cardPath;
        var failedReceipt = await http.PostAsJsonAsync("/api/runner/completion", completionRequest, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failedReceipt.StatusCode);
        Assert.Equal(beforeReceipt, File.ReadAllText(cardPath));
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        Assert.Equal(AttemptLifecycleState.Leased, authority.GetRun(lease.Lease.AttemptId!)!.State);
        writer.ShouldFail = null;

        var completion = await client.CompleteRunAsync(completionRequest, ct);

        Assert.NotNull(completion);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        Assert.Equal(lease.Lease.AttemptId, completion.RunAttemptId);
        Assert.False(string.IsNullOrWhiteSpace(completion.ReviewAttemptId));
        Assert.False(string.IsNullOrWhiteSpace(completion.ReviewSubjectId));

        var projection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{TaskKey}", ApiJson, ct);
        Assert.Equal(resultSha, projection!.CurrentRunAttempt!.ResultSha);
        Assert.Equal(resultSha, projection.CurrentReviewSubject!.ExpectedResultSha);

        ReviewRepositoryCompatibilityFixture.AssertRead(projection.CurrentReviewSubject.Plan!, "futureCompletionField");
        var duplicate = await client.CompleteRunAsync(completionRequest, ct);
        Assert.Equal(completion.ReviewAttemptId, duplicate!.ReviewAttemptId);
        // AGT-4545: a repeated completion is answered with the stored receipt.
        Assert.Equal(JsonSerializer.Serialize(completion, ApiJson), JsonSerializer.Serialize(duplicate, ApiJson));
        var cardReceipt = JsonNode.Parse(File.ReadAllText(
            Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey, "task.json")))!;
        var commandReceipts = cardReceipt["tokenSummary"]!["StatusCommandsByRun"]!.AsObject();
        Assert.Single(commandReceipts);
        Assert.Equal(commandCounts, commandReceipts[lease.Lease.AttemptId!]!.Deserialize<Contract.StatusCommandSummary>());

        var claimReviewResponse = await http.PostAsJsonAsync(
            $"/api/attempts/reviews/{completion.ReviewAttemptId}/claim",
            new ClaimReviewAttemptRequest(completion.ReviewAttemptId!, "review-worker", "review-host", "claim-review", 60), ct);
        claimReviewResponse.EnsureSuccessStatusCode();
        var claimReview = await claimReviewResponse.Content.ReadFromJsonAsync<AttemptWriteResult>(ApiJson, ct);
        Assert.NotNull(claimReview?.ReviewAttempt);

        var reviewWrite = new AttemptWriteReference(
            completion.ReviewAttemptId!,
            claimReview!.ReviewAttempt!.LastFence,
            claimReview.ReviewAttempt.AuthorityEpoch,
            "settle-review-mismatched-sha");
        var mismatchResponse = await http.PostAsJsonAsync(
            $"/api/attempts/reviews/{completion.ReviewAttemptId}/settle",
            new SettleReviewAttemptRequest(reviewWrite, "61306343", ReviewTerminalOutcome.Pass), ct);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, mismatchResponse.StatusCode);
        using (var refused = JsonDocument.Parse(await mismatchResponse.Content.ReadAsStringAsync(ct)))
            Assert.Equal("review-delivery-required", refused.RootElement.GetProperty("code").GetString());
        var stillPending = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{TaskKey}", ApiJson, ct);
        Assert.Equal(AttemptLifecycleState.Leased, stillPending!.CurrentReviewAttempt!.State);
        var moved = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        Assert.True(Directory.Exists(moved));
        Assert.Equal(
            lease.Lease.AttemptId,
            ReviewSubjectStore.Read(moved)!.RunAttemptId);
        Assert.Equal(
            "refs/heads/main",
            ReviewSubjectStore.Read(moved)!.IntegrationBranch);

        var taskJson = File.ReadAllText(Path.Combine(moved, "task.json"));
        using (var completedJson = JsonDocument.Parse(taskJson))
        {
            Assert.Equal(
                "refs/heads/main",
                completedJson.RootElement.GetProperty("integrationBranch").GetString());
        }
        Assert.DoesNotContain("externalCompletion", taskJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(LifecyclePhases.PostProcessingRunning, taskJson, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(moved, "lifecycle.json")));
        var timeline = File.ReadAllText(Path.Combine(moved, "logs", "timeline.jsonl"));
        Assert.Contains("agent_run_finished", timeline);
        Assert.Contains("resultSha", timeline);
        Assert.Contains("idempotencyKey", timeline);
        Assert.Contains($"\"runId\":\"{lease.Lease.AttemptId}\"", timeline, StringComparison.Ordinal);
        Assert.Contains("\"idempotencyKey\":\"lane-completion:remote-done-completion\"", timeline, StringComparison.Ordinal);
        Assert.DoesNotContain("external_completion", timeline);
        Assert.Equal(1, timeline.Split("agent_run_finished", StringSplitOptions.None).Length - 1);
        var status = File.ReadAllText(Path.Combine(moved, "status.md"));
        Assert.Contains("Done and verified by the remote result fixture.", status);
        Assert.DoesNotContain(TaskTransitionService.ResultScaffoldMarker, status);
        Assert.Equal(
            "# Remote deliverables\n",
            File.ReadAllText(Path.Combine(moved, "results", "deliverables.md")));
        Assert.Equal(
            "remote proof",
            File.ReadAllText(Path.Combine(moved, "results", "nested", "proof.txt")));
        Assert.Equal(
            0,
            factory.Services.GetRequiredService<TaskTransitionService>().ResultScaffoldCreatedCount);
    }

    [Fact]
    public async Task In_repo_main_delivery_projects_receive_commits_tokens_and_sha_bound_test_evidence()
    {
        const string teKey = "TE-41";
        var origin = await SeedOriginAsync();
        var repo = Path.Combine(_workspace, "token-economy-repo");
        await GitAsync(_workspace, "clone", origin, repo);
        // -B, not -b: the clone already checked out a local "main" (the bare
        // origin's HEAD points at it), so creating it again must not fail.
        await GitAsync(repo, "checkout", "-B", "main", "origin/main");
        await GitAsync(repo, "config", "user.email", "test@example.invalid");
        await GitAsync(repo, "config", "user.name", "Test");
        var baseSha = (await GitAsync(repo, "rev-parse", "HEAD")).StdOut.Trim();
        await File.WriteAllTextAsync(Path.Combine(repo, "release.txt"), "v0.3.2");
        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "commit", "-m", "fix(TE-41): publish v0.3.2");
        var resultSha = (await GitAsync(repo, "rev-parse", "HEAD")).StdOut.Trim();
        // Reproduce TE: the task itself publishes main before completion.
        await GitAsync(repo, "push", "origin", "HEAD:main");

        var teWatchPath = Path.Combine(repo, ".orchestrator", "jobs");
        var progressFolder = Path.Combine(teWatchPath, "tasks", "000", teKey);
        Directory.CreateDirectory(progressFolder);
        await File.WriteAllTextAsync(Path.Combine(progressFolder, "task.json"), JsonSerializer.Serialize(new
        {
            id = teKey,
            key = teKey,
            title = "Release token economy",
            state = TaskStates.Progress,
            order = 1,
            agent = "codex",
            kind = TaskKinds.Task,
            cliType = "codex",
            model = "gpt-5.6-codex",
            provenance = new
            {
                branch = "task/TE-41",
                @base = (string?)null,
                transitions = new[]
                {
                    new
                    {
                        lane = TaskStates.Progress,
                        atUtc = DateTime.UtcNow,
                        workBranchHead = baseSha,
                    },
                },
            },
        }));
        await File.WriteAllTextAsync(Path.Combine(progressFolder, "prompt.md"), "Release and verify.");
        await File.WriteAllTextAsync(Path.Combine(progressFolder, "status.md"), "Result: pending.");

        using var factory = BuildFactory(
            repositoryPath: repo,
            primaryProjectName: "Token Economy",
            primaryWatchPath: teWatchPath);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync("Token Economy", "service", CancellationToken.None);
        StartInProgress(factory, teKey, teWatchPath);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(teKey, RunnerId, "Token Economy", "hetzner-test", 4242, "codex"),
            CancellationToken.None);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        var immutableRef = Contract.FencedGitRefs.ImmutableResult(
            lease.Lease!.AttemptId!,
            lease.Lease.FencingToken,
            resultSha);
        await GitAsync(repo, "push", "origin", $"{resultSha}:{immutableRef}");
        var inspectedRange = factory.Services.GetRequiredService<GitService>()
            .InspectRemoteDeliveryCommitRange(
                repo,
                immutableRef,
                resultSha,
                "refs/heads/main",
                baseSha);
        Assert.True(inspectedRange.Success, inspectedRange.Warning);
        Assert.Equal(resultSha, Assert.Single(inspectedRange.Commits).Sha);
        var usageFrame = JsonSerializer.Serialize(new
        {
            type = "turn.completed",
            usage = new
            {
                input_tokens = 1200,
                cached_input_tokens = 800,
                output_tokens = 300,
                reasoning_output_tokens = 100,
            },
        });
        await client.IngestLogsAsync(new RLogIngest(teKey,
        [
            new RCliLine(DateTime.UtcNow, "stdout", usageFrame),
            new RCliLine(DateTime.UtcNow, "stdout", "[[TASK_DONE]]"),
        ],
            RunnerId: lease.Lease.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "te-41-log"), CancellationToken.None);

        var postSteps = Path.Combine(progressFolder, "post-steps");
        Directory.CreateDirectory(postSteps);
        await File.WriteAllTextAsync(
            Path.Combine(postSteps, "build-test-gate-1.log"),
            "verdict=Ok exit=0 signal=n/a durationMs=1000\n"
            + "gateId=post-build-test-gate failureKind=None failureFingerprint=n/a\n"
            + "gateRunId=te-gate startedAtUtc=2026-08-11T14:30:00Z completedAtUtc=2026-08-11T14:31:00Z\n"
            + $"repository=token-economy expectedSha={resultSha} testedSha={resultSha}\n"
            + "reason=All selected commands passed.\n");

        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            teKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: "Token Economy",
            ExitCode: 0,
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: origin,
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "te-41-completion",
            BaseSha: baseSha,
            ImmutableResultRef: immutableRef,
            ArtifactManifestDigest: new string('a', 64),
            IntegrationBranch: "refs/heads/main"), CancellationToken.None);

        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var moved = progressFolder;
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var task = scanner.FindJob(teKey, teWatchPath);
        Assert.NotNull(task);
        Assert.Equal(resultSha, Assert.Single(task!.Commits).Sha);

        using var taskJson = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(moved, "task.json")));
        var tokenSummary = taskJson.RootElement.GetProperty("tokenSummary");
        Assert.Equal(1, tokenSummary.GetProperty("Calls").GetInt32());
        Assert.Equal(400, tokenSummary.GetProperty("InputTokens").GetInt64());
        Assert.Equal(300, tokenSummary.GetProperty("OutputTokens").GetInt64());
        Assert.Equal(800, tokenSummary.GetProperty("CacheReadTokens").GetInt64());
        // AGT-2986: the receipt row carries the executing runner and CLI, and
        // the workspace timeline aggregates it next to local usage.
        var receiptCall = Assert.Single(tokenSummary.GetProperty("Entries").EnumerateArray().ToList());
        Assert.Equal(RunnerId, receiptCall.GetProperty("Host").GetString());
        Assert.Equal("codex", receiptCall.GetProperty("CliType").GetString());
        // The window ends at the start of the current bucket, so evaluate it
        // one bucket later to include the usage frame ingested just now.
        var timeline = factory.Services.GetRequiredService<ITokenAggregator>()
            .WorkspaceTimeline(
                [("Token Economy", teWatchPath)],
                windowHours: 24,
                bucketMinutes: 60,
                nowUtc: receiptCall.GetProperty("Ts").GetDateTime().AddHours(1));
        var timelineProject = Assert.Single(timeline.Projects);
        Assert.Equal(1500, timelineProject.Total);
        Assert.Equal(400, timelineProject.Input);
        Assert.Equal(800, timelineProject.CacheRead);
        Assert.Equal(RunnerId, Assert.Single(timeline.Models).Host);

        var evidence = factory.Services
            .GetRequiredService<TestRunService>()
            .BuildLookup([task])[task.TaskKey];
        Assert.Equal("proven", evidence.EvidenceState);
        Assert.Equal("perfect", evidence.MatchQuality);
        Assert.Equal(resultSha, Assert.Single(evidence.Sources).Commit);

        // Reproduce the historical TE-41 card, then prove the bounded boot
        // sweep restores both receipts from its fenced review subject and log.
        var jsonPath = Path.Combine(moved, "task.json");
        var historical = JsonNode.Parse(await File.ReadAllTextAsync(jsonPath))!.AsObject();
        historical["commits"] = new JsonArray();
        historical["commit"] = null;
        historical["tokenSummary"] = null;
        await File.WriteAllTextAsync(jsonPath, historical.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
        }));
        var legacySubject = ReviewSubjectStore.Read(moved);
        Assert.NotNull(legacySubject);
        ReviewSubjectStore.Write(moved, legacySubject! with
        {
            Version = 2,
            BaseSha = null,
        });
        scanner.InvalidateCache();
        var historicalTask = scanner.FindJob(teKey, teWatchPath);
        Assert.Contains(baseSha, RemoteCompletionAttributionSweep.BaseCandidates(
            historicalTask!,
            ReviewSubjectStore.Read(moved)!));
        var sweep = new RemoteCompletionAttributionSweep(
            scanner,
            factory.Services.GetRequiredService<GitService>(),
            factory.Services.GetRequiredService<TaskMutationService>(),
            factory.Services.GetRequiredService<RemoteTokenReceiptService>(),
            Path.Combine(_workspace, "te-backfill-report.json"),
            DateTimeOffset.UtcNow,
            NullLogger<RemoteCompletionAttributionSweep>.Instance);

        var report = sweep.RunOnce();

        Assert.Equal(1, report.RepairedCommitTasks);
        Assert.Equal(1, report.RepairedTokenTasks);
        Assert.Equal(0, report.UnresolvedTasks);
        var repaired = scanner.FindJob(teKey, teWatchPath);
        Assert.Equal(resultSha, Assert.Single(repaired!.Commits).Sha);
        using var repairedJson = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath));
        Assert.Equal(1500, repairedJson.RootElement
            .GetProperty("tokenSummary")
            .GetProperty("TotalTokens")
            .GetInt64());
        var repairedEvidence = factory.Services
            .GetRequiredService<TestRunService>()
            .BuildLookup([repaired])[repaired.TaskKey];
        Assert.Equal("proven", repairedEvidence.EvidenceState);
    }

    [Fact]
    public async Task Remote_result_finalization_exhaustion_is_typed_degraded_before_scaffold_fallback()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        SeedTask(TaskStates.Progress, TaskKey, "Remote summary gap", "Make a trivial change.", publicKey: TaskKey);
        File.Delete(Path.Combine(_watchPath, TaskStates.Progress, TaskKey, "status.md"));

        var summaryOneShot = new StubSummaryOneShot(false);
        using var factory = BuildFactory(summaryOneShot: summaryOneShot);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        StartInProgress(factory, TaskKey);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        await client.IngestLogsAsync(new RLogIngest(TaskKey,
        [
            new RCliLine(DateTime.UtcNow, "stdout", "Implemented and verified."),
            new RCliLine(DateTime.UtcNow, "stdout", "[[TASK_DONE]]"),
        ],
            RunnerId: lease.Lease!.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-missing-summary-logs"), ct);
        var artifactUpload = await client.UploadArtifactsAsync(new RArtifactIngest(TaskKey,
        [
            new RArtifact(
                "proof.txt",
                Convert.ToBase64String(Encoding.UTF8.GetBytes("remote proof"))),
        ],
            RunnerId: lease.Lease.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-missing-summary-artifacts",
            FinalizeResult: true), ct);
        Assert.NotNull(artifactUpload);
        Assert.False(artifactUpload!.ResultDocumentGenerated);
        Assert.StartsWith("degraded:", artifactUpload.ResultDocumentStatus);
        Assert.Contains("summary fixture failed", artifactUpload.ResultDocumentStatus);
        Assert.Equal(3, summaryOneShot.Calls);
        var canonicalTaskKey = Assert.Single(factory.Services
            .GetRequiredService<ITaskScanner>()
            .ScanAllJobs(), item => item.Id == TaskKey).TaskKey;
        var summaryState = factory.Services
            .GetRequiredService<SummaryGenerationService>()
            .GetState(canonicalTaskKey);
        Assert.NotNull(summaryState);
        Assert.Equal(TaskSummaryStatus.Degraded, summaryState.Status);
        Assert.Equal(3, summaryState.Attempt);
        Assert.Equal(3, summaryState.MaxAttempts);
        var activeFolder = Assert.Single(Directory.GetDirectories(
            _watchPath, TaskKey, SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(activeFolder, "status.md")));

        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            ExitCode: 0,
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-missing-summary-completion",
            BaseSha: "4136f00d4136f00d4136f00d4136f00d4136f00d",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            IntegrationBranch: "refs/heads/main"), ct);

        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var moved = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        var status = File.ReadAllText(Path.Combine(moved, "status.md"));
        Assert.Contains(TaskTransitionService.ResultScaffoldMarker, status);
        Assert.Equal("remote proof", File.ReadAllText(Path.Combine(moved, "results", "proof.txt")));
        Assert.Equal(
            1,
            factory.Services.GetRequiredService<TaskTransitionService>().ResultScaffoldCreatedCount);
    }

    [Fact]
    public async Task Cancelled_remote_summary_still_acknowledges_the_result_and_a_later_retry_publishes_it()
    {
        // AGT-2850, observed 16.09.2026 (AGT-2847): the Haiku summary one-shot sat
        // in the host load throttle until the upload request was aborted, so a
        // finished run was acknowledged as lost and requeued. A cancelled
        // summary must cost nothing but the summary.
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        SeedTask(TaskStates.Progress, TaskKey, "Remote summary cancelled", "Make a trivial change.", publicKey: TaskKey);
        File.Delete(Path.Combine(_watchPath, TaskStates.Progress, TaskKey, "status.md"));

        var summaryOneShot = new CancellingSummaryOneShot(cancelledCalls: 3);
        using var factory = BuildFactory(summaryOneShot: summaryOneShot);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        StartInProgress(factory, TaskKey);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "claude"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        await client.IngestLogsAsync(new RLogIngest(TaskKey,
        [
            new RCliLine(DateTime.UtcNow, "stdout", "Implemented and verified."),
            new RCliLine(DateTime.UtcNow, "stdout", "[[TASK_DONE]]"),
        ],
            RunnerId: lease.Lease!.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-cancelled-summary-logs"), ct);

        // 1. The delivered result is acknowledged even though every summary
        //    attempt died with the throttle's TaskCanceledException.
        var artifactUpload = await client.UploadArtifactsAsync(new RArtifactIngest(TaskKey,
        [
            new RArtifact(
                "proof.txt",
                Convert.ToBase64String(Encoding.UTF8.GetBytes("remote proof"))),
        ],
            RunnerId: lease.Lease.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-cancelled-summary-artifacts",
            FinalizeResult: true,
            ResultSha: resultSha), ct);
        Assert.NotNull(artifactUpload);
        Assert.Equal(1, artifactUpload!.Uploaded);
        Assert.Equal(["results/proof.txt"], artifactUpload.Files);
        Assert.False(artifactUpload.ResultDocumentGenerated);
        Assert.StartsWith("degraded:", artifactUpload.ResultDocumentStatus);
        Assert.Equal(3, summaryOneShot.SummaryCalls);

        var scanner = factory.Services.GetRequiredService<ITaskScanner>();
        var delivered = Assert.Single(scanner.ScanAllJobs(), item => item.Id == TaskKey);
        var timeline = factory.Services.GetRequiredService<TimelineLog>();
        Assert.StartsWith(
            "Summary pending (degraded:",
            Assert.Single(
                timeline.ReadAll(delivered.FolderPath),
                row => row.Kind == TimelineEventKinds.ResultSummaryPending).Summary);
        var finalization = factory.Services.GetRequiredService<RemoteResultFinalizationService>();
        Assert.Equal(delivered.TaskKey, Assert.Single(finalization.Pending).TaskKey);

        // 2. The acknowledged run completes normally and reaches Auto Review.
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            ExitCode: 0,
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-cancelled-summary-completion",
            BaseSha: "4136f00d4136f00d4136f00d4136f00d4136f00d",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            IntegrationBranch: "refs/heads/main"), ct);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var reviewFolder = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        Assert.Equal("remote proof", File.ReadAllText(Path.Combine(reviewFolder, "results", "proof.txt")));
        Assert.Contains(
            TaskTransitionService.ResultScaffoldMarker,
            File.ReadAllText(Path.Combine(reviewFolder, "status.md")));

        // 3. The owed summary comes due once the host recovers and replaces the
        //    scaffold in the card's CURRENT lane folder.
        Assert.Equal(1, await finalization.RunDueRetriesAsync(DateTime.UtcNow.AddMinutes(10), ct));
        Assert.Empty(finalization.Pending);
        Assert.Equal(4, summaryOneShot.SummaryCalls);
        var published = File.ReadAllText(Path.Combine(reviewFolder, "status.md"));
        Assert.DoesNotContain(TaskTransitionService.ResultScaffoldMarker, published);
        Assert.Contains("Done and verified by the remote result fixture.", published);
        Assert.Equal(resultSha, SummaryAssessmentStore.ReadFor(reviewFolder, published)?.EvidenceVersion?.ResultSha);
    }

    [Fact]
    public async Task Coding_done_without_base_sha_requeues_with_the_salvage_fence_before_review_is_created()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        const string fenceBranch = "agent-studio/salvage/runner-e2e/AGT-RUNNER-E2E/run-1/fence-1/589c462f";
        SeedTask(TaskStates.Progress, TaskKey, "Remote done without envelope", "Make a trivial change.", publicKey: TaskKey);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);

        StartInProgress(factory, TaskKey);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease!.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            ExitCode: 0,
            SalvageBranch: fenceBranch,
            SalvageCommitSha: resultSha,
            SalvageBranchUrl: "https://example.invalid/fence/run-1",
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "remote-done-without-base-sha",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), ct);

        Assert.NotNull(completion);
        Assert.Equal("delivery-failed", completion!.Outcome);
        Assert.Equal(TaskStates.Ready, completion.TargetState);
        Assert.Contains("BaseSha", completion.Message, StringComparison.Ordinal);

        var projection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{TaskKey}", ApiJson, ct);
        Assert.NotNull(projection);
        Assert.Equal(AttemptLifecycleState.Failed, projection.CurrentRunAttempt!.State);
        Assert.Equal("delivery-failed", projection.CurrentRunAttempt.TerminalOutcome);
        Assert.Contains("result envelope", projection.CurrentRunAttempt.TerminalReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(resultSha, projection.CurrentRunAttempt.ResultSha);
        Assert.Null(projection.CurrentRunAttempt.ResultEnvelope);
        Assert.Null(projection.CurrentReviewSubject);
        Assert.Empty(projection.ReviewAttempts);

        var ready = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        Assert.True(Directory.Exists(ready));
        var status = File.ReadAllText(Path.Combine(ready, "status.md"));
        Assert.Contains("Delivery status: `delivery-failed`", status);
        Assert.Contains("Envelope attempt: 1/2", status);
        Assert.Contains(fenceBranch, status);
        Assert.Contains("automatically requeued to `2-ready`", status);
        Assert.DoesNotContain("cannot be materialized", status, StringComparison.OrdinalIgnoreCase);
        var retryPrompt = File.ReadAllText(Path.Combine(ready, "prompt.md"));
        Assert.Contains("Automatic remote delivery retry", retryPrompt);
        Assert.Contains(fenceBranch, retryPrompt);
        Assert.Contains("BaseSha", retryPrompt);
        using var taskJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(ready, "task.json")));
        var failureState = taskJson.RootElement.GetProperty("remoteDeliveryFailure");
        Assert.Equal("delivery-failed", failureState.GetProperty("status").GetString());
        Assert.Equal(1, failureState.GetProperty("consecutiveAttempts").GetInt32());
        Assert.Equal(fenceBranch, failureState.GetProperty("fenceBranch").GetString());
        var timeline = File.ReadAllText(Path.Combine(ready, "logs", "timeline.jsonl"));
        Assert.Contains("\"status\":\"delivery-failed\"", timeline);
        Assert.Contains("\"deliveryAction\":\"requeue\"", timeline);
        Assert.DoesNotContain("\"status\":\"done\"", timeline);
        Assert.Empty(factory.Services.GetRequiredService<AttemptAuthorityService>()
            .TerminalizeLegacyReviewSubjectsWithoutResultEnvelope());
    }

    [Fact]
    public async Task Second_consecutive_envelope_failure_escalates_as_unverified_delivery()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        const string firstFence = "agent-studio/salvage/runner-e2e/AGT-RUNNER-E2E/run-1/fence-1/589c462f";
        const string secondFence = "agent-studio/salvage/runner-e2e/AGT-RUNNER-E2E/run-2/fence-2/589c462f";
        SeedTask(TaskStates.Progress, TaskKey, "Repeated envelope failure", "Make a trivial change.", publicKey: TaskKey);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(ProjectName, "service", CancellationToken.None);

        StartInProgress(factory, TaskKey);
        var firstLease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"),
            CancellationToken.None);
        Assert.True(firstLease.Granted);
        var first = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            firstLease.Lease!.LeaseId,
            firstLease.Lease.FencingToken,
            RunnerId,
            "Blocked",
            Reason: "Stable still runs the pre-fix binary.",
            Source: ProjectName,
            SalvageBranch: firstFence,
            SalvageCommitSha: resultSha,
            ResultSha: resultSha,
            AttemptChainId: firstLease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: firstLease.Lease.AttemptId,
            AuthorityEpoch: firstLease.Lease.AuthorityEpoch,
            IdempotencyKey: "first-envelope-failure",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                firstLease.Lease.AttemptId!,
                firstLease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
            CancellationToken.None);
        Assert.Equal(TaskStates.Ready, first!.TargetState);

        var release = await client.ReleaseLeaseAsync(new RRelease(
            TaskKey,
            firstLease.Lease.LeaseId,
            firstLease.Lease.FencingToken,
            RunnerId,
            firstLease.Lease.AttemptId,
            firstLease.Lease.AuthorityEpoch,
            "release-after-first-envelope-failure"), CancellationToken.None);
        Assert.Equal("Released", release.Outcome);

        StartInProgress(factory, TaskKey);
        var secondLease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"),
            CancellationToken.None);
        Assert.True(secondLease.Granted);
        var moved = await factory.Services.GetRequiredService<TaskTransitionService>().MoveAsync(
            TaskKey,
            TaskStates.Progress,
            _watchPath,
            CancellationToken.None,
            cause: "remote-runner:test-second-envelope-attempt",
            authorityWrite: new AttemptWriteReference(
                secondLease.Lease!.AttemptId!,
                secondLease.Lease.FencingToken,
                secondLease.Lease.AuthorityEpoch,
                "lane-claim:second-envelope-attempt"),
            suppressProductExecution: true);
        Assert.Equal(MoveJobStatus.Success, moved.Status);

        var second = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            secondLease.Lease.LeaseId,
            secondLease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            SalvageBranch: secondFence,
            SalvageCommitSha: resultSha,
            ResultSha: resultSha,
            AttemptChainId: secondLease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: secondLease.Lease.AttemptId,
            AuthorityEpoch: secondLease.Lease.AuthorityEpoch,
            IdempotencyKey: "second-envelope-failure",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                secondLease.Lease.AttemptId!,
                secondLease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest:
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"),
            CancellationToken.None);

        Assert.NotNull(second);
        Assert.Equal("delivery-failed", second!.Outcome);
        Assert.Equal(TaskStates.Escalated, second.TargetState);
        var escalated = Path.Combine(_watchPath, TaskStates.Escalated, TaskKey);
        var status = File.ReadAllText(Path.Combine(escalated, "status.md"));
        Assert.Contains(firstFence, status);
        Assert.Contains(secondFence, status);
        Assert.Contains("Envelope attempt: 2/2", status);
        Assert.Contains("category `unverified-delivery`", status);
        using var taskJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(escalated, "task.json")));
        Assert.Equal(
            2,
            taskJson.RootElement
                .GetProperty("remoteDeliveryFailure")
                .GetProperty("consecutiveAttempts")
                .GetInt32());
        var decision = Assert.Single(ReviewDecisionLog.ReadAll(_workspace, ProjectName));
        Assert.Equal(ReviewDecisionKind.Escalate, decision.Kind);
        Assert.Contains("[unverified-delivery]", decision.Reason, StringComparison.Ordinal);
    }
}
