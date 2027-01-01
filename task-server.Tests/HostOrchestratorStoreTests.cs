using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

public sealed class HostOrchestratorStoreTests
{
    [Fact]
    public async Task Failed_route_origin_write_leaves_the_permit_available_after_restart()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(new("Workspace"), "test", default);
        var project = await store.CreateProjectAsync(new(workspace.WorkspaceId, "Project", "TS"), "test", default);
        var task = await store.CreateTaskAsync(project.ProjectId, new("Task", "Work", "2-ready"), "test", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "runner-a", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, task.CreatedAt);
        var available = await store.AcceptHostReportAsync("runner-a", Report(1, new HostCapacityDto(2, 2, 0, 0, 2)),
            "runner-a", default);
        var permit = Assert.Single(available.AvailableWork);
        var request = new WorkPermitAcceptRequest(HostOrchestratorContract.Current, "host-a", "instance-a", "runner-a",
            available.AcceptedSequence, available.PolicyVersion, "retry-origin");

        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_route_origin BEFORE UPDATE OF route_origin_json ON runs
                BEGIN SELECT RAISE(ABORT, 'route origin write failed'); END;
                """;
            await command.ExecuteNonQueryAsync();
            var failure = await Assert.ThrowsAsync<SqliteException>(() =>
                store.AcceptWorkPermitAsync(permit.PermitId, request, "runner-a", default));
            Assert.Contains("route origin write failed", failure.Message);
            command.CommandText = "DROP TRIGGER reject_route_origin;";
            await command.ExecuteNonQueryAsync();
        }

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        var history = await restarted.GetTaskHistoryAsync(project.ProjectId, task.TaskKey, 0, default);
        Assert.Empty(history!.Runs);
        Assert.Equal("2-ready", history.Task.State);
        var retry = await restarted.AcceptWorkPermitAsync(permit.PermitId, request, "runner-a", default);
        Assert.Equal("accepted", retry.Status);
        Assert.Equal(1, retry.Lease.Fence);
        Assert.Empty(await restarted.ListEventsAsync(retry.Run.RunId, 0, default));
    }

    [Theory]
    [InlineData("medium", true)]
    [InlineData("high", false)]
    public async Task Permit_acceptance_and_replay_resume_only_the_admitted_fallback(
        string thinkingLevel, bool resume)
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var routing = new FallbackRoutingAuthority();
        var store = Store(temp.Path, routing);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(new("Workspace"), "test", default);
        var project = await store.CreateProjectAsync(new(workspace.WorkspaceId, "Project", "TS"), "test", default);
        var task = await store.CreateTaskAsync(project.ProjectId, new("Task", "Work", "2-ready"), "test", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "runner-a", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, task.CreatedAt);
        var claim = await store.ClaimAsync(new("runner-a", "instance-a"), "test", default);
        var route = claim.ModelSelection!.Route;
        var session = new SessionContinuationLedgerEntry(
            claim.Run!.RunId, task.TaskKey, route.CliType, "repo", "tree", "branch",
            null, null, null, null, "fallback-session", "fresh-run", null, false, 0,
            null, null, null, null, null, task.CreatedAt, Model: route.Model, ThinkingLevel: route.ThinkingLevel);
        await store.CompleteRunAsync(claim.Run.RunId, new CompleteRunRequest(
            "runner-a", "instance-a", claim.Lease!.LeaseId, claim.Lease.Fence,
            ExecutionOutcomeKind.LaunchFailure.ToString(), IdempotencyKey: "fallback-completion",
            Sequence: 1, SessionContinuation: session), "test", default);
        var current = await store.GetTaskAsync(project.ProjectId, task.TaskKey, default);
        await store.UpdateTaskAsync(project.ProjectId, task.TaskKey,
            new UpdateTaskRequest(null, null, "2-ready", current!.Version), "test", default);

        routing.ThinkingLevel = thinkingLevel;
        var available = await store.AcceptHostReportAsync("runner-a", Report(1, new HostCapacityDto(2, 2, 0, 0, 2)),
            "runner-a", default);
        var permit = Assert.Single(available.AvailableWork);
        var request = new WorkPermitAcceptRequest(HostOrchestratorContract.Current, "host-a", "instance-a", "runner-a",
            available.AcceptedSequence, available.PolicyVersion, "accept-fallback");
        var accepted = await store.AcceptWorkPermitAsync(permit.PermitId, request, "runner-a", default);
        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        var replay = await restarted.AcceptWorkPermitAsync(permit.PermitId, request, "runner-a", default);

        Assert.Equal("accepted", accepted.Status);
        Assert.Equal("replayed", replay.Status);
        Assert.Null(accepted.MechanicalFreshRoute);
        Assert.True(accepted.ModelSelection?.IsFallback);
        Assert.Equal(thinkingLevel, accepted.ModelSelection?.Route.ThinkingLevel);
        Assert.Equal(accepted.ModelSelection?.Route, replay.ModelSelection?.Route);
        Assert.Equal(resume ? session.CapturedSessionId : null, accepted.PreviousSession?.CapturedSessionId);
        Assert.Equal(accepted.PreviousSession, replay.PreviousSession);
    }

    private sealed class FallbackRoutingAuthority : IModelRouteAdmission
    {
        public string ThinkingLevel { get; set; } = "medium";

        public Task<SelectionResult> SelectAsync(ModelRouteAdmissionRequest request, CancellationToken ct)
            => Task.FromResult(new SelectionResult
            {
                Outcome = SelectionOutcome.Fallback, Primary = new("claude", "claude-sonnet-5", "high"),
                Route = new("codex", "gpt-6-sol", ThinkingLevel),
                Rule = SelectionRules.QuotaCap, Reason = "Fixture quota exhausted.",
            });
    }

    [Fact]
    public async Task Work_permit_requires_the_physical_allocation_and_retains_the_original_charge_and_principal()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(new("Workspace"), "test", default);
        var project = await store.CreateProjectAsync(new(workspace.WorkspaceId, "Project", "TS"), "test", default);
        var task = await store.CreateTaskAsync(project.ProjectId, new("Task", "Work", "2-ready"), "test", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "runner-a", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, task.CreatedAt);
        var profile = new PhysicalReservationProfile(8, 0, ["host-a"]);
        var capacity = await store.UpdateRuntimeCapacitySettingsAsync("parent", new(2, 80, "balanced", 0, profile),
            "operator", default);
        var available = await store.AcceptHostReportAsync("runner-a", Report(1, new HostCapacityDto(2, 2, 0, 0, 2)),
            "runner-a", default);
        var permit = Assert.Single(available.AvailableWork);
        var request = new WorkPermitAcceptRequest(HostOrchestratorContract.Current, "host-a", "instance-a", "runner-a",
            available.AcceptedSequence, available.PolicyVersion, "accept-once");
        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.AcceptWorkPermitAsync(permit.PermitId, request, "runner-a", default));
        Assert.Equal("allocation-version-mismatch", stale.Code);
        request = request with { RuntimeCapacityAppliedVersion = capacity.AllocationVersion };
        var accepted = await store.AcceptWorkPermitAsync(permit.PermitId, request, "runner-a", default,
            claimPrincipalId: "coding-principal");
        Assert.Equal(new PhysicalHostGrant("parent", capacity.AllocationVersion, 4), accepted.PhysicalGrant);

        await store.UpdateRuntimeCapacitySettingsAsync("parent",
            new(2, 80, "balanced", capacity.Version, profile with { CpuHalfCores = 1, CodingHalfCores = 1 }),
            "operator", default);
        var replay = await store.AcceptWorkPermitAsync(permit.PermitId, request, "runner-a", default);
        Assert.Equal("replayed", replay.Status);
        Assert.Equal(accepted.Lease, replay.Lease);
        Assert.Equal(accepted.PhysicalGrant, replay.PhysicalGrant);

        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = store.DatabasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT coding_host_id, claim_principal_id, reservation_half_cores, reservation_version
              FROM runs WHERE id = $run;
            """;
        command.Parameters.AddWithValue("$run", replay.Run.RunId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("host-a", reader.GetString(0));
        Assert.Equal("coding-principal", reader.GetString(1));
        Assert.Equal(4, reader.GetInt32(2));
        Assert.Equal(capacity.AllocationVersion, reader.GetInt64(3));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Host_report_permit_queue_restart_reconcile_and_post_processing_form_one_fenced_flow(
        bool accountAdmission, bool handoffBeforeRestart)
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var routing = accountAdmission ? new PermitRoutingAuthority() : null;
        var first = Store(temp.Path, routing);
        await first.InitializeAsync();
        Assert.Contains("host-orchestrator", first.Status().Protocol.Capabilities ?? []);
        var workspace = await first.CreateWorkspaceAsync(new CreateWorkspaceRequest("Workspace"), "test", default);
        var project = await first.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Project", "TS"),
            "test",
            default);
        var task = await first.CreateTaskAsync(
            project.ProjectId,
            new CreateTaskRequest("Task", "Do the work", "2-ready"),
            "test",
            default);
        var delta = new MechanicalRoundDelta(new string('b', 40),
            "refs/heads/result", new string('a', 40), ["src/Feature.cs"],
            "Resolve the conflict.", "Run focused tests.");
        await first.UpdateTaskAsync(project.ProjectId, task.TaskKey,
            new UpdateTaskRequest(null, null, "2-ready", task.Version, delta), "test", default);
        await first.RegisterRunnerAsync("runner-a", Runner("instance-a"), "runner-a", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(first, task.CreatedAt);
        if (routing is not null)
        {
            routing.ObservedAt = task.CreatedAt;
            var digest = ProviderAccountDigest.Create("codex", "permit-fixture");
            await first.ObserveProviderAccountAsync("runner-a",
                new("instance-a", "codex", digest, new(digest, "native-cli-store:100")), default);
        }

        var report1 = Report(
            sequence: 1,
            capacity: new HostCapacityDto(2, 2, 0, 0, 2));
        var available = await first.AcceptHostReportAsync("runner-a", report1, "runner-a", default);
        var permit = Assert.Single(available.AvailableWork);
        await first.SetStatusCommandIntervalAsync(project.ProjectId, new(0), "test", default);
        await first.SetCommitCoAuthorAsync(project.ProjectId,
            new SetCommitCoAuthorRequest("Robin Owner", "4242+robin@users.noreply.github.com"), "test", default);

        var acceptance = await first.AcceptWorkPermitAsync(
            permit.PermitId,
            new WorkPermitAcceptRequest(
                HostOrchestratorContract.Current,
                "host-a",
                "instance-a",
                "runner-a",
                available.AcceptedSequence,
                available.PolicyVersion,
                "accept-once"),
            "runner-a",
            default);
        Assert.Equal("accepted", acceptance.Status);
        Assert.Equal(0, acceptance.StatusCommandIntervalSeconds);
        Assert.Equal(new CommitCoAuthor("Robin Owner", "4242+robin@users.noreply.github.com"), acceptance.CommitCoAuthor);
        Assert.Equal(delta.DeliverySha, acceptance.MechanicalDelta?.DeliverySha);
        Assert.Equal("pending-mechanical-continuation", acceptance.MechanicalFreshRoute?.Reason);
        Assert.Equal(CodexRoutingPolicy.StandardModel, acceptance.MechanicalFreshRoute?.Model);
        await first.SetStatusCommandIntervalAsync(project.ProjectId, new(60), "test", default);
        var replayStore = Store(temp.Path);
        await replayStore.InitializeAsync();
        var replay = await replayStore.AcceptWorkPermitAsync(
            permit.PermitId,
            new WorkPermitAcceptRequest(
                HostOrchestratorContract.Current, "host-a", "instance-a", "runner-a",
                available.AcceptedSequence, available.PolicyVersion, "accept-once"),
            "runner-a", default);
        Assert.Equal("replayed", replay.Status);
        Assert.Equal(0, replay.StatusCommandIntervalSeconds);
        Assert.Equal(delta.DeliverySha, replay.MechanicalDelta?.DeliverySha);
        Assert.Equal(acceptance.MechanicalFreshRoute, replay.MechanicalFreshRoute);
        if (accountAdmission)
        {
            Assert.True(acceptance.ModelSelection?.RequiresCleanContext);
            Assert.Equal("codex", acceptance.ModelSelection?.AccountQuota?.Binding.Provider);
            Assert.Equal(acceptance.ModelSelection?.AccountQuota, replay.ModelSelection?.AccountQuota);
        }
        Assert.Equal(2, acceptance.PostProcessingPlan.Count);
        var postStep = Assert.Single(
            acceptance.PostProcessingPlan,
            step => step.StepId == HostPostStepIds.WorktreeContainment);
        var resultStep = Assert.Single(
            acceptance.PostProcessingPlan,
            step => step.StepId == HostPostStepIds.ResultFinalization);
        Assert.Equal("runner-a", postStep.EligibleRunnerId);
        Assert.Equal("runner-a", resultStep.EligibleRunnerId);

        var queuedWork = Work(acceptance, "queued", queuePosition: 0);
        var report2 = Report(
            sequence: 2,
            capacity: new HostCapacityDto(2, 2, 0, 1, 2),
            work: [queuedWork]);
        await first.AcceptHostReportAsync("runner-a", report2, "runner-a", default);
        var queuedProjection = Assert.Single(await first.ListHostProjectionsAsync(default));
        Assert.Equal(2, queuedProjection.Sequence);
        Assert.Equal(1, queuedProjection.Capacity.Queued);
        Assert.Equal("queued", Assert.Single(queuedProjection.Work).Phase);

        var incomplete = await Assert.ThrowsAsync<TaskServerConflictException>(() => first.CompleteRunAsync(
            acceptance.Run.RunId,
            new CompleteRunRequest(
                "runner-a",
                "instance-a",
                acceptance.Lease.LeaseId,
                acceptance.Lease.Fence,
                "success"),
            "runner-a",
            default));
        Assert.Equal("host-post-processing-incomplete", incomplete.Code);

        var resultSha = new string('2', 40);
        var envelope = new ImmutableResultEnvelope(
            "project",
            acceptance.Run.RunId,
            new string('1', 40),
            resultSha,
            FencedGitRefs.ImmutableResult(acceptance.Run.RunId, acceptance.Lease.Fence, resultSha),
            null,
            new string('3', 64));
        var envelopeDigest = ResultEnvelopeDigest.Compute(envelope);
        var handoff = new ResultHandoffRequest(
            "runner-a",
            "instance-a",
            acceptance.Lease.LeaseId,
            acceptance.Lease.Fence,
            1,
            $"handoff:{acceptance.Run.RunId}:{envelopeDigest}",
            envelopeDigest,
            envelope);
        if (handoffBeforeRestart)
            await first.AcknowledgeResultHandoffAsync(acceptance.Run.RunId, handoff, "runner-a", default);

        // Simulate a central process restart while the host process continues.
        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        await restarted.RegisterRunnerAsync(
            "runner-a",
            Runner("instance-replacement"),
            "runner-a",
            default);
        var runningWork = Work(acceptance, "running", processId: 4242);
        var report3 = Report(
            sequence: 3,
            capacity: new HostCapacityDto(2, 2, 1, 0, 1),
            work: [runningWork],
            instanceId: "instance-replacement");
        await restarted.AcceptHostReportAsync("runner-a", report3, "runner-a", default);
        if (!handoffBeforeRestart)
        {
            var reconciled = await restarted.ReconcileRunAsync(
                acceptance.Run.RunId,
                new RunReconcileRequest(
                    HostOrchestratorContract.Current,
                    "host-a",
                    "instance-replacement",
                    "runner-a",
                    acceptance.Lease.LeaseId,
                    acceptance.Lease.Fence,
                    3,
                    LeaseInstanceId: "instance-a"),
                "runner-a",
                default);
            Assert.Equal("reconciled", reconciled.Status);
            Assert.Equal(acceptance.Lease.Fence, reconciled.Lease.Fence);
        }

        await restarted.RegisterRunnerAsync("runner-b", Runner("instance-b", "host-b"), "runner-b", default);
        var duplicate = await restarted.ClaimAsync(new ClaimRequest("runner-b", "instance-b"), "runner-b", default);
        Assert.Equal("empty", duplicate.Status);

        var claim = await restarted.ClaimPostStepAsync(
            acceptance.Run.RunId,
            postStep.StepExecutionId,
            new PostStepClaimRequest(
                HostOrchestratorContract.Current,
                "host-a",
                "instance-replacement",
                "runner-a",
                acceptance.Lease.LeaseId,
                acceptance.Lease.Fence,
                3,
                "post-claim-once",
                LeaseInstanceId: "instance-a"),
            "runner-a",
            default);
        var completion = await restarted.CompletePostStepAsync(
            acceptance.Run.RunId,
            postStep.StepExecutionId,
            new PostStepCompleteRequest(
                HostOrchestratorContract.Current,
                "host-a",
                "instance-replacement",
                "runner-a",
                acceptance.Lease.LeaseId,
                acceptance.Lease.Fence,
                claim.ClaimFence,
                "passed",
                ["sha256:host-evidence"],
                "post-complete-once",
                LeaseInstanceId: "instance-a"),
            "runner-a",
            default);
        Assert.Equal("completed", completion.Status);
        Assert.Equal("runner-a", completion.Step.EligibleRunnerId);
        var completedClaimReplay = await restarted.ClaimPostStepAsync(
            acceptance.Run.RunId,
            postStep.StepExecutionId,
            new PostStepClaimRequest(
                HostOrchestratorContract.Current,
                "host-a",
                "instance-replacement",
                "runner-a",
                acceptance.Lease.LeaseId,
                acceptance.Lease.Fence,
                3,
                "post-claim-once",
                LeaseInstanceId: "instance-a"),
            "runner-a",
            default);
        Assert.Equal("completed", completedClaimReplay.Status);

        var resultFinalization = await restarted.FinalizeResultAsync(
            acceptance.Run.RunId,
            new ResultFinalizationRequest(
                "runner-a",
                "instance-a",
                acceptance.Lease.LeaseId,
                acceptance.Lease.Fence,
                1,
                "result-finalization-once"),
            "runner-a",
            default);
        Assert.Equal(ResultFinalizationStatus.Ready, resultFinalization.Status);
        var resultClaim = await restarted.ClaimPostStepAsync(
            acceptance.Run.RunId,
            resultStep.StepExecutionId,
            new PostStepClaimRequest(
                HostOrchestratorContract.Current,
                "host-a",
                "instance-replacement",
                "runner-a",
                acceptance.Lease.LeaseId,
                acceptance.Lease.Fence,
                3,
                "result-step-claim-once",
                LeaseInstanceId: "instance-a"),
            "runner-a",
            default);
        await restarted.CompletePostStepAsync(
            acceptance.Run.RunId,
            resultStep.StepExecutionId,
            new PostStepCompleteRequest(
                HostOrchestratorContract.Current,
                "host-a",
                "instance-replacement",
                "runner-a",
                acceptance.Lease.LeaseId,
                acceptance.Lease.Fence,
                resultClaim.ClaimFence,
                "passed",
                [resultFinalization.ArtifactSha256!],
                "result-step-complete-once",
                LeaseInstanceId: "instance-a"),
            "runner-a",
            default);

        if (!handoffBeforeRestart)
            await restarted.AcknowledgeResultHandoffAsync(acceptance.Run.RunId, handoff, "runner-a", default);
        await restarted.CompleteRunAsync(
            acceptance.Run.RunId,
            new CompleteRunRequest(
                "runner-a",
                "instance-a",
                acceptance.Lease.LeaseId,
                acceptance.Lease.Fence,
                "success",
                ResultEnvelopeDigest: envelopeDigest,
                IdempotencyKey: $"completion:{acceptance.Run.RunId}",
                Sequence: 2),
            "runner-a",
            default);
        var completedTask = await restarted.GetTaskAsync(project.ProjectId, task.TaskKey, default);
        Assert.Equal("4-auto-review", completedTask!.State);
        _ = await restarted.UpdateTaskAsync(
            project.ProjectId,
            task.TaskKey,
            new UpdateTaskRequest(null, null, "2-ready", completedTask.Version),
            "review-reissue",
            default);
        var nextReport = await restarted.AcceptHostReportAsync(
            "runner-a",
            Report(
                sequence: 4,
                capacity: new HostCapacityDto(2, 2, 0, 0, 2),
                instanceId: "instance-replacement"),
            "runner-a",
            default);
        Assert.NotEqual(permit.PermitId, Assert.Single(nextReport.AvailableWork).PermitId);
        var history = await restarted.GetTaskHistoryAsync(project.ProjectId, task.TaskKey, 0, default);
        var postProcessingEvent = Assert.Single(
            history!.Events,
            item => item.Kind == LifecycleEventKinds.PostProcessingCompleted);
        Assert.Contains("\"reviewAuthority\":\"task-server\"", postProcessingEvent.PayloadJson);

        var audit = await restarted.ListAuditAsync(0, default);
        Assert.Contains(audit, item => item.Action == "host.report.accepted");
        Assert.Contains(audit, item => item.Action == "work.permit.accepted");
        Assert.Equal(handoffBeforeRestart ? 0 : 1, audit.Count(item => item.Action == "run.reconciled"));
        Assert.Contains(audit, item => item.Action == "post-step.completed");
    }

