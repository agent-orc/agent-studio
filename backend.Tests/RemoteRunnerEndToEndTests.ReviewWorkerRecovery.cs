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
    public async Task Review_host_runs_tool_and_agent_aspect_end_to_end_with_honest_step_location()
    {
        if (OperatingSystem.IsWindows()) return;
        const string reviewRunnerId = "review-runner-pipeline-parity";
        var origin = await SeedOriginAsync();
        // The claim resolves the project's develop integration line while this
        // fixture uses main for the result ref.
        await GitAsync(origin, "branch", "develop", "main");
        var resultSha = (await GitAsync(origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        var fakeCodex = Path.Combine(_workspace, "fake-review-codex.sh");
        await File.WriteAllTextAsync(fakeCodex, """
            #!/bin/sh
            printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"Exact subject reviewed.\n[[ASPECT_VERDICT: status=pass; summary=Remote code quality aspect passed.]]"}}'
            printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":34,"output_tokens":9,"cached_input_tokens":7}}'
            """);
        File.SetUnixFileMode(
            fakeCodex,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        SeedTask(
            TaskStates.AutoReview,
            TaskKey,
            "Run the remote pipeline",
            "Execute one tool gate and one semantic aspect on the review host.",
            // The result equals its base. AGT-2920 lets a card without an
            // integrated delivery reach Human Review only when it needs none.
            requiresIntegration: false);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(origin)!;
        var run = authority.AcquireRun(
            TaskKey,
            repositoryId,
            null,
            RunnerId,
            "coding-host",
            120,
            "remote-pipeline-run").RunAttempt!;
        var completed = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId,
                run.LastFence,
                run.AuthorityEpoch,
                "remote-pipeline-run-complete"),
            Outcome = "done",
            ResultSha = resultSha,
            Reason = null,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(
                repositoryId,
                run.AttemptId,
                resultSha,
                resultSha,
                "refs/heads/main",
                null,
                new string('c', 64),
                RepositoryUrl: origin),
        });
        Assert.True(completed.Accepted);
        var task = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(TaskKey, _watchPath)!;
        var remotePlan = factory.Services.GetRequiredService<RemoteReviewPlanBuilder>()
            .Build(task, repositoryPath: null, projectSettings: null, "refs/heads/main");
        Assert.Contains(remotePlan.Commands, command =>
            command.ExecutionKind == Contract.ReviewCommandKinds.Tool);
        Assert.Contains(remotePlan.Commands, command =>
            command.ExecutionKind == Contract.ReviewCommandKinds.AgentAspect
            && command.StepId == "aspect-code-quality");
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey,
            repositoryId,
            resultSha,
            run.AttemptId,
            "requirements",
            "remote-pipeline-policy",
            [],
            "remote-pipeline-review-create",
            RepositoryUrl: origin,
            ResultRef: "refs/heads/main",
            Plan: remotePlan));
        Assert.True(created.Accepted);

        var options = ReviewRunnerOptions(
            reviewRunnerId,
            claimMaxLoadPerCore: double.MaxValue,
            codexCliBin: fakeCodex);
        using var client = new RClient(
            http,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: options,
            runnerInstanceId: "review-host:pipeline-parity");
        await client.EnsureCompatibleAsync(CancellationToken.None);
        await client.RegisterAsync(
            "pipeline parity review host",
            "review-executor",
            CancellationToken.None);
        await AdvertiseCheckoutReadAsync(http, reviewRunnerId, "review-host:pipeline-parity",
            factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(
                reviewRunnerId,
                "review-host:pipeline-parity",
                120,
                AvailableSlots: 1),
            CancellationToken.None);
        Assert.Equal("claimed", claim.Status);

        var workspace = new RReviewWorkspace(
            options,
            claim.Subject!,
            claim.Lease!,
            _ => { });
        await workspace.PrepareAsync(client, CancellationToken.None);
        var evidence = await workspace.ExecutePlanAsync(CancellationToken.None);
        var report = await ReportReviewUntilSettledAsync(
            http,
            claim.Attempt!.AttemptId,
            new Contract.ReviewReportRequest(
                claim.Lease!.ExecutorId,
                claim.Lease.InstanceId,
                claim.Lease.LeaseId,
                claim.Lease.Fence,
                "remote-pipeline-review-report",
                evidence.Outcome,
                null,
                "Remote tool and aspect steps passed.",
                evidence.Workspace,
                workspace.EnvironmentEvidence(),
                evidence.Commands,
                evidence.Artifacts,
                evidence.Verdicts,
                claim.Lease.AuthorityEpoch),
            CancellationToken.None);
        Assert.True(string.Equals("Pass", report.Outcome, StringComparison.Ordinal),
            JsonSerializer.Serialize(report));

        var humanFolder = Path.Combine(_watchPath, TaskStates.HumanReview, TaskKey);
        Assert.True(Directory.Exists(humanFolder));

        // Evidence projection (AGT-2762) now runs on a background queue after
        // the settlement response, so the aspect files and pipeline/timeline
        // entries it writes are not guaranteed to exist the instant the report
        // call returns. Wait on the timeline entries specifically: they are
        // the last thing ProjectAsync writes, after the pipeline steps and
        // aspect files, so their presence orders-after everything else below.
        // It writes them one by one, so wait for both steps asserted here.
        // A transient IOException (e.g. racing this same request's own lane
        // move) sends a projection through one 5s-backoff retry, so the
        // budget here is longer than WaitUntilAsync's default 10s.
        var timelineLog = factory.Services.GetRequiredService<TimelineLog>();
        await WaitUntilAsync(
            () => timelineLog.ReadAll(humanFolder).Where(item =>
                    item.Kind == TimelineEventKinds.PostStepFinished
                    && item.RunId == created.ReviewAttempt!.AttemptId).ToArray() is { } finished
                && finished.Any(item => item.Details?["pipelineStepId"] == PipelineCatalogue.BuildTestGateStepId)
                && finished.Any(item => item.Details?["stepId"] == "aspect-code-quality"),
            () => "Evidence projection did not record both step timeline entries before the wait budget expired.",
            attempts: 400);

        var pipeline = factory.Services.GetRequiredService<PipelineExecutionLog>().Read(humanFolder)!;
        var tool = Assert.Single(pipeline.Steps, step =>
            step.StepId == PipelineCatalogue.BuildTestGateStepId);
        var aspect = Assert.Single(pipeline.Steps, step =>
            step.StepId == "aspect-code-quality");
        Assert.Equal("remote", tool.ExecutionLocation);
        Assert.Equal("remote", aspect.ExecutionLocation);
        Assert.Equal("review-host", aspect.ExecutionHostId);
        Assert.Equal(reviewRunnerId, aspect.ExecutionExecutorId);
        Assert.Equal(created.ReviewAttempt!.AttemptId, aspect.ExecutionAttemptId);
        Assert.Equal(27, aspect.InputTokens);
        Assert.True(File.Exists(Path.Combine(humanFolder, "aspect-code-quality.md")));
        Assert.True(File.Exists(Path.Combine(humanFolder, "aspect-code-quality.json")));

        var timeline = factory.Services.GetRequiredService<TimelineLog>().ReadAll(humanFolder);
        var remoteSteps = timeline.Where(item =>
                item.Kind == TimelineEventKinds.PostStepFinished
                && item.RunId == created.ReviewAttempt.AttemptId)
            .ToArray();
        Assert.Contains(remoteSteps, item =>
            item.Details?["pipelineStepId"] == PipelineCatalogue.BuildTestGateStepId);
        Assert.Contains(remoteSteps, item =>
            item.Details?["stepId"] == "aspect-code-quality");
        Assert.All(remoteSteps, item => Assert.Equal("remote", item.Details?["executionLocation"]));
        Assert.All(remoteSteps, item => Assert.Equal("review-host", item.Details?["hostId"]));

        Assert.True(await workspace.CleanupAsync());
        var cleanup = await client.CleanupReviewAsync(
            claim.Attempt.AttemptId,
            new Contract.ReviewCleanupRequest(
                claim.Lease.ExecutorId,
                claim.Lease.InstanceId,
                claim.Lease.LeaseId,
                claim.Lease.Fence,
                "remote-pipeline-review-cleanup",
                WorkspaceRemoved: true,
                AuthorityEpoch: claim.Lease.AuthorityEpoch),
            CancellationToken.None);
        Assert.Equal("cleaned", cleanup.Status);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Review_daemon_restart_adopts_six_in_flight_workers_without_losing_or_repeating_commands()
    {
        const string reviewRunnerId = "review-runner-restart";
        const int reviewCount = 6;
        const int hostCores = 2 * (reviewCount + 1);
        static Runner::AgentRunner.ReviewPlaneBudgetProbe PlaneBudget() =>
            new(() => hostCores, () => "max 100000", () => "throttled_usec 0");
        var origin = await SeedOriginAsync();
        var resultSha = (await GitAsync(origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        var release = Path.Combine(_workspace, "release-review-command");

        using var factory = BuildFactory();
        using var httpOne = factory.CreateClient();
        // The server hands a new review host the baseline of two slots and caps
        // it at one review per two cores. This drill needs all six reviews in
        // flight, with room for a seventh slot on the replacement host.
        factory.Services.GetRequiredService<IConfiguration>()[
            "AutoReviewQueueAdaptiveParallelism:BaselineParallelism"] =
            reviewCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(origin)!;
        var reviews = new List<(string TaskKey, string Marker, string AttemptId)>();
        for (var index = 1; index <= reviewCount; index++) SeedReview(index);
        void SeedReview(int index)
        {
            var taskKey = $"{TaskKey}-{index:D2}";
            var marker = Path.Combine(_workspace, $"review-command-marker-{index:D2}.txt");
            SeedTask(
                TaskStates.AutoReview,
                taskKey,
                $"Adopt review {index} across daemon restart",
                "Run both review commands once.",
                order: index,
                // The result equals its base, so the review owns no merge (AGT-2920).
                requiresIntegration: false);
            var run = authority.AcquireRun(
                taskKey,
                repositoryId,
                null,
                RunnerId,
                "coding-host",
                120,
                $"restart-review-run-{index:D2}").RunAttempt!;
            var completed = authority.SettleRun(new SettleRunAttemptRequest
            {
                Write = new AttemptWriteReference(
                    run.AttemptId,
                    run.LastFence,
                    run.AuthorityEpoch,
                    $"restart-review-run-complete-{index:D2}"),
                Outcome = "done",
                ResultSha = resultSha,
                Reason = null,
                ResultEnvelope = new Contract.ImmutableResultEnvelope(
                    repositoryId,
                    run.AttemptId,
                    resultSha,
                    resultSha,
                    "refs/heads/main",
                    null,
                    new string('a', 64),
                    RepositoryUrl: origin),
            });
            Assert.True(completed.Accepted);
            var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
                taskKey,
                repositoryId,
                resultSha,
                run.AttemptId,
                "requirements",
                "restart-adoption-policy",
                [],
                $"restart-review-create-{index:D2}",
                RepositoryUrl: origin,
                ResultRef: "refs/heads/main",
                Plan: new Contract.ReviewPlanDto(
                    [
                        AppendLineCommand("completed-before-restart", marker, "first"),
                        AwaitFileThenAppendLineCommand(
                            "in-flight-during-restart", release, marker, "second"),
                    ],
                    ["build-tests"])));
            Assert.True(created.Accepted);
            reviews.Add((taskKey, marker, created.ReviewAttempt!.AttemptId));
        }

        var options = ReviewRunnerOptions(
            reviewRunnerId,
            hostMaxParallelism: reviewCount,
            claimMaxLoadPerCore: double.MaxValue);
        var firstLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var firstClient = new RClient(
            httpOne,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: options,
            runnerInstanceId: "review-host:generation-1");
        using var firstStop = new CancellationTokenSource();
        // Deterministic idle-host telemetry: the real sampler reads
        // /proc/loadavg, which does not exist on Windows (admission would stay
        // closed forever) and reports whatever the host happens to be doing on
        // Linux. This daemon must be admitted, so its host is idle by fiat.
        var firstDaemon = new RReviewDaemon(
            options,
            firstClient,
            firstLogs.Enqueue,
            telemetryProbe: (activeSlots, _) => IdleHostTelemetry(activeSlots) with { CpuCores = hostCores },
            planeBudgetProbe: PlaneBudget())
        {
            AdmissionEnvelopeProbe = () => Runner::AgentRunner.WorkerResourceEnvelope.Compute(
                hostCores, codingSlots: 0, reviewSlots: options.HostMaxParallelism),
        };
        var firstRun = firstDaemon.RunAsync(firstStop.Token);

        // Each detached worker is a separate dotnet process. Seeing the first
        // checkpoint from every slot proves that all six reviews are running
        // concurrently and parked inside their second command at shutdown. The
        // budget also covers the daemon's startup probes on a busy host.
        await WaitUntilAsync(
            () => reviews.All(review =>
                TryReadAllLines(review.Marker) is { } lines
                && lines.SequenceEqual(["first"])),
            () => "not all first review commands completed; daemon log:\n"
                  + string.Join("\n", firstLogs),
            attempts: 2400);
        var firstSlots = new RReviewStateStore(options.StateDir).LoadAll();
        Assert.Equal(reviewCount, firstSlots.Count);
        Assert.Equal(reviewCount, firstSlots.Select(slot => slot.ProcessId).Distinct().Count());
        Assert.All(firstSlots, slot =>
        {
            Assert.NotNull(slot.ProcessId);
            Assert.Equal("review-host:generation-1", slot.Claim.Lease!.InstanceId);
            using var process = Process.GetProcessById(slot.ProcessId.Value);
            Assert.False(process.HasExited);
        });
        var originalFences = firstSlots.ToDictionary(
            slot => slot.AttemptId,
            slot => slot.Claim.Lease!.Fence,
            StringComparer.Ordinal);

        firstStop.Cancel();
        await firstRun.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.All(reviews, review => Assert.Contains(firstLogs, line => line.Contains(
            $"attempt={review.AttemptId}",
            StringComparison.Ordinal)
            && line.Contains(
                "detached worker left running for replacement adoption",
                StringComparison.Ordinal)));

        // One more review waits. The server never grants more than six slots, so
        // the ceiling holds it while the adopted six run. Once they release their
        // slots, only the busy-host signal can keep the replacement from claiming it.
        SeedReview(reviewCount + 1);
        var waiting = reviews[^1];
        reviews.Remove(waiting);
        factory.Services.GetRequiredService<AgentStudio.Tasks.TaskIndexCache>().ForceRefresh();

        using var httpTwo = factory.CreateClient();
        var replacementOptions = ReviewRunnerOptions(
            reviewRunnerId,
            hostMaxParallelism: reviewCount + 1,
            claimMaxLoadPerCore: double.Epsilon);
        var secondLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var secondClient = new RClient(
            httpTwo,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: replacementOptions,
            runnerInstanceId: "review-host:generation-2");
        using var secondStop = new CancellationTokenSource();
        var released = false;
        var freeSlotSamples = 0;
        // Deterministic busy-host telemetry: this daemon must adopt the
        // persisted review but keep NEW claims closed by the load gate. One
        // full load per core is at or above the epsilon threshold on any host;
        // the real sampler could report exactly 0.00 on an idle box and never
        // close the gate.
        var secondDaemon = new RReviewDaemon(
            replacementOptions,
            secondClient,
            secondLogs.Enqueue,
            telemetryProbe: (activeSlots, _) =>
            {
                if (Volatile.Read(ref released) && activeSlots == 0) Interlocked.Increment(ref freeSlotSamples);
                return BusyHostTelemetry(activeSlots, hostCores);
            },
            planeBudgetProbe: PlaneBudget())
        {
            AdmissionEnvelopeProbe = () => Runner::AgentRunner.WorkerResourceEnvelope.Compute(
                hostCores, codingSlots: 0, reviewSlots: replacementOptions.HostMaxParallelism),
        };
        var secondRun = secondDaemon.RunAsync(secondStop.Token);

        await WaitUntilAsync(
            () => reviews.All(review => secondLogs.Any(line =>
                line.Contains($"attempt={review.AttemptId}", StringComparison.Ordinal)
                && line.Contains("adopting persisted review", StringComparison.Ordinal))),
            () => "replacement daemon did not adopt all persisted reviews; daemon log:\n"
                  + string.Join("\n", secondLogs),
            attempts: 1200);
        await WaitUntilAsync(
            () => reviews.All(review => secondLogs.Any(line =>
                line.Contains($"attempt={review.AttemptId}", StringComparison.Ordinal)
                && line.Contains("review adoption lease verified", StringComparison.Ordinal))),
            () => "replacement daemon did not verify every adopted lease; daemon log:\n"
                  + string.Join("\n", secondLogs),
            attempts: 1200);
        await WaitUntilAsync(
            () => secondLogs.Any(line => line.Contains(
                "review slot admission closed: ",
                StringComparison.Ordinal)),
            () => "admission did not close while the persisted reviews continued; daemon log:\n"
                  + string.Join("\n", secondLogs),
            attempts: 600);
        Volatile.Write(ref released, true);
        await File.WriteAllTextAsync(release, "continue");
        // From here every step rides on the detached worker process plus a
        // daemon poll plus server-side moves; each observation gets the same
        // generous budget instead of a knife-edge 10 s.
        await WaitUntilAsync(
            () => reviews.All(review => Directory.Exists(
                Path.Combine(_watchPath, TaskStates.HumanReview, review.TaskKey))),
            () => "not every adopted review reached Human Review; daemon log:\n"
                  + string.Join("\n", secondLogs),
            attempts: 1200);
        // Slot-state hygiene rides on the adopting daemon noticing the worker's
        // exit and removing the workspace (read-only git objects, Windows file
        // handles) before it deletes the state file. Poll gently - a tight
        // LoadAll loop holds the very files the daemon is deleting - and give
        // the slow path a real budget; on timeout the daemon names its reason.
        await WaitUntilAsync(
            () => !new RReviewStateStore(options.StateDir).LoadAll().Any(),
            () => "adopted review state was not cleaned up; replacement daemon log:\n"
                  + string.Join("\n", secondLogs),
            attempts: 240,
            delayMs: 500);
        await WaitUntilAsync(
            () => Volatile.Read(ref freeSlotSamples) >= 2,
            () => "replacement daemon took no admission decision with free slots; daemon log:\n"
                  + string.Join("\n", secondLogs),
            attempts: 600);

        secondStop.Cancel();
        await secondRun.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(AttemptLifecycleState.Pending, authority.GetReview(waiting.AttemptId)!.State);
        Assert.Null(TryReadAllLines(waiting.Marker));
        Assert.All(reviews, review =>
        {
            Assert.Equal(["first", "second"], File.ReadAllLines(review.Marker));
            Assert.Contains(secondLogs, line =>
                line.Contains($"attempt={review.AttemptId}", StringComparison.Ordinal)
                && line.Contains("review report accepted", StringComparison.Ordinal));
            var terminal = authority.GetReview(review.AttemptId)!;
            Assert.Equal(AttemptLifecycleState.Completed, terminal.State);
            Assert.Equal(ReviewTerminalOutcome.Pass, terminal.Outcome);
            Assert.Equal(originalFences[review.AttemptId], terminal.LastFence);
            Assert.Single(terminal.Reports);
        });
    }

    [Fact]
    public async Task Backend_restart_during_active_review_is_re_adopted_and_report_lands()
    {
        const string reviewRunnerId = "review-runner-server-restart";
        const string reviewInstance = "review-host:server-restart";
        var now = DateTime.UtcNow;
        SeedTask(
            TaskStates.AutoReview,
            TaskKey,
            "Review survives backend restart",
            "Report the review after authority is re-adopted.");
        var generatedResultPath = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey, "status.md");
        var generatedResult = Encoding.UTF8.GetBytes(
            "# Status\n\n- Result: Success\n- Case: feature\n\n## What Was Done\n\n- Result predates backend restart.\n");
        File.WriteAllBytes(generatedResultPath, generatedResult);

        Contract.ReviewClaimResponse claim;
        using (var firstFactory = BuildFactory(authorityNow: () => now))
        using (var firstHttp = firstFactory.CreateClient())
        {
            var authority = firstFactory.Services.GetRequiredService<AttemptAuthorityService>();
            var run = authority.AcquireRun(
                TaskKey,
                "PROJ-RESTART",
                null,
                RunnerId,
                "coding-host",
                30,
                "review-restart-source").RunAttempt!;
            Assert.True(authority.SettleRun(new SettleRunAttemptRequest
            {
                Write = new AttemptWriteReference(
                    run.AttemptId,
                    run.LastFence,
                    run.AuthorityEpoch,
                    "review-restart-source-complete"),
                Outcome = "done",
                ResultSha = "589c462f589c462f589c462f589c462f589c462f",
                ResultEnvelope = new Contract.ImmutableResultEnvelope(
                    "PROJ-RESTART",
                    run.AttemptId,
                    "4136f00d4136f00d4136f00d4136f00d4136f00d",
                    "589c462f589c462f589c462f589c462f589c462f",
                    "refs/heads/restart-review-result",
                    null,
                    "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
            }).Accepted);
            Assert.True(authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
                TaskKey,
                "PROJ-RESTART",
                "589c462f589c462f589c462f589c462f589c462f",
                run.AttemptId,
                "requirements",
                "policy",
                [],
                "review-restart-create")).Accepted);

            await RegisterReviewExecutorAsync(firstHttp, reviewRunnerId, reviewInstance);
            var claimed = await firstHttp.PostAsJsonAsync(
                $"/api/v1/runners/{reviewRunnerId}/review-claims",
                new Contract.ReviewClaimRequest(
                    reviewRunnerId,
                    reviewInstance,
                    30,
                    AvailableSlots: 1));
            claimed.EnsureSuccessStatusCode();
            claim = (await claimed.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
            Assert.Equal("claimed", claim.Status);
        }

        now = now.AddMinutes(2);
        using var restartedFactory = BuildFactory(authorityNow: () => now);
        using var restartedHttp = restartedFactory.CreateClient();
        restartedHttp.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var registration = await restartedHttp.PutAsJsonAsync(
            $"/api/v1/runners/{reviewRunnerId}",
            new Contract.RegisterRunnerRequest(
                reviewRunnerId,
                "review-host",
                reviewInstance,
                "1.0.0",
                Contract.TaskServerProtocol.Current,
                [
                    Contract.ReviewCapabilities.ReviewExecutor,
                    Contract.ReviewCapabilities.BaselineComparison,
                    Contract.ReviewCapabilities.DependencyPreparation,
                    Contract.ReviewCapabilities.GitMaterialization,
                    Contract.ReviewCapabilities.SemanticReview,
                ],
                ActiveAttempts:
                [
                    new Contract.RunnerActiveAttempt(
                        Contract.RunnerAttemptKinds.Review,
                        claim.Attempt!.AttemptId,
                        claim.Attempt.TaskId,
                        claim.Lease!.LeaseId,
                        claim.Lease.Fence,
                        claim.Lease.AuthorityEpoch,
                        claim.Lease.InstanceId),
                ],
                AttemptLeaseTtlSeconds: 900));
        registration.EnsureSuccessStatusCode();
        var registered = await registration.Content.ReadFromJsonAsync<Contract.RunnerDto>();
        Assert.Equal("adopted", Assert.Single(registered!.AttemptAdoptions!).Status);
        Assert.Equal(generatedResult, File.ReadAllBytes(generatedResultPath));
        var reviewHosts = await restartedHttp.GetFromJsonAsync<
            IReadOnlyList<Contract.RunnerCapabilitySnapshotDto>>(
            "/api/v1/management/remote-hosts");
        Assert.Equal(1, Assert.Single(reviewHosts!, host =>
            host.RunnerId == reviewRunnerId).Telemetry!.ActiveSlots);

        var boardStatus = await restartedHttp.GetFromJsonAsync<AutoReviewStatusView>(
            "/api/auto-review/status");
        Assert.Contains(boardStatus!.ActiveJobs, activity =>
            activity.Project == ProjectName && activity.JobId == TaskKey);

        var report = await restartedHttp.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{claim.Attempt.AttemptId}/report",
            InfrastructureReport(
                claim,
                reviewRunnerId,
                reviewInstance,
                "review-report-after-server-restart"));
        report.EnsureSuccessStatusCode();
        var terminal = restartedFactory.Services
            .GetRequiredService<AttemptAuthorityService>()
            .GetReview(claim.Attempt.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Failed, terminal.State);
        Assert.Single(terminal.Reports);
    }

    [Fact]
    public async Task Backend_restart_during_coding_run_is_re_adopted_and_completion_lands()
    {
        const string codingInstance = "coding-host:server-restart";
        var now = DateTime.UtcNow;
        SeedTask(
            TaskStates.Progress,
            TaskKey,
            "Coding survives backend restart",
            "Complete after authority is re-adopted.",
            publicKey: TaskKey);

        RunAttemptDto run;
        using (var firstFactory = BuildFactory(authorityNow: () => now))
        {
            _ = firstFactory.CreateClient();
            run = firstFactory.Services.GetRequiredService<AttemptAuthorityService>().AcquireRun(
                TaskKey,
                "PROJ-RESTART",
                null,
                RunnerId,
                "coding-host",
                30,
                "coding-restart-claim",
                clientId: RunnerId,
                leaseInstanceId: codingInstance).RunAttempt!;
        }

        now = now.AddMinutes(2);
        using var restartedFactory = BuildFactory(authorityNow: () => now);
        using var restartedHttp = restartedFactory.CreateClient();
        restartedHttp.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var registration = await restartedHttp.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            new Contract.RegisterRunnerRequest(
                ProjectName,
                "coding-host",
                codingInstance,
                "1.0.0",
                Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.CodingExecutor],
                ActiveAttempts:
                [
                    new Contract.RunnerActiveAttempt(
                        Contract.RunnerAttemptKinds.Coding,
                        run.AttemptId,
                        run.TaskKey,
                        run.Lease!.LeaseId,
                        run.LastFence,
                        run.AuthorityEpoch,
                        codingInstance),
                ],
                AttemptLeaseTtlSeconds: 120));
        registration.EnsureSuccessStatusCode();
        var registered = await registration.Content.ReadFromJsonAsync<Contract.RunnerDto>();
        Assert.Equal("adopted", Assert.Single(registered!.AttemptAdoptions!).Status);
        var codingHosts = await restartedHttp.GetFromJsonAsync<
            IReadOnlyList<Contract.RunnerCapabilitySnapshotDto>>(
            "/api/v1/management/remote-hosts");
        Assert.Equal(1, Assert.Single(codingHosts!, host =>
            host.RunnerId == RunnerId).Telemetry!.ActiveSlots);
        // AGT-3094: resolve from the scanned card, whose TaskKey is the
        // composite scanner key; the badge must still find the claim's lease.
        var scannedTask = restartedFactory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(TaskKey, _watchPath)!;
        var runnerBadge = restartedFactory.Services
            .GetRequiredService<TaskRunnerService>()
            .ResolveRunnerBadge(scannedTask);
        Assert.Equal(run.AttemptId, runnerBadge!.AttemptId);
        Assert.Equal(RunnerId, runnerBadge.RunnerId);

        var completion = await restartedHttp.PostAsJsonAsync(
            "/api/runner/completion",
            new RemoteRunCompletionRequest(
                TaskKey,
                run.Lease.LeaseId,
                run.LastFence,
                RunnerId,
                "Blocked",
                Reason: "controlled server-restart integration test",
                GateItems:
                [
                    "worktree-blocked: controlled restart test retains the fenced worker authority.",
                ],
                AttemptId: run.AttemptId,
                AuthorityEpoch: run.AuthorityEpoch,
                IdempotencyKey: "coding-completion-after-server-restart"));
        completion.EnsureSuccessStatusCode();
        var terminal = restartedFactory.Services
            .GetRequiredService<AttemptAuthorityService>()
            .GetRun(run.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Failed, terminal.State);
        Assert.Equal("blocked", terminal.TerminalOutcome);
    }

    [Fact]
    public async Task Review_daemon_restart_during_preparation_completes_the_same_attempt_without_charging_the_card()
    {
        // AGT-3647: the 9 November variant "no persisted review process
        // identity". The old daemon stopped before it launched a worker; the
        // replacement prepares again under the same lease and the review passes.
        const string reviewRunnerId = "review-runner-cut-preparation";
        var origin = await SeedOriginAsync();
        var resultSha = (await GitAsync(origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        var marker = Path.Combine(_workspace, "cut-preparation-marker.txt");
        SeedTask(
            TaskStates.AutoReview,
            TaskKey,
            "Relaunch a cut review preparation",
            "A restart never ends the review.");

        using var factory = BuildFactory();
        using var firstHttp = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var created = SeedSettledReview(authority, origin, resultSha, "cut-preparation",
            [AppendLineCommand("only-command", marker, "ran")]);

        var options = ReviewRunnerOptions(reviewRunnerId, claimMaxLoadPerCore: double.MaxValue);
        using (var firstClient = new RClient(
                   firstHttp,
                   reviewRunnerId,
                   usesDurableTaskServer: true,
                   options: options,
                   runnerInstanceId: "review-host:cut-generation"))
        {
            await firstClient.RegisterAsync(reviewRunnerId, "review-executor", CancellationToken.None);
            var claim = await firstClient.ClaimReviewAsync(
                new Contract.ReviewClaimRequest(reviewRunnerId, "review-host:cut-generation", 120),
                CancellationToken.None);
            Assert.Equal("claimed", claim.Status);
            var repositoryPath = Path.Combine(
                options.ReviewWorkDir, claim.Lease!.ResourceNamespace, "repository");
            // Half a preparation: the attempt root exists, no worker was started.
            Directory.CreateDirectory(repositoryPath);
            new RReviewStateStore(options.StateDir).Create(claim, repositoryPath);
        }

        using var replacementHttp = factory.CreateClient();
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var replacementClient = new RClient(
            replacementHttp,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: options,
            runnerInstanceId: "review-host:replacement-generation");
        using var stop = new CancellationTokenSource();
        var replacement = new RReviewDaemon(options, replacementClient, logs.Enqueue,
                telemetryProbe: (activeSlots, _) => IdleHostTelemetry(activeSlots))
            .RunAsync(stop.Token);

        await WaitUntilAsync(
            () => authority.GetReview(created.AttemptId)?.Outcome is not null,
            () => "relaunched review did not settle; daemon log:\n" + string.Join("\n", logs),
            attempts: 1200);
        stop.Cancel();
        await replacement.WaitAsync(TimeSpan.FromSeconds(30));

        var terminal = authority.GetReview(created.AttemptId)!;
        Assert.Equal(ReviewTerminalOutcome.Pass, terminal.Outcome);
        Assert.NotEqual("ExecutorRestarted", terminal.FailureClassification);
        Assert.Single(terminal.Reports);
        Assert.Equal(["ran"], File.ReadAllLines(marker));
        Assert.Contains(logs, line => line.Contains("relaunching within the same attempt", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("prepareAgain=True", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("settling visible restart loss", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Review_worker_killed_by_a_restart_resumes_the_same_attempt_without_repeating_commands()
    {
        // AGT-3647: the 9 November variant "Process with an Id of ... is not
        // running". A container recreate or a forced restart killed the worker
        // after one of two commands; the replacement daemon relaunches it and
        // the worker resumes from its checkpoint.
        const string reviewRunnerId = "review-runner-killed-worker";
        var origin = await SeedOriginAsync();
        var resultSha = (await GitAsync(origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        var marker = Path.Combine(_workspace, "killed-worker-marker.txt");
        var release = Path.Combine(_workspace, "killed-worker-release");
        SeedTask(
            TaskStates.AutoReview,
            TaskKey,
            "Resume a killed review worker",
            "A restart never ends the review.");

        using var factory = BuildFactory();
        using var firstHttp = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var created = SeedSettledReview(authority, origin, resultSha, "killed-worker",
            [
                AppendLineCommand("completed-before-kill", marker, "first"),
                AwaitFileThenAppendLineCommand("in-flight-during-kill", release, marker, "second"),
            ]);

        var options = ReviewRunnerOptions(reviewRunnerId, claimMaxLoadPerCore: double.MaxValue);
        var firstLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var firstClient = new RClient(
            firstHttp,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: options,
            runnerInstanceId: "review-host:killed-generation");
        await firstClient.RegisterAsync(reviewRunnerId, "review-executor", CancellationToken.None);
        var claim = await firstClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, "review-host:killed-generation", 120),
            CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        using var firstStop = new CancellationTokenSource();
        // The first generation runs the claimed attempt the way its daemon does.
        var first = new Runner::AgentRunner.RemoteReviewExecutor(
                options, firstClient, new RReviewStateStore(options.StateDir), firstLogs.Enqueue)
            .RunClaimedAsync(claim, firstStop.Token);
        await WaitUntilAsync(
            () => TryReadAllLines(marker) is { } lines && lines.SequenceEqual(["first"]),
            () => "first review command did not complete; daemon log:\n" + string.Join("\n", firstLogs),
            attempts: 1200);
        var slot = Assert.Single(new RReviewStateStore(options.StateDir).LoadAll());
        // The command writes its marker before the worker saves the checkpoint.
        // The kill under test comes after that save, during the second command.
        await WaitUntilAsync(
            () => Runner::AgentRunner.DurableReviewProcess.Attach(slot).ReadProgress()
                is { CompletedStepIds.Count: 1 },
            () => "first review command was not checkpointed; daemon log:\n" + string.Join("\n", firstLogs),
            attempts: 1200);
        var fence = slot.Claim.Lease!.Fence;
        firstStop.Cancel();
        await first.WaitAsync(TimeSpan.FromSeconds(30));
        using (var worker = Process.GetProcessById(slot.ProcessId!.Value))
        {
            worker.Kill(entireProcessTree: true);
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }

        using var replacementHttp = factory.CreateClient();
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var replacementClient = new RClient(
            replacementHttp,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: options,
            runnerInstanceId: "review-host:replacement-generation");
        using var stop = new CancellationTokenSource();
        var replacement = new RReviewDaemon(options, replacementClient, logs.Enqueue,
                telemetryProbe: (activeSlots, _) => IdleHostTelemetry(activeSlots))
            .RunAsync(stop.Token);
        await WaitUntilAsync(
            () => logs.Any(line => line.Contains("review worker relaunch", StringComparison.Ordinal)),
            () => "replacement daemon did not relaunch the worker; daemon log:\n" + string.Join("\n", logs),
            attempts: 1200);
        await File.WriteAllTextAsync(release, "continue");
        await WaitUntilAsync(
            () => authority.GetReview(created.AttemptId)?.Outcome is not null,
            () => "resumed review did not settle; daemon log:\n" + string.Join("\n", logs),
            attempts: 1200);
        stop.Cancel();
        await replacement.WaitAsync(TimeSpan.FromSeconds(30));

        var terminal = authority.GetReview(created.AttemptId)!;
        Assert.Equal(ReviewTerminalOutcome.Pass, terminal.Outcome);
        Assert.Equal(fence, terminal.LastFence);
        Assert.Single(terminal.Reports);
        Assert.Equal(["first", "second"], File.ReadAllLines(marker));
        Assert.Contains(logs, line => line.Contains("resumeCompleted=1", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("settling visible restart loss", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Draining_review_executor_claims_nothing_new_and_reports_drained_when_its_review_ends()
    {
        // AGT-3647: deploy drain. A drained executor keeps its running review,
        // gets no new one, and reports drained once the running review ends.
        const string reviewRunnerId = "review-runner-draining";
        var origin = await SeedOriginAsync();
        var resultSha = (await GitAsync(origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        SeedTask(TaskStates.AutoReview, TaskKey, "Drain the review host", "Finish, then stop claiming.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var management = factory.CreateClient();
        management.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var marker = Path.Combine(_workspace, "draining-marker.txt");
        var running = SeedSettledReview(authority, origin, resultSha, "draining-first",
            [AppendLineCommand("only-command", marker, "ran")]);
        // The drain is set on the runner's client identity, as on a real host.
        var identity = factory.Services.GetRequiredService<AgentStudio.Clients.ClientIdentityStore>()
            .Register(new RegisterClientRequest { DisplayName = reviewRunnerId, Kind = "service" });
        Assert.Equal(reviewRunnerId, identity.Id);
        var options = ReviewRunnerOptions(reviewRunnerId);
        using var client = new RClient(http, reviewRunnerId, usesDurableTaskServer: true,
            options: options, runnerInstanceId: "review-host:draining");
        await client.RegisterAsync(reviewRunnerId, "review-executor", CancellationToken.None);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, "review-host:draining", 120), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        Assert.Equal(running.AttemptId, claim.Attempt!.AttemptId);

        (await management.PostAsync($"/api/clients/{reviewRunnerId}/drain", null)).EnsureSuccessStatusCode();
        var draining = (await management.GetFromJsonAsync<AgentStudio.Clients.ClientDrainStatus>(
            $"/api/clients/{reviewRunnerId}/drain-status", ApiJson))!;
        Assert.True(draining.Draining);
        Assert.False(draining.Drained);
        var work = Assert.Single(draining.Running);
        Assert.Equal("review", work.Kind);
        Assert.Equal(running.AttemptId, work.AttemptId);
        // AGT-3852: the host switch is refused before the quiet point.
        Assert.Equal(System.Net.HttpStatusCode.Conflict,
            (await management.PostAsync($"/api/clients/{reviewRunnerId}/deploy-switch", null)).StatusCode);
        Assert.Null(draining.SwitchStartedAt);

        // A second queued review stays unclaimed while the executor drains.
        const string secondTask = TaskKey + "-QUEUED";
        SeedTask(TaskStates.AutoReview, secondTask, "Queued behind the drain", "Wait for resume.", order: 2);
        SeedSettledReview(authority, origin, resultSha, "draining-second",
            [AppendLineCommand("only-command", marker, "second")], secondTask);
        var refused = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, "review-host:draining", 120), CancellationToken.None);
        Assert.NotEqual("claimed", refused.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.ExecutorDraining, refused.Reason);

        var settled = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(running.AttemptId, claim.Lease!.Fence, claim.Lease.AuthorityEpoch,
                "draining-first-settle"),
            resultSha, ReviewTerminalOutcome.InfrastructureFailure, "ReviewWorkerFailed", "test settles the review"));
        Assert.Equal(AttemptWriteStatus.Accepted, settled.Status);
        var drained = (await management.GetFromJsonAsync<AgentStudio.Clients.ClientDrainStatus>(
            $"/api/clients/{reviewRunnerId}/drain-status", ApiJson))!;
        Assert.True(drained.Drained);
        Assert.Empty(drained.Running);

        // AGT-3852: the recorded switch start is what a reload or a second
        // operator reads back; a repeated start keeps the first time.
        var switchStart = await management.PostAsync($"/api/clients/{reviewRunnerId}/deploy-switch", null);
        switchStart.EnsureSuccessStatusCode();
        var started = (await switchStart.Content.ReadFromJsonAsync<AgentStudio.Clients.ClientDrainStatus>(ApiJson))!;
        Assert.NotNull(started.SwitchStartedAt);
        (await management.PostAsync($"/api/clients/{reviewRunnerId}/deploy-switch", null)).EnsureSuccessStatusCode();
        var reloaded = (await management.GetFromJsonAsync<AgentStudio.Clients.ClientDrainStatus>(
            $"/api/clients/{reviewRunnerId}/drain-status", ApiJson))!;
        Assert.Equal(started.SwitchStartedAt, reloaded.SwitchStartedAt);
        Assert.Equal(drained.DrainRequestedAt, reloaded.DrainRequestedAt);

        // AGT-3930: a cancel from a session that loaded before the switch is
        // refused with the current status; the drain and switch start stay.
        var cancel = await management.PostAsync($"/api/clients/{reviewRunnerId}/deploy-cancel", null);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, cancel.StatusCode);
        var refusal = (await cancel.Content.ReadFromJsonAsync<CancelRefusal>(ApiJson))!;
        Assert.Equal("client-switch-started", refusal.Error);
        Assert.Equal(started.SwitchStartedAt, refusal.Status.SwitchStartedAt);
        Assert.True(refusal.Status.Draining);
        var kept = (await management.GetFromJsonAsync<AgentStudio.Clients.ClientDrainStatus>(
            $"/api/clients/{reviewRunnerId}/drain-status", ApiJson))!;
        Assert.Equal(started.SwitchStartedAt, kept.SwitchStartedAt);
        Assert.Equal(drained.DrainRequestedAt, kept.DrainRequestedAt);

        (await management.PostAsync($"/api/clients/{reviewRunnerId}/resume", null)).EnsureSuccessStatusCode();
        var resumed = (await management.GetFromJsonAsync<AgentStudio.Clients.ClientDrainStatus>(
            $"/api/clients/{reviewRunnerId}/drain-status", ApiJson))!;
        Assert.False(resumed.Draining);
        Assert.Null(resumed.SwitchStartedAt);
    }

    private sealed record CancelRefusal(string Error, AgentStudio.Clients.ClientDrainStatus Status);

    /// <summary>A coding run settled with a result and one review attempt over it.</summary>
    private static ReviewAttemptDto SeedSettledReview(
        AttemptAuthorityService authority,
        string origin,
        string resultSha,
        string key,
        IReadOnlyList<Contract.ReviewCommandDto> commands,
        string taskKey = TaskKey)
    {
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(origin)!;
        var run = authority.AcquireRun(
            taskKey, repositoryId, null, RunnerId, "coding-host", 120, $"{key}-run").RunAttempt!;
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId, run.LastFence, run.AuthorityEpoch, $"{key}-run-complete"),
            Outcome = "done",
            ResultSha = resultSha,
            Reason = null,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(
                repositoryId, run.AttemptId, resultSha, resultSha, "refs/heads/main", null,
                new string('b', 64), RepositoryUrl: origin),
        });
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey,
            repositoryId,
            resultSha,
            run.AttemptId,
            "requirements",
            $"{key}-policy",
            [],
            $"{key}-create",
            RepositoryUrl: origin,
            ResultRef: "refs/heads/main",
            Plan: new Contract.ReviewPlanDto([.. commands], ["build-tests"])));
        Assert.True(created.Accepted);
        return created.ReviewAttempt!;
    }

    [Fact]
    public async Task Review_daemon_restart_reports_non_adoptable_process_once_the_relaunch_budget_is_spent()
    {
        const string reviewRunnerId = "review-runner-lost-process";
        var origin = await SeedOriginAsync();
        var resultSha = (await GitAsync(origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        SeedTask(
            TaskStates.AutoReview,
            TaskKey,
            "Report non-adoptable review",
            "Keep restart loss visible.");

        using var factory = BuildFactory();
        using var firstHttp = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(origin)!;
        var run = authority.AcquireRun(
            TaskKey,
            repositoryId,
            null,
            RunnerId,
            "coding-host",
            120,
            "lost-review-run").RunAttempt!;
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId,
                run.LastFence,
                run.AuthorityEpoch,
                "lost-review-run-complete"),
            Outcome = "done",
            ResultSha = resultSha,
            Reason = null,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(
                repositoryId,
                run.AttemptId,
                resultSha,
                resultSha,
                "refs/heads/main",
                null,
                new string('b', 64),
                RepositoryUrl: origin),
        });
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey,
            repositoryId,
            resultSha,
            run.AttemptId,
            "requirements",
            "lost-process-policy",
            [],
            "lost-review-create",
            RepositoryUrl: origin,
            ResultRef: "refs/heads/main",
            Plan: new Contract.ReviewPlanDto([], [])));
        Assert.True(created.Accepted);

        var options = ReviewRunnerOptions(reviewRunnerId);
        using (var firstClient = new RClient(
                   firstHttp,
                   reviewRunnerId,
                   usesDurableTaskServer: true,
                   options: options,
                   runnerInstanceId: "review-host:lost-generation"))
        {
            await firstClient.RegisterAsync(reviewRunnerId, "review-executor", CancellationToken.None);
            var claim = await firstClient.ClaimReviewAsync(
                new Contract.ReviewClaimRequest(
                    reviewRunnerId,
                    "review-host:lost-generation",
                    120),
                CancellationToken.None);
            Assert.Equal("claimed", claim.Status);
            var repositoryPath = Path.Combine(
                options.ReviewWorkDir,
                claim.Lease!.ResourceNamespace,
                "repository");
            // AGT-3647: a worker that already died twice is settled as lost.
            var store = new RReviewStateStore(options.StateDir);
            store.Save(store.Create(claim, repositoryPath) with
            {
                WorkerRelaunches = Runner::AgentRunner.DurableReviewProcess.MaximumWorkerRelaunches,
            });
        }

        using var replacementHttp = factory.CreateClient();
        var replacementLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var replacementClient = new RClient(
            replacementHttp,
            reviewRunnerId,
            usesDurableTaskServer: true,
            options: options,
            runnerInstanceId: "review-host:replacement-generation");
        using var replacementStop = new CancellationTokenSource();
        var replacementRun = new RReviewDaemon(
                options,
                replacementClient,
                replacementLogs.Enqueue)
            .RunAsync(replacementStop.Token);

        await WaitUntilAsync(
            () => authority.GetReview(created.ReviewAttempt!.AttemptId)?.Outcome
                  == ReviewTerminalOutcome.InfrastructureFailure,
            "non-adoptable review did not produce an infrastructure terminal");
        replacementStop.Cancel();
        await replacementRun.WaitAsync(TimeSpan.FromSeconds(10));

        var terminal = authority.GetReview(created.ReviewAttempt!.AttemptId)!;
        Assert.Equal("ExecutorRestarted", terminal.FailureClassification);
        Assert.Contains("Lost work extent: 0 of 0 review commands completed", terminal.TerminalReason);
        Assert.Contains("no persisted review process identity", terminal.TerminalReason);
        Assert.Contains(replacementLogs, line => line.Contains(
            "settling visible restart loss",
            StringComparison.Ordinal));
        var reportPath = Path.Combine(
            _watchPath,
            TaskStates.AutoReview,
            TaskKey,
            $"remote-review-grade-{created.ReviewAttempt.AttemptId}.md");
        // Evidence projection (AGT-2762) runs on a background queue after the
        // settlement checked above, so the grade file is not guaranteed to
        // exist the instant the daemon's run task completes. A transient
        // IOException sends it through one 5s-backoff retry, so the budget
        // here is longer than WaitUntilAsync's default 10s.
        await WaitUntilAsync(
            () => File.Exists(reportPath),
            "evidence projection did not write the grade file before the wait budget expired",
            attempts: 400);
        Assert.Contains("ExecutorRestarted", File.ReadAllText(reportPath), StringComparison.Ordinal);
        Assert.Contains("Lost work extent", File.ReadAllText(reportPath), StringComparison.Ordinal);
    }
}
