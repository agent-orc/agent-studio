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
    public async Task Monolith_v1_review_executor_accepts_capability_advertisement()
    {
        const string reviewRunnerId = "review-runner-capabilities";
        const string reviewInstance = "review-capability-host:4243";

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        var advertisedAt = DateTime.UtcNow;

        var response = await http.PutAsJsonAsync(
            $"/api/v1/runners/{reviewRunnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(
                reviewRunnerId,
                reviewInstance,
                Contract.CapabilityProtocol.CurrentSchemaVersion,
                advertisedAt,
                180,
                1,
                [
                    new(
                        Contract.CapabilityProtocol.ReviewExecutor,
                        "executor",
                        Identity: "review"),
                    new(
                        Contract.ReviewCapabilities.SemanticReview,
                        "review",
                        Identity: "remote-review"),
                    new(
                        Contract.ReviewCapabilities.BaselineComparison,
                        "review",
                        Identity: "merge-base"),
                ]));

        response.EnsureSuccessStatusCode();
        var snapshot =
            await response.Content.ReadFromJsonAsync<Contract.RunnerCapabilitySnapshotDto>();
        Assert.NotNull(snapshot);
        Assert.Equal(reviewRunnerId, snapshot.RunnerId);
        Assert.Equal(reviewInstance, snapshot.InstanceId);
        Assert.Equal("open", snapshot.HostAdmission.AdmissionState);
        Assert.Contains(
            snapshot.Capabilities,
            capability => capability.Key == Contract.CapabilityProtocol.ReviewExecutor
                          && capability.HealthState == Contract.CapabilityHealthStates.Healthy
                          && capability.IsFresh);
    }

    [Fact]
    public async Task Unknown_authority_review_report_returns_LeaseExpired_quickly()
    {
        const string executorId = "review-runner-unknown-authority";
        const string instanceId = "review-host:unknown-authority";
        const string expectedSha = "589c462f589c462f589c462f589c462f589c462f";
        var request = new Contract.ReviewReportRequest(
            executorId,
            instanceId,
            "lease-unknown-authority",
            1,
            "unknown-authority-report",
            "Pass",
            null,
            "The report must fail at the authority boundary.",
            new Contract.ReviewWorkspaceProofDto(
                "repository-unknown-authority",
                expectedSha,
                expectedSha,
                expectedSha,
                false,
                false,
                new string('c', 64),
                "review-unknown-authority-f1"),
            new Contract.ReviewEnvironmentDto(
                "review-host",
                executorId,
                instanceId,
                "linux",
                "x64",
                "10.0",
                new Dictionary<string, string>(),
                new Dictionary<string, string>()),
            [],
            [],
            [new Contract.ReviewVerdictDto(
                "build-tests",
                "pass",
                "Verified",
                "Build and tests passed.")],
            1);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        // Warm the host first: the invariant under test is that the REPORT
        // returns quickly at the authority boundary, not that a cold Kestrel
        // pipeline JITs within the same budget - on a loaded Windows host the
        // first request alone can eat the two seconds.
        (await http.GetAsync("/healthz")).EnsureSuccessStatusCode();
        using var response = await http.PostAsJsonAsync(
                "/api/v1/reviews/attempts/review_unknown_authority/report",
                request)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<Contract.ApiError>();
        Assert.NotNull(error);
        Assert.Equal(AttemptWriteStatus.LeaseExpired.ToString(), error.Code);
    }

    [Fact]
    public async Task Review_claim_waits_for_publication_and_replans_the_same_pending_attempt()
    {
        const string reviewer = "published-plan-reviewer";
        const string instance = "published-plan-reviewer:4243";
        var origin = await SeedOriginAsync();
        var checkout = Path.Combine(_workspace, "developer-checkout");
        await GitAsync(_workspace, "clone", origin, checkout);
        await GitAsync(checkout, "switch", "-c", "develop");
        var published = (await GitAsync(checkout, "rev-parse", "HEAD")).StdOut.Trim();
        SeedTask(TaskStates.AutoReview, TaskKey, "Review waits for its plan", "Build and verify.");

        var clock = new FakeTimeProvider();
        using var factory = BuildFactory(repositoryPath: checkout, authorityNow: () => clock.GetUtcNow().UtcDateTime);
        using var http = factory.CreateClient();
        var services = factory.Services;
        var task = services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var plan = services.GetRequiredService<RemoteReviewPlanBuilder>()
            .Build(task, checkout, null, "refs/heads/develop");
        Assert.Null(plan.PlanCommitSha);
        Assert.Contains("origin/develop", plan.PublishedPlanWaitReason);
        var pending = SeedReviewAttempt(services, includeResultEnvelope: true, plan: plan);
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var request = new Contract.ReviewClaimRequest(reviewer, instance, 120);

        var empty = await client.ClaimReviewAsync(request, CancellationToken.None);
        Assert.Equal("empty", empty.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.PublishedPlanUnavailable, empty.Reason);
        var waiting = authority.GetReview(pending.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Pending, waiting.State);
        Assert.Equal(pending.LastFence, waiting.LastFence);
        Assert.Null(waiting.Outcome);

        await GitAsync(checkout, "push", "origin", "develop");
        var claimed = await client.ClaimReviewAsync(request, CancellationToken.None);
        Assert.Equal("claimed", claimed.Status);
        Assert.Equal(pending.AttemptId, claimed.Attempt!.AttemptId);
        Assert.Equal(published, claimed.Subject!.Plan.PlanCommitSha);
        Assert.Null(claimed.Subject.Plan.PublishedPlanWaitReason);
    }

    [Fact]
    public async Task Review_claim_replans_a_stored_plan_commit_that_origin_cannot_reach()
    {
        const string reviewer = "unpublished-plan-reviewer";
        const string instance = "unpublished-plan-reviewer:4243";
        var origin = await SeedOriginAsync();
        var checkout = Path.Combine(_workspace, "developer-checkout");
        await GitAsync(_workspace, "clone", origin, checkout);
        await GitAsync(checkout, "switch", "-c", "develop");
        await GitAsync(checkout, "push", "origin", "develop");
        var published = (await GitAsync(checkout, "rev-parse", "HEAD")).StdOut.Trim();
        File.WriteAllText(Path.Combine(checkout, "local-only.txt"), "operator change");
        await GitAsync(checkout, "add", "local-only.txt");
        await GitAsync(checkout, "-c", "user.name=t", "-c", "user.email=t@example.invalid",
            "commit", "-m", "local only");
        var unpublished = (await GitAsync(checkout, "rev-parse", "HEAD")).StdOut.Trim();
        SeedTask(TaskStates.AutoReview, TaskKey, "Review replans an unpublished plan", "Build and verify.");

        var clock = new FakeTimeProvider();
        using var factory = BuildFactory(repositoryPath: checkout, authorityNow: () => clock.GetUtcNow().UtcDateTime);
        using var http = factory.CreateClient();
        var services = factory.Services;
        var task = services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var plan = services.GetRequiredService<RemoteReviewPlanBuilder>()
            .Build(task, checkout, null, "refs/heads/develop")
            with { PlanCommitSha = unpublished, PublishedPlanWaitReason = null };
        var pending = SeedReviewAttempt(services, includeResultEnvelope: true, plan: plan);
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);

        var claimed = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewer, instance, 120), CancellationToken.None);

        Assert.Equal("claimed", claimed.Status);
        Assert.Equal(pending.AttemptId, claimed.Attempt!.AttemptId);
        Assert.Equal(published, claimed.Subject!.Plan.PlanCommitSha);
    }

    [Fact]
    public async Task Monolith_v1_review_claim_terminalizes_legacy_subject_without_result_envelope()
    {
        const string reviewRunnerId = "review-runner-legacy";
        const string reviewInstance = "review-legacy-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Legacy review subject", "Build and verify.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var legacy = SeedReviewAttempt(factory.Services, includeResultEnvelope: false);
        // The claim-time terminalization honours a grace window (rollout of
        // old runner binaries); age the seeded review past it so this test
        // exercises the terminalize path, not the grace.
        factory.Services.GetRequiredService<AttemptAuthorityService>()
            .AgeReviewForTests(legacy.AttemptId, TimeSpan.FromMinutes(16));
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        var firstClaim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);
        Assert.Equal("empty", firstClaim.Status);

        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var terminal = authority.GetReview(legacy.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Failed, terminal.State);
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, terminal.Outcome);
        Assert.Equal("SnapshotUnavailable", terminal.FailureClassification);
        Assert.Equal(
            AttemptAuthorityService.UnmaterializableReviewSubjectReason,
            terminal.TerminalReason);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));

        var terminalAt = terminal.TerminalAt;
        var secondClaim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);
        Assert.Equal("empty", secondClaim.Status);
        Assert.Equal(terminalAt, authority.GetReview(legacy.AttemptId)!.TerminalAt);
        Assert.Single(authority.GetTaskProjection(TaskKey).ReviewAttempts);
    }

    [Fact]
    public async Task Monolith_v1_review_claim_leaves_an_envelope_less_subject_inside_the_grace_alone()
    {
        const string reviewRunnerId = "review-runner-grace";
        const string reviewInstance = "review-grace-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Fresh review subject", "Build and verify.");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        // No envelope yet and still inside the grace: the completion ingest may
        // simply be in flight. The subject must neither be killed nor handed to
        // an executor that provably cannot materialize it - it waits.
        var fresh = SeedReviewAttempt(factory.Services, includeResultEnvelope: false);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        var claim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);

        Assert.Equal("empty", claim.Status);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var waiting = authority.GetReview(fresh.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Pending, waiting.State);
        Assert.Null(waiting.Lease);
        Assert.Null(waiting.TerminalAt);
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));
    }

    [Fact]
    public void Monolith_v1_review_terminalization_never_kills_an_actively_leased_subject()
    {
        const string reviewRunnerId = "review-runner-leased";
        const string reviewInstance = "review-leased-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Leased review subject", "Build and verify.");

        using var factory = BuildFactory();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var leased = SeedReviewAttempt(factory.Services, includeResultEnvelope: false);
        var claimed = authority.ClaimReview(
            leased.AttemptId,
            reviewRunnerId,
            "review-host",
            300,
            "leased-envelope-less-claim",
            reviewInstance);
        Assert.True(claimed.Accepted);
        // Age past the grace: the terminalizer would now normally kill it, but a
        // live lease means an executor is working - killing it would clear the
        // lease under the running report.
        authority.AgeReviewForTests(leased.AttemptId, TimeSpan.FromMinutes(16));

        var terminalized = authority.TerminalizeLegacyReviewSubjectsWithoutResultEnvelope();

        Assert.DoesNotContain(terminalized, review => review.AttemptId == leased.AttemptId);
        var survivor = authority.GetReview(leased.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Leased, survivor.State);
        Assert.NotNull(survivor.Lease);
        Assert.Null(survivor.TerminalAt);
    }

    [Fact]
    public async Task Monolith_v1_review_claim_replaces_a_stale_card_integration_branch()
    {
        const string reviewRunnerId = "review-runner-stale-branch";
        const string reviewInstance = "review-stale-branch-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Stale integration branch", "Build and verify.");
        // AGT-2220 shape: the card still records the pre-30.07. integration line
        // while develop is the project's working branch. A merge-base against
        // main is an ancient commit the baseline commands no longer run on.
        SetCardIntegrationBranch(TaskStates.AutoReview, "refs/heads/main");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        // The project truth the stale card must yield to: the configured
        // integration branch (blank would mean the checkout's origin/HEAD,
        // and this fixture has no checkout).
        factory.Services.GetRequiredService<ProjectSettingsService>()
            .SetIntegrationBranch(ProjectName, "develop");
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        var claim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);

        Assert.Equal("claimed", claim.Status);
        Assert.Equal("refs/heads/develop", claim.Subject!.Plan.IntegrationRef);
        Assert.Equal("refs/heads/develop", ReadCardIntegrationBranch(TaskStates.AutoReview));
        var corrected = Assert.Single(
            ReadTimeline(TaskStates.AutoReview),
            entry => entry.GetProperty("kind").GetString() == "integration_branch_corrected");
        var details = corrected.GetProperty("details");
        Assert.Equal("main", details.GetProperty("previousBranch").GetString());
        Assert.Equal("refs/heads/develop", details.GetProperty("integrationRef").GetString());
    }

    [Fact]
    public async Task Review_scheduler_creates_a_missing_attempt_once_after_timeout()
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        const string repositoryUrl = "https://example.invalid/agent-studio.git";
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(repositoryUrl)!;
        SeedTask(
            TaskStates.AutoReview,
            TaskKey,
            "Missing review attempt",
            "Build and verify.",
            enteredLaneAt: DateTime.UtcNow.AddHours(-2));

        // The test drives the recovery tick after the same index publication the hosted scheduler awaits.
        using var parent = BuildFactory();
        using var factory = parent.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Startup:HostedServices", "false");
            builder.UseSetting("Startup:RepairSweeps", "false");
        });
        await factory.Services.GetRequiredService<TaskScannerService>().WaitForFirstPublicationAsync(CancellationToken.None);

        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var run = authority.AcquireRun(
            TaskKey, repositoryId, null, RunnerId, "coding-host", 120, "missing-review-run").RunAttempt!;
        var envelope = new Contract.ImmutableResultEnvelope(
            repositoryId,
            run.AttemptId,
            "4136f00d4136f00d4136f00d4136f00d4136f00d",
            resultSha,
            "refs/heads/agent-studio/results/missing-review",
            null,
            new string('a', 64),
            RepositoryUrl: repositoryUrl);
        Assert.True(authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "missing-review-complete"),
            Outcome = "done",
            ResultSha = resultSha,
            ResultEnvelope = envelope,
        }).Accepted);
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();

        Assert.Equal(1, scheduler.RunOnce());
        Assert.Equal(AttemptLifecycleState.Pending,
            authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!.State);
        Assert.Equal(0, scheduler.RunOnce());
        Assert.Single(authority.GetTaskProjection(TaskKey).ReviewAttempts);
    }
}
