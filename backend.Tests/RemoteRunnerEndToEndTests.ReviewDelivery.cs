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
    public async Task Monolith_v1_review_plane_runs_one_concern_fix_round_then_accepts_pass_end_to_end()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        const string baseSha = "4136f00d4136f00d4136f00d4136f00d4136f00d";
        const string artifactDigest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string reviewRunnerId = "review-runner-e2e";
        const string reviewInstance = "review-host:4243";
        SeedTask(TaskStates.Progress, TaskKey, "Remote review plane", "Build and verify.", publicKey: TaskKey);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var coding = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await coding.RegisterAsync(ProjectName, "service", ct);
        StartInProgress(factory, TaskKey);
        var lease = await coding.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "coding-host", 4242, "codex"), ct);
        Assert.True(lease.Granted);

        var mismatchedRef = await Assert.ThrowsAsync<Runner::AgentRunner.TaskServerException>(() =>
            coding.CompleteRunAsync(new RRemoteComplete(
                TaskKey,
                lease.Lease!.LeaseId,
                lease.Lease.FencingToken,
                RunnerId,
                "Done",
                ResultSha: resultSha,
                AttemptChainId: lease.Lease.LeaseId,
                Repository: "https://example.invalid/agent-studio.git",
                AttemptId: lease.Lease.AttemptId,
                AuthorityEpoch: lease.Lease.AuthorityEpoch,
                IdempotencyKey: "v1-review-plane-wrong-fence-ref",
                BaseSha: baseSha,
                ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                    lease.Lease.AttemptId!,
                    lease.Lease.FencingToken + 1,
                    resultSha),
                ArtifactManifestDigest: artifactDigest), ct));
        Assert.Equal(400, mismatchedRef.StatusCode);
        Assert.Contains("current fenced attempt", mismatchedRef.Message);

        var completion = await coding.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease!.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "v1-review-plane-completion",
            BaseSha: baseSha,
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                resultSha),
            ArtifactManifestDigest: artifactDigest), ct);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var codingRelease = await coding.ReleaseLeaseAsync(new RRelease(
            TaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            lease.Lease.AttemptId,
            lease.Lease.AuthorityEpoch,
            "v1-review-plane-coding-release"), ct);
        Assert.Equal("Released", codingRelease.Outcome);

        var compatibility = await http.PostAsJsonAsync(
            "/api/v1/protocol/compatibility",
            new Contract.ProtocolCompatibilityRequest(
                "review-runner",
                "1.0.0",
                Contract.TaskServerProtocol.Current),
            ct);
        compatibility.EnsureSuccessStatusCode();
        var compatible = await compatibility.Content.ReadFromJsonAsync<Contract.ProtocolCompatibilityResponse>(ct);
        Assert.True(compatible!.Supported);
        Assert.Contains("review-plane", compatible.Server.Capabilities!);

        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);

        using var reviewClient = new RClient(
            http,
            reviewRunnerId,
            usesDurableTaskServer: true);
        var claim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            ct);
        Assert.Equal("claimed", claim.Status);
        Assert.Equal(completion.ReviewAttemptId, claim.Attempt!.AttemptId);
        Assert.True(claim.Lease!.Fence > 0);
        Assert.True(claim.Lease.AuthorityEpoch > 0);
        Assert.Equal(resultSha, claim.Subject!.ExpectedResultSha);

        var renewed = await reviewClient.RenewReviewLeaseAsync(
            claim.Attempt.AttemptId,
            new Contract.ReviewLeaseRenewRequest(
                reviewRunnerId,
                reviewInstance,
                claim.Lease.LeaseId,
                claim.Lease.Fence,
                "v1-review-renew",
                120,
                claim.Lease.AuthorityEpoch),
            ct);
        Assert.Equal(claim.Lease.AuthorityEpoch, renewed.AuthorityEpoch);

        var reportRequest = new Contract.ReviewReportRequest(
            reviewRunnerId,
            reviewInstance,
            claim.Lease.LeaseId,
            claim.Lease.Fence,
            "v1-review-concern",
            "Pass",
            null,
            "Requirement fit found one actionable concern.",
            new Contract.ReviewWorkspaceProofDto(
                claim.Subject.RepositoryId,
                resultSha,
                resultSha,
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                false,
                false,
                "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                claim.Lease.ResourceNamespace),
            new Contract.ReviewEnvironmentDto(
                "review-host",
                reviewRunnerId,
                reviewInstance,
                "linux",
                "x64",
                "10.0",
                new Dictionary<string, string>(),
                new Dictionary<string, string>()),
            SealedPlanEvidence(claim),
            [],
            [
                // A code-quality concern is advisory and starts no fix round, so
                // the concern that spends the round comes from requirement fit.
                .. PassingPlanVerdicts(claim).Where(verdict => verdict.Aspect != "requirement-fit"),
                new Contract.ReviewVerdictDto(
                    "requirement-fit",
                    "concerns",
                    "RemoteAspectVerdict",
                    "Dead assertion in backend.Tests/FooTests.cs.",
                    "backend.Tests/FooTests.cs",
                    "Remove the dead assertion."),
            ],
            claim.Lease.AuthorityEpoch);
        var concernReport = await ReportReviewUntilSettledAsync(
            http,
            claim.Attempt.AttemptId,
            reportRequest,
            ct);
        Assert.Equal("Pass", concernReport.Outcome);
        Assert.Equal(TaskStates.Ready, concernReport.TaskState);
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        Assert.True(Directory.Exists(readyFolder));
        var followUp = await File.ReadAllTextAsync(
            Path.Combine(readyFolder, "orchestrator-follow-up.md"), ct);
        Assert.Contains("Review concern fix round", followUp);
        Assert.Contains("Remove the dead assertion.", followUp);
        var usedRound = Assert.IsType<ReviewConcernRoundLedger>(
            ReviewConcernRoundStore.Read(readyFolder));
        Assert.Equal(1, usedRound.Used);
        Assert.True(usedRound.StillOpen);

        var duplicate = await ReportReviewUntilSettledAsync(
            http,
            claim.Attempt.AttemptId,
            reportRequest,
            ct);
        Assert.Equal(concernReport.ReportId, duplicate.ReportId);

        var reportedAttempt = await http.GetFromJsonAsync<Contract.ReviewAttemptDto>(
            $"/api/v1/reviews/attempts/{claim.Attempt.AttemptId}",
            ct);
        Assert.Equal("Pass", reportedAttempt!.Outcome);

        var firstCleanup = await reviewClient.CleanupReviewAsync(
            claim.Attempt.AttemptId,
            new Contract.ReviewCleanupRequest(
                reviewRunnerId,
                reviewInstance,
                claim.Lease.LeaseId,
                claim.Lease.Fence,
                "v1-review-concern-cleanup",
                true,
                AuthorityEpoch: claim.Lease.AuthorityEpoch),
            ct);
        Assert.Equal("cleaned", firstCleanup.Status);

        // Run the continuation through the remote coding claim path. This is
        // intentionally a fresh lease with no resumable CLI session: trigger
        // provenance must still say review-concern rather than initial.
        using var continuationHttp = factory.CreateClient();
        using var continuationCoding = new RClient(continuationHttp, RunnerId);
        await RegisterCodingRunnerAsync(continuationCoding, continuationHttp, ct);
        await AssignRemoteAsync(continuationHttp);
        await AddRepositoryUrlAsync(
            continuationHttp,
            "https://example.invalid/agent-studio.git");
        var continuationClaim = await ClaimWithSuccessfulPreflightAsync(
            continuationCoding,
            new RClaim(
                RunnerId,
                ProjectName,
                "coding-host",
                4242,
                "codex",
                IdempotencyKey: "v1-review-concern-fix-claim"));
        Assert.Equal(RClaimStatus.Claimed, continuationClaim.Status);
        Assert.False(string.IsNullOrWhiteSpace(continuationClaim.TaskKey));
        Assert.NotNull(continuationClaim.Lease);
        var continuationLease = continuationClaim.Lease!;
        var authoritativeRun = factory.Services
            .GetRequiredService<AttemptAuthorityService>()
            .GetRun(continuationLease.AttemptId!);
        Assert.NotNull(authoritativeRun);
        Assert.Equal(authoritativeRun!.TaskKey, continuationClaim.TaskKey);
        var claimedFolder = Assert.Single(Directory.GetDirectories(
            _watchPath, TaskKey, SearchOption.AllDirectories));
        Assert.Equal(TaskStates.Progress, Directory.GetParent(claimedFolder)!.Name);
        var sessions = File.ReadAllLines(TaskPaths.SessionEventsLog(claimedFolder))
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonSerializer.Deserialize<SessionEvent>(line, ApiJson))
            .OfType<SessionEvent>()
            .ToList();
        var concernRun = Assert.Single(sessions, item =>
            string.Equals(item.RunAttemptId, continuationLease.AttemptId, StringComparison.Ordinal));
        Assert.Equal(RunTriggers.ReviewConcern, concernRun.Trigger);
        Assert.Equal("pipeline", concernRun.TriggeredBy);
        Assert.Contains(claim.Attempt!.AttemptId, concernRun.TriggerSource, StringComparison.Ordinal);

        var secondCompletion = await continuationCoding.CompleteRunAsync(new RRemoteComplete(
            continuationClaim.TaskKey!,
            continuationLease.LeaseId,
            continuationLease.FencingToken,
            RunnerId,
            "Done",
            ResultSha: resultSha,
            AttemptChainId: continuationLease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: continuationLease.AttemptId,
            AuthorityEpoch: continuationLease.AuthorityEpoch,
            IdempotencyKey: "v1-review-concern-fix-completion",
            BaseSha: baseSha,
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                continuationLease.AttemptId!,
                continuationLease.FencingToken,
                resultSha),
            ArtifactManifestDigest: artifactDigest), ct);
        Assert.Equal(TaskStates.AutoReview, secondCompletion!.TargetState);

        var secondClaim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            ct);
        Assert.Equal("claimed", secondClaim.Status);
        Assert.Equal(secondCompletion.ReviewAttemptId, secondClaim.Attempt!.AttemptId);
        var passRequest = PassingV1ReviewReport(secondClaim, "v1-review-pass") with
        {
            Summary = "The concern is fixed and the scoped review passed.",
            Commands = SealedPlanEvidence(secondClaim),
            Verdicts =
            [
                .. PassingPlanVerdicts(secondClaim).Where(verdict => verdict.Aspect != "requirement-fit"),
                new Contract.ReviewVerdictDto(
                    "requirement-fit",
                    "pass",
                    "RemoteAspectVerdict",
                    "The dead assertion is gone.",
                    "backend.Tests/FooTests.cs",
                    "none"),
            ],
        };
        // The reconciler moves the waiting card on within a second (AGT-3428: this
        // repository defines no verify commands). Stopped, it cannot race the reads below.
        await factory.Services.GetRequiredService<DeliveryChainReconciler>().StopAsync(ct);
        var passReport = await ReportReviewUntilSettledAsync(
            http,
            secondClaim.Attempt.AttemptId,
            passRequest,
            ct);
        Assert.Equal("Pass", passReport.Outcome);
        // AGT-2920: the guarded delivery chain admits Human Review only with an
        // integrated delivery. This fixture's result lives in no repository the
        // merge runner can reach, so the accepted Pass waits in Auto Review in
        // the integrating phase for the delivery-chain reconciler.
        Assert.Equal(TaskStates.AutoReview, passReport.TaskState);
        var integratingFolder = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        Assert.True(Directory.Exists(integratingFolder));
        Assert.Equal(
            LifecyclePhases.Integrating,
            factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!.Phase);
        var settledRound = Assert.IsType<ReviewConcernRoundLedger>(
            ReviewConcernRoundStore.Read(integratingFolder));
        Assert.Equal(1, settledRound.Used);
        Assert.False(settledRound.StillOpen);

        var secondCleanup = await reviewClient.CleanupReviewAsync(
            secondClaim.Attempt.AttemptId,
            new Contract.ReviewCleanupRequest(
                reviewRunnerId,
                reviewInstance,
                secondClaim.Lease!.LeaseId,
                secondClaim.Lease.Fence,
                "v1-review-pass-cleanup",
                true,
                AuthorityEpoch: secondClaim.Lease.AuthorityEpoch),
            ct);
        Assert.Equal("cleaned", secondCleanup.Status);

        var handoff = await http.GetFromJsonAsync<Contract.ResultHandoffDto>(
            $"/api/v1/runs/{lease.Lease.AttemptId}/result-handoff",
            ct);
        Assert.Equal(resultSha, handoff!.Envelope.ResultSha);
        Assert.Equal(lease.Lease.AttemptId, handoff.Envelope.SourceRunAttemptId);
    }

    [Theory]
    [InlineData("QS")]
    [InlineData("CAC")]
    [InlineData("TE")]
    [Trait("Category", "MachineBound")]
    public async Task Monolith_v1_green_remote_delivery_integrates_before_human_review(
        string deliveryProject)
    {
        const string reviewRunnerId = "review-runner-immediate-integration";
        const string reviewInstance = "review-host:immediate-integration";
        var origin = await SeedOriginAsync();
        await GitAsync(origin, "branch", "develop", "main");
        var repository = Path.Combine(_workspace, "integration-repository");
        await GitAsync(_workspace, "clone", origin, repository);
        await GitAsync(repository, "config", "user.name", "Remote Integration Test");
        await GitAsync(repository, "config", "user.email", "remote-integration@example.invalid");
        await GitAsync(repository, "checkout", "-b", "delivery-work", "origin/develop");
        // AGT-3428: a repository without checks merges only when its definition says so.
        Directory.CreateDirectory(Path.Combine(repository, ".agent-studio"));
        await File.WriteAllTextAsync(Path.Combine(repository, ".agent-studio", "project.yml"),
            "schemaVersion: 1\nstack: [custom]\ncommands:\n  prepare: .agent-studio/prepare\n"
            + "  build: []\n  test: []\n  lint: []\n");
        await File.WriteAllTextAsync(Path.Combine(repository, ".agent-studio", "prepare"), "#!/bin/sh\nset -eu\n");
        await GitAsync(repository, "add", ".agent-studio");
        await GitAsync(repository, "commit", "-m", "chore: declare that no checks apply");
        await GitAsync(repository, "push", "origin", "HEAD:develop");
        var baseSha = (await GitAsync(repository, "rev-parse", "origin/develop")).StdOut.Trim();
        await File.WriteAllTextAsync(
            Path.Combine(repository, "remote-immediate.txt"),
            "remote delivery\n");
        await GitAsync(repository, "add", "remote-immediate.txt");
        await GitAsync(repository, "commit", "-m", "feat: remote immediate delivery");
        var resultSha = (await GitAsync(repository, "rev-parse", "HEAD")).StdOut.Trim();
        SeedTask(
            TaskStates.Progress,
            TaskKey,
            "Immediate Remote integration",
            "Deliver and integrate before Human Review.");

        using var factory = BuildFactory(
            repositoryPath: repository,
            primaryProjectName: deliveryProject);
        using var http = factory.CreateClient();
        // This test owns acceptance below. The push worker otherwise triggers
        // the automatic rail, which can move the folder while proof is read.
        factory.Services.GetRequiredService<IConfiguration>()["AcceptanceRail:Enabled"] = "false";
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var seededTask = scanner.FindJob(TaskKey, _watchPath)!;
        var canonicalTaskKey = seededTask.Key ?? seededTask.TaskKey;
        factory.Services.GetRequiredService<ProjectSettingsService>()
            .SetIntegrationBranch(deliveryProject, "develop");
        using var coding = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await coding.RegisterAsync(deliveryProject, "service", ct);
        StartInProgress(factory, TaskKey);
        var lease = await coding.AcquireLeaseAsync(
            new RAcquire(canonicalTaskKey, RunnerId, deliveryProject, "coding-host", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        var immutableRef = Contract.FencedGitRefs.ImmutableResult(
            lease.Lease!.AttemptId!,
            lease.Lease.FencingToken,
            resultSha);
        await GitAsync(repository, "push", "origin", $"HEAD:{immutableRef}");
        await GitAsync(repository, "checkout", "main");

        var completion = await coding.CompleteRunAsync(new RRemoteComplete(
            canonicalTaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            ResultSha: resultSha,
            AttemptChainId: lease.Lease.LeaseId,
            Repository: origin,
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "immediate-integration-completion",
            BaseSha: baseSha,
            ImmutableResultRef: immutableRef,
            ArtifactManifestDigest: new string('a', 64),
            IntegrationBranch: "refs/heads/develop"), ct);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);

        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(
            http,
            reviewRunnerId,
            usesDurableTaskServer: true);
        var claim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            ct);
        Assert.Equal("claimed", claim.Status);
        // AGT-2839: the executor reports the integration ref and the merge base
        // it verified the delivery on, so the local gate can later tell an
        // unchanged base from a moved one.
        var reviewedBase = baseSha;
        var reportRequest = PassingV1ReviewReport(claim, "immediate-integration-review") with
        {
            Summary = "All applicable Remote gates passed; build/test is not applicable.",
            Commands = SealedPlanEvidence(claim),
            Verdicts = PassingPlanVerdicts(claim),
        };
        reportRequest = reportRequest with
        {
            Workspace = reportRequest.Workspace with
            {
                IntegrationRef = "refs/heads/develop",
                MergeBaseSha = reviewedBase,
                IntegrationTipSha = reviewedBase,
            },
        };

        var report = await ReportReviewUntilSettledAsync(http, claim.Attempt!.AttemptId, reportRequest, ct);
        Assert.True(report.TaskState == TaskStates.HumanReview, JsonSerializer.Serialize(report));
        var reviewed = scanner.FindJob(canonicalTaskKey, _watchPath)!;
        // AGT-2996: the merge lands on the Studio integration lane and then on
        // origin; it never creates or moves the checkout's own develop branch.
        async Task<string> IntegratedTipAsync()
        {
            var line = factory.Services.GetRequiredService<GitService>()
                .IntegrationBaseRef(repository, "develop");
            return (await GitAsync(repository, "rev-parse", line)).StdOut.Trim();
        }
        var ancestry = await GitAsync(
            repository,
            ["merge-base", "--is-ancestor", resultSha, await IntegratedTipAsync()],
            allowFailure: true);
        var branches = await GitAsync(repository, "branch", "--all", "--verbose");
        Assert.True(
            ancestry.ExitCode == 0,
            $"Delivery did not reach develop: {ancestry.StdErr}\n{branches.StdOut}\n" +
            (File.Exists(Path.Combine(reviewed.FolderPath, PipelineExecutionLog.FileName))
                ? File.ReadAllText(Path.Combine(reviewed.FolderPath, PipelineExecutionLog.FileName))
                : "no pipeline record"));

        Assert.Equal(TaskStates.HumanReview, reviewed.State);
        var integration = Assert.Single(
            factory.Services.GetRequiredService<TaskIntegrationStatusService>()
                .BuildLookup([reviewed]).Values);
        // AGT-2849: immediate integration merges into the integration lane and
        // hands the origin push to its own worker. Whether that push
        // has already landed at this instant is a race, so the assertion is the
        // one that is actually decided here - the delivery is merged - and the
        // exact verdict is integrated or merged-locally accordingly.
        Assert.True(
            IntegrationStatuses.IsMerged(integration.Status),
            $"the delivery is not merged into develop: {integration.Status} ({integration.Detail})");

        // AGT-2839: the settle path records what the review verified, durably
        // and synchronously - the merge gate reads it before the async evidence
        // projection has run.
        var verification = ReviewVerificationStore.Read(reviewed.FolderPath);
        Assert.NotNull(verification);
        Assert.Equal(claim.Attempt!.AttemptId, verification!.AttemptId);
        Assert.Equal("Pass", verification.Outcome);
        Assert.Equal(resultSha, verification.ResultSha);
        Assert.Equal("refs/heads/develop", verification.IntegrationRef);
        Assert.Equal(reviewedBase, verification.MergeBaseSha);
        Assert.Equal(reviewedBase, verification.IntegrationTipSha);
        Assert.Equal(reportRequest.Workspace.TreeHash, verification.TestedTreeSha);
        // This plan declares no build/test aspect, so there is no test verdict
        // to reuse and a later merge still runs the full gate.
        Assert.Equal(ReviewBuildTestGateClasses.NotApplicable, verification.BuildTestGate);

        var timeline = factory.Services.GetRequiredService<TimelineLog>()
            .ReadAll(reviewed.FolderPath)
            .ToList();
        var integratedAt = timeline.FindIndex(item =>
            item.Kind == TimelineEventKinds.IntegrationSucceeded
            && item.Details?.GetValueOrDefault("stage") == "pre-human-review");
        var humanReviewAt = timeline.FindIndex(item =>
            item.Kind == TimelineEventKinds.LaneChanged
            && item.Details?.GetValueOrDefault("to") == TaskStates.HumanReview);
        Assert.True(integratedAt >= 0, "Immediate integration evidence was not recorded.");
        Assert.True(humanReviewAt > integratedAt, "Human Review was entered before integration settled.");

        // AGT-2860: the durable resume point travels with the card and reaches
        // its final stage on the happy path, so a restart anywhere inside this
        // sequence has something to resume from instead of a terminal Pass with
        // no record of what the delivery gate decided.
        var settlement = RemoteDeliverySettlementStore.Read(reviewed.FolderPath);
        Assert.NotNull(settlement);
        Assert.Equal(claim.Attempt.AttemptId, settlement!.ReviewAttemptId);
        Assert.True(settlement.ShouldIntegrate);
        Assert.Equal(RemoteDeliverySettlementStage.LaneSettled, settlement.Stage);
        Assert.Equal("develop", settlement.IntegrationBranch);

        var developBeforeAcceptance = await IntegratedTipAsync();
        var pipelineBeforeAcceptance = factory.Services.GetRequiredService<PipelineExecutionLog>()
            .Read(reviewed.FolderPath)!.Steps.Single(step =>
                step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        var accepted = await factory.Services.GetRequiredService<TaskTransitionService>()
            .MoveAsync(canonicalTaskKey, TaskStates.Completed, _watchPath, ct);
        Assert.True(accepted.Status == MoveJobStatus.Success, $"{accepted.Status}: {accepted.Message}");
        var completedTask = scanner.FindJob(canonicalTaskKey, _watchPath)!;
        Assert.Equal(TaskStates.Completed, completedTask.State);
        Assert.Equal(developBeforeAcceptance, await IntegratedTipAsync());
        var pipelineAfterAcceptance = factory.Services.GetRequiredService<PipelineExecutionLog>()
            .Read(completedTask.FolderPath)!.Steps.Single(step =>
                step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.Equal(pipelineBeforeAcceptance.Status, pipelineAfterAcceptance.Status);
        Assert.Equal(pipelineBeforeAcceptance.Verdict, pipelineAfterAcceptance.Verdict);
        Assert.Equal(pipelineBeforeAcceptance.CompletedAt, pipelineAfterAcceptance.CompletedAt);
    }
}
