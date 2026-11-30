using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class HostOrchestratorJournalTests
{
    [Fact]
    public void Accepted_work_queue_and_pending_report_survive_process_reopen()
    {
        using var temp = new JournalDirectory();
        var path = Path.Combine(temp.Path, "journal.json");
        var journal = new HostOrchestratorJournal(path);
        var first = Acceptance("TS-1", "task-1", "permit-1", "run-1", "lease-1", 1);
        var second = Acceptance("TS-2", "task-2", "permit-2", "run-2", "lease-2", 1);
        journal.Enqueue(first);
        journal.Enqueue(second);

        Assert.Equal("TS-1", journal.TryStartNext()!.Task.TaskKey);
        var prepared = journal.PrepareReport(
            "runner-a",
            "host-a",
            "instance-a",
            1,
            [new HostCapabilityDto("git-push", "ready")]);
        Assert.Equal(1, prepared.Sequence);
        Assert.Equal(new HostCapacityDto(1, 1, 1, 1, 0), prepared.Capacity);
        Assert.Equal(["TS-1", "TS-2"], prepared.Work.Select(item => item.TaskKey));
        Assert.Equal(2, prepared.PostProcessing.Count);
        Assert.All(
            prepared.PostProcessing,
            step => Assert.Equal("post-worktree-containment", step.StepId));
        Assert.Null(prepared.Work[0].QueuePosition);
        Assert.Null(prepared.Work[0].ProcessId);
        Assert.Equal(0, prepared.Work[1].QueuePosition);

        var reopened = new HostOrchestratorJournal(path);
        var replay = reopened.PrepareReport(
            "runner-a",
            "host-a",
            "instance-a",
            1,
            [new HostCapabilityDto("changed", "faulted")]);
        Assert.Equal(prepared.Sequence, replay.Sequence);
        Assert.Equal(prepared.ObservedAt, replay.ObservedAt);
        Assert.Equal("git-push", Assert.Single(replay.Capabilities).Kind);
        reopened.AcknowledgeReport(1);
        var withExternalOccupancy = reopened.PrepareReport(
            "runner-a",
            "host-a",
            "instance-a",
            3,
            [],
            occupiedCapacity: 2);
        Assert.Equal(new HostCapacityDto(3, 3, 2, 1, 1), withExternalOccupancy.Capacity);
        reopened.AcknowledgeReport(withExternalOccupancy.Sequence);
        reopened.Complete(first);

        var reopenedAgain = new HostOrchestratorJournal(path);
        Assert.Equal("TS-2", reopenedAgain.TryStartNext()!.Task.TaskKey);
        var next = reopenedAgain.PrepareReport(
            "runner-a",
            "host-a",
            "instance-a",
            1,
            [new HostCapabilityDto("git-push", "ready")]);
        Assert.Equal(3, next.Sequence);
        Assert.Equal(1, next.Capacity.Active);
        Assert.Equal(0, next.Capacity.Queued);
    }

    [Fact]
    public void Replacement_instance_rolls_a_pending_report_forward_without_losing_work()
    {
        using var temp = new JournalDirectory();
        var path = Path.Combine(temp.Path, "journal.json");
        var journal = new HostOrchestratorJournal(path);
        journal.Enqueue(Acceptance("TS-1", "task-1", "permit-1", "run-1", "lease-1", 1));
        var original = journal.PrepareReport(
            "runner-a", "host-a", "instance-a", 1, []);

        var reopened = new HostOrchestratorJournal(path);
        var replacement = reopened.PrepareReport(
            "runner-a", "host-a", "instance-b", 1, []);

        Assert.Equal(original.Sequence + 1, replacement.Sequence);
        Assert.Equal("instance-b", replacement.InstanceId);
        Assert.Equal("TS-1", Assert.Single(replacement.Work).TaskKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_replays_the_same_generation_before_the_slot_handoff(bool slotAlreadySaved)
    {
        using var host = new RecoveryHost();
        var accepted = Acceptance("TS-1", "task-1", "permit-1", "run-1", "lease-1", 7);
        host.Journal.Enqueue(accepted);
        Assert.Equal(accepted, host.Journal.TryStartNext());
        var originalSlot = slotAlreadySaved ? host.CreateSlot(accepted) : null;
        host.Attempts = [new ExecutionAttemptTimelineDto(accepted.Run, null)];
        host.AllowReconciliation = accepted;

        await host.RunUntilExecutionAsync();

        var slot = Assert.Single(host.ExecutionStarts);
        Assert.Equal(accepted.Run.RunId, slot.RunId);
        Assert.Equal(accepted.Run.RunId, slot.AttemptId);
        Assert.Equal(accepted.Lease.Fence, slot.Lease.FencingToken);
        Assert.Equal(accepted.Lease.InstanceId, slot.LeaseInstanceId);
        Assert.True(slot.Lease.ExpiresAt > accepted.Lease.ExpiresAt);
        if (originalSlot is not null)
            Assert.Equal(originalSlot.PreparationCopyId, slot.PreparationCopyId);
        var reconcile = Assert.Single(host.Reconciliations);
        Assert.Equal((accepted.Lease.LeaseId, accepted.Lease.Fence, accepted.Lease.InstanceId),
            (reconcile.LeaseId, reconcile.Fence, reconcile.LeaseInstanceId));
        Assert.Equal(1, host.Reports.First().Capacity.Active);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Startup_retires_the_permit_after_slot_deletion_with_exact_terminal_evidence(bool centralReadAllowed)
    {
        using var host = new RecoveryHost(capacity: 1);
        var completed = Acceptance("TS-1", "task-1", "permit-1", "run-1", "lease-1", 7);
        var next = Acceptance("TS-2", "task-2", "permit-2", "run-2", "lease-2", 3);
        host.Journal.Enqueue(completed);
        host.Journal.Enqueue(next);
        host.Journal.TryStartNext();
        host.WriteLegacyJournal();
        var deletedSlot = host.CreateSlot(completed);
        host.State.Delete(deletedSlot);
        host.Attempts = centralReadAllowed
            ? [new ExecutionAttemptTimelineDto(completed.Run with { Status = "done", FinishedAt = completed.Run.CreatedAt.AddSeconds(1) }, null)]
            : null;
        if (!centralReadAllowed)
        {
            var outbox = DurableRunOutbox.Open(Path.Combine(host.Options.WorkDir, "outbox"),
                new RunOutboxAuthority(completed.Run.RunId, completed.Task.TaskKey, completed.Lease.RunnerId,
                    completed.Lease.InstanceId, completed.Lease.LeaseId, completed.Lease.Fence));
            var entry = outbox.Enqueue("completion", "{}");
            outbox.Acknowledge(entry.Sequence);
            outbox.RecordHandoffState("completed");
        }
        host.AllowReconciliation = next;

        await host.RunUntilExecutionAsync();

        Assert.Equal(next.Run.RunId, Assert.Single(host.ExecutionStarts).RunId);
        Assert.Equal(next.Lease.LeaseId, Assert.Single(host.Reconciliations).LeaseId);
        Assert.Equal([next.PermitId], new HostOrchestratorJournal(host.JournalPath)
            .RecoverAcceptedWork().Select(item => item.PermitId));
        Assert.Contains(host.Reports, report => report.Capacity.Free == 1 && report.Faults.Count == 0);
    }

    [Fact]
    public async Task Acknowledged_release_records_settlement_before_the_slot_is_deleted()
    {
        using var host = new RecoveryHost(capacity: 1);
        var released = Acceptance("TS-1", "task-1", "permit-1", "run-1", "lease-1", 7);
        var next = Acceptance("TS-2", "task-2", "permit-2", "run-2", "lease-2", 3);
        host.Journal.Enqueue(released);
        host.Journal.Enqueue(next);
        host.Journal.TryStartNext();
        var slot = host.CreateSlot(released);
        host.AllowRelease = released;
        using var client = host.CreateClient();
        client.RestoreHostWorkAuthority(released);
        var runner = new RemoteTaskRunner(host.Options, client, _ => { }, host.State, hostJournal: host.Journal);
        Assert.True(await runner.ReleaseDeadAsync(slot, "injected worker loss"));
        Assert.Empty(host.State.LoadAll());
        Assert.Contains(host.Journal.RecoverAcceptedWork(), permit => permit.PermitId == released.PermitId);

        host.AllowReconciliation = next;
        await host.RunUntilExecutionAsync();

        Assert.Equal(next.Run.RunId, Assert.Single(host.ExecutionStarts).RunId);
        Assert.Equal([next.PermitId], new HostOrchestratorJournal(host.JournalPath)
            .RecoverAcceptedWork().Select(item => item.PermitId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Polling_frees_the_capacity_of_an_exact_slot_held_after_startup_release_failure(
        bool releaseAlreadySettled)
    {
        using var host = new RecoveryHost(capacity: 1);
        var accepted = Acceptance("TS-1", "task-1", "permit-1", "run-1", "lease-1", 7);
        host.Journal.Enqueue(accepted);
        host.Journal.TryStartNext();
        var slot = host.CreateSlot(accepted);
        host.Journal.ConfirmSlot(accepted, slot);
        host.AllowRelease = accepted;
        host.RecoverReleaseDuringPolling = true;
        if (releaseAlreadySettled)
        {
            host.Attempts = [new ExecutionAttemptTimelineDto(
                accepted.Run with { Status = "released", FinishedAt = accepted.Run.CreatedAt.AddSeconds(1) }, null)];
        }

        await host.RunUntilFourthReportAsync();

        var reports = host.Reports.ToArray();
        Assert.Equal(1, reports[0].Capacity.Active);
        Assert.Equal(accepted.PermitId, Assert.Single(reports[0].Faults).Scope);
        Assert.Equal(reports[1].Sequence, reports[2].Sequence);
        Assert.Equal(1, reports[2].Capacity.Active);
        Assert.Equal(1, reports[3].Capacity.Free);
        Assert.Empty(reports[3].Faults);
        Assert.Empty(reports[3].Work);
        Assert.Empty(host.State.LoadAll());
        Assert.Empty(new HostOrchestratorJournal(host.JournalPath).RecoverAcceptedWork());
        Assert.Empty(host.ExecutionStarts);
        Assert.Empty(host.Reconciliations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ambiguous_permit_reserves_only_its_own_capacity_and_reports_a_hold(bool conflictingSlot)
    {
        using var host = new RecoveryHost();
        var ambiguous = Acceptance("TS-1", "task-1", "permit-1", "run-1", "lease-1", 7);
        var next = Acceptance("TS-2", "task-2", "permit-2", "run-2", "lease-2", 3);
        host.Journal.Enqueue(ambiguous);
        host.Journal.Enqueue(next);
        host.Journal.TryStartNext();
        host.WriteLegacyJournal();
        if (conflictingSlot)
            host.CreateSlot(Acceptance("TS-1", "task-1", "older-permit", "older-run", "older-lease", 6));
        // Even a terminal observation for the same task and run id cannot
        // settle the permit when its fence differs.
        host.Attempts = [new ExecutionAttemptTimelineDto(
            ambiguous.Run with { Fence = 6, Status = "done", FinishedAt = ambiguous.Run.CreatedAt.AddSeconds(1) }, null)];
        host.AllowReconciliation = next;

        await host.RunUntilExecutionAsync();

        Assert.Equal(next.Run.RunId, Assert.Single(host.ExecutionStarts).RunId);
        Assert.Equal(next.Lease.LeaseId, Assert.Single(host.Reconciliations).LeaseId);
        var report = host.Reports.Last();
        var fault = Assert.Single(report.Faults);
        Assert.Equal("host-permit-recovery-held", fault.Code);
        Assert.Equal(ambiguous.PermitId, fault.Scope);
        Assert.Contains("run=run-1 fence=7", fault.Message);
        Assert.Equal(new HostCapacityDto(2, 2, 1, 1, 1), report.Capacity);
        Assert.Contains(new HostOrchestratorJournal(host.JournalPath).RecoverAcceptedWork(),
            item => item.PermitId == ambiguous.PermitId);
        if (conflictingSlot)
            Assert.Contains(host.State.LoadAll(), slot => slot.RunId == "older-run");
    }

    private sealed class RecoveryHost(int capacity = 2) : HttpMessageHandler
    {
        private readonly JournalDirectory _directory = new();
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(25));
        public string JournalPath => Path.Combine(Options.StateDir, "host-orchestrator.json");
        private HostOrchestratorJournal? _journal;
        public HostOrchestratorJournal Journal => _journal ??= new(JournalPath);
        public RunnerStateStore State => new(Options.StateDir);
        public RunnerOptions Options => new()
        {
            ServerUrl = "http://task-server",
            RunnerName = "Runner",
            RunnerId = "runner-a",
            Hostname = "host-a",
            BackendName = "fixture",
            StateDir = Path.Combine(_directory.Path, "state"),
            WorkDir = Path.Combine(_directory.Path, "work"),
            ClaudeCliBin = Path.Combine(_directory.Path, "unused-claude"),
            CodexCliBin = Path.Combine(_directory.Path, "unused-codex"),
            BaseBranch = "main",
            HostMaxParallelism = capacity,
            PostMergeEnabled = false,
            ClaimMaxLoadPerCore = double.MaxValue,
            TtlSeconds = 120,
            HeartbeatSeconds = 5,
            PollSeconds = 1,
            RunTimeoutSeconds = 60,
        };

        public ExecutionAttemptTimelineDto[]? Attempts { get; set; }
        public WorkPermitAcceptanceDto? AllowReconciliation { get; set; }
        public WorkPermitAcceptanceDto? AllowRelease { get; set; }
        public bool RecoverReleaseDuringPolling { get; set; }
        public ConcurrentQueue<HostReportRequest> Reports { get; } = new();
        public ConcurrentQueue<RunReconcileRequest> Reconciliations { get; } = new();
        public ConcurrentQueue<PersistedRunnerSlot> ExecutionStarts { get; } = new();

        public PersistedRunnerSlot CreateSlot(WorkPermitAcceptanceDto accepted)
        {
            var lease = accepted.Lease;
            return State.Create(accepted.Task.TaskKey,
                new RunLeaseInfoDto(accepted.Task.TaskKey, lease.RunnerId, Options.RunnerName, Options.Hostname,
                    Environment.ProcessId, Options.BackendName, lease.LeaseId, lease.Fence, lease.AcquiredAt,
                    lease.ExpiresAt, accepted.Run.RunId),
                Path.Combine(Options.WorkDir, "worktree"), accepted.Run.RunId, lease.InstanceId);
        }

        public void WriteLegacyJournal()
        {
            var document = JsonNode.Parse(File.ReadAllText(JournalPath))!;
            foreach (var work in document["work"]!.AsArray())
            {
                work!.AsObject().Remove("slotPending");
                work.AsObject().Remove("settled");
                work.AsObject().Remove("holdReason");
            }
            File.WriteAllText(JournalPath, document.ToJsonString());
        }

        public TaskServerClient CreateClient()
        {
            var options = Options;
            var http = new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri(options.ServerUrl) };
            return new TaskServerClient(http, options.RunnerId, usesDurableTaskServer: true,
                options: options, runnerInstanceId: "instance-replacement", supportsHostOrchestrator: true);
        }

        public async Task RunUntilExecutionAsync()
        {
            var log = await RunDaemonAsync(() => !ExecutionStarts.IsEmpty);
            Assert.True(!ExecutionStarts.IsEmpty, string.Join(Environment.NewLine, log));
        }

        public async Task RunUntilFourthReportAsync()
        {
            var log = await RunDaemonAsync(() => Reports.Count == 4);
            Assert.True(Reports.Count == 4, string.Join(Environment.NewLine, log));
        }

        private async Task<ConcurrentQueue<string>> RunDaemonAsync(Func<bool> reachedStopPoint)
        {
            var options = Options;
            Directory.CreateDirectory(options.WorkDir);
            using var client = CreateClient();
            var log = new ConcurrentQueue<string>();
            var daemon = new RemoteRunnerDaemon(options, client, log.Enqueue);
            try
            {
                await daemon.RunAsync(_stop.Token).WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (OperationCanceledException) when (reachedStopPoint()) { }
            return log;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/reports", StringComparison.Ordinal))
            {
                var report = (await request.Content!.ReadFromJsonAsync<HostReportRequest>(ct))!;
                Reports.Enqueue(report);
                if (RecoverReleaseDuringPolling)
                {
                    // Fail the first main-loop report to trigger its normal reconnect
                    // reconciliation without waiting for the periodic timer.
                    if (Reports.Count == 2)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    if (Reports.Count == 4)
                    {
                        _stop.Cancel();
                        throw new OperationCanceledException(_stop.Token);
                    }
                }
                return Json(new HostReportResponse("accepted", report.Sequence,
                    new HostContractRangeDto(HostOrchestratorContract.Current, HostOrchestratorContract.Current),
                    1, "active", [], []));
            }
            if (path.EndsWith("/reconcile", StringComparison.Ordinal))
            {
                var reconcile = (await request.Content!.ReadFromJsonAsync<RunReconcileRequest>(ct))!;
                Reconciliations.Enqueue(reconcile);
                if (AllowReconciliation is { } permit && path == $"/api/v1/runs/{permit.Run.RunId}/reconcile"
                    && reconcile.LeaseId == permit.Lease.LeaseId && reconcile.Fence == permit.Lease.Fence
                    && reconcile.LeaseInstanceId == permit.Lease.InstanceId
                    && reconcile.ReportSequence == Reports.Last().Sequence)
                    return Json(new RunReconcileResponse("reconciled",
                        permit.Lease with { ExpiresAt = permit.Lease.ExpiresAt.AddMinutes(1) }, reconcile.ReportSequence));

                return new HttpResponseMessage(HttpStatusCode.Conflict);
            }
            if (AllowReconciliation is { } running && path == $"/api/v1/runs/{running.Run.RunId}/lease/renew")
                return Json(new LeaseResponse("renewed", running.Lease with { ExpiresAt = running.Lease.ExpiresAt.AddMinutes(1) }));
            if (AllowRelease is { } released && path == $"/api/v1/runs/{released.Run.RunId}/lease/release")
            {
                var release = (await request.Content!.ReadFromJsonAsync<LeaseReleaseRequest>(ct))!;
                Assert.Equal((released.Lease.LeaseId, released.Lease.Fence, released.Lease.InstanceId),
                    (release.LeaseId, release.Fence, release.InstanceId));
                if (RecoverReleaseDuringPolling)
                {
                    if (Reports.Count < 3)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    if (Attempts is not null)
                        return new HttpResponseMessage(HttpStatusCode.Conflict);
                }
                return Json(new LeaseResponse("released", released.Lease with { Status = "released" }));
            }
            if (path.EndsWith("/attempts", StringComparison.Ordinal))
                return Attempts is null || (RecoverReleaseDuringPolling && Reports.Count < 3)
                    ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                    : Json(Attempts);
            if (path == "/api/v1/artifact-limits")
            {
                var slot = State.LoadAll().Single(slot => slot.RunId == AllowReconciliation!.Run.RunId);
                ExecutionStarts.Enqueue(slot);
                // Stop after the real task runner persisted the slot and
                // entered execution, before repository preparation or a CLI.
                _stop.Cancel();
                throw new OperationCanceledException(_stop.Token);
            }
            if (path == "/api/v1/runners/runner-a" || path.EndsWith("/capabilities", StringComparison.Ordinal))
                return Json<object?>(null);
            if (path.EndsWith("/clean-context/terminal", StringComparison.Ordinal))
                return Json(Array.Empty<string>());
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json<T>(T value)
            => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _stop.Dispose();
                _directory.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private static WorkPermitAcceptanceDto Acceptance(
        string taskKey,
        string taskId,
        string permitId,
        string runId,
        string leaseId,
        long fence)
    {
        var now = DateTime.UtcNow;
        var task = new TaskDto(taskId, "project-a", taskKey, taskKey, "3-progress", 2, now, now, "prompt");
        var run = new RunDto(runId, taskId, "running", "runner-a", fence, now, now, null);
        var lease = new LeaseDto(leaseId, runId, taskId, "runner-a", "instance-a", fence, now, now.AddMinutes(2), "active");
        return new WorkPermitAcceptanceDto(
            "accepted",
            permitId,
            run,
            task,
            lease,
            lease.ExpiresAt,
            [new PostStepPlanDto($"step-{taskId}", runId, "post-worktree-containment", "runner-a", "available")]);
    }

    private sealed class JournalDirectory : IDisposable
    {
        public JournalDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "host-orchestrator-journal-tests",
                Guid.NewGuid().ToString("N"));
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
