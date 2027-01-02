using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentRunner;
using AgentRunner.WorkContainers;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class RemoteReviewExecutorTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _reviewRoot = Path.Combine(
        Path.GetTempPath(),
        "remote-review-executor-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Source_cache_failure_reports_source_unavailable_with_path()
    {
        if (OperatingSystem.IsWindows()) return;
        var priorXdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", "relative-cache");
            var handler = new InterruptedArtifactHandler();
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
            var options = Options();
            using var client = new TaskServerClient(http, options.RunnerId,
                usesDurableTaskServer: true, options: options);
            var claim = Claim();
            claim = claim with { Subject = claim.Subject! with
            {
                RepositoryUrl = "https://github.com/example/repository.git",
                SourceBundleArtifactId = null,
                SourceBundleSha256 = null,
            } };
            var state = new ReviewStateStore(options.StateDir);

            var exitCode = await new RemoteReviewExecutor(options, client, state, _ => { })
                .RunClaimedAsync(claim, CancellationToken.None);

            Assert.Equal(3, exitCode);
            var report = Assert.Single(handler.Reports);
            Assert.Equal("ReviewInfra", report.Outcome);
            Assert.Equal("SourceUnavailable", report.FailureClassification);
            Assert.Contains("relative-cache", report.Summary, StringComparison.Ordinal);
            Assert.Contains("repository", report.Summary, StringComparison.Ordinal);
            Assert.Empty(state.LoadAll());
        }
        finally { Environment.SetEnvironmentVariable("XDG_CACHE_HOME", priorXdg); }
    }

    [Fact]
    public async Task Disk_full_preparation_reports_the_disk_cause()
    {
        var handler = new InterruptedArtifactHandler { DiskFull = true };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(http, options.RunnerId, usesDurableTaskServer: true, options: options);
        var state = new ReviewStateStore(options.StateDir);
        Assert.Equal(3, await new RemoteReviewExecutor(options, client, state, _ => { })
            .RunClaimedAsync(Claim(), CancellationToken.None));
        var report = Assert.Single(handler.Reports);
        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal("DiskFull", report.FailureClassification);
    }

    [Fact]
    public async Task Graceful_shutdown_during_preparation_hands_the_attempt_to_the_replacement()
    {
        // AGT-3647: a daemon stop is not a lost review. The slot stays for the
        // replacement daemon, which prepares again under the same lease.
        var handler = new InterruptedArtifactHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(
            http,
            options.RunnerId,
            usesDurableTaskServer: true,
            options: options);
        var logs = new List<string>();
        using var shutdown = new CancellationTokenSource();
        var state = new ReviewStateStore(options.StateDir);
        var execution = new RemoteReviewExecutor(options, client, state, logs.Add)
            .RunClaimedAsync(Claim(), shutdown.Token);

        await handler.ArtifactRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await shutdown.CancelAsync();

        Assert.Equal(0, await execution.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(handler.Reports);
        Assert.Empty(handler.Cleanups);
        var slot = Assert.Single(state.LoadAll());
        Assert.Equal("handed-off", slot.Phase);
        Assert.Null(slot.ProcessId);
        Assert.False(DurableReviewProcess.MayHaveLaunched(slot));
        Assert.True(DurableReviewProcess.CanRelaunch(slot));
        Assert.Contains(logs, line => line.Contains("review daemon handoff", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("ExecutorRestarted", StringComparison.Ordinal));
    }

    [Fact]
    public void Relaunch_budget_ends_at_its_maximum_and_never_follows_a_settled_result()
    {
        var options = Options();
        var state = new ReviewStateStore(options.StateDir);
        var slot = state.Create(Claim(), Path.Combine(_reviewRoot, "repository"));

        Assert.True(DurableReviewProcess.CanRelaunch(slot));
        Assert.True(DurableReviewProcess.CanRelaunch(
            slot with { WorkerRelaunches = DurableReviewProcess.MaximumWorkerRelaunches - 1 }));
        Assert.False(DurableReviewProcess.CanRelaunch(
            slot with { WorkerRelaunches = DurableReviewProcess.MaximumWorkerRelaunches }));
        Assert.False(DurableReviewProcess.CanRelaunch(slot with { TerminalClassification = "ReviewInfra" }));
        Assert.False(DurableReviewProcess.CanRelaunch(slot with { ReportPendingSinceUtc = new DateTime(2026, 11, 9, 18, 6, 0, DateTimeKind.Utc) }));
        File.WriteAllText(Path.Combine(slot.WorkerDirectory, "review-result.json"), "{}");
        Assert.False(DurableReviewProcess.CanRelaunch(slot));
    }

    public void Dispose()
    {
        try { Directory.Delete(_reviewRoot, recursive: true); }
        catch { /* best effort */ }
    }

    [Fact]
    public async Task Atomic_worker_state_write_is_cleanly_abandoned_after_cleanup_removes_directory()
    {
        var stateDirectory = Path.Combine(_reviewRoot, "removed-attempt-state");
        Directory.CreateDirectory(stateDirectory);
        var target = Path.Combine(stateDirectory, "review-result.json");
        Directory.Delete(stateDirectory, recursive: true);

        var written = await DurableReviewProcess.WriteAtomicAsync(target, "{}");

        Assert.False(written);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task Reattach_with_durable_result_reports_it_without_starting_a_worker(bool container, bool missing, bool superseded)
    {
        var handler = new InterruptedArtifactHandler { ConfirmRenewal = true, NewAuthorityEpoch = superseded };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(
            http,
            options.RunnerId,
            usesDurableTaskServer: true,
            options: options);
        var logs = new List<string>();
        var state = new ReviewStateStore(options.StateDir);
        var workspacePath = Path.Combine(_reviewRoot, "review-attempt-1-f17", "repository");
        var claim = Claim();
        var clock = new FakeTimeProvider(claim.Lease!.AcquiredAt);
        var slot = state.Create(claim, workspacePath);
        var activity = new ReviewCodexActivity(slot.WorkerDirectory, logs.Add);
        Assert.Null(ReviewCodexActivity.Read(slot.WorkerDirectory).Steps);
        File.WriteAllText(Path.Combine(slot.WorkerDirectory, "review-codex-steps"), "2");
        var legacy = ReviewCodexActivity.Read(slot.WorkerDirectory);
        Assert.Equal(2, legacy.Steps);
        Assert.Null(legacy.Waiting);
        activity.Start();
        Assert.Equal((0, 0), ReviewCodexActivity.Read(slot.WorkerDirectory));
        using var first = activity.Enter();
        using (var second = activity.Enter())
        {
            Assert.Equal((2, 2), ReviewCodexActivity.Read(slot.WorkerDirectory));
            second.Admitted();
            Assert.Equal((2, 1), ReviewCodexActivity.Read(slot.WorkerDirectory));
        }
        var result = new DetachedReviewResult(
            new ReviewExecutionEvidence(
                "Pass",
                new ReviewWorkspaceProofDto(
                    "example/repository", new string('a', 40), new string('a', 40), "main",
                    false, false, new string('b', 64), "review-attempt-1-f17"),
                [], [], []), null, null, DateTime.UtcNow);
        var spool = WorkContainerResultSpool.For(slot);
        if (container)
        {
            await using var held = await spool.LockAsync(default);
            var input = new WorkContainerResultSpool.Intent(WorkResultOwner.From(slot), slot.Claim.Subject!.ExpectedResultSha,
                "image", null, "example", 10001, new(2, 1L << 30, 32), null);
            if (missing)
                spool.RecordMissing(input, 137);
            else
            {
                var payload = new WorkResultPayload(input.InputSha, null, null, null, result, []);
                spool.Store(input, 0, JsonSerializer.Serialize(payload, WorkResultPayload.Json));
            }
        }
        else
            await File.WriteAllTextAsync(Path.Combine(slot.WorkerDirectory, "review-result.json"),
                JsonSerializer.Serialize(result, Json));

        var exitCode = await new RemoteReviewExecutor(options, client, state, logs.Add, clock)
            .ReattachAsync(slot, CancellationToken.None);

        if (superseded)
        {
            Assert.Equal(3, exitCode);
            Assert.Empty(handler.Reports);
            Assert.Empty(handler.Cleanups);
            Assert.True(spool.IsExported);
            Assert.Single(handler.Renewals);
            return;
        }
        var renewal = Assert.Single(handler.Renewals);
        Assert.Equal(1, renewal.CodexSteps);
        Assert.Equal(1, renewal.CodexWaitingSteps);
        Assert.Equal(3, exitCode); // The fixture acknowledges every report as ReviewInfra.
        var report = Assert.Single(handler.Reports);
        Assert.Equal(missing ? "ReviewInfra" : "Pass", report.Outcome);
        Assert.Equal(missing ? "ExecutorRestarted" : null, report.FailureClassification);
        Assert.DoesNotContain(logs, line => line.Contains(
            "detached review worker started",
            StringComparison.Ordinal));
        Assert.Empty(state.LoadAll());
        Assert.Equal(container, spool.IsAcknowledged);
        Assert.False(spool.IsExported);
        Assert.False(spool.IsMissing);

    }

    /// <summary>
    /// Scenario test for AGT-2750: a replacement daemon re-adopts a persisted
    /// review slot whose worker survived a <c>PrivateTmp=true</c> restart but
    /// lost its <c>/tmp</c> mount. <see cref="DetachedWorkerTmpMountGuard"/>
    /// (exercised here with the exact captured mountinfo shape) is what
    /// <see cref="DurableReviewProcess.VerifyLive"/> would report as the
    /// not-live reason; this proves the existing non-adoptable settlement path
    /// turns that straight into a fenced <c>ReviewInfra</c>/<c>ExecutorRestarted</c>
    /// report the moment the daemon reconciles the slot, instead of a live
    /// worker being left to run to a doomed conclusion and getting graded as a
    /// product failure an hour later.
    /// </summary>
    [Fact]
    public async Task Torn_down_tmp_mount_settles_immediately_as_review_infra()
    {
        var mountInfo = new[]
        {
            "656 654 0:59 " +
            "/tmp/systemd-private-dedae28ed8ee49ab9d9a88405a36b280-agent-runner-review.service-WhdhIS/tmp//deleted " +
            "/tmp rw,nosuid,nodev shared:326 - tmpfs tmpfs rw,size=1048576k",
        };
        Assert.True(DetachedWorkerTmpMountGuard.TmpMountWasTornDown(mountInfo, out var reason));

        var handler = new InterruptedArtifactHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(
            http,
            options.RunnerId,
            usesDurableTaskServer: true,
            options: options);
        var logs = new List<string>();
        var state = new ReviewStateStore(options.StateDir);
        var workspacePath = Path.Combine(_reviewRoot, "review-attempt-1-f17", "repository");
        var slot = state.Create(Claim(), workspacePath) with { Phase = "running" };
        state.Save(slot);

        var exitCode = await new RemoteReviewExecutor(options, client, state, logs.Add)
            .ReportNonAdoptableAsync(slot, reason, CancellationToken.None);

        Assert.Equal(3, exitCode); // The fixture acknowledges every report as ReviewInfra.
        var report = Assert.Single(handler.Reports);
        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal("ExecutorRestarted", report.FailureClassification);
        Assert.Contains("deleted", report.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("NewTestFailures", report.Summary, StringComparison.Ordinal);
        Assert.Empty(state.LoadAll());
    }

    [Fact]
    public async Task Report_submission_retries_transient_failures_with_the_same_durable_result()
    {
        var handler = new ReportSequenceHandler(transientFailures: 2);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(
            http,
            options.RunnerId,
            usesDurableTaskServer: true,
            options: options);
        var logs = new List<string>();
        var state = new ReviewStateStore(options.StateDir);
        var slot = await CreateCompletedSlotAsync(state);
        var executor = new RemoteReviewExecutor(options, client, state, logs.Add)
        {
            ReportRetryDelayOverride = _ => TimeSpan.Zero,
        };

        var exitCode = await executor.ReattachAsync(slot, CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(3, handler.ReportAttempts);
        Assert.Equal(1, handler.CleanupAttempts);
        Assert.Equal(2, logs.Count(line => line.Contains("review-report-pending", StringComparison.Ordinal)));
        Assert.Contains(logs, line => line.Contains("submissionAttempts=3", StringComparison.Ordinal));
        Assert.Empty(state.LoadAll());
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, 1)]
    [InlineData(HttpStatusCode.BadGateway, 3)]
    public async Task Size_rejection_or_repeated_bad_gateway_resends_reduced_report_with_verdict(
        HttpStatusCode failure, int failures)
    {
        var handler = new ReducedReportHandler(failure, failures);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(http, options.RunnerId,
            usesDurableTaskServer: true, options: options);
        var state = new ReviewStateStore(options.StateDir);
        var slot = await CreateCompletedSlotAsync(state);
        slot = slot with { ProcessId = 987654 };
        WorkerProcessAccounting.Save(slot.WorkerDirectory, slot.ProcessId.Value, new(WorkerAttachment.Unavailable,
            new WorkerResourceUsage(12.5, -1, MemoryPeakBytes: 123456, Method: "process-tree")));
        await SeedProductFailureResultAsync(slot);
        var executor = new RemoteReviewExecutor(options, client, state, _ => { })
        {
            ReportRetryDelayOverride = _ => TimeSpan.Zero,
        };

        await executor.ReattachAsync(slot, CancellationToken.None);

        Assert.Equal(failures + 1, handler.Reports.Count);
        var first = handler.Reports[0];
        var reduced = handler.Reports[^1];
        Assert.All(handler.Reports.Take(failures), report =>
            Assert.NotNull(Assert.Single(report.Artifacts).ContentBase64));
        Assert.Null(Assert.Single(reduced.Artifacts).ContentBase64);
        Assert.True(reduced.ArtifactsReduced);
        Assert.Equal(first.Outcome, reduced.Outcome);
        Assert.Equal(first.FailureClassification, reduced.FailureClassification);
        Assert.Equal(first.Verdicts, reduced.Verdicts);
        Assert.Equal(first.IdempotencyKey, reduced.IdempotencyKey);
        Assert.Equal(new WorkerResourceMeasurement(12.5, 123456, "process-tree"), first.WorkerResources);
        Assert.Equal(first.WorkerResources, reduced.WorkerResources);
        Assert.Equal(first.WorkerResources, JsonSerializer.Deserialize<ReviewReportRequest>(
            JsonSerializer.Serialize(first, Json), Json)!.WorkerResources);
        Assert.Equal(1, handler.CleanupAttempts);
        Assert.Empty(state.LoadAll());
    }

    [Fact]
    public async Task Second_size_rejection_ends_after_one_reduced_resend()
    {
        var handler = new ReducedReportHandler(HttpStatusCode.RequestEntityTooLarge, failures: 2);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(http, options.RunnerId,
            usesDurableTaskServer: true, options: options);
        var state = new ReviewStateStore(options.StateDir);
        var slot = await CreateCompletedSlotAsync(state);

        var exitCode = await new RemoteReviewExecutor(options, client, state, _ => { })
            .ReattachAsync(slot, CancellationToken.None);

        Assert.Equal(3, exitCode);
        Assert.Equal(3, handler.Reports.Count);
        AssertSettlement(handler.Reports[^1], "ReportRejected", "status=413");
        Assert.Equal(1, handler.CleanupAttempts);
        Assert.Empty(state.LoadAll());
    }

    [Fact]
    public async Task A_report_refused_for_good_is_settled_with_a_short_report_rejected_report()
    {
        var handler = new ReducedReportHandler(HttpStatusCode.UnprocessableEntity, failures: 1);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(http, options.RunnerId,
            usesDurableTaskServer: true, options: options);
        var state = new ReviewStateStore(options.StateDir);
        var slot = await CreateCompletedSlotAsync(state);
        var logs = new List<string>();

        var exitCode = await new RemoteReviewExecutor(options, client, state, logs.Add)
            .ReattachAsync(slot, CancellationToken.None);

        Assert.Equal(3, exitCode);
        Assert.Equal(2, handler.Reports.Count);
        var settlement = AssertSettlement(handler.Reports[1], "ReportRejected", "status=422");
        Assert.Equal(handler.Reports[0].Fence, settlement.Fence);
        Assert.Equal(handler.Reports[0].LeaseId, settlement.LeaseId);
        Assert.Equal(1, handler.CleanupAttempts);
        Assert.Contains(logs, line => line.Contains("review-report-settled", StringComparison.Ordinal)
            && line.Contains("classification=ReportRejected", StringComparison.Ordinal));
        Assert.Empty(state.LoadAll());
    }

    [Fact]
    public async Task A_refused_settlement_report_still_ends_the_attempt_locally()
    {
        var handler = new ReducedReportHandler(HttpStatusCode.UnprocessableEntity, failures: 2);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(http, options.RunnerId,
            usesDurableTaskServer: true, options: options);
        var state = new ReviewStateStore(options.StateDir);
        var slot = await CreateCompletedSlotAsync(state);
        var logs = new List<string>();

        var exitCode = await new RemoteReviewExecutor(options, client, state, logs.Add)
            .ReattachAsync(slot, CancellationToken.None);

        Assert.Equal(3, exitCode);
        Assert.Equal(2, handler.Reports.Count);
        AssertSettlement(handler.Reports[1], "ReportRejected", "status=422");
        Assert.Equal(0, handler.CleanupAttempts);
        Assert.Contains(logs, line => line.Contains("review-report-settlement-failed", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("review-report-terminal", StringComparison.Ordinal)
            && line.Contains("settled=false", StringComparison.Ordinal));
        Assert.Empty(state.LoadAll());
    }

    [Fact]
    public async Task A_settlement_report_survives_a_transient_server_failure()
    {
        var handler = new ReducedReportHandler(HttpStatusCode.UnprocessableEntity, 1,
            [HttpStatusCode.ServiceUnavailable]);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(http, options.RunnerId,
            usesDurableTaskServer: true, options: options);
        var state = new ReviewStateStore(options.StateDir);
        var slot = await CreateCompletedSlotAsync(state);
        var executor = new RemoteReviewExecutor(options, client, state, _ => { })
        {
            ReportRetryDelayOverride = _ => TimeSpan.Zero,
        };

        Assert.Equal(3, await executor.ReattachAsync(slot, CancellationToken.None));

        Assert.Equal(3, handler.Reports.Count);
        Assert.Equal(handler.Reports[1].IdempotencyKey,
            AssertSettlement(handler.Reports[2], "ReportRejected", "status=422").IdempotencyKey);
        Assert.Equal(1, handler.CleanupAttempts);
        Assert.Empty(state.LoadAll());
    }

    private static ReviewReportRequest AssertSettlement(
        ReviewReportRequest report, string classification, string status)
    {
        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal(classification, report.FailureClassification);
        Assert.StartsWith("review-report-settlement:", report.IdempotencyKey, StringComparison.Ordinal);
        Assert.Contains(status, report.Summary, StringComparison.Ordinal);
        Assert.Empty(report.Commands);
        Assert.Empty(report.Artifacts);
        Assert.Empty(report.Verdicts);
        return report;
    }

    [Fact]
    public async Task Reduced_report_survives_bad_gateway_unavailable_and_timeout_before_acceptance()
    {
        var handler = new ReducedReportHandler(HttpStatusCode.RequestEntityTooLarge, 1,
            [HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable, null]);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(http, options.RunnerId,
            usesDurableTaskServer: true, options: options);
        var state = new ReviewStateStore(options.StateDir);
        var slot = await CreateCompletedSlotAsync(state);
        await SeedProductFailureResultAsync(slot);
        var executor = new RemoteReviewExecutor(options, client, state, _ => { })
        {
            ReportRetryDelayOverride = _ => TimeSpan.Zero,
        };

        var exitCode = await executor.ReattachAsync(slot, CancellationToken.None);

        Assert.Equal(3, exitCode);
        Assert.Equal(5, handler.Reports.Count);
        var reduced = handler.Reports[1];
        Assert.True(reduced.ArtifactsReduced);
        Assert.All(handler.Reports.Skip(2), report => Assert.Equal(
            JsonSerializer.Serialize(reduced, Json),
            JsonSerializer.Serialize(report, Json)));
        Assert.Equal(handler.Reports[0].Outcome, reduced.Outcome);
        Assert.Equal(handler.Reports[0].FailureClassification, reduced.FailureClassification);
        Assert.Equal(handler.Reports[0].Verdicts, reduced.Verdicts);
        Assert.Equal("NewTestFailures", reduced.FailureClassification);
        Assert.Single(reduced.Verdicts);
        Assert.Equal(1, handler.CleanupAttempts);
        Assert.Empty(state.LoadAll());
    }

    [Fact]
    public async Task Reduced_report_stops_after_bounded_transient_failures()
    {
        var failures = Enumerable.Repeat<HttpStatusCode?>(
            HttpStatusCode.BadGateway,
            ReviewReportSubmissionPolicy.MaxReducedReportTransientFailures).ToArray();
        var handler = new ReducedReportHandler(HttpStatusCode.RequestEntityTooLarge, 1, failures);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(http, options.RunnerId,
            usesDurableTaskServer: true, options: options);
        var state = new ReviewStateStore(options.StateDir);
        var slot = await CreateCompletedSlotAsync(state);
        var logs = new List<string>();
        var executor = new RemoteReviewExecutor(options, client, state, logs.Add)
        {
            ReportRetryDelayOverride = _ => TimeSpan.Zero,
        };

        var exitCode = await executor.ReattachAsync(slot, CancellationToken.None);

        Assert.Equal(3, exitCode);
        Assert.Equal(2 + ReviewReportSubmissionPolicy.MaxReducedReportTransientFailures,
            handler.Reports.Count);
        Assert.All(handler.Reports.Skip(1).Take(ReviewReportSubmissionPolicy.MaxReducedReportTransientFailures),
            report => Assert.True(report.ArtifactsReduced));
        AssertSettlement(handler.Reports[^1], "ReportDeliveryExhausted", "status=502");
        Assert.Equal(1, handler.CleanupAttempts);
        Assert.Contains(logs, line => line.Contains(
            "classification=ReportDeliveryExhausted", StringComparison.Ordinal));
        Assert.Empty(state.LoadAll());
    }

    [Theory]
    [InlineData("ProductFailure", null, 2)]
    [InlineData("ReviewInfra", "ReviewReportOversize", 3)]
    public async Task Terminal_report_acknowledgement_deletes_the_cleaned_slot_record(
        string outcome, string? classification, int expectedExitCode)
    {
        var handler = new ReportSequenceHandler(reportOutcome: outcome, reportClassification: classification);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(
            http,
            options.RunnerId,
            usesDurableTaskServer: true,
            options: options);
        var logs = new List<string>();
        var state = new ReviewStateStore(options.StateDir);
        var slot = await CreateCompletedSlotAsync(state);

        var exitCode = await new RemoteReviewExecutor(options, client, state, logs.Add)
            .ReattachAsync(slot, CancellationToken.None);

        Assert.Equal(expectedExitCode, exitCode);
        Assert.Equal(1, handler.ReportAttempts);
        Assert.Equal(1, handler.CleanupAttempts);
        Assert.Empty(state.LoadAll());
        Assert.Contains(logs, line =>
            line.Contains("review slot state deleted", StringComparison.Ordinal)
            && line.Contains($"terminalOutcome={outcome}", StringComparison.Ordinal));
    }

    /// <summary>
    /// AGT-2864: deleting the settled slot record is the daemon's
    /// acknowledgement that an attempt is finished. The heartbeat keeps
    /// renewing until the executor returns, so a renewal the Task Server has
    /// already answered can persist that answer after the record was reaped -
    /// on a loaded host purely because the continuation waited for a thread.
    /// The late save must not write the record back: a resurrected slot names a
    /// reported fence and an attempt that no longer exists, and the next daemon
    /// generation would adopt it and re-report work that is already graded.
    /// </summary>
    [Fact]
    public async Task Renewal_persisted_after_terminal_cleanup_leaves_the_slot_reaped()
    {
        var handler = new BlockingCleanupHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options(heartbeatSeconds: 1);
        using var client = new TaskServerClient(
            http,
            options.RunnerId,
            usesDurableTaskServer: true,
            options: options);
        var state = new ReviewStateStore(options.StateDir);
        var slot = await CreateCompletedSlotAsync(state);
        var renewalParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slotReaped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logs = new List<string>();
        var executor = new RemoteReviewExecutor(
            options,
            client,
            state,
            line =>
            {
                lock (logs) logs.Add(line);
                if (line.Contains("review slot state deleted", StringComparison.Ordinal))
                    slotReaped.TrySetResult();
            })
        {
            // Adoption and any renewal before the terminal phase persist
            // straight through; the heartbeat renewal that overlaps cleanup is
            // held until the record is reaped, which is the interleaving the
            // promotion gate hit by chance.
            BeforeAuthorityPersistOverride = async () =>
            {
                if (!handler.CleanupStarted.Task.IsCompleted) return;
                renewalParked.TrySetResult();
                await slotReaped.Task;
            },
        };

        var execution = executor.ReattachAsync(slot, CancellationToken.None);
        await handler.CleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await renewalParked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        handler.ReleaseCleanup.TrySetResult();

        Assert.Equal(0, await execution.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(slotReaped.Task.IsCompletedSuccessfully);
        Assert.True(handler.Renewals >= 2, $"expected a heartbeat renewal, saw {handler.Renewals}");
        Assert.Empty(state.LoadAll());
        Assert.Contains(logs, line =>
            line.Contains("review slot state deleted", StringComparison.Ordinal)
            && line.Contains("terminalOutcome=Pass", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "task-not-found", "TaskNotFound")]
    [InlineData(HttpStatusCode.NotFound, "not-found", "TaskNotFound")]
    [InlineData(HttpStatusCode.Conflict, "Superseded", "Superseded")]
    public async Task Permanent_report_rejection_is_classified_and_reaps_the_orphaned_slot(
        HttpStatusCode status,
        string errorCode,
        string classification)
    {
        var handler = new ReportSequenceHandler(terminalStatus: status, terminalCode: errorCode);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        var options = Options();
        using var client = new TaskServerClient(
            http,
            options.RunnerId,
            usesDurableTaskServer: true,
            options: options);
        var logs = new List<string>();
        var state = new ReviewStateStore(options.StateDir);
        var slot = await CreateCompletedSlotAsync(state);

        var exitCode = await new RemoteReviewExecutor(options, client, state, logs.Add)
            .ReattachAsync(slot, CancellationToken.None);

        Assert.Equal(3, exitCode);
        Assert.Equal(1, handler.ReportAttempts);
        Assert.Equal(0, handler.CleanupAttempts);
        Assert.Contains(logs, line =>
            line.Contains("review-report-terminal", StringComparison.Ordinal)
            && line.Contains($"classification={classification}", StringComparison.Ordinal)
            && line.Contains("cleanup=removed", StringComparison.Ordinal));
        Assert.Empty(state.LoadAll());
        Assert.False(Directory.Exists(Path.GetDirectoryName(slot.WorkspacePath)));
    }

    [Fact]
    public async Task Slot_hygiene_counts_report_pending_age_without_refreshing_its_start_time()
    {
        var options = Options();
        var state = new ReviewStateStore(options.StateDir);
        var slot = await CreateCompletedSlotAsync(state);
        var now = new DateTime(2026, 8, 10, 12, 0, 0, DateTimeKind.Utc);
        state.Save(slot with
        {
            Phase = "report-pending",
            ReportPendingSinceUtc = now.AddMinutes(-90),
            ReportSubmissionAttempts = 4,
        });

        var snapshot = state.GetHygieneSnapshot(now);

        Assert.Equal(1, snapshot.Total);
        Assert.Equal(1, snapshot.ReportPending);
        Assert.Equal(TimeSpan.FromMinutes(90), snapshot.OldestReportPendingAge);
        Assert.Equal(0, snapshot.TerminalCleanupPending);
    }

    [Fact]
    public async Task Slot_hygiene_loads_legacy_state_and_uses_updated_time_as_age_fallback()
    {
        var options = Options();
        var state = new ReviewStateStore(options.StateDir);
        var slot = state.Create(Claim(), Path.Combine(_reviewRoot, "legacy", "repository"));
        var legacyUpdatedAt = new DateTime(2026, 8, 10, 10, 30, 0, DateTimeKind.Utc);
        var statePath = Path.Combine(state.Root, "attempt-1.review-slot.json");
        var legacy = JsonSerializer.SerializeToNode(slot with { Phase = "report-pending" }, Json)!
            .AsObject();
        legacy["updatedAtUtc"] = legacyUpdatedAt;
        foreach (var field in new[]
                 {
                     "createdAtUtc",
                     "reportPendingSinceUtc",
                     "reportSubmissionAttempts",
                     "lastReportSubmissionAtUtc",
                     "lastReportStatusCode",
                     "lastReportErrorCode",
                     "lastReportError",
                     "terminalClassification",
                 })
        {
            legacy.Remove(field);
        }
        await File.WriteAllTextAsync(statePath, legacy.ToJsonString(Json));

        var loaded = Assert.Single(state.LoadAll());
        var snapshot = state.GetHygieneSnapshot(legacyUpdatedAt.AddMinutes(90));

        Assert.Null(loaded.CreatedAtUtc);
        Assert.Null(loaded.ReportPendingSinceUtc);
        Assert.Equal(0, loaded.ReportSubmissionAttempts);
        Assert.Equal(1, snapshot.ReportPending);
        Assert.Equal(TimeSpan.FromMinutes(90), snapshot.OldestReportPendingAge);
    }

    private async Task<PersistedReviewSlot> CreateCompletedSlotAsync(ReviewStateStore state)
    {
        var workspacePath = Path.Combine(_reviewRoot, "review-attempt-1-f17", "repository");
        Directory.CreateDirectory(workspacePath);
        var slot = state.Create(Claim(), workspacePath);
        await File.WriteAllTextAsync(
            Path.Combine(slot.WorkerDirectory, "review-result.json"),
            JsonSerializer.Serialize(
                new DetachedReviewResult(
                    new ReviewExecutionEvidence(
                        "Pass",
                        new ReviewWorkspaceProofDto(
                            "example/repository",
                            new string('a', 40),
                            new string('a', 40),
                            "main",
                            false,
                            false,
                            new string('b', 64),
                            "review-attempt-1-f17"),
                        [],
                        [],
                        []),
                    null,
                    null,
                    DateTime.UtcNow),
                Json));
        return slot;
    }

    private RunnerOptions Options(int heartbeatSeconds = 30) => new()
    {
        ServerUrl = "http://task-server",
        RunnerId = "review-runner",
        RunnerName = "review-runner",
        Hostname = "review-host",
        BackendName = "test",
        Role = "review",
        WorkDir = _reviewRoot,
        ReviewWorkDir = _reviewRoot,
        StateDir = Path.Combine(_reviewRoot, "state"),
        BaseBranch = "main",
        ClaudeCliBin = "test",
        TtlSeconds = 120,
        HeartbeatSeconds = heartbeatSeconds,
    };

    private static ReviewClaimResponse Claim()
    {
        var now = new DateTime(2026, 8, 2, 15, 0, 0, DateTimeKind.Utc);
        var attempt = new ReviewAttemptDto(
            "attempt-1",
            "subject-1",
            "AGT-2471",
            1,
            "leased",
            "review-runner",
            "review-host",
            17,
            now,
            null,
            null,
            null,
            null);
        var subject = new ReviewSubjectDto(
            "subject-1",
            "AGT-2471",
            "run-1",
            "example/repository",
            null,
            new string('a', 40),
            null,
            "bundle",
            new string('b', 64),
            "coding-host",
            "policy-v1",
            new ReviewPlanDto([], []),
            now);
        var lease = new ReviewLeaseDto(
            "lease-1",
            attempt.AttemptId,
            subject.SubjectId,
            "review-runner",
            "instance-1",
            "review-host",
            17,
            now,
            now.AddMinutes(2),
            "active",
            "review-attempt-1-f17",
            25000,
            23);
        return new ReviewClaimResponse("claimed", attempt, subject, lease);
    }

    private sealed class InterruptedArtifactHandler : HttpMessageHandler
    {
        public bool DiskFull { get; init; }
        public bool ConfirmRenewal { get; init; }
        public bool NewAuthorityEpoch { get; init; }
        public List<ReviewLeaseRenewRequest> Renewals { get; } = [];
        public TaskCompletionSource ArtifactRequested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<ReviewReportRequest> Reports { get; } = [];
        public List<ReviewCleanupRequest> Cleanups { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (ConfirmRenewal && path.EndsWith("/lease/renew", StringComparison.Ordinal))
            {
                var renew = await ReadAsync<ReviewLeaseRenewRequest>(request);
                Renewals.Add(renew);
                var lease = Claim().Lease!;
                return JsonResponse(lease with
                {
                    ExpiresAt = lease.ExpiresAt.AddMinutes(2),
                    AuthorityEpoch = NewAuthorityEpoch ? lease.AuthorityEpoch + 1 : lease.AuthorityEpoch,
                });
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/artifacts/bundle/content", StringComparison.Ordinal))
            {
                if (DiskFull) throw new IOException("No space left on device");
                ArtifactRequested.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The cancelled artifact request must not complete.");
            }

            if (path.EndsWith("/report", StringComparison.Ordinal))
            {
                Reports.Add(await ReadAsync<ReviewReportRequest>(request));
                return JsonResponse(new ReviewReportDto(
                    "report-1",
                    "attempt-1",
                    "subject-1",
                    "ReviewInfra",
                    "ExecutorRestarted",
                    "retry required",
                    new string('c', 64),
                    DateTime.UtcNow,
                    true,
                    "4-auto-review"));
            }

            if (path.EndsWith("/cleanup", StringComparison.Ordinal))
            {
                Cleanups.Add(await ReadAsync<ReviewCleanupRequest>(request));
                return JsonResponse(new ReviewCleanupResponse(
                    "cleaned",
                    "attempt-1",
                    DateTime.UtcNow,
                    true));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("unexpected test request"),
            };
        }

        private static async Task<T> ReadAsync<T>(HttpRequestMessage request)
            => JsonSerializer.Deserialize<T>(
                   await request.Content!.ReadAsStringAsync(),
                   Json)
               ?? throw new InvalidDataException($"Request body was not valid {typeof(T).Name} JSON.");

        private static HttpResponseMessage JsonResponse<T>(T value)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(value, Json)),
            };
    }

    /// <summary>
    /// Accepts the terminal report and then holds the cleanup acknowledgement,
    /// which keeps the executor inside its terminal phase long enough for the
    /// heartbeat to renew against the same slot.
    /// </summary>
    private sealed class BlockingCleanupHandler : HttpMessageHandler
    {
        private int _renewals;

        public TaskCompletionSource CleanupStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCleanup { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Renewals => Volatile.Read(ref _renewals);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;

            if (path.EndsWith("/lease/renew", StringComparison.Ordinal))
            {
                var renew = await ReadAsync<ReviewLeaseRenewRequest>(request);
                Interlocked.Increment(ref _renewals);
                return JsonResponse(new ReviewLeaseDto(
                    renew.LeaseId,
                    "attempt-1",
                    "subject-1",
                    renew.ExecutorId,
                    renew.InstanceId,
                    "review-host",
                    renew.Fence,
                    DateTime.UtcNow,
                    DateTime.UtcNow.AddSeconds(renew.RequestedTtlSeconds),
                    "active",
                    "review-attempt-1-f17",
                    25000,
                    23));
            }

            if (path.EndsWith("/report", StringComparison.Ordinal))
            {
                var report = await ReadAsync<ReviewReportRequest>(request);
                return JsonResponse(new ReviewReportDto(
                    "report-1",
                    "attempt-1",
                    "subject-1",
                    report.Outcome,
                    report.FailureClassification,
                    "accepted",
                    new string('c', 64),
                    DateTime.UtcNow,
                    false,
                    "5-human-review"));
            }

            if (path.EndsWith("/cleanup", StringComparison.Ordinal))
            {
                CleanupStarted.TrySetResult();
                await ReleaseCleanup.Task;
                return JsonResponse(new ReviewCleanupResponse(
                    "cleaned",
                    "attempt-1",
                    DateTime.UtcNow,
                    false));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent($"unexpected test request: {path}"),
            };
        }

        private static async Task<T> ReadAsync<T>(HttpRequestMessage request)
            => JsonSerializer.Deserialize<T>(
                   await request.Content!.ReadAsStringAsync(),
                   Json)
               ?? throw new InvalidDataException($"Request body was not valid {typeof(T).Name} JSON.");

        private static HttpResponseMessage JsonResponse<T>(T value)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(value, Json)),
            };
    }

    private sealed class ReportSequenceHandler(
        int transientFailures = 0,
        HttpStatusCode? terminalStatus = null,
        string? terminalCode = null,
        string reportOutcome = "Pass",
        string? reportClassification = null) : HttpMessageHandler
    {
        public int ReportAttempts { get; private set; }
        public int CleanupAttempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/lease/renew", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(Claim().Lease!));
            if (path.EndsWith("/report", StringComparison.Ordinal))
            {
                ReportAttempts++;
                if (terminalStatus is { } rejected)
                    return Task.FromResult(ApiError(rejected, terminalCode ?? "rejected"));
                if (ReportAttempts <= transientFailures)
                    return Task.FromResult(ApiError(HttpStatusCode.ServiceUnavailable, "temporary-overload"));
                return Task.FromResult(JsonResponse(new ReviewReportDto(
                    "report-1",
                    "attempt-1",
                    "subject-1",
                    reportOutcome,
                    reportClassification,
                    "review passed",
                    new string('c', 64),
                    DateTime.UtcNow,
                    false,
                    "5-human-review")));
            }

            if (path.EndsWith("/cleanup", StringComparison.Ordinal))
            {
                CleanupAttempts++;
                return Task.FromResult(JsonResponse(new ReviewCleanupResponse(
                    "cleaned",
                    "attempt-1",
                    DateTime.UtcNow,
                    false)));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage ApiError(HttpStatusCode status, string code)
            => new(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    code,
                    message = "synthetic report failure",
                    detail = (string?)null,
                }, Json)),
            };

        private static HttpResponseMessage JsonResponse<T>(T value)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(value, Json)),
            };
    }

    private static async Task SeedProductFailureResultAsync(PersistedReviewSlot slot)
    {
        var resultPath = Path.Combine(slot.WorkerDirectory, "review-result.json");
        var result = JsonSerializer.Deserialize<DetachedReviewResult>(
            await File.ReadAllTextAsync(resultPath), Json)!;
        var log = Encoding.UTF8.GetBytes("review failure evidence");
        var artifact = new ReviewArtifactEvidenceDto("candidate.verify-3.stdout.log", "text/plain",
            Convert.ToHexString(SHA256.HashData(log)).ToLowerInvariant(), log.Length,
            Convert.ToBase64String(log));
        var verdict = new ReviewVerdictDto("build-tests", "block", "NewTestFailures",
            "One new failure", "command:verify-3", "test failed");
        await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(result with
        {
            Evidence = result.Evidence! with
            {
                Outcome = "ProductFailure",
                Artifacts = [artifact],
                Verdicts = [verdict],
            },
            FailureClassification = "NewTestFailures",
            Summary = "One new failure",
        }, Json));
    }

    private sealed class ReducedReportHandler(
        HttpStatusCode failure,
        int failures,
        IReadOnlyList<HttpStatusCode?>? reducedFailures = null) : HttpMessageHandler
    {
        public List<ReviewReportRequest> Reports { get; } = [];
        public int CleanupAttempts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/lease/renew", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(Claim().Lease!, Json)),
                };
            }
            if (path.EndsWith("/report", StringComparison.Ordinal))
            {
                var report = JsonSerializer.Deserialize<ReviewReportRequest>(
                    await request.Content!.ReadAsStringAsync(cancellationToken), Json)!;
                Reports.Add(report);
                if (Reports.Count <= failures)
                    return new HttpResponseMessage(failure)
                    {
                        Content = new StringContent("{\"code\":\"review-report-too-large\"}"),
                    };
                var reducedFailureIndex = Reports.Count - failures - 1;
                if (reducedFailures is not null && reducedFailureIndex < reducedFailures.Count)
                {
                    var status = reducedFailures[reducedFailureIndex];
                    if (status is null)
                        throw new TaskCanceledException("simulated report timeout");
                    return new HttpResponseMessage(status.Value);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new ReviewReportDto(
                        "report-1", "attempt-1", "subject-1", report.Outcome,
                        report.FailureClassification, report.Summary, new string('c', 64),
                        DateTime.UnixEpoch, false, "5-human-review"), Json)),
                };
            }
            if (path.EndsWith("/cleanup", StringComparison.Ordinal))
            {
                CleanupAttempts++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new ReviewCleanupResponse(
                        "cleaned", "attempt-1", DateTime.UnixEpoch, false), Json)),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
