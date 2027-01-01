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
    /// <summary>
    /// The bounded chain: three infrastructure retries, then Escalated. Each
    /// attempt fails for a different reason: three identical failures are one
    /// cause, and AGT-W57's cause breaker parks the card on a cause card
    /// instead of spending its retry budget. The AGT-3089 row sends the
    /// AGT-3033 report of a worker that predates the diagnosis contract once.
    /// A retry on the unchanged SHA would give the same report, so it escalates
    /// at once and names the worker release.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Monolith_v1_review_plane_exhausts_three_infrastructure_retries_to_escalated(
        bool preDiagnosisWorker)
    {
        const string reviewRunnerId = "review-runner-budget";
        const string reviewInstance = "review-budget-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Remote review retry budget", "Build and verify.");

        var now = DateTime.UtcNow;
        using var factory = BuildFactory(authorityNow: () => now);
        using var http = factory.CreateClient();
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        Contract.ReviewReportDto? terminal = null;
        var reports = preDiagnosisWorker ? 1 : AttemptAuthorityService.ReviewInfrastructureRetryBudget + 1;
        for (var attemptNumber = 1; attemptNumber <= reports; attemptNumber++)
        {
            var claim = await reviewClient.ClaimReviewAsync(
                new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
                CancellationToken.None);
            Assert.Equal("claimed", claim.Status);

            var report = await reviewClient.ReportReviewAsync(
                claim.Attempt!.AttemptId,
                preDiagnosisWorker
                    ? PreDiagnosisWorkerReport(claim, reviewRunnerId, reviewInstance, $"review-infra-{attemptNumber}")
                    : InfrastructureReport(
                        claim,
                        reviewRunnerId,
                        reviewInstance,
                        $"review-infra-{attemptNumber}",
                        DistinctInfrastructureCauses[attemptNumber - 1]),
                CancellationToken.None);
            if (attemptNumber < reports)
            {
                Assert.True(report.RetryScheduled);
                Assert.Equal(TaskStates.AutoReview, report.TaskState);

                // AGT-2841: the successor is scheduled with bounded backoff, not
                // minted synchronously - advance the fake clock past the
                // longest configured delay and fire the scheduler so the next
                // claim in this loop has a successor to pick up.
                now = now.Add(AttemptAuthorityService.ReviewInfrastructureRetryBackoff[^1])
                          .Add(TimeSpan.FromSeconds(1));
                Assert.Equal(1, scheduler.RunOnce());
            }
            else
            {
                terminal = report;
            }
        }

        Assert.NotNull(terminal);
        Assert.False(terminal.RetryScheduled);
        Assert.Equal(TaskStates.Escalated, terminal.TaskState);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));

        var projection = factory.Services
            .GetRequiredService<AttemptAuthorityService>()
            .GetTaskProjection(TaskKey);
        Assert.Equal(reports, projection.ReviewAttempts.Count);
        Assert.All(
            projection.ReviewAttempts,
            attempt => Assert.Equal(
                projection.CurrentReviewSubject!.SubjectId,
                attempt.Subject.SubjectId));
        Assert.DoesNotContain(
            projection.ReviewAttempts,
            attempt => attempt.State is AttemptLifecycleState.Pending or AttemptLifecycleState.Leased);
        if (!preDiagnosisWorker) return;

        Assert.Equal("ReviewInfra", terminal.Outcome);
        Assert.Equal(
            Contract.ReviewReportDiagnosisPolicy.DiagnosisContractUnsupported,
            terminal.FailureClassification);
        Assert.Equal(0, scheduler.RunOnce());
        Assert.DoesNotContain(
            ReadTimeline(TaskStates.Escalated),
            entry => entry.GetProperty("kind").GetString() == "review_infrastructure_retry_scheduled");
        var status = await File.ReadAllTextAsync(
            Path.Combine(_watchPath, TaskStates.Escalated, TaskKey, "status.md"));
        var category = status
            .Split('\n')
            .First(line => line.StartsWith("- Category: ", StringComparison.Ordinal));
        Assert.Contains(HumanReviewEscalationCategories.Environmental, category, StringComparison.Ordinal);
        var reason = status
            .Split('\n')
            .First(line => line.StartsWith("- Reason: ", StringComparison.Ordinal));
        Assert.Contains(
            $"Review worker {PreDiagnosisWorkerRelease} on {reviewRunnerId} predates the diagnosis contract",
            reason,
            StringComparison.Ordinal);
        Assert.DoesNotContain("exhausted its budget", reason, StringComparison.Ordinal);
    }

    /// <summary>One retryable infrastructure class per attempt of the bounded chain.</summary>
    private static readonly string[] DistinctInfrastructureCauses =
        ["SnapshotUnavailable", "PreparationFailed", "BaselineUnavailable", "CommandStalled"];

    /// <summary>Release the AGT-3033 review host reported (commit of 27.09.).</summary>
    private const string PreDiagnosisWorkerRelease = "20260928T1211Z-v0.9.4-6759fe303";

    /// <summary>
    /// The AGT-3033 report of a worker that predates the AGT-2916 diagnosis
    /// contract: ProductFailure, one failed candidate verify command without a
    /// diagnosis, no clean repeat, and the worker release in the environment.
    /// </summary>
    private static Contract.ReviewReportRequest PreDiagnosisWorkerReport(
        Contract.ReviewClaimResponse claim,
        string runnerId,
        string instanceId,
        string idempotencyKey)
    {
        var report = InfrastructureReport(claim, runnerId, instanceId, idempotencyKey);
        var ranAt = claim.Lease!.AcquiredAt;
        string[] failures =
        [
            "TestClockGuardTests.Test_files_do_not_read_the_wall_clock_or_date_data_without_a_clock",
            "WaitsOnEndpointsTests.PutWaitsOn_DropsUnsatisfiableDependency_AndReleasesReadyCard",
        ];
        return report with
        {
            Outcome = "ProductFailure",
            FailureClassification = "NewTestFailures",
            Summary = "2 new failures; Step verify-3 is already exiting 1 on the merge base.",
            Environment = report.Environment with
            {
                Worker = new Contract.ReviewWorkerProvenanceDto(
                    PreDiagnosisWorkerRelease,
                    "/opt/agent-runner/AgentRunner",
                    PreDiagnosisWorkerRelease),
            },
            Commands =
            [
                new Contract.ReviewCommandEvidenceDto(
                    "verify-3",
                    "build-tests",
                    "dotnet",
                    ["test", "backend.Tests", "--no-build"],
                    claim.Subject!.ExpectedResultSha,
                    claim.Subject.ExpectedResultSha,
                    report.Workspace.TreeHash,
                    ranAt,
                    ranAt,
                    1,
                    null,
                    new string('d', 64),
                    new string('e', 64),
                    BaselineSha: "13dfb3cc813dfb3cc813dfb3cc813dfb3cc813df",
                    NewFailures: failures,
                    PreExistingFailures: [],
                    RetryPerformed: true,
                    BaselineExitCode: 1),
            ],
            Verdicts =
            [
                new Contract.ReviewVerdictDto(
                    "build-tests",
                    "block",
                    "NewTestFailures",
                    "2 new failures; 0 pre-existing failures. Step verify-3 is already exiting 1 on the merge base.",
                    "command:verify-3",
                    string.Join(", ", failures)),
            ],
        };
    }

    /// <summary>
    /// AGT-2220 acceptance: when the last, youngest attempt of an exhausted
    /// chain carries a HARDER classification than the ones before it, the park
    /// summary must be built from that youngest cause. The frequency reading
    /// ("all attempts were SnapshotUnavailable, so it is a baseline infra
    /// problem") would send the operator after a remedy that cannot work.
    /// </summary>
    [Fact]
    public async Task Monolith_v1_review_escalation_summary_names_the_youngest_failure_class()
    {
        const string reviewRunnerId = "review-runner-divergent";
        const string reviewInstance = "review-divergent-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Remote review divergent chain", "Build and verify.");

        var now = WallClockNow();
        using var factory = BuildFactory(authorityNow: () => now);
        using var http = factory.CreateClient();
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        var last = AttemptAuthorityService.ReviewInfrastructureRetryBudget + 1;
        // Keep the first failures in the same class for the divergent-chain
        // assertion, while giving each a distinct cause. Repeating one cause
        // opens the fleet breaker before the retry budget is spent.
        string[] snapshotFailures =
        [
            "The immutable snapshot was unavailable while fetching the remote ref.",
            "The immutable snapshot was unavailable while opening the workspace.",
            "The immutable snapshot was unavailable while reading the result tree.",
        ];
        for (var attemptNumber = 1; attemptNumber <= last; attemptNumber++)
        {
            var claim = await reviewClient.ClaimReviewAsync(
                new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
                CancellationToken.None);
            Assert.Equal("claimed", claim.Status);

            // The youngest attempt fails differently and harder than its
            // predecessors: an immutable Result-SHA that was never materializable.
            var report = attemptNumber == last
                ? InfrastructureReport(
                    claim, reviewRunnerId, reviewInstance, $"review-infra-{attemptNumber}",
                    "ShaMismatch",
                    "Materialized HEAD '744deb892' does not match expected Result-SHA 'f538f896'.")
                : InfrastructureReport(
                    claim, reviewRunnerId, reviewInstance, $"review-infra-{attemptNumber}",
                    "SnapshotUnavailable", snapshotFailures[attemptNumber - 1]);
            await reviewClient.ReportReviewAsync(claim.Attempt!.AttemptId, report, CancellationToken.None);

            if (attemptNumber < last)
            {
                // AGT-2841: bounded backoff - advance past the longest
                // configured delay and fire the scheduler so the chain keeps
                // moving without an operator move.
                now = now.Add(AttemptAuthorityService.ReviewInfrastructureRetryBackoff[^1])
                          .Add(TimeSpan.FromSeconds(1));
                scheduler.RunOnce();
            }
        }

        var status = await File.ReadAllTextAsync(
            Path.Combine(_watchPath, TaskStates.Escalated, TaskKey, "status.md"));

        // 1. The youngest attempt owns the situation report.
        Assert.Contains("ReviewInfra/ShaMismatch", status);
        Assert.Contains("Materialized HEAD", status);
        Assert.Contains("- Newest attempt: ", status);
        // 2. Every distinct class is enumerated, dated, and none is dropped.
        Assert.Contains("- Failure classifications (2 distinct, complete, newest first):", status);
        Assert.Contains("ReviewInfra/ShaMismatch: 1 attempt, ", status);
        Assert.Contains(
            $"ReviewInfra/SnapshotUnavailable: {AttemptAuthorityService.ReviewInfrastructureRetryBudget} attempts, ",
            status);
        Assert.Contains(
            $"- Divergent attempts: {AttemptAuthorityService.ReviewInfrastructureRetryBudget} of {last} attempts are classified differently",
            status);
        // 3. The options match the youngest cause, not the majority one.
        Assert.Contains("- Operator options for the newest cause ReviewInfra/ShaMismatch:", status);
        Assert.Contains("Re-run the source coding attempt", status);
        Assert.DoesNotContain("Restore the baseline ref", status);
        // The board's status-stub contract stays intact: exactly one Category
        // line and one Reason line, and the Reason names the youngest cause.
        Assert.Equal(1, CountLines(status, "- Category: "));
        Assert.Equal(1, CountLines(status, "- Reason: "));
        var reason = status
            .Split('\n')
            .First(line => line.StartsWith("- Reason: ", StringComparison.Ordinal));
        Assert.Contains("ReviewInfra/ShaMismatch", reason);
        Assert.Contains("ReviewInfra/SnapshotUnavailable", reason, StringComparison.Ordinal);
        Assert.True(reason.IndexOf("ReviewInfra/SnapshotUnavailable", StringComparison.Ordinal)
            < reason.IndexOf("ReviewInfra/ShaMismatch", StringComparison.Ordinal));
        Assert.Contains(snapshotFailures[0], reason);
        Assert.Contains("Divergent chain", reason);
    }

    /// <summary>
    /// AGT-3690 (S5-F14): the operator crisis playthrough killed the review host
    /// mid-review. The runner settled the lost review as ReviewInfra /
    /// ExecutorRestarted and the Task Server scheduled retry 1 of 3, yet the
    /// card's CURRENT line said only "review ended (infrastructureFailure)". The
    /// card names the restart, the host and the retry, and a chain the host
    /// keeps losing escalates on the restarts, not on "cannot be materialized".
    /// </summary>
    [Fact]
    public async Task Monolith_v1_review_host_restart_names_the_host_and_retry_then_escalates_on_the_restarts()
    {
        const string reviewRunnerId = "first-run-review";
        const string reviewInstance = "review-restart-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Remote review lost to host restarts", "Build and verify.");

        var now = WallClockNow();
        using var factory = BuildFactory(authorityNow: () => now);
        using var http = factory.CreateClient();
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        // One adoption failure per restart, worded as RemoteReviewExecutor does.
        // Identical wording would open the fleet-wide cause breaker at the
        // third restart and park the card on a cause card before the budget
        // is spent; that path is the cause breaker's, not this test's.
        string[] adoptionFailures =
        [
            "worker process is gone",
            "daemon stopped during workspace preparation",
            "worker identity file names another process",
            "worker exited without writing a result",
        ];
        var last = AttemptAuthorityService.ReviewInfrastructureRetryBudget + 1;
        for (var attemptNumber = 1; attemptNumber <= last; attemptNumber++)
        {
            var claim = await reviewClient.ClaimReviewAsync(
                new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
                CancellationToken.None);
            Assert.Equal("claimed", claim.Status);
            var lostAt = now;
            var report = await reviewClient.ReportReviewAsync(
                claim.Attempt!.AttemptId,
                InfrastructureReport(
                    claim, reviewRunnerId, reviewInstance, $"review-restart-{attemptNumber}",
                    "ExecutorRestarted",
                    $"The replacement daemon could not adopt the persisted review process: "
                    + $"{adoptionFailures[attemptNumber - 1]}. Lost work extent: 1 of 5 review commands "
                    + "completed (12 command-seconds; steps: verify-1)."),
                CancellationToken.None);

            if (attemptNumber == 1)
            {
                Assert.True(report.RetryScheduled);
                var activity = authority.ReadBoardAuthoritySnapshot().Reviews[TaskKey];
                var queue = TaskLiveStatusProjection.ReviewQueueFor(true, activity, null, null, null, now)!;
                Assert.Equal(TaskLiveQueueStates.RetryScheduled, queue.State);
                Assert.Equal(TaskLiveReviewLossCauses.HostRestarted, queue.Lost!.Cause);
                Assert.Equal("review-host", queue.Lost.HostId);
                Assert.Equal(reviewRunnerId, queue.Lost.ExecutorId);
                Assert.Equal(lostAt, queue.Lost.At);
                Assert.Equal(1, queue.Retry!.Number);
                Assert.Equal(AttemptAuthorityService.ReviewInfrastructureRetryBudget, queue.Retry.Budget);
                Assert.Equal(lostAt.Add(AttemptAuthorityService.ReviewInfrastructureRetryBackoff[0]), queue.Retry.DueAt);
                Assert.StartsWith("Review lost: review host restarted (review-host, ", queue.Reason);
                Assert.EndsWith(
                    $"Automatic retry 1 of {AttemptAuthorityService.ReviewInfrastructureRetryBudget} at "
                    + $"{queue.Retry.DueAt:yyyy-MM-dd HH:mm:ss}Z.",
                    queue.Reason);
            }

            if (attemptNumber < last)
            {
                now = now.Add(AttemptAuthorityService.ReviewInfrastructureRetryBackoff[^1])
                          .Add(TimeSpan.FromSeconds(1));
                scheduler.RunOnce();
            }
        }

        var status = await File.ReadAllTextAsync(
            Path.Combine(_watchPath, TaskStates.Escalated, TaskKey, "status.md"));
        var reason = status
            .Split('\n')
            .First(line => line.StartsWith("- Reason: ", StringComparison.Ordinal));
        Assert.Contains($"The review was lost to {last} review host restarts: review-host ", reason);
        Assert.Contains(
            $"The automatic retry budget of {AttemptAuthorityService.ReviewInfrastructureRetryBudget} is spent",
            reason);
        Assert.DoesNotContain("cannot be materialized", status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"- Category: {HumanReviewEscalationCategories.Environmental}", status);
        Assert.Contains("Find out why the review host restarted", status);
    }
}
