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
    [Theory]
    [InlineData(TaskStates.Completed)]
    [InlineData(TaskStates.Archive)]
    public async Task Monolith_v1_review_report_after_operator_acceptance_keeps_terminal_lane_and_records_evidence(
        string terminalState)
    {
        const string resultSha = "589c462f589c462f589c462f589c462f589c462f";
        const string repositoryUrl = "https://example.invalid/agent-studio.git";
        const string reviewRunnerId = "review-runner-post-acceptance";
        const string reviewInstance = "review-host:5252";
        // AGT-2920: the operator can accept a card without an integrated
        // delivery only when the card needs no integration.
        SeedTask(TaskStates.AutoReview, TaskKey, "Accepted before review report", "Keep acceptance terminal.",
            requiresIntegration: false);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(repositoryUrl)!;
        var run = authority.AcquireRun(
            TaskKey,
            repositoryId,
            null,
            "coding-runner",
            "coding-host",
            120,
            "post-acceptance-run").RunAttempt!;
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId,
                run.LastFence,
                run.AuthorityEpoch,
                "post-acceptance-run-complete"),
            Outcome = "done",
            ResultSha = resultSha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(
                repositoryId,
                run.AttemptId,
                resultSha,
                resultSha,
                "refs/heads/agent-studio/results/post-acceptance",
                null,
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                RepositoryUrl: repositoryUrl),
        });
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey,
            repositoryId,
            resultSha,
            run.AttemptId,
            "requirements",
            "policy",
            [],
            "post-acceptance-review",
            RepositoryUrl: repositoryUrl,
            ResultRef: resultSha,
            Plan: new Contract.ReviewPlanDto([], [])));
        Assert.Equal(AttemptWriteStatus.Accepted, created.Status);

        var registration = await http.PutAsJsonAsync(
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
                ]));
        registration.EnsureSuccessStatusCode();

        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);
        var claim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);
        Assert.Equal("claimed", claim.Status);

        var moved = factory.Services.GetRequiredService<TaskStateMachine>().MoveJob(
            TaskKey,
            terminalState,
            _watchPath,
            TimelineActors.Human("operator"));
        Assert.Equal(MoveJobStatus.Success, moved.Status);

        var reportRequest = PassingV1ReviewReport(claim, "post-acceptance-report");
        var report = await ReportReviewUntilSettledAsync(
            http,
            claim.Attempt!.AttemptId,
            reportRequest,
            CancellationToken.None);
        var replay = await ReportReviewUntilSettledAsync(
            http,
            claim.Attempt.AttemptId,
            reportRequest,
            CancellationToken.None);

        var completedFolder = Path.Combine(_watchPath, terminalState, TaskKey);
        var evidenceFile = Path.Combine(
            completedFolder,
            $"remote-review-grade-{claim.Attempt.AttemptId}.md");
        Assert.Equal(terminalState, report.TaskState);
        // The replay answers the fast idempotent-duplicate path (AGT-2762): it
        // matches the original settlement in every field except
        // EvidenceProjection, which the original leaves queued and the replay
        // reports as an unrepeated duplicate.
        Assert.Equal(Contract.ReviewEvidenceProjectionStatus.Queued, report.EvidenceProjection);
        Assert.Equal(
            report with { EvidenceProjection = Contract.ReviewEvidenceProjectionStatus.Duplicate },
            replay);
        Assert.False(report.RetryScheduled);
        Assert.True(Directory.Exists(completedFolder));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, TaskKey)));
        // Evidence projection (AGT-2762) now runs on a background queue after
        // the settlement response, so the grade file is not guaranteed to
        // exist the instant the report call returns. A transient IOException
        // sends it through one 5s-backoff retry, so the budget here is longer
        // than WaitUntilAsync's default 10s.
        await WaitUntilAsync(
            () => File.Exists(evidenceFile),
            "evidence projection did not write the grade file before the wait budget expired",
            attempts: 400);
        Assert.Contains("Remote Review Grade", File.ReadAllText(evidenceFile), StringComparison.Ordinal);

        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance).ReadAll(completedFolder);
        var recorded = Assert.Single(
            timeline,
            item => item.Kind == TimelineEventKinds.PostAcceptanceReviewReportRecorded);
        Assert.Equal("post-acceptance review report recorded", recorded.Summary);
        Assert.Equal(Path.GetFileName(evidenceFile), recorded.PayloadRef);
        Assert.DoesNotContain(
            timeline,
            item => item.Kind == TimelineEventKinds.LaneChanged
                    && item.Details?.GetValueOrDefault("to") == TaskStates.HumanReview);
    }

    private static Contract.ReviewReportRequest PassingV1ReviewReport(
        Contract.ReviewClaimResponse claim,
        string idempotencyKey)
    {
        var lease = claim.Lease!;
        var subject = claim.Subject!;
        return new Contract.ReviewReportRequest(
            lease.ExecutorId,
            lease.InstanceId,
            lease.LeaseId,
            lease.Fence,
            idempotencyKey,
            "Pass",
            null,
            "Remote review passed after operator acceptance.",
            new Contract.ReviewWorkspaceProofDto(
                subject.RepositoryId,
                subject.ExpectedResultSha,
                subject.ExpectedResultSha,
                "0123456789abcdef0123456789abcdef01234567",
                false,
                false,
                new string('c', 64),
                lease.ResourceNamespace),
            new Contract.ReviewEnvironmentDto(
                lease.HostId,
                lease.ExecutorId,
                lease.InstanceId,
                "linux",
                "x64",
                "10.0",
                new Dictionary<string, string>(),
                new Dictionary<string, string>()),
            [],
            [],
            [new Contract.ReviewVerdictDto("build-tests", "pass", "Verified", "Build and tests passed.")],
            lease.AuthorityEpoch);
    }

    [Theory]
    [InlineData("Monolith", "toolchain", "ReviewReportOversize")]
    [InlineData("Engine", "toolchain", "ReviewReportOversize")]
    [InlineData("Monolith", "workspace", "ReviewReportOversize")]
    [InlineData("Engine", "workspace", "ReviewReportOversize")]
    [InlineData("Monolith", "verdict", "ToolUnavailable")]
    [InlineData("Engine", "verdict", "ToolUnavailable")]
    public async Task Oversize_review_report_settles_and_accepts_cleanup(
        string mode, string oversizedField, string expectedClassification)
    {
        const string reviewer = "oversize-reviewer";
        const string instance = "oversize-reviewer:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Oversize remote review", "Build and verify.");
        var clock = new FakeTimeProvider();
        using var baselineFactory = BuildFactory(clock: clock, authorityNow: () => clock.GetUtcNow().UtcDateTime);
        using var factory = baselineFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("Orchestration:Transitions:ReviewReport", mode));
        using var http = factory.CreateClient();
        var services = factory.Services;
        SeedReviewAttempt(services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewer, instance, 120), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        var attemptId = claim.Attempt!.AttemptId;
        var passing = PassingV1ReviewReport(claim, "oversize-report");
        var oversized = new string('x', RemoteReviewSettlementJournal.MaximumFileBytes);
        var workspace = passing.Workspace with
        {
            MergeBaseSha = new string('b', 40),
            IntegrationTipSha = new string('c', 40),
        };
        var request = oversizedField switch
        {
            "workspace" => passing with
            {
                Workspace = workspace with { TreeHash = oversized, IntegrationTipSha = oversized },
            },
            "verdict" => passing with
            {
                Workspace = workspace,
                Outcome = "ReviewInfra",
                FailureClassification = "ToolUnavailable",
                Summary = "The declared review tool was unavailable.",
                Verdicts = [new("build-tests", "concerns", "ToolUnavailable", oversized)],
            },
            _ => passing with
            {
                Workspace = workspace,
                Environment = passing.Environment with
                {
                    Toolchain = new Dictionary<string, string> { ["inventory"] = oversized },
                },
            },
        };

        var response = await client.ReportReviewAsync(attemptId, request, CancellationToken.None);

        Assert.Equal("ReviewInfra", response.Outcome);
        Assert.Equal(expectedClassification, response.FailureClassification);
        Assert.Equal(mode == "Monolith", response.RetryScheduled);
        if (mode == "Engine")
        {
            var store = services.GetRequiredService<MonolithOrchestrationStore>();
            var run = store.GetByIdempotencyKey($"review-report:{attemptId}:{request.IdempotencyKey}")!;
            Assert.True(store.GetOccurrence(run.RunId)!.Claimable);
            Assert.Contains(expectedClassification, run.PayloadJson, StringComparison.Ordinal);
        }
        var attempt = services.GetRequiredService<AttemptAuthorityService>().GetReview(attemptId)!;
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, attempt.Outcome);
        Assert.Equal(response.FailureClassification, attempt.FailureClassification);
        var task = services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var read = RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId);
        Assert.Equal(RemoteReviewSettlementReadStatus.Ready, read.Status);
        Assert.Equal(response.Outcome, read.Entry!.Report.Outcome);
        Assert.Equal(response.FailureClassification, read.Entry.Report.FailureClassification);
        Assert.Equal(passing.Workspace.ActualHead, read.Entry.Report.Workspace.ActualHead);
        Assert.Equal(request.Workspace.MergeBaseSha, read.Entry.Report.Workspace.MergeBaseSha);
        Assert.Equal(oversizedField == "workspace" ? "unknown" : request.Workspace.TreeHash,
            read.Entry.Report.Workspace.TreeHash);
        Assert.Equal(oversizedField == "workspace" ? null : request.Workspace.IntegrationTipSha,
            read.Entry.Report.Workspace.IntegrationTipSha);
        Assert.Null(read.Entry.Delivery);
        Assert.Null(read.Entry.Continuation);
        if (oversizedField == "verdict")
            Assert.Contains("[truncated, original length", Assert.Single(read.Entry.Report.Verdicts).Summary,
                StringComparison.Ordinal);
        else
        {
            Assert.Empty(read.Entry.Report.Verdicts);
            Assert.Contains($"Original outcome: {request.Outcome}", read.Entry.Report.Summary);
        }
        Assert.InRange(new FileInfo(RemoteReviewSettlementJournal.PathFor(task.FolderPath, attemptId)).Length,
            1, RemoteReviewSettlementJournal.MaximumFileBytes);

        var replay = await client.ReportReviewAsync(attemptId, request, CancellationToken.None);
        Assert.Equal(response.ReportId, replay.ReportId);
        Assert.Equal(response.ReportSha256, replay.ReportSha256);
        Assert.Equal(response.Outcome, replay.Outcome);
        var changed = request with { Workspace = request.Workspace with { WorkspaceIdentity = "different-workspace" } };
        var conflict = await Assert.ThrowsAsync<Runner::AgentRunner.TaskServerException>(() =>
            client.ReportReviewAsync(attemptId, changed, CancellationToken.None));
        Assert.Equal(409, conflict.StatusCode);
        Assert.Equal("idempotency-conflict", conflict.ErrorCode);
        var lease = claim.Lease!;
        var cleanup = await client.CleanupReviewAsync(attemptId,
            new Contract.ReviewCleanupRequest(reviewer, instance, lease.LeaseId, lease.Fence,
                "oversize-cleanup", true, AuthorityEpoch: lease.AuthorityEpoch), CancellationToken.None);
        Assert.Equal("cleaned", cleanup.Status);
    }

    [Theory]
    [InlineData("RemoteAspectVerdict", "Infra crash recovery loses pending state", false)]
    [InlineData("RemoteAspectVerdict", "The product returns no parseable verdict when input is valid", false)]
    [InlineData("review:unparseable", "Reviewer unavailable.", true)]
    [InlineData("ReviewInfra", "Reviewer unavailable.", true)]
    public async Task Monolith_v1_review_plane_routes_by_explicit_infrastructure_classification(
        string classification, string summary, bool infrastructure)
    {
        const string reviewer = "review-classification";
        const string instance = "review-classification-host:4243";
        const string citedPath = "backend/Features/Runner/ProjectRunner.cs";
        SeedTask(TaskStates.AutoReview, TaskKey, "Aspect classification", "Build and verify.",
            cliType: "codex", model: "gpt-6-sol");
        var now = DateTime.UtcNow;
        using var factory = BuildFactory(authorityNow: () => now);
        using var http = factory.CreateClient();
        // AGT-2916: a semantic block charges the card only when its aspect is
        // a planned agent aspect and its evidence cites a path the delivery
        // changed. A plan-less subject has no semantic aspect, so its block
        // carries no product diagnosis and the report settles as Pass.
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, plan: AgentAspectPlan("code-quality"));
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewer, instance, 120), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        var passing = PassingV1ReviewReport(claim, "classification-report");
        var request = passing with
        {
            Outcome = "ProductFailure",
            Workspace = passing.Workspace with { ChangedPaths = [citedPath] },
            Verdicts = [new Contract.ReviewVerdictDto(
                "code-quality", "block", classification, summary,
                citedPath, "Preserve pending state.")
            {
                FindingClaims =
                [
                    new(citedPath + " Recover", "Preserve pending state.", summary, citedPath + ":24"),
                    new(citedPath + " Recover", "Preserve pending state.",
                        "Recovery duplicates the pending write.", citedPath + ":30"),
                ],
            }],
        };

        var response = await client.ReportReviewAsync(claim.Attempt!.AttemptId, request, CancellationToken.None);

        Assert.Equal(infrastructure ? TaskStates.Escalated : TaskStates.Ready, response.TaskState);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var followUp = Path.Combine(task.FolderPath, "orchestrator-follow-up.md");
        var attempt = factory.Services.GetRequiredService<AttemptAuthorityService>()
            .GetReview(claim.Attempt.AttemptId)!;
        Assert.Equal(infrastructure ? ReviewTerminalOutcome.InfrastructureFailure : ReviewTerminalOutcome.ProductFailure, attempt.Outcome);
        if (infrastructure)
        {
            Assert.Equal("AspectVerdictUnparseable", attempt.FailureClassification);
            Assert.False(File.Exists(followUp));
        }
        else
        {
            var prompt = File.ReadAllText(followUp);
            Assert.Contains(summary, prompt);
            var settled = RemoteReviewSettlementJournal.Read(task.FolderPath, claim.Attempt.AttemptId).Entry!;
            var ids = settled.Report.FindingRound!.OpenFindings.Select(item => item.Id!).ToArray();
            Assert.Equal(2, ids.Distinct(StringComparer.Ordinal).Count());
            var ledger = ReviewConcernRoundStore.Read(task.FolderPath)!;
            Assert.Equal(RunTriggers.ReviewFinding, ledger.RoundKind);
            Assert.Equal(ids, Contract.ReviewFindingRoundPrompt.RoutedFindingIds(prompt));
            var replay = await client.ReportReviewAsync(claim.Attempt.AttemptId, request, CancellationToken.None);
            Assert.Equal(response.ReportId, replay.ReportId);
            Assert.Equal(prompt, File.ReadAllText(followUp));

            var cleanup = await client.CleanupReviewAsync(claim.Attempt.AttemptId,
                new Contract.ReviewCleanupRequest(reviewer, instance, claim.Lease!.LeaseId, claim.Lease.Fence,
                    "classification-cleanup", true, AuthorityEpoch: claim.Lease.AuthorityEpoch), CancellationToken.None);
            Assert.Equal("cleaned", cleanup.Status);

            using var coding = new RClient(http, RunnerId);
            await RegisterCodingRunnerAsync(coding, http);
            await AssignRemoteAsync(http);
            await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
            var codingClaim = await ClaimWithSuccessfulPreflightAsync(coding,
                new RClaim(RunnerId, ProjectName, "coding-host", 4242, "codex",
                    IdempotencyKey: "classification-fix-claim"));
            Assert.Equal(RClaimStatus.Claimed, codingClaim.Status);
            var codingLease = codingClaim.Lease!;
            var active = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
            var start = Assert.Single(TaskSessionLog.ReadSessionEventsInFolder(active.FolderPath));
            Assert.Equal(codingLease.AttemptId, start.RunAttemptId);
            Assert.Equal(ids, start.ReviewFindingIds);

            const string usage = """{"type":"turn.completed","usage":{"input_tokens":120,"cached_input_tokens":40,"output_tokens":30}}""";
            await coding.IngestLogsAsync(new RLogIngest(codingClaim.TaskKey!, [new RCliLine(start.Ts, "stdout", usage)],
                RunnerId: RunnerId, LeaseId: codingLease.LeaseId, FencingToken: codingLease.FencingToken,
                AttemptId: codingLease.AttemptId, Fence: codingLease.FencingToken,
                AuthorityEpoch: codingLease.AuthorityEpoch, IdempotencyKey: "classification-fix-usage"), CancellationToken.None);
            var receipts = factory.Services.GetRequiredService<RemoteTokenReceiptService>();
            Assert.True(receipts.PersistFromLog(active, start.RunAttemptId!, RunnerId).Persisted);
            Assert.True(receipts.PersistFromLog(active, start.RunAttemptId!, RunnerId).Persisted);
            using var taskJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(active.FolderPath, "task.json")));
            var usageSummary = taskJson.RootElement.GetProperty("tokenSummary");
            var receipt = Assert.Single(usageSummary.GetProperty("Entries").EnumerateArray(), item =>
                item.GetProperty("ParticipantId").GetString()!.StartsWith(
                    $"agent:remote-runner:{start.RunAttemptId}:usage:", StringComparison.Ordinal));
            Assert.Equal(150, receipt.GetProperty("InputTokens").GetInt64()
                + receipt.GetProperty("OutputTokens").GetInt64() + receipt.GetProperty("CacheReadTokens").GetInt64());
            Assert.Equal(150, usageSummary.GetProperty("TotalTokens").GetInt64());
        }
    }

    [Theory]
    [InlineData("repeated-claim")]
    [InlineData("explicit-recheck")]
    [InlineData("omitted")]
    public async Task Remote_report_does_not_route_a_sole_unchecked_recurrence(string recurrence)
    {
        const string reviewer = "review-finding-recurrence";
        const string instance = "review-finding-recurrence-host";
        const string citedPath = "runner/ReviewTestFailureAttribution.cs";
        var finding = new Contract.ReviewFindingClaim(citedPath + " ReadAssertion",
            "Preserve failed test identity.", "The parser selects the wrong test.", citedPath + ":30");
        var verdict = new Contract.ReviewVerdictDto("code-quality", "block", "RemoteAspectVerdict",
            finding.Violation, citedPath, finding.Contract);
        SeedTask(TaskStates.AutoReview, TaskKey, "Recheck the parser", "Preserve assertion boundaries.");
        var clock = new FakeTimeProvider();
        using var factory = BuildFactory(authorityNow: () => clock.GetUtcNow().UtcDateTime, clock: clock);
        using var http = factory.CreateClient();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var plan = AgentAspectPlan("code-quality");
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, plan: plan);
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claimRequest = new Contract.ReviewClaimRequest(reviewer, instance, 120);
        var first = await client.ClaimReviewAsync(claimRequest, CancellationToken.None);
        Assert.Equal("claimed", first.Status);
        var initial = PassingV1ReviewReport(first, "first-finding");
        initial = initial with
        {
            Outcome = "ProductFailure",
            Workspace = initial.Workspace with { ChangedPaths = [citedPath] },
            Verdicts = [verdict with { FindingClaims = [finding] }],
        };
        Assert.Equal(TaskStates.Ready, (await client.ReportReviewAsync(
            first.Attempt!.AttemptId, initial, CancellationToken.None)).TaskState);
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var original = Assert.Single(RemoteReviewSettlementJournal.Read(task.FolderPath, first.Attempt.AttemptId)
            .Entry!.Report.FindingRound!.OpenFindings);
        var cleanup = await client.CleanupReviewAsync(first.Attempt.AttemptId,
            new Contract.ReviewCleanupRequest(reviewer, instance, first.Lease!.LeaseId, first.Lease.Fence,
                "first-finding-cleanup", true, AuthorityEpoch: first.Lease.AuthorityEpoch), CancellationToken.None);
        Assert.Equal("cleaned", cleanup.Status);
        // Stand in for the next coding delivery while keeping the first review journal.
        var moved = factory.Services.GetRequiredService<TaskStateMachine>().MoveJob(
            TaskKey, TaskStates.AutoReview, _watchPath, TimelineActors.Human("operator"),
            expectedSourceState: TaskStates.Ready);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        clock.Advance(TimeSpan.FromSeconds(1));
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, plan: plan, seed: "-recurrence");
        var next = await client.ClaimReviewAsync(claimRequest, CancellationToken.None);
        Assert.Equal("claimed", next.Status);
        var report = PassingV1ReviewReport(next, "unchecked-recurrence");
        report = report with
        {
            Outcome = "ProductFailure",
            Workspace = report.Workspace with { ChangedPaths = [citedPath] },
            Verdicts = [recurrence switch
            {
                "repeated-claim" => verdict with { FindingClaims = [finding with { Evidence = citedPath }] },
                "explicit-recheck" => verdict with { FindingRechecks = [new(original.Id!, "still-present", citedPath)] },
                "omitted" => verdict,
                _ => throw new ArgumentOutOfRangeException(nameof(recurrence)),
            }],
        };
        var response = await client.ReportReviewAsync(next.Attempt!.AttemptId, report, CancellationToken.None);

        Assert.Equal(TaskStates.AutoReview, response.TaskState);
        task = scanner.FindJob(TaskKey, _watchPath)!;
        var settled = RemoteReviewSettlementJournal.Read(task.FolderPath, next.Attempt.AttemptId).Entry!;
        Assert.Equal(original, Assert.Single(settled.Report.FindingRound!.OpenFindings));
        Assert.Equal(new Contract.ReviewFindingRecheck(original.Id!, "not-rechecked") { Reason = "No model answer" },
            Assert.Single(settled.Report.FindingRound.Rechecks));
        Assert.Empty(Assert.Single(settled.Report.Verdicts).FindingClaims!);
        Assert.Null(settled.Continuation);
        var delivery = Assert.IsType<RemoteDeliverySettlementRecord>(RemoteDeliverySettlementStore.Read(task.FolderPath));
        Assert.Equal(RemoteDeliverySettlementStage.IntegrationSettled, delivery.Stage);
        Assert.Equal(AcceptedIntegrationFailureCodes.DeliveryGateFailed, delivery.IntegrationOutcome);
        var payload = new StagePayload(ReviewOutcome: settled.Report.Outcome,
            ReviewAttemptId: next.Attempt.AttemptId, Verdicts: settled.Report.Verdicts);
        Assert.Equal(TransitionAction.HumanReview, StageDecisionPolicy.Review(TaskKey, 1, payload).Transition!.Action);
        Assert.Empty(Assert.Single(StageDecisionPolicy.DeliveredHistory([payload]).Rounds).BlockingAspects);
        Assert.Empty(Assert.Single(ReviewRoundBudgetStore.Read(task.FolderPath).Rounds,
            round => round.AttemptId == next.Attempt.AttemptId).BlockingAspects);
        var timeline = factory.Services.GetRequiredService<TimelineLog>();
        Assert.DoesNotContain(timeline.ReadAll(task.FolderPath), item =>
            item.Kind == TimelineEventKinds.QualityLoopReopened
            && item.Details?.GetValueOrDefault("reviewAttemptId") == next.Attempt.AttemptId);
        var replay = await client.ReportReviewAsync(next.Attempt.AttemptId, report, CancellationToken.None);
        Assert.Equal(response.ReportId, replay.ReportId);
        Assert.Equal(TaskStates.AutoReview, replay.TaskState);
        Assert.Null(OperatorSweepTriggers.FixRound(TaskStates.HumanReview,
            new(next.Attempt.AttemptId, ReviewTerminalOutcome.ProductFailure, report.Workspace.ExpectedResultSha),
            report.Workspace.ExpectedResultSha, [], settled.Report));
    }

    [Theory]
    [InlineData("build-tests")]
    [InlineData("tests-and-evidence")]
    [InlineData("code-quality")]
    public async Task Monolith_v1_review_plane_applies_the_spent_card_budget_once(string aspect)
    {
        // AGT-3054 (D18 A): the same facts as the local orchestrator cases in
        // ReviewDecisionOrchestratorTests. A spent card budget escalates a test
        // block with a receipt and degrades any other block to Pass plus one
        // follow-up card; replaying the report changes nothing.
        const string reviewer = "review-card-budget";
        const string instance = "review-card-budget-host:4243";
        var escalates = aspect != "code-quality";
        SeedTask(TaskStates.AutoReview, TaskKey, "Card budget", "Build and verify.");
        // The degraded row creates its follow-up card in flat storage, and a
        // project with any flat card is scanned in flat storage only. Seed the
        // source card there too, so the scanner keeps it after the follow-up.
        Directory.CreateDirectory(TaskStorageLayout.BucketDir(_watchPath, 0));
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey),
            TaskStorageLayout.JobDir(_watchPath, 0, TaskKey));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var timeline = factory.Services.GetRequiredService<TimelineLog>();
        var seededFolder = scanner.FindJob(TaskKey, _watchPath)!.FolderPath;
        for (var round = 1; round <= CardRoundBudget.DefaultRoundsPerCard; round++)
            timeline.Append(seededFolder, TimelineEventKinds.QualityLoopReopened, TimelineActors.QualityLoop,
                $"Seeded review finding round {round}.",
                details: new Dictionary<string, string>
                {
                    ["reviewAttemptId"] = $"review-seeded-{round}",
                    ["cause"] = "multi-aspect-block",
                });
        // AGT-2916: a block reaches the card budget only when it charges the
        // card. A semantic aspect does so by citing a path the delivery
        // changed; build-tests is a deterministic step and does so through a
        // diagnosed failed command. A plan-less block carries neither and
        // settles as Pass before the budget is asked.
        var semantic = aspect != "build-tests";
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true,
            plan: semantic ? AgentAspectPlan(aspect) : null);
        await RegisterReviewExecutorAsync(http, reviewer, instance);
        using var client = new RClient(http, reviewer, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewer, instance, 120), CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        var passing = PassingV1ReviewReport(claim, "card-budget-report");
        var request = passing with
        {
            Outcome = "ProductFailure",
            Workspace = passing.Workspace with { ChangedPaths = ["backend/Other.cs"] },
            Commands = semantic ? [] : DiagnosedBuildTestFailure(claim),
            Verdicts = [new Contract.ReviewVerdictDto(
                aspect, "block", "RemoteAspectVerdict", "The finding persists in backend/Other.cs.",
                "backend/Other.cs", "Fix backend/Other.cs.")],
        };

        var response = await client.ReportReviewAsync(claim.Attempt!.AttemptId, request, CancellationToken.None);

        scanner.InvalidateCache();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var attempt = factory.Services.GetRequiredService<AttemptAuthorityService>()
            .GetReview(claim.Attempt.AttemptId)!;
        var followUps = scanner.ScanAllJobs()
            .Where(item => item.CreationSource == "review-budget-follow-up").ToArray();
        Assert.False(File.Exists(Path.Combine(task.FolderPath, "orchestrator-follow-up.md")));
        Assert.DoesNotContain(timeline.ReadAll(task.FolderPath), item =>
            item.Kind == TimelineEventKinds.QualityLoopReopened
            && item.Details?.GetValueOrDefault("reviewAttemptId") == claim.Attempt.AttemptId);
        if (escalates)
        {
            Assert.Equal(TaskStates.Escalated, response.TaskState);
            Assert.Equal(TaskStates.Escalated, task.State);
            Assert.Equal(ReviewTerminalOutcome.ProductFailure, attempt.Outcome);
            Assert.Empty(followUps);
            var receipt = Assert.Single(timeline.ReadAll(task.FolderPath), item =>
                item.Kind == TimelineEventKinds.OrchestratorEscalated
                && item.Details?.GetValueOrDefault("reviewAttemptId") == claim.Attempt.AttemptId);
            Assert.Equal("card-round-budget", receipt.Details!["cause"]);
            Assert.Equal(nameof(CardRoundBudgetAction.Escalate), receipt.Details["disposition"]);
            Assert.Equal("4", receipt.Details["roundsUsed"]);
            Assert.Equal("4", receipt.Details["roundsAllowed"]);
            Assert.Equal(aspect, receipt.Details["blockingAspects"]);
        }
        else
        {
            Assert.Equal("Pass", response.Outcome);
            Assert.Equal(ReviewTerminalOutcome.Pass, attempt.Outcome);
            Assert.NotEqual(TaskStates.Ready, task.State);
            var followUp = Assert.Single(followUps);
            // The boot backfill keyed the seeded card; references name that key.
            Assert.Contains(task.Key ?? task.Id, followUp.References?.FollowUpOf ?? []);
            var receipt = Assert.Single(timeline.ReadAll(task.FolderPath), item =>
                item.Kind == TimelineEventKinds.CardRoundBudgetDisposition);
            Assert.Equal(nameof(CardRoundBudgetAction.DegradeToFollowUp), receipt.Details!["disposition"]);
            Assert.Equal("4", receipt.Details["roundsUsed"]);
            Assert.Equal(aspect, receipt.Details["blockingAspects"]);
        }

        var promptBefore = File.ReadAllText(Path.Combine(task.FolderPath, "prompt.md"));
        // Evidence projection may still append its own rows in the background;
        // the budget decision rows are the ones a replay must not repeat.
        string[] decisionKinds =
        [
            TimelineEventKinds.LaneChanged, TimelineEventKinds.OrchestratorEscalated,
            TimelineEventKinds.QualityLoopReopened, TimelineEventKinds.CardRoundBudgetDisposition,
        ];
        var timelineBefore = timeline.ReadAll(task.FolderPath).Count(item => decisionKinds.Contains(item.Kind));
        var replay = await client.ReportReviewAsync(claim.Attempt.AttemptId, request, CancellationToken.None);

        Assert.Equal(response.ReportId, replay.ReportId);
        Assert.Equal(Contract.ReviewEvidenceProjectionStatus.Duplicate, replay.EvidenceProjection);
        scanner.InvalidateCache();
        var replayed = scanner.FindJob(TaskKey, _watchPath)!;
        Assert.Equal(task.State, replayed.State);
        Assert.Equal(promptBefore, File.ReadAllText(Path.Combine(replayed.FolderPath, "prompt.md")));
        Assert.Equal(timelineBefore,
            timeline.ReadAll(replayed.FolderPath).Count(item => decisionKinds.Contains(item.Kind)));
        Assert.Equal(followUps.Length, scanner.ScanAllJobs()
            .Count(item => item.CreationSource == "review-budget-follow-up"));
    }

    /// <summary>
    /// The shape <c>RemoteReviewPlanBuilder</c> gives a current subject, cut to
    /// the one semantic aspect a test reports on.
    /// </summary>
    private static Contract.ReviewPlanDto AgentAspectPlan(params string[] aspects) => new(
        aspects.Select(aspect =>
            new Contract.ReviewCommandDto(
                $"aspect-{aspect}",
                aspect,
                CliTypes.Codex,
                [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect,
                Prompt: $"Review the {aspect} aspect of the delivery.",
                CliType: CliTypes.Codex)).ToArray(),
        aspects,
        LibraryVersion: Contract.ReviewLibraryStepPolicy.Version);

    /// <summary>
    /// A build-tests step the delivery broke: the candidate fails, the merge
    /// base passes and the clean repeat fails again, so the diagnosis charges
    /// the card.
    /// </summary>
    private static Contract.ReviewCommandEvidenceDto[] DiagnosedBuildTestFailure(Contract.ReviewClaimResponse claim)
    {
        var subject = claim.Subject!;
        var ranAt = claim.Lease!.AcquiredAt;
        var candidate = new Contract.ReviewCommandEvidenceDto(
            "verify-build-tests",
            "build-tests",
            "dotnet",
            ["test", "backend.Tests"],
            subject.ExpectedResultSha,
            subject.ExpectedResultSha,
            new string('c', 40),
            ranAt,
            ranAt,
            1,
            null,
            new string('d', 64),
            new string('e', 64),
            BaselineSha: new string('b', 40),
            NewFailures: ["OtherTests.Fails_after_the_delivery"],
            BaselineExitCode: 0,
            Diagnosis: new Contract.DeliveryFailureDiagnosisResult(
                Contract.DeliveryFailureDiagnosis.Product, 1, ["merge base passed", "clean repeat failed"]));
        return [candidate, candidate with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat", Diagnosis = null }];
    }

    /// <param name="requiredStep">
    /// AGT-5044: a frozen required test step has no result in a conflict report
    /// and must not turn the merge round into RequiredTestEvidenceIncomplete.
    /// </param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Target_merge_conflict_settles_without_retry_and_queues_the_integration_round(bool requiredStep)
    {
        const string reviewRunnerId = "review-runner-target-conflict";
        const string reviewInstance = "review-target-conflict:4243";
        const string frozenIntegrationBranch = "release/next";
        var clock = new FakeTimeProvider(WallClockNow());
        SeedTask(TaskStates.AutoReview, TaskKey, "Target merge conflict", "Build and verify.", publicKey: TaskKey);
        using var factory = BuildFactory(authorityNow: () => clock.GetUtcNow().UtcDateTime, clock: clock).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                var hosted = services.Single(item => item.ImplementationType == typeof(RemoteReviewSettlementReconciler));
                services.Remove(hosted);
                services.AddSingleton<RemoteReviewSettlementReconciler>();
            }));
        using var http = factory.CreateClient();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var review = SeedReviewAttempt(factory.Services, includeResultEnvelope: true,
            plan: requiredStep
                ? new Contract.ReviewPlanDto([RequiredStep()], ["build-tests"], IntegrationRef: "refs/heads/" + frozenIntegrationBranch)
                : new Contract.ReviewPlanDto([], [], IntegrationRef: "refs/heads/" + frozenIntegrationBranch));
        var envelope = Assert.IsType<Contract.ImmutableResultEnvelope>(authority.GetRun(review.SourceRunAttemptId)?.ResultEnvelope);
        ReviewSubjectStore.Write(task.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = TaskKey,
            Project = ProjectName,
            RunAttemptId = review.SourceRunAttemptId,
            AttemptChainId = review.SourceRunAttemptId,
            ResultSha = review.Subject.ExpectedResultSha,
            ImmutableResultRef = envelope.ImmutableRemoteRef,
            CompletedAtUtc = clock.GetUtcNow(),
        });
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var client = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);
        var conflict = new Contract.ReviewTargetMergeConflictDto(new string('9', 40), ["src/overlap.cs", " "]);
        var report = InfrastructureReport(claim, reviewRunnerId, reviewInstance, "review-target-merge-conflict");
        report = report with
        {
            Outcome = Contract.ReviewOutcomeKinds.DeliveryMergeConflict,
            FailureClassification = null,
            Summary = conflict.Summary(),
            Workspace = report.Workspace with
            {
                IntegrationRef = "refs/heads/" + frozenIntegrationBranch,
                IntegrationTipSha = conflict.IntegrationTipSha,
            },
            TargetMergeConflict = conflict,
        };

        var response = await client.ReportReviewAsync(review.AttemptId, report, CancellationToken.None);
        Assert.Equal(Contract.ReviewOutcomeKinds.DeliveryMergeConflict, response.Outcome);
        Assert.False(response.RetryScheduled);
        var replay = await client.ReportReviewAsync(review.AttemptId, report, CancellationToken.None);
        Assert.Equal(response.ReportSha256, replay.ReportSha256);
        Assert.False(replay.RetryScheduled);
        Assert.False(authority.HasScheduledReviewInfrastructureRetry(review.AttemptId));
        Assert.Single(authority.GetTaskProjection(TaskKey).ReviewAttempts);
        Assert.True(authority.IsReviewedDeliveryCurrent(review.AttemptId));

        var ledger = await http.GetFromJsonAsync<JsonElement>(
            $"/api/tasks/{TaskKey}/timeline?watchPath={Uri.EscapeDataString(_watchPath)}");
        var conflictRow = Assert.Single(ledger.EnumerateArray(), row => row.GetProperty("kind").GetString()
            == TimelineEventKinds.ReviewTargetMergeConflict);
        Assert.Equal(conflict.Summary(), conflictRow.GetProperty("summary").GetString());

        var reconciler = factory.Services.GetRequiredService<RemoteReviewSettlementReconciler>();
        var status = reconciler.Reconcile(task);
        var ready = scanner.FindJob(TaskKey, _watchPath)!;
        Assert.True(ready.State == TaskStates.Ready, $"Reconciliation {status}, card lane {ready.State}.");
        reconciler.Reconcile(ready);
        var queued = Assert.Single(ReadTimeline(TaskStates.Ready), row => row.GetProperty("kind").GetString()
            == TimelineEventKinds.IntegrationRecoveryQueued);
        var details = queued.GetProperty("details");
        Assert.Equal(conflict.IntegrationTipSha, details.GetProperty("integrationTipSha").GetString());
        Assert.Equal(frozenIntegrationBranch, details.GetProperty("integrationBranch").GetString());
        Assert.Equal(string.Join(", ", conflict.Files), details.GetProperty("conflictedFiles").GetString());
        Assert.Contains("src/overlap.cs", queued.GetProperty("summary").GetString());
    }

    private static Contract.ReviewCommandDto RequiredStep()
    {
        const string filter = "FullyQualifiedName~Example.RequiredTests.";
        return new("verify-required-7be870d99f20f0949bd02007", "build-tests", "sh",
            ["-lc", $"dotnet test --no-build --filter \"{filter}\""],
            CompareToBaseline: true, RequiredTests: new(filter, ["Example.RequiredTests"]));
    }

    [Fact]
    public async Task Card_timeline_explains_legacy_target_merge_conflicts_from_settled_reports()
    {
        const string reviewRunnerId = "review-runner-legacy-conflict";
        const string reviewInstance = "review-legacy-conflict:4243";
        var integrationTip = new string('9', 40);
        var clock = new FakeTimeProvider(WallClockNow());
        SeedTask(TaskStates.AutoReview, TaskKey, "Legacy target merge conflict", "Build and verify.");
        using var factory = BuildFactory(authorityNow: () => clock.GetUtcNow().UtcDateTime, clock: clock);
        using var http = factory.CreateClient();
        var review = SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var client = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);
        var claim = await client.ClaimReviewAsync(new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);
        var report = InfrastructureReport(claim, reviewRunnerId, reviewInstance, "legacy-target-merge-conflict",
            "BaselineUnavailable", $"Target merge could not be measured: Auto-merging src/old.cs\n"
            + "CONFLICT (add/add): Merge conflict in src/old.cs\nAutomatic merge failed; fix conflicts.\n"
            + $" [review-diagnosis base={integrationTip}; ref=refs/heads/develop; step=verify-1]");
        Assert.Equal("ReviewInfra", (await client.ReportReviewAsync(review.AttemptId, report, CancellationToken.None)).Outcome);

        var ledger = await http.GetFromJsonAsync<JsonElement>(
            $"/api/tasks/{TaskKey}/timeline?watchPath={Uri.EscapeDataString(_watchPath)}");
        var conflict = Assert.Single(ledger.EnumerateArray(), row => row.GetProperty("kind").GetString()
            == TimelineEventKinds.ReviewTargetMergeConflict);
        Assert.Equal(review.AttemptId, conflict.GetProperty("runId").GetString());
        Assert.Equal(new Contract.ReviewTargetMergeConflictDto(integrationTip, ["src/old.cs"]).Summary(),
            conflict.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task Monolith_v1_review_plane_names_a_repeated_baseline_failure_on_the_card()
    {
        const string reviewRunnerId = "review-runner-repeat-diagnosis";
        const string reviewInstance = "review-repeat-host:4243";
        const string baselineSha = "b649ff8dab649ff8dab649ff8dab649ff8dab649f";
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated baseline failure", "Build and verify.");

        var now = DateTime.UtcNow;
        using var factory = BuildFactory(authorityNow: () => now);
        using var http = factory.CreateClient();
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        // Two attempts, one identical infrastructure cause - the AGT-2220 loop
        // that previously left only a classification behind.
        for (var attemptNumber = 1; attemptNumber <= 2; attemptNumber++)
        {
            var claim = await reviewClient.ClaimReviewAsync(
                new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
                CancellationToken.None);
            Assert.Equal("claimed", claim.Status);
            var report = await reviewClient.ReportReviewAsync(
                claim.Attempt!.AttemptId,
                InfrastructureReport(
                    claim,
                    reviewRunnerId,
                    reviewInstance,
                    $"review-baseline-{attemptNumber}",
                    "BaselineUnavailable",
                    Contract.ReviewInfrastructureDiagnosis.Append(
                        "Baseline command 'verify-2' did not complete normally.",
                        [
                            new(Contract.ReviewInfrastructureDiagnosis.BaseKey, baselineSha),
                            new(Contract.ReviewInfrastructureDiagnosis.RefKey, "refs/heads/develop"),
                            new(Contract.ReviewInfrastructureDiagnosis.StepKey, "verify-2"),
                            new(Contract.ReviewInfrastructureDiagnosis.CommandKey, "sh -lc dotnet test"),
                        ])),
                CancellationToken.None);
            Assert.True(report.RetryScheduled);

            // The successor is not minted in the same instant as the report
            // (AGT-2841's bounded backoff); advance the fake clock past the
            // scheduled delay and drive the scheduler's tick explicitly so the
            // next claim in this loop has something to pick up.
            now = now.AddMinutes(10);
            scheduler.RunOnce();
        }

        var diagnosed = Assert.Single(
            ReadTimeline(TaskStates.AutoReview),
            entry => entry.GetProperty("kind").GetString()
                     == "review_infrastructure_repeat_diagnosed");
        var details = diagnosed.GetProperty("details");
        Assert.Equal("BaselineUnavailable", details.GetProperty("classification").GetString());
        Assert.Equal("2", details.GetProperty("repeatCount").GetString());
        Assert.Equal(baselineSha, details.GetProperty("baselineSha").GetString());
        Assert.Equal("refs/heads/develop", details.GetProperty("integrationRef").GetString());
        Assert.Equal("verify-2", details.GetProperty("step").GetString());
        Assert.Equal("sh -lc dotnet test", details.GetProperty("command").GetString());
        Assert.Contains(
            baselineSha,
            diagnosed.GetProperty("summary").GetString(),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-2836 reproduction (15.09.2026 16:56): a fake aspect model call times
    /// out, the review plane reports ReviewInfra/AspectTimeout, and the card
    /// must not need an operator move to get a new attempt. This asserts the
    /// full acceptance shape end to end: the report response schedules a
    /// retry instead of minting it inline, the card timeline names the retry
    /// number, the budget, and the reason, no successor exists before the
    /// backoff elapses, and once it does the successor reuses the exact same
    /// immutable delivery subject while rebuilding the commands from current
    /// project settings for every infrastructure classification.
    /// </summary>
    [Theory]
    [InlineData("AspectTimeout")]
    [InlineData("PreparationFailed")]
    [InlineData("BaselineUnavailable")]
    [InlineData("CommandStalled")]
    public async Task Monolith_v1_review_plane_rebuilds_the_retry_plan_from_current_settings(
        string classification)
    {
        const string reviewRunnerId = "review-runner-aspect-timeout";
        const string reviewInstance = "review-aspect-timeout-host:4243";
        SeedTask(TaskStates.AutoReview, TaskKey, "Fake aspect timeout", "Build and verify.");

        // A fixed clock rather than the 16:56 AGT-2836 incident time: the report
        // endpoint checks lease expiry against the real wall clock (not the
        // injected authority clock), so the fake "now" must track real time.
        var now = DateTime.UtcNow;
        using var factory = BuildFactory(authorityNow: () => now);
        using var http = factory.CreateClient();
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        await RegisterReviewExecutorAsync(http, reviewRunnerId, reviewInstance);
        using var reviewClient = new RClient(http, reviewRunnerId, usesDurableTaskServer: true);

        var claim = await reviewClient.ClaimReviewAsync(
            new Contract.ReviewClaimRequest(reviewRunnerId, reviewInstance, 120),
            CancellationToken.None);
        Assert.Equal("claimed", claim.Status);
        var failedAttemptId = claim.Attempt!.AttemptId;
        var subjectId = claim.Subject!.SubjectId;

        var report = await reviewClient.ReportReviewAsync(
            failedAttemptId,
            InfrastructureReport(
                claim,
                reviewRunnerId,
                reviewInstance,
                "review-aspect-timeout-1",
                classification,
                "Review aspect 'aspect-code-quality' was killed on its timeout, not its toolchain."),
            CancellationToken.None);

        Assert.True(report.RetryScheduled);
        Assert.Equal(TaskStates.AutoReview, report.TaskState);

        var scheduled = Assert.Single(
            ReadTimeline(TaskStates.AutoReview),
            entry => entry.GetProperty("kind").GetString() == "review_infrastructure_retry_scheduled");
        Assert.Equal(
            failedAttemptId,
            scheduled.GetProperty("details").GetProperty("attemptId").GetString());
        Assert.Equal("1", scheduled.GetProperty("details").GetProperty("retryNumber").GetString());
        Assert.Equal(
            AttemptAuthorityService.ReviewInfrastructureRetryBudget.ToString(
                System.Globalization.CultureInfo.InvariantCulture),
            scheduled.GetProperty("details").GetProperty("retryBudget").GetString());
        var summary = scheduled.GetProperty("summary").GetString()!;
        Assert.Contains("review infrastructure retry 1/2 scheduled in 1m", summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(classification, summary, StringComparison.Ordinal);
        Assert.Contains("killed on its timeout", summary, StringComparison.Ordinal);

        // No successor exists yet: the card would still sit unattended without
        // an operator move if the backoff had not elapsed.
        Assert.Equal(AttemptWriteStatus.NotFound, authority.ClaimNextReview("r", "h", "i", 60).Status);

        // A moment before the 1-minute backoff: still nothing due.
        now = now.AddSeconds(59);
        Assert.Equal(0, scheduler.RunOnce());

        // A changed model route must reach the very next attempt for every
        // infrastructure classification, including a withdrawn model.
        factory.Services.GetRequiredService<ProjectSettingsService>().SetPipelineStep(
            ProjectName, "aspect-code-quality", new PipelineStepSetting { Model = "review-model-updated" });
        // Past the backoff: the scheduler mints the successor on its own.
        now = now.AddSeconds(2);
        Assert.Equal(1, scheduler.RunOnce());

        var projection = authority.GetTaskProjection(TaskKey);
        var successor = projection.CurrentReviewAttempt!;
        Assert.NotEqual(failedAttemptId, successor.AttemptId);
        Assert.Equal(failedAttemptId, successor.SourceReviewAttemptId);
        Assert.Equal(subjectId, successor.Subject.SubjectId);
        Assert.Equal(claim.Subject.ExpectedResultSha, successor.Subject.ExpectedResultSha);
        Assert.Equal(AttemptLifecycleState.Pending, successor.State);
        Assert.Contains(successor.Subject.Plan!.Commands, command =>
            command.StepId == "aspect-code-quality" && command.Model == "review-model-updated");
        // The fresh plan still names the failed ReviewInfra attempt for wire
        // compatibility; candidate results are reused only from receipts (AGT-4753).
        Assert.Equal([failedAttemptId], successor.Subject.Plan.VerifyReuseFromAttemptIds);

        Assert.Empty(factory.Services.GetRequiredService<CauseBreakerService>().List(openOnly: true));
    }
}