    [Fact]
    public async Task Report_sequence_is_idempotent_and_capacity_invariants_fail_closed()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "runner-a", default);
        var report = Report(1, new HostCapacityDto(4, 3, 1, 2, 2));

        var accepted = await store.AcceptHostReportAsync("runner-a", report, "runner-a", default);
        var replayed = await store.AcceptHostReportAsync("runner-a", report, "runner-a", default);
        Assert.Equal("accepted", accepted.Status);
        Assert.Equal("replayed", replayed.Status);

        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.AcceptHostReportAsync(
            "runner-a",
            report with { Faults = [new HostFaultDto("changed", "host", "different payload")] },
            "runner-a",
            default));
        Assert.Equal("host-report-sequence-conflict", conflict.Code);

        var invalid = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.AcceptHostReportAsync(
            "runner-a",
            Report(2, new HostCapacityDto(2, 2, 1, 0, 2)),
            "runner-a",
            default));
        Assert.Equal("host-capacity-invalid", invalid.Code);
        Assert.Equal(1, Assert.Single(await store.ListHostProjectionsAsync(default)).Sequence);

        var nonPositive = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.AcceptHostReportAsync(
            "runner-a",
            Report(0, new HostCapacityDto(2, 2, 0, 0, 2)),
            "runner-a",
            default));
        Assert.Equal("host-report-sequence-invalid", nonPositive.Code);
    }

    [Fact]
    public async Task Permit_acceptance_rechecks_central_task_state_and_host_identity()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(new CreateWorkspaceRequest("Workspace"), "test", default);
        var project = await store.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Project", "TS"),
            "test",
            default);
        var task = await store.CreateTaskAsync(
            project.ProjectId,
            new CreateTaskRequest("Task", "Do the work", "2-ready"),
            "test",
            default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "runner-a", default);
        var report = await store.AcceptHostReportAsync(
            "runner-a",
            Report(1, new HostCapacityDto(1, 1, 0, 0, 1)),
            "runner-a",
            default);
        var permit = Assert.Single(report.AvailableWork);

        var wrongHost = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.AcceptWorkPermitAsync(
            permit.PermitId,
            new WorkPermitAcceptRequest(
                HostOrchestratorContract.Current,
                "spoofed-host",
                "instance-a",
                "runner-a",
                report.AcceptedSequence,
                report.PolicyVersion,
                "wrong-host"),
            "runner-a",
            default));
        Assert.Equal("runner-host-mismatch", wrongHost.Code);

        _ = await store.UpdateTaskAsync(
            project.ProjectId,
            task.TaskKey,
            new UpdateTaskRequest(null, null, "0-backlog", task.Version),
            "test",
            default);
        var staleState = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.AcceptWorkPermitAsync(
            permit.PermitId,
            new WorkPermitAcceptRequest(
                HostOrchestratorContract.Current,
                "host-a",
                "instance-a",
                "runner-a",
                report.AcceptedSequence,
                report.PolicyVersion,
                "stale-state"),
            "runner-a",
            default));
        Assert.Equal("work-permit-task-not-ready", staleState.Code);
    }

    [Fact]
    public async Task Host_project_policy_filters_permits_and_is_rechecked_on_acceptance()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(
            new CreateWorkspaceRequest("Workspace"),
            "test",
            default);
        var blockedProject = await store.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Blocked", "BLK"),
            "test",
            default);
        await store.CreateTaskAsync(
            blockedProject.ProjectId,
            new CreateTaskRequest("Blocked task", "work", "2-ready"),
            "test",
            default);
        var allowedProject = await store.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Allowed", "ALW"),
            "test",
            default);
        await store.CreateTaskAsync(
            allowedProject.ProjectId,
            new CreateTaskRequest("Allowed task", "work", "2-ready"),
            "test",
            default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "runner-a", default);
        var policy = await store.UpdateHostProjectPolicyAsync(
            "host-a",
            new UpdateHostProjectPolicyRequest(false, [allowedProject.ProjectId], 0),
            "operator",
            default);

        var report = await store.AcceptHostReportAsync(
            "runner-a",
            Report(1, new HostCapacityDto(1, 1, 0, 0, 1)),
            "runner-a",
            default);
        var permit = Assert.Single(report.AvailableWork);
        Assert.Equal(allowedProject.ProjectId, permit.Task.ProjectId);

        await store.UpdateHostProjectPolicyAsync(
            "host-a",
            new UpdateHostProjectPolicyRequest(false, [], policy.Version),
            "operator",
            default);
        var blocked = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.AcceptWorkPermitAsync(
                permit.PermitId,
                new WorkPermitAcceptRequest(
                    HostOrchestratorContract.Current,
                    "host-a",
                    "instance-a",
                    "runner-a",
                    report.AcceptedSequence,
                    report.PolicyVersion,
                    "policy-changed"),
                "runner-a",
                default));
        Assert.Equal("work-permit-project-not-allowed", blocked.Code);
    }

    [Fact]
    public async Task Permit_path_refuses_pinned_runner_and_full_project_like_the_claim_path()
    {
        using var temp = InitializedStoreFixture.CreateInitializedDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(new CreateWorkspaceRequest("Workspace"), "test", default);
        var project = await store.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Placed", "PLC"), "test", default);
        await store.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("First", "work", "2-ready"), "test", default);
        await store.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("Second", "work", "2-ready"), "test", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "runner-a", default);
        await store.RegisterRunnerAsync("runner-b", Runner("instance-b", "host-b"), "runner-b", default);
        var listedBeforePin = await store.AcceptHostReportAsync(
            "runner-a", Report(1, new HostCapacityDto(2, 2, 0, 0, 2)), "runner-a", default);
        Assert.Equal(2, listedBeforePin.AvailableWork.Count);

        // F8: a project pinned to runner-b lists and accepts nothing for runner-a.
        var placement = await store.UpdateProjectPlacementAsync(project.ProjectId,
            new UpdateProjectPlacementRequest([], "runner-b", 1, 0), "operator", default);
        var pinnedReport = await store.AcceptHostReportAsync(
            "runner-a", Report(2, new HostCapacityDto(2, 2, 0, 0, 2)), "runner-a", default);
        Assert.Empty(pinnedReport.AvailableWork);
        var pinned = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.AcceptWorkPermitAsync(
            listedBeforePin.AvailableWork[0].PermitId,
            new WorkPermitAcceptRequest(HostOrchestratorContract.Current, "host-a", "instance-a", "runner-a",
                pinnedReport.AcceptedSequence, pinnedReport.PolicyVersion, "pinned-elsewhere"),
            "runner-a", default));
        Assert.Equal("work-permit-pinned-runner-mismatch", pinned.Code);
        var pinnedClaim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "runner-a", default);
        Assert.Equal("empty", pinnedClaim.Status);
        Assert.Equal("pinned-runner-mismatch", pinnedClaim.PlacementReason);

        // The pinned runner accepts one task; the project's single slot is then
        // full on both paths.
        var pinnedRunnerReport = await store.AcceptHostReportAsync(
            "runner-b", Report(1, new HostCapacityDto(2, 2, 0, 0, 2), hostId: "host-b", instanceId: "instance-b"),
            "runner-b", default);
        Assert.Equal(2, pinnedRunnerReport.AvailableWork.Count);
        await store.AcceptWorkPermitAsync(
            pinnedRunnerReport.AvailableWork[0].PermitId,
            new WorkPermitAcceptRequest(HostOrchestratorContract.Current, "host-b", "instance-b", "runner-b",
                pinnedRunnerReport.AcceptedSequence, pinnedRunnerReport.PolicyVersion, "first-slot"),
            "runner-b", default);
        var fullReport = await store.AcceptHostReportAsync(
            "runner-b", Report(2, new HostCapacityDto(2, 2, 1, 0, 1), hostId: "host-b", instanceId: "instance-b"),
            "runner-b", default);
        Assert.Empty(fullReport.AvailableWork);
        var full = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.AcceptWorkPermitAsync(
            pinnedRunnerReport.AvailableWork[1].PermitId,
            new WorkPermitAcceptRequest(HostOrchestratorContract.Current, "host-b", "instance-b", "runner-b",
                fullReport.AcceptedSequence, fullReport.PolicyVersion, "second-slot"),
            "runner-b", default));
        Assert.Equal("work-permit-project-concurrency-full", full.Code);

        // Unpinning keeps the concurrency refusal for every runner.
        await store.UpdateProjectPlacementAsync(project.ProjectId,
            new UpdateProjectPlacementRequest([], null, 1, placement.Version), "operator", default);
        var unpinnedReport = await store.AcceptHostReportAsync(
            "runner-a", Report(3, new HostCapacityDto(2, 2, 0, 0, 2)), "runner-a", default);
        Assert.Empty(unpinnedReport.AvailableWork);
        var fullClaim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "runner-a", default);
        Assert.Equal("empty", fullClaim.Status);
        Assert.Equal("project-concurrency-full", fullClaim.PlacementReason);
    }

    private sealed class PermitRoutingAuthority : IModelRouteAdmission
    {
        public DateTime ObservedAt { get; set; }

        public Task<SelectionResult> SelectAsync(ModelRouteAdmissionRequest request, CancellationToken ct)
        {
            Assert.Equal(SelectionPinMode.Hard, request.Request.Pins.Mode);
            var binding = Assert.Single(request.Request.AccountBindings!);
            var route = new SelectionRoute(request.Request.Pins.CliType!, request.Request.Pins.Model,
                request.Request.Pins.ThinkingLevel);
            return Task.FromResult(new SelectionResult
            {
                Outcome = SelectionOutcome.Primary, Route = route, Primary = route,
                Rule = SelectionRules.Pin, Reason = "Fixture route.",
                AccountQuota = new(binding, ObservedAt, ObservedAt.AddMinutes(10)),
            });
        }
    }

    private static TaskServerStore Store(string dataDirectory, IModelRouteAdmission? modelRouteAdmission = null)
        => new(
            Options.Create(new TaskServerOptions
            {
                DataDirectory = dataDirectory,
                MinimumLeaseSeconds = 30,
                MaximumLeaseSeconds = 600,
            }),
            TimeProvider.System, new ApplicationResultFinalizationSummaryGenerator(), null, null,
            modelRouteAdmission: modelRouteAdmission);

    private static RegisterRunnerRequest Runner(string instanceId, string hostId = "host-a")
        => new(
            "runner",
            hostId,
            instanceId,
            "1.0.0",
            TaskServerProtocol.Current,
            [
                ReviewCapabilities.CodingExecutor,
                "permits",
                "local-queue",
                "host-post-processing",
            ],
            HostOrchestratorContract.MinimumSupported,
            HostOrchestratorContract.MaximumSupported);

    private static HostReportRequest Report(
        long sequence,
        HostCapacityDto capacity,
        IReadOnlyList<HostWorkStatusDto>? work = null,
        string instanceId = "instance-a",
        string hostId = "host-a")
        => new(
            HostOrchestratorContract.Current,
            hostId,
            instanceId,
            sequence,
            DateTime.UtcNow,
            capacity,
            [new HostCapabilityDto("git-push", "ready", ObservedAt: DateTime.UtcNow)],
            work ?? [],
            [],
            []);

    private static HostWorkStatusDto Work(
        WorkPermitAcceptanceDto acceptance,
        string phase,
        int? queuePosition = null,
        int? processId = null)
        => new(
            acceptance.PermitId,
            acceptance.Task.TaskId,
            acceptance.Task.TaskKey,
            acceptance.Run.RunId,
            acceptance.Lease.LeaseId,
            acceptance.Lease.Fence,
            phase,
            queuePosition,
            processId,
            acceptance.Lease.AcquiredAt,
            DateTime.UtcNow);
}
