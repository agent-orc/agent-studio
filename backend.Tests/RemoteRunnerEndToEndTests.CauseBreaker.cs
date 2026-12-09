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
    public async Task Cause_breaker_disable_endpoint_closes_open_records_before_reenable()
    {
        var clock = new FakeTimeProvider();
        const string nextTaskKey = "AGT-RUNNER-E2E-NEXT";
        SeedTask(TaskStates.AutoReview, TaskKey, "First affected review", "Build and verify.");
        SeedTask(TaskStates.AutoReview, nextTaskKey, "Pending affected review", "Build and verify.");
        // The intervention service creates the cause card in flat storage.
        // Seed both affected cards there too, so the scanner keeps them in
        // its snapshot after the cause card is created.
        Directory.CreateDirectory(TaskStorageLayout.BucketDir(_watchPath, 0));
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey),
            TaskStorageLayout.JobDir(_watchPath, 0, TaskKey));
        var nextTaskFolder = TaskStorageLayout.JobDir(_watchPath, 0, nextTaskKey);
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, nextTaskKey), nextTaskFolder);
        using var factory = BuildFactory(clock: clock);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, taskKey: nextTaskKey);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var next = Assert.IsType<TaskInfo>(scanner.FindJob(nextTaskKey, _watchPath));
        Assert.Equal(TaskStates.AutoReview, next.State);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var first = scanner.FindJob(TaskKey, _watchPath)!;
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            evidence.StderrTail, 127, "tool:npm");
        for (var number = 1; number <= 3; number++)
            breaker.Observe(first, TaskKey, $"rva-{number}", fingerprint, evidence, evidence.StderrTail);
        Assert.Equal(first.ProjectName, next.ProjectName);
        Assert.NotNull(scanner.FindJob(nextTaskKey, _watchPath));

        var disabled = await http.PutAsJsonAsync($"/api/projects/{Uri.EscapeDataString(ProjectName)}/cause-breaker",
            new { enabled = false, attemptThreshold = 3, cardThreshold = 2, windowHours = 24 });
        disabled.EnsureSuccessStatusCode();
        Assert.Empty(breaker.List(openOnly: true));
        Assert.Equal("disabled", Assert.Single(breaker.List()).CloseReason);
        Assert.DoesNotContain(nextTaskKey, breaker.HoldPendingReviews());
        Assert.Null(CauseWaitMarker.TryRead(nextTaskFolder));

        var enabled = await http.PutAsJsonAsync($"/api/projects/{Uri.EscapeDataString(ProjectName)}/cause-breaker",
            new { enabled = true, attemptThreshold = 3, cardThreshold = 2, windowHours = 24 });
        enabled.EnsureSuccessStatusCode();
        Assert.True(breaker.IsEnabled(ProjectName));
        Assert.Empty(breaker.List(openOnly: true));
        Assert.DoesNotContain(nextTaskKey, breaker.HoldPendingReviews());
        Assert.Null(CauseWaitMarker.TryRead(nextTaskFolder));
    }

    [Fact]
    public void Cause_breaker_rechecks_pending_review_when_another_project_observes_the_open_cause()
    {
        const string otherProjectName = "other-project";
        const string otherFailingKey = "OTH-FAILING";
        const string otherPendingKey = "OTH-PENDING";
        var otherWatchPath = Path.Combine(_workspace, "projects", otherProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(otherWatchPath, state));
        SeedTask(TaskStates.AutoReview, TaskKey, "First affected review", "Build and verify.");
        SeedTask(TaskStates.AutoReview, otherFailingKey, "Failing review elsewhere", "Build and verify.",
            watchPath: otherWatchPath);
        SeedTask(TaskStates.AutoReview, otherPendingKey, "Pending review elsewhere", "Build and verify.",
            watchPath: otherWatchPath, order: 2);
        // Flat storage keeps the cards in the scanner snapshot after the
        // intervention service creates the cause card.
        foreach (var (watchPath, key) in new[]
                 { (_watchPath, TaskKey), (otherWatchPath, otherFailingKey), (otherWatchPath, otherPendingKey) })
        {
            Directory.CreateDirectory(TaskStorageLayout.BucketDir(watchPath, 0));
            Directory.Move(Path.Combine(watchPath, TaskStates.AutoReview, key),
                TaskStorageLayout.JobDir(watchPath, 0, key));
        }
        var pendingFolder = TaskStorageLayout.JobDir(otherWatchPath, 0, otherPendingKey);
        using var factory = BuildFactory(
            additionalProjectName: otherProjectName,
            additionalWatchPath: otherWatchPath);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, taskKey: otherPendingKey);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var first = scanner.FindJob(TaskKey, _watchPath)!;
        var otherFailing = scanner.FindJob(otherFailingKey, otherWatchPath)!;
        Assert.Equal(otherProjectName, otherFailing.ProjectName);
        var fingerprint = OpenPreparationBreaker(breaker, first);

        // The tool-level cause has only been seen in the first project: the
        // other project's pending review is checked, cached and admitted.
        Assert.DoesNotContain(otherPendingKey, breaker.HoldPendingReviews());
        Assert.Null(CauseWaitMarker.TryRead(pendingFolder));

        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        Assert.Equal(CauseBreakerAction.Wait, breaker.Observe(otherFailing, otherFailingKey, "rva-other-1",
            fingerprint, evidence, evidence.StderrTail).Decision.Action);

        // The same cause now applies to the other project; the cached pending
        // attempt must be reconsidered instead of running into it.
        Assert.Contains(otherPendingKey, breaker.HoldPendingReviews());
        Assert.NotNull(CauseWaitMarker.TryRead(pendingFolder));
    }

    [Fact]
    public void Cause_breaker_rechecks_pending_review_when_a_project_known_only_to_a_closed_fingerprint_meets_the_open_cause()
    {
        const string otherProjectName = "other-project";
        const string otherFailingKey = "OTH-FAILING";
        const string otherPendingKey = "OTH-PENDING";
        var otherWatchPath = Path.Combine(_workspace, "projects", otherProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(otherWatchPath, state));
        SeedTask(TaskStates.AutoReview, TaskKey, "First affected review", "Build and verify.");
        SeedTask(TaskStates.AutoReview, otherFailingKey, "Failing review elsewhere", "Build and verify.",
            watchPath: otherWatchPath);
        SeedTask(TaskStates.AutoReview, otherPendingKey, "Pending review elsewhere", "Build and verify.",
            watchPath: otherWatchPath, order: 2);
        foreach (var (watchPath, key) in new[]
                 { (_watchPath, TaskKey), (otherWatchPath, otherFailingKey), (otherWatchPath, otherPendingKey) })
        {
            Directory.CreateDirectory(TaskStorageLayout.BucketDir(watchPath, 0));
            Directory.Move(Path.Combine(watchPath, TaskStates.AutoReview, key),
                TaskStorageLayout.JobDir(watchPath, 0, key));
        }
        var pendingFolder = TaskStorageLayout.JobDir(otherWatchPath, 0, otherPendingKey);
        using var factory = BuildFactory(
            additionalProjectName: otherProjectName,
            additionalWatchPath: otherWatchPath);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, taskKey: otherPendingKey);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var first = scanner.FindJob(TaskKey, _watchPath)!;
        var otherFailing = scanner.FindJob(otherFailingKey, otherWatchPath)!;

        // The other project is already known to the breaker store through a
        // different, still closed fingerprint.
        var dotnetEvidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "dotnet restore: command not found");
        var dotnetFingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            dotnetEvidence.StderrTail, 127, "tool:dotnet");
        Assert.Equal(CauseBreakerAction.Retry, breaker.Observe(otherFailing, otherFailingKey, "rva-other-dotnet",
            dotnetFingerprint, dotnetEvidence, dotnetEvidence.StderrTail).Decision.Action);
        var fingerprint = OpenPreparationBreaker(breaker, first);

        Assert.DoesNotContain(otherPendingKey, breaker.HoldPendingReviews());
        Assert.Null(CauseWaitMarker.TryRead(pendingFolder));

        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        Assert.Equal(CauseBreakerAction.Wait, breaker.Observe(otherFailing, otherFailingKey, "rva-other-npm",
            fingerprint, evidence, evidence.StderrTail).Decision.Action);
        // This project's first observation of the open npm cause adds it to
        // the observed projects. The stamp changes and revokes cached admission.
        Assert.Contains(otherPendingKey, breaker.HoldPendingReviews());
        Assert.NotNull(CauseWaitMarker.TryRead(pendingFolder));
        Assert.Contains(otherPendingKey, breaker.HoldPendingReviews());
    }

    [Fact]
    public void Cause_breaker_rechecks_pending_review_whose_card_reaches_auto_review_after_the_check()
    {
        const string nextTaskKey = "AGT-RUNNER-E2E-NEXT";
        SeedTask(TaskStates.AutoReview, TaskKey, "First affected review", "Build and verify.");
        SeedTask(TaskStates.Ready, nextTaskKey, "Card not yet moved to review", "Build and verify.");
        Directory.CreateDirectory(TaskStorageLayout.BucketDir(_watchPath, 0));
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey),
            TaskStorageLayout.JobDir(_watchPath, 0, TaskKey));
        var nextTaskFolder = TaskStorageLayout.JobDir(_watchPath, 0, nextTaskKey);
        Directory.Move(Path.Combine(_watchPath, TaskStates.Ready, nextTaskKey), nextTaskFolder);
        using var factory = BuildFactory();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, taskKey: nextTaskKey);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        OpenPreparationBreaker(breaker, scanner.FindJob(TaskKey, _watchPath)!);
        Assert.Equal(TaskStates.Ready, scanner.FindJob(nextTaskKey, _watchPath)!.State);

        // The attempt is minted before the board shows the lane move: not
        // held yet, and not settled either.
        Assert.DoesNotContain(nextTaskKey, breaker.HoldPendingReviews());
        Assert.Null(CauseWaitMarker.TryRead(nextTaskFolder));

        var taskJson = JsonNode.Parse(File.ReadAllText(Path.Combine(nextTaskFolder, "task.json")))!;
        taskJson["state"] = TaskStates.AutoReview;
        File.WriteAllText(Path.Combine(nextTaskFolder, "task.json"), taskJson.ToJsonString());
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        Assert.Equal(TaskStates.AutoReview, scanner.FindJob(nextTaskKey, _watchPath)!.State);

        Assert.Contains(nextTaskKey, breaker.HoldPendingReviews());
        Assert.NotNull(CauseWaitMarker.TryRead(nextTaskFolder));
    }

    [Fact]
    public void Cause_breaker_opens_once_parks_claims_and_closes_on_green_probe()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        using var factory = BuildFactory();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var lifecycle = factory.Services.GetRequiredService<ReviewAttemptTaskLifecycleService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var firstClaim = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var firstReview = Assert.IsType<ReviewAttemptDto>(firstClaim.ReviewAttempt);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(firstReview.AttemptId, firstReview.LastFence,
                firstReview.AuthorityEpoch, "seed-infrastructure-failure"),
            firstReview.Subject.ExpectedResultSha, ReviewTerminalOutcome.InfrastructureFailure,
            "PreparationFailed", "npm ci: command not found")).Status);
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found", EvidencePointers: ["logs/review-1.json"]);
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            "npm ci: command not found", 127, "tool:npm");

        Assert.Equal(CauseBreakerAction.Retry,
            breaker.Observe(task, TaskKey, "rva-1", fingerprint,
                evidence with { EvidencePointers = ["logs/review-1.json"] }, evidence.StderrTail).Decision.Action);
        Assert.Equal(1, breaker.Observe(task, TaskKey, "rva-1", fingerprint, evidence,
            evidence.StderrTail).Decision.Attempts);
        Assert.Equal(CauseBreakerAction.Retry,
            breaker.Observe(task, TaskKey, "rva-2", fingerprint,
                evidence with { EvidencePointers = ["logs/review-2.json"] }, evidence.StderrTail).Decision.Action);
        var opened = breaker.Observe(task, TaskKey, "rva-3", fingerprint,
            evidence with { EvidencePointers = ["logs/review-3.json"] }, evidence.StderrTail);
        Assert.Equal(CauseBreakerAction.Open, opened.Decision.Action);
        Assert.True(opened.Parked);
        Assert.Equal(3, opened.Intervention!.Intervention.EvidencePointers.Count);
        Assert.NotNull(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.Equal(1, opened.Breaker.Opens);
        Assert.NotNull(scanner.FindJob(opened.Breaker.CauseTaskId!, opened.Breaker.CauseWatchPath));

        var waitingEvents = ReadTimeline(TaskStates.AutoReview).Count(entry =>
            entry.GetProperty("kind").GetString() == TimelineEventKinds.CauseBreakerWaiting);
        Assert.Equal(CauseBreakerAction.Wait,
            breaker.Observe(task, TaskKey, "rva-4", fingerprint, evidence, evidence.StderrTail).Decision.Action);
        Assert.Equal(waitingEvents, ReadTimeline(TaskStates.AutoReview).Count(entry =>
            entry.GetProperty("kind").GetString() == TimelineEventKinds.CauseBreakerWaiting));
        Assert.Equal(opened.Breaker.CauseTaskId, Assert.Single(breaker.List()).CauseTaskId);

        var held = breaker.HoldPendingReviews();
        Assert.Contains(TaskKey, held);
        Assert.Equal(AttemptWriteStatus.NotFound,
            lifecycle.ClaimNextReview("executor", "host", "host:1", 120, heldTaskKeys: held).Status);
        Assert.Null(breaker.ObserveGreen(TaskKey, firstReview.AttemptId));
        Assert.True(Assert.Single(breaker.List()).IsOpen);
        Assert.True(Directory.Exists(task.FolderPath));
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure,
            authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.Outcome);
        var waiting = Assert.Single(Assert.Single(breaker.List(openOnly: true)).Waiting);
        var rescanned = scanner.ScanJobFolder(waiting.FolderPath!,
            new WatchPathEntry { Name = task.ProjectName, Path = waiting.WatchPath! },
            TaskStates.AutoReview);
        Assert.NotNull(rescanned);
        Assert.Equal(TaskStates.AutoReview, rescanned.State);

        var probe = breaker.RequestProbe(fingerprint.Value)!;
        Assert.Equal(TaskKey, probe.ProbeTaskKey);
        Assert.False(string.IsNullOrWhiteSpace(probe.ProbeAttemptId));
        Assert.Equal("running", Assert.Single(breaker.List(openOnly: true)).ProbeState);
        Assert.NotEqual(firstReview.AttemptId, probe.ProbeAttemptId);
        Assert.Null(breaker.ObserveGreen(TaskKey, "unrelated-passing-attempt"));
        Assert.True(Assert.Single(breaker.List()).IsOpen);
        Assert.NotNull(CauseWaitMarker.TryRead(task.FolderPath));

        // A product-red probe must free its reservation and return to the
        // visible wait. Its successor is a new review of the same subject,
        // since product failures are not infrastructure retry predecessors.
        var claimedProbe = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var firstProbeReview = Assert.IsType<ReviewAttemptDto>(claimedProbe.ReviewAttempt);
        Assert.Equal(probe.ProbeAttemptId, firstProbeReview.AttemptId);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(firstProbeReview.AttemptId, firstProbeReview.LastFence,
                firstProbeReview.AuthorityEpoch, "product-red-probe"),
            firstProbeReview.Subject.ExpectedResultSha, ReviewTerminalOutcome.ProductFailure,
            null, "product finding")).Status);
        Assert.False(breaker.ObserveProbeFailure(task, TaskKey, firstReview.AttemptId, "ProductFailure"));
        Assert.True(breaker.ObserveProbeFailure(task, TaskKey, firstProbeReview.AttemptId, "ProductFailure"));
        Assert.Null(Assert.Single(breaker.List()).ProbeAttemptId);
        Assert.False(CauseWaitMarker.TryRead(task.FolderPath)!.Probe);
        Assert.True(Assert.Single(breaker.List()).IsOpen);

        var secondProbe = breaker.RequestProbe(fingerprint.Value)!;
        Assert.NotEqual(firstProbeReview.AttemptId, secondProbe.ProbeAttemptId);
        var claimedSecondProbe = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var secondProbeReview = Assert.IsType<ReviewAttemptDto>(claimedSecondProbe.ReviewAttempt);
        Assert.Equal(secondProbe.ProbeAttemptId, secondProbeReview.AttemptId);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(secondProbeReview.AttemptId, secondProbeReview.LastFence,
                secondProbeReview.AuthorityEpoch, "excluded-infrastructure-probe"),
            secondProbeReview.Subject.ExpectedResultSha, ReviewTerminalOutcome.InfrastructureFailure,
            "AspectTimeout", "malformed aspect exhausted")).Status);
        Assert.True(breaker.ObserveProbeFailure(task, TaskKey, secondProbeReview.AttemptId, "ReviewInfra"));
        Assert.False(CauseWaitMarker.TryRead(task.FolderPath)!.Probe);
        var thirdProbe = breaker.RequestProbe(fingerprint.Value)!;
        Assert.NotEqual(secondProbeReview.AttemptId, thirdProbe.ProbeAttemptId);
        Assert.Null(breaker.ObserveGreen(TaskKey, secondProbeReview.AttemptId));
        var claimedThirdProbe = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var thirdProbeReview = Assert.IsType<ReviewAttemptDto>(claimedThirdProbe.ReviewAttempt);
        Assert.Equal(thirdProbe.ProbeAttemptId, thirdProbeReview.AttemptId);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(thirdProbeReview.AttemptId, thirdProbeReview.LastFence,
                thirdProbeReview.AuthorityEpoch, "green-probe"),
            thirdProbeReview.Subject.ExpectedResultSha, ReviewTerminalOutcome.Pass,
            null, "probe passed")).Status);
        Assert.Equal("passed", Assert.Single(breaker.List(openOnly: true)).ProbeState);
        Assert.NotNull(breaker.ObserveGreen(TaskKey, thirdProbe.ProbeAttemptId!));
        Assert.Null(breaker.ObserveGreen(TaskKey, thirdProbe.ProbeAttemptId!));
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.False(Assert.Single(breaker.List()).IsOpen);
    }

    [Fact]
    public async Task Cause_breaker_report_endpoint_closes_a_passing_probe_even_if_delivery_stalls()
    {
        var clock = new FakeTimeProvider();
        SeedTask(TaskStates.AutoReview, TaskKey, "Probe report", "Build and verify.");
        Directory.CreateDirectory(TaskStorageLayout.BucketDir(_watchPath, 0));
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey),
            TaskStorageLayout.JobDir(_watchPath, 0, TaskKey));
        using var factory = BuildFactory(clock: clock);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            evidence.StderrTail, 127, "tool:npm");
        for (var number = 1; number <= 3; number++)
            breaker.Observe(task, TaskKey, $"report-rva-{number}", fingerprint,
                evidence, evidence.StderrTail);
        var probe = breaker.RequestProbe(fingerprint.Value)!;
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        var listed = await http.GetFromJsonAsync<List<CauseBreakerRecord>>(
            "/api/cause-breakers?openOnly=true");
        Assert.Equal("running", Assert.Single(listed!).ProbeState);

        const string executor = "probe-review-worker";
        const string instance = "probe-review-host:1";
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var claim = Assert.IsType<ReviewAttemptDto>(authority.ClaimNextReview(
            executor, "review-host", instance, 120).ReviewAttempt);
        Assert.Equal(probe.ProbeAttemptId, claim.AttemptId);
        var lease = Assert.IsType<AttemptLeaseDto>(claim.Lease);
        var isolation = authority.GetReviewLeaseIsolation(claim.AttemptId, lease.LeaseId)!;
        var report = new Contract.ReviewReportRequest(
            executor, instance, lease.LeaseId, claim.LastFence,
            "green-breaker-probe", "Pass", null, "Probe passed.",
            new Contract.ReviewWorkspaceProofDto(claim.Subject.RepositoryId,
                claim.Subject.ExpectedResultSha, claim.Subject.ExpectedResultSha,
                new string('a', 40), false, false, new string('c', 64),
                isolation.ResourceNamespace),
            new Contract.ReviewEnvironmentDto("review-host", executor, instance,
                "linux", "x64", "10.0", new Dictionary<string, string>(),
                new Dictionary<string, string>()),
            [], [], [new Contract.ReviewVerdictDto("build-tests", "pass", "Verified", "Probe passed.")],
            claim.AuthorityEpoch);
        var response = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{Uri.EscapeDataString(claim.AttemptId)}/report", report);
        Assert.True(authority.GetReview(claim.AttemptId)?.Outcome == ReviewTerminalOutcome.Pass,
            $"Report status {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");

        Assert.Empty(breaker.List(openOnly: true));
        Assert.Equal("probe-green", Assert.Single(breaker.List()).CloseReason);
        await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{Uri.EscapeDataString(claim.AttemptId)}/report", report);
        Assert.Empty(breaker.List(openOnly: true));
    }

    /// <summary>
    /// AGT-3617: the cause card's detail view reads its breaker by key, and
    /// "Re-check now" posts the probe without a body.
    /// </summary>
    [Fact]
    public async Task Cause_breaker_cause_view_and_bodiless_recheck_are_reachable_over_http()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated test report failure", "Build and verify.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var fingerprint = OpenPreparationBreaker(breaker, scanner.FindJob(TaskKey, _watchPath)!);
        var causeKey = Assert.Single(breaker.List(openOnly: true)).CauseKey!;

        var none = await http.GetFromJsonAsync<CauseBreakerForCauseResponse>("/api/cause-breakers/by-cause/NOPE-1");
        Assert.Null(none!.Breaker);
        var view = (await http.GetFromJsonAsync<CauseBreakerForCauseResponse>(
            $"/api/cause-breakers/by-cause/{Uri.EscapeDataString(causeKey)}"))!.Breaker!;
        Assert.Equal(fingerprint.Value, view.Fingerprint);
        Assert.Equal("review preparation fails", view.Summary);
        var held = Assert.Single(view.Held);
        Assert.Equal(TaskKey, held.TaskKey);
        Assert.True(held.RecheckFirst);

        var probe = await http.PostAsync($"/api/cause-breakers/{fingerprint.Value}/probe", content: null);
        Assert.True(probe.IsSuccessStatusCode, await probe.Content.ReadAsStringAsync());
        Assert.Equal(TaskKey, Assert.Single(breaker.List(openOnly: true)).ProbeTaskKey);
        Assert.Equal("running", (await http.GetFromJsonAsync<CauseBreakerForCauseResponse>(
            $"/api/cause-breakers/by-cause/{Uri.EscapeDataString(causeKey)}"))!.Breaker!.ProbeState);
    }

    /// <summary>
    /// AGT-3617: "Move to Accepted" on the intervention card was refused for a
    /// missing delivery brief and content verdict. The owner's plain move now
    /// completes it as a recorded decision, and the sweep releases the cards.
    /// </summary>
    [Fact]
    public async Task Owner_moving_the_intervention_card_to_accepted_records_the_decision_and_releases_the_hold()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated test report failure", "Build and verify.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        OpenPreparationBreaker(breaker, task);
        var opened = Assert.Single(breaker.List(openOnly: true));
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();

        var moved = await http.PostAsJsonAsync(
            $"/api/tasks/{Uri.EscapeDataString(opened.CauseTaskId!)}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
            new MoveJobRequest { TargetState = TaskStates.Completed });

        Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync());
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        var cause = scanner.FindJob(opened.CauseTaskId!, opened.CauseWatchPath)!;
        Assert.Equal(TaskStates.Completed, cause.State);
        Assert.Equal(CompletionClaimBases.DeliverableWithoutCode, cause.CompletionClaim!.Basis);
        Assert.Equal(InterventionOwnerDecisionPolicy.RecordedReason, cause.CompletionClaim.Reason);
        Assert.Equal(1, breaker.Sweep());
        Assert.Equal("cause-integrated", Assert.Single(breaker.List()).CloseReason);
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
    }

    [Fact]
    public async Task Cause_breaker_evidence_projection_closes_a_passing_probe()
    {
        var clock = new FakeTimeProvider();
        SeedTask(TaskStates.AutoReview, TaskKey, "Evidence probe", "Build and verify.");
        using var factory = BuildFactory(clock: clock);
        var (breaker, task, review) = SettlePassingProbe(factory.Services, "green-evidence");
        var report = new Contract.ReviewReportRequest(
            "review-worker", "review-instance", "review-lease", review.LastFence,
            "green-evidence", "Pass", null, "Probe passed.",
            new Contract.ReviewWorkspaceProofDto(review.Subject.RepositoryId,
                review.Subject.ExpectedResultSha, review.TestedResultSha!,
                new string('a', 40), false, false, "workspace", "namespace"),
            new Contract.ReviewEnvironmentDto("review-host", "review-worker", "review-instance",
                "linux", "x64", "10.0", new Dictionary<string, string>(),
                new Dictionary<string, string>()),
            [], [], [], review.AuthorityEpoch);
        RemoteReviewSettlementJournal.Write(task.FolderPath, new RemoteReviewSettlementEntry
        {
            AttemptId = review.AttemptId,
            TaskKey = review.TaskKey,
            IdempotencyKey = report.IdempotencyKey,
            ReportSha256 = RemoteReviewSettlementJournal.Hash(report),
            Report = report,
            ReceivedAtUtc = clock.GetUtcNow().UtcDateTime,
            EvidenceComplete = true,
        });
        var worker = new RemoteReviewEvidenceProjectionWorker(
            factory.Services.GetRequiredService<RemoteReviewEvidenceProjectionQueue>(),
            factory.Services.GetRequiredService<TaskScannerService>(),
            factory.Services.GetRequiredService<AttemptAuthorityService>(),
            factory.Services.GetRequiredService<RemotePipelineReviewEvidenceProjector>(),
            NullLogger<RemoteReviewEvidenceProjectionWorker>.Instance, breaker);
        await worker.ProcessAsync(new RemoteReviewEvidenceProjectionRequest(
            review.AttemptId, review.TaskKey, review, report,
            RemoteReviewReportEvidence.EvidenceFileName(review.AttemptId),
            RemoteReviewSettlementJournal.Hash(report),
            clock.GetUtcNow().UtcDateTime, clock.GetUtcNow().UtcDateTime), CancellationToken.None);

        Assert.Empty(breaker.List(openOnly: true));
        Assert.Equal("probe-green", Assert.Single(breaker.List()).CloseReason);
    }

    [Fact]
    public async Task Cause_breaker_delivery_resume_closes_a_passing_probe_before_delivery_progress()
    {
        var clock = new FakeTimeProvider();
        SeedTask(TaskStates.AutoReview, TaskKey, "Resume probe", "Build and verify.");
        using var factory = BuildFactory(clock: clock);
        var (breaker, task, _) = SettlePassingProbe(factory.Services, "green-resume");

        await factory.Services.GetRequiredService<AutoReviewDeliveryResumeService>()
            .ResumeAsync(task, "probe-test");

        Assert.Empty(breaker.List(openOnly: true));
        Assert.Equal("probe-green", Assert.Single(breaker.List()).CloseReason);
    }

    [Fact]
    public void Cause_breaker_sweep_reconciles_an_already_passed_probe()
    {
        var clock = new FakeTimeProvider();
        SeedTask(TaskStates.AutoReview, TaskKey, "Previously passed probe", "Build and verify.");
        using var factory = BuildFactory(clock: clock);
        var (breaker, _, _) = SettlePassingProbe(factory.Services, "green-before-restart");

        Assert.Equal(1, breaker.Sweep());
        Assert.Empty(breaker.List(openOnly: true));
        Assert.Equal("probe-green", Assert.Single(breaker.List()).CloseReason);
        Assert.Equal(0, breaker.Sweep());
    }

    private (CauseBreakerService Breaker, TaskInfo Task, ReviewAttemptDto Review) SettlePassingProbe(
        IServiceProvider services, string idempotencyKey)
    {
        SeedReviewAttempt(services, includeResultEnvelope: true);
        var scanner = services.GetRequiredService<TaskScannerService>();
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        var breaker = services.GetRequiredService<CauseBreakerService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            evidence.StderrTail, 127, "tool:npm");
        for (var number = 1; number <= 3; number++)
            breaker.Observe(task, TaskKey, $"settlement-rva-{number}", fingerprint,
                evidence, evidence.StderrTail);
        var probe = breaker.RequestProbe(fingerprint.Value)!;
        var claimed = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var review = Assert.IsType<ReviewAttemptDto>(claimed.ReviewAttempt);
        Assert.Equal(probe.ProbeAttemptId, review.AttemptId);
        var settled = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(review.AttemptId, review.LastFence,
                review.AuthorityEpoch, idempotencyKey),
            review.Subject.ExpectedResultSha, ReviewTerminalOutcome.Pass, null, "Probe passed."));
        Assert.Equal(AttemptWriteStatus.Accepted, settled.Status);
        Assert.Equal("passed", Assert.Single(breaker.List(openOnly: true)).ProbeState);
        return (breaker, task, settled.ReviewAttempt!);
    }

    [Fact]
    public void Cause_breaker_closes_when_its_cause_card_is_integrated()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        using var factory = BuildFactory();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            evidence.StderrTail, 127, "tool:npm");
        for (var number = 1; number <= 3; number++)
            breaker.Observe(task, TaskKey, $"rva-{number}", fingerprint, evidence, evidence.StderrTail);
        var opened = Assert.Single(breaker.List(openOnly: true));
        var cause = scanner.FindJob(opened.CauseTaskId!, opened.CauseWatchPath)!;
        var causeFile = Path.Combine(cause.FolderPath, "task.json");
        var causeJson = JsonNode.Parse(File.ReadAllText(causeFile))!;
        causeJson["state"] = TaskStates.Completed;
        File.WriteAllText(causeFile, causeJson.ToJsonString());
        var integratedFolder = Path.Combine(cause.WatchPath, TaskStates.Completed, Path.GetFileName(cause.FolderPath));
        Directory.Move(cause.FolderPath, integratedFolder);
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        Assert.Equal(TaskStates.Completed,
            scanner.FindJob(opened.CauseKey!, opened.CauseWatchPath)!.State);

        Assert.Equal(1, breaker.Sweep());
        Assert.False(Assert.Single(breaker.List()).IsOpen);
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
    }

    [Fact]
    public void Cause_breaker_keeps_wait_until_failed_successor_creation_can_be_retried()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        using var factory = BuildFactory(causeWaitReleaseFactory: services =>
            new FailOnceCauseWaitRelease(new SchedulerCauseWaitRelease(
                services.GetRequiredService<AttemptAuthorityService>(),
                services.GetRequiredService<ReviewInfrastructureRetryScheduler>(),
                services.GetRequiredService<ILogger<SchedulerCauseWaitRelease>>() )));
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var claim = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var review = Assert.IsType<ReviewAttemptDto>(claim.ReviewAttempt);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(review.AttemptId, review.LastFence,
                review.AuthorityEpoch, "seed-infrastructure-failure"),
            review.Subject.ExpectedResultSha, ReviewTerminalOutcome.InfrastructureFailure,
            "PreparationFailed", "npm ci: command not found")).Status);
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            evidence.StderrTail, 127, "tool:npm");
        for (var number = 1; number <= 3; number++)
            breaker.Observe(task, TaskKey, $"rva-{number}", fingerprint, evidence, evidence.StderrTail);
        var opened = Assert.Single(breaker.List(openOnly: true));
        var cause = scanner.FindJob(opened.CauseTaskId!, opened.CauseWatchPath)!;
        var causeJson = JsonNode.Parse(File.ReadAllText(Path.Combine(cause.FolderPath, "task.json")))!;
        causeJson["state"] = TaskStates.Completed;
        File.WriteAllText(Path.Combine(cause.FolderPath, "task.json"), causeJson.ToJsonString());
        Directory.Move(cause.FolderPath,
            Path.Combine(cause.WatchPath, TaskStates.Completed, Path.GetFileName(cause.FolderPath)));
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();

        Assert.Equal(0, breaker.Sweep());
        Assert.True(Assert.Single(breaker.List(openOnly: true)).Waiting.Any());
        Assert.NotNull(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.Contains(TaskKey, breaker.HoldPendingReviews());
        Assert.Equal(1, breaker.Sweep());
        Assert.False(Assert.Single(breaker.List()).IsOpen);
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
        var successor = authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId;
        Assert.NotNull(successor);
        Assert.NotEqual(review.AttemptId, successor);
        var replayed = new SchedulerCauseWaitRelease(authority,
            factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>(),
            factory.Services.GetRequiredService<ILogger<SchedulerCauseWaitRelease>>())
            .Release(task, $"cause-breaker-release:{fingerprint.Value}:{opened.Opens}");
        Assert.Equal(successor, replayed);
    }

    private sealed class FailOnceCauseWaitRelease(ICauseWaitRelease inner) : ICauseWaitRelease
    {
        private bool _failed;

        public string? Release(TaskInfo task, string deliveryKey)
        {
            if (!_failed)
            {
                _failed = true;
                return null;
            }
            return inner.Release(task, deliveryKey);
        }
    }

    /// <summary>Delegates to the file store and fails the next N writes or deletes.</summary>
    private sealed class FlakyCauseWaitMarkerStore : ICauseWaitMarkerStore
    {
        private readonly FileCauseWaitMarkerStore _inner = new(NullLogger<FileCauseWaitMarkerStore>.Instance);

        public int FailWrites { get; set; }

        public int FailClears { get; set; }

        public CauseWaitRecord? TryRead(string jobFolder) => _inner.TryRead(jobFolder);

        public bool Write(string jobFolder, CauseWaitRecord marker)
        {
            if (FailWrites > 0)
            {
                FailWrites--;
                return false;
            }
            return _inner.Write(jobFolder, marker);
        }

        public bool Clear(string jobFolder)
        {
            if (FailClears > 0)
            {
                FailClears--;
                return false;
            }
            return _inner.Clear(jobFolder);
        }
    }

    private static ReviewAttemptDto SettleClaimedReviewAsPreparationFailure(AttemptAuthorityService authority)
    {
        var claim = authority.ClaimNextReview("review-worker", "review-host", "review-instance", 120);
        var review = Assert.IsType<ReviewAttemptDto>(claim.ReviewAttempt);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(review.AttemptId, review.LastFence,
                review.AuthorityEpoch, "seed-infrastructure-failure"),
            review.Subject.ExpectedResultSha, ReviewTerminalOutcome.InfrastructureFailure,
            "PreparationFailed", "npm ci: command not found")).Status);
        return review;
    }

    private static CauseFingerprint OpenPreparationBreaker(CauseBreakerService breaker, TaskInfo task)
    {
        var evidence = new FailureCommandEvidence("PreparationFailed", "ReviewInfra", 127,
            StderrTail: "npm ci: command not found");
        var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", "PreparationFailed",
            evidence.StderrTail, 127, "tool:npm");
        for (var number = 1; number <= 3; number++)
            breaker.Observe(task, TaskKey, $"rva-{number}", fingerprint, evidence, evidence.StderrTail);
        return fingerprint;
    }

    private static void IntegrateCauseCard(IServiceProvider services, CauseBreakerRecord opened)
    {
        var scanner = services.GetRequiredService<TaskScannerService>();
        var cause = scanner.FindJob(opened.CauseTaskId!, opened.CauseWatchPath)!;
        var causeJson = JsonNode.Parse(File.ReadAllText(Path.Combine(cause.FolderPath, "task.json")))!;
        causeJson["state"] = TaskStates.Completed;
        File.WriteAllText(Path.Combine(cause.FolderPath, "task.json"), causeJson.ToJsonString());
        // Lane storage carries the state in the folder; flat storage in task.json.
        if (Path.GetFileName(Path.GetDirectoryName(cause.FolderPath)) == cause.State)
            Directory.Move(cause.FolderPath,
                Path.Combine(cause.WatchPath, TaskStates.Completed, Path.GetFileName(cause.FolderPath)));
        services.GetRequiredService<TaskIndexCache>().ForceRefresh();
    }

    [Fact]
    public void Cause_breaker_keeps_wait_when_marker_delete_fails_and_plans_exactly_one_successor()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        var markers = new FlakyCauseWaitMarkerStore();
        using var factory = BuildFactory(causeWaitMarkers: markers);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var review = SettleClaimedReviewAsPreparationFailure(authority);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        OpenPreparationBreaker(breaker, task);
        IntegrateCauseCard(factory.Services, Assert.Single(breaker.List(openOnly: true)));

        markers.FailClears = 1;
        Assert.Equal(0, breaker.Sweep());
        var closing = Assert.Single(breaker.List(openOnly: true));
        Assert.True(Assert.Single(closing.Waiting).Released);
        Assert.NotNull(CauseWaitMarker.TryRead(task.FolderPath));
        var successor = authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId;
        Assert.NotNull(successor);
        Assert.NotEqual(review.AttemptId, successor);
        // The successor is already planned, so the claim admits it while the
        // stale marker waits for its delete to be retried.
        Assert.DoesNotContain(TaskKey, breaker.HoldPendingReviews());

        Assert.Equal(1, breaker.Sweep());
        Assert.False(Assert.Single(breaker.List()).IsOpen);
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.Equal(successor, authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);
        Assert.Single(ReadTimeline(TaskStates.AutoReview), entry =>
            entry.GetProperty("kind").GetString() == TimelineEventKinds.CauseBreakerReleased);
    }

    [Fact]
    public void Cause_breaker_parks_card_when_marker_write_fails_and_sweep_rewrites_the_marker()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        var markers = new FlakyCauseWaitMarkerStore { FailWrites = 1 };
        using var factory = BuildFactory(causeWaitMarkers: markers);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var fingerprint = OpenPreparationBreaker(breaker, task);

        Assert.Equal(0, markers.FailWrites);
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.Contains(TaskKey, breaker.HoldPendingReviews());

        Assert.Equal(0, breaker.Sweep());
        var marker = Assert.IsType<CauseWaitRecord>(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.False(marker.Probe);
        Assert.Equal(fingerprint.Value, marker.Fingerprint);
        Assert.Equal(Assert.Single(breaker.List(openOnly: true)).CauseKey, marker.CauseKey);
    }

    [Fact]
    public void Cause_breaker_sweep_releases_a_wait_marker_no_breaker_accounts_for()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Orphaned wait", "Build and verify.");
        using var factory = BuildFactory();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var review = SettleClaimedReviewAsPreparationFailure(authority);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        // A marker whose breaker is gone (a delete that failed before this
        // fix, or a store lost to corruption) withholds every retry.
        Assert.True(CauseWaitMarker.Write(task.FolderPath, new CauseWaitRecord
        {
            CauseKey = "AGT-GONE",
            Fingerprint = "fp-without-breaker",
            FailureClass = "PreparationFailed",
        }));
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();

        Assert.Equal(0, breaker.Sweep());
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
        var successor = authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId;
        Assert.NotNull(successor);
        Assert.NotEqual(review.AttemptId, successor);
        Assert.Contains(ReadTimeline(TaskStates.AutoReview), entry =>
            entry.GetProperty("kind").GetString() == TimelineEventKinds.CauseBreakerReleased);
        Assert.Empty(breaker.List());
    }

    [Fact]
    public void Cause_breaker_sweep_adopts_a_wait_marker_of_its_open_cause()
    {
        const string nextTaskKey = "AGT-RUNNER-E2E-NEXT";
        SeedTask(TaskStates.AutoReview, TaskKey, "First affected review", "Build and verify.");
        SeedTask(TaskStates.AutoReview, nextTaskKey, "Second affected review", "Build and verify.");
        Directory.CreateDirectory(TaskStorageLayout.BucketDir(_watchPath, 0));
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey),
            TaskStorageLayout.JobDir(_watchPath, 0, TaskKey));
        var nextTaskFolder = TaskStorageLayout.JobDir(_watchPath, 0, nextTaskKey);
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, nextTaskKey), nextTaskFolder);
        using var factory = BuildFactory();
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, taskKey: nextTaskKey);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var fingerprint = OpenPreparationBreaker(breaker, scanner.FindJob(TaskKey, _watchPath)!);
        var opened = Assert.Single(breaker.List(openOnly: true));
        Assert.DoesNotContain(opened.Waiting, card => card.TaskKey == nextTaskKey);
        Assert.True(CauseWaitMarker.Write(nextTaskFolder, new CauseWaitRecord
        {
            CauseKey = opened.CauseKey!,
            Fingerprint = fingerprint.Value,
            FailureClass = opened.FailureClass,
        }));
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();

        Assert.Equal(0, breaker.Sweep());
        Assert.Contains(Assert.Single(breaker.List(openOnly: true)).Waiting, card => card.TaskKey == nextTaskKey);
        Assert.Contains(Assert.Single(breaker.List(openOnly: true)).Waiting, card => card.TaskKey == nextTaskKey);
        Assert.NotNull(CauseWaitMarker.TryRead(nextTaskFolder));
        Assert.Contains(nextTaskKey, breaker.HoldPendingReviews());
    }

    [Fact]
    public void Cause_breaker_resolved_breaker_does_not_hold_new_pending_reviews()
    {
        const string nextTaskKey = "AGT-RUNNER-E2E-NEXT";
        SeedTask(TaskStates.AutoReview, TaskKey, "First affected review", "Build and verify.");
        SeedTask(TaskStates.AutoReview, nextTaskKey, "Pending review after the fix", "Build and verify.");
        Directory.CreateDirectory(TaskStorageLayout.BucketDir(_watchPath, 0));
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey),
            TaskStorageLayout.JobDir(_watchPath, 0, TaskKey));
        var nextTaskFolder = TaskStorageLayout.JobDir(_watchPath, 0, nextTaskKey);
        Directory.Move(Path.Combine(_watchPath, TaskStates.AutoReview, nextTaskKey), nextTaskFolder);
        using var factory = BuildFactory(causeWaitReleaseFactory: _ => new NeverCauseWaitRelease());
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true, taskKey: nextTaskKey);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        OpenPreparationBreaker(breaker,
            factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!);
        IntegrateCauseCard(factory.Services, Assert.Single(breaker.List(openOnly: true)));

        // The first card's release keeps failing, so the breaker stays open
        // with its close reason; the cause itself is fixed.
        Assert.Equal(0, breaker.Sweep());
        Assert.NotNull(Assert.Single(breaker.List(openOnly: true)).CloseReason);
        var held = breaker.HoldPendingReviews();
        Assert.Contains(TaskKey, held);
        Assert.DoesNotContain(nextTaskKey, held);
        Assert.Null(CauseWaitMarker.TryRead(nextTaskFolder));
    }

    [Fact]
    public void Cause_breaker_disable_closes_a_partially_released_open_record()
    {
        var clock = new FakeTimeProvider();
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        using var factory = BuildFactory(clock: clock, causeWaitReleaseFactory: _ => new NeverCauseWaitRelease());
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        OpenPreparationBreaker(breaker, task);
        IntegrateCauseCard(factory.Services, Assert.Single(breaker.List(openOnly: true)));

        Assert.Equal(0, breaker.Sweep());
        Assert.Equal("cause-integrated", Assert.Single(breaker.List(openOnly: true)).CloseReason);

        Assert.Equal(1, breaker.CloseForDisabledProject(ProjectName));
        var disabled = Assert.Single(breaker.List());
        Assert.False(disabled.IsOpen);
        Assert.Equal("disabled", disabled.CloseReason);
        Assert.Single(disabled.Waiting);
        Assert.Empty(breaker.List(openOnly: true));
        var stored = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(_workspace, CauseBreakerService.RelativePath)));
        Assert.Equal("disabled", stored.RootElement[0].GetProperty("closeReason").GetString());
        Assert.Equal("closed", stored.RootElement[0].GetProperty("state").GetString());
    }

    [Fact]
    public void Cause_breaker_sweep_persists_final_waiter_cleanup_on_disabled_record()
    {
        var clock = new FakeTimeProvider();
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        var markers = new FlakyCauseWaitMarkerStore();
        using var factory = BuildFactory(clock: clock, causeWaitMarkers: markers);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        SettleClaimedReviewAsPreparationFailure(factory.Services.GetRequiredService<AttemptAuthorityService>());
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        OpenPreparationBreaker(breaker, task);

        markers.FailClears = 1;
        Assert.Equal(1, breaker.CloseForDisabledProject(ProjectName));
        var disabled = Assert.Single(breaker.List());
        Assert.False(disabled.IsOpen);
        Assert.True(Assert.Single(disabled.Waiting).Released);
        Assert.NotNull(CauseWaitMarker.TryRead(task.FolderPath));

        Assert.Equal(0, breaker.Sweep());
        Assert.Empty(Assert.Single(breaker.List()).Waiting);
        Assert.Null(CauseWaitMarker.TryRead(task.FolderPath));
        var stored = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(_workspace, CauseBreakerService.RelativePath)));
        Assert.Equal(0, stored.RootElement[0].GetProperty("waiting").GetArrayLength());
        Assert.Equal(0, stored.RootElement[0].GetProperty("observations").GetArrayLength());
    }

    private sealed class NeverCauseWaitRelease : ICauseWaitRelease
    {
        public string? Release(TaskInfo task, string deliveryKey) => null;
    }

    [Fact]
    public void Cause_breaker_probe_skips_a_card_whose_probe_marker_cannot_be_written()
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated preparation failure", "Build and verify.");
        var markers = new FlakyCauseWaitMarkerStore();
        using var factory = BuildFactory(causeWaitMarkers: markers);
        SeedReviewAttempt(factory.Services, includeResultEnvelope: true);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var review = SettleClaimedReviewAsPreparationFailure(authority);
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var fingerprint = OpenPreparationBreaker(breaker, task);

        markers.FailWrites = 1;
        var skipped = breaker.RequestProbe(fingerprint.Value)!;
        Assert.Null(skipped.ProbeTaskKey);
        Assert.False(CauseWaitMarker.TryRead(task.FolderPath)!.Probe);
        Assert.Equal(review.AttemptId, authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);
        Assert.Contains(TaskKey, breaker.HoldPendingReviews());

        var probe = breaker.RequestProbe(fingerprint.Value)!;
        Assert.Equal(TaskKey, probe.ProbeTaskKey);
        Assert.True(CauseWaitMarker.TryRead(task.FolderPath)!.Probe);
    }

    [Fact]
    public void Cause_breaker_preserves_a_corrupt_store_and_never_overwrites_an_unreadable_one()
    {
        var storePath = Path.Combine(_workspace, CauseBreakerService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
        File.WriteAllText(storePath, "{ not json");
        using (var factory = BuildFactory())
        {
            Assert.Empty(factory.Services.GetRequiredService<CauseBreakerService>().List());
            var quarantined = Assert.Single(Directory.GetFiles(
                Path.GetDirectoryName(storePath)!, Path.GetFileName(storePath) + ".corrupt-*"));
            Assert.Equal("{ not json", File.ReadAllText(quarantined));
        }

        File.WriteAllText(storePath, """[{"fingerprint":"fp-open","state":"open"}]""");
        using (var factory = BuildFactory())
        {
            var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
            using (new FileStream(storePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<InvalidOperationException>(() => breaker.Sweep());
            }
            Assert.Equal("fp-open", Assert.Single(breaker.List(openOnly: true)).Fingerprint);
        }
    }

    [Theory]
    [InlineData("withdrawn-review-model", 59, 12)]
    [InlineData("repeated-preparation-failure", 411, 411)]
    public void Cause_breaker_E1_window_replay_creates_one_real_cause_card(
        string windowName, int historicalAttempts, int extractedAttempts)
    {
        SeedTask(TaskStates.AutoReview, TaskKey, "Repeated review infrastructure failure", "Build and verify.");
        using var factory = BuildFactory();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var breaker = factory.Services.GetRequiredService<CauseBreakerService>();
        var task = scanner.FindJob(TaskKey, _watchPath)!;
        using var replay = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "cause-breaker", "e1-attempts.json")));
        var window = replay.RootElement.GetProperty("windows").EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == windowName);
        Assert.Equal(historicalAttempts, window.GetProperty("historicalAttemptCount").GetInt32());
        var observations = window.GetProperty("observations").EnumerateArray().ToArray();
        Assert.Equal(extractedAttempts, observations.Length);
        var attempts = 0;

        foreach (var observation in observations)
        {
            if (observation.GetProperty("outcome").GetString() != "infrastructureFailure") continue;
            var failureClass = observation.GetProperty("failureClassification").GetString()!;
            var text = observation.GetProperty("terminalReason").GetString()!;
            var exitCode = observation.GetProperty("exitCode").GetInt32();
            var fingerprint = CauseFingerprintPolicy.Compute("ReviewInfra", failureClass, text, exitCode,
                observation.GetProperty("toolchain").GetString());
            var evidencePath = observation.GetProperty("evidencePath").GetString()!;
            var evidence = new FailureCommandEvidence(failureClass, "ReviewInfra", exitCode,
                StderrTail: text, EvidencePointers: [evidencePath]);
            var outcome = breaker.Observe(task, TaskKey,
                observation.GetProperty("attemptId").GetString()!, fingerprint, evidence, text);
            attempts++;
            if (outcome.Decision.Action == CauseBreakerAction.Open) break;
        }

        Assert.Equal(3, attempts);
        var opened = Assert.Single(breaker.List(openOnly: true));
        Assert.Equal(3, opened.Observations.Count);
        Assert.NotNull(CauseWaitMarker.TryRead(task.FolderPath));
        Assert.Single(scanner.ScanAllAutomationJobs(), card =>
            card.Title.StartsWith("Intervention:", StringComparison.Ordinal));
    }
}
