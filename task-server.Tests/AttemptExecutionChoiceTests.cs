using System.Text.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

/// <summary>AGT-5038: the executor and capability choice on coding, review and verification attempt records.</summary>
public sealed class AttemptExecutionChoiceTests
{
    private static readonly DateTime ChosenAt = DateTime.Parse("2026-12-13T10:00:00Z").ToUniversalTime();

    private static AttemptExecutionChoice Choice(string identity = "process", bool enforced = false)
        => new(AttemptExecutorKinds.Process, CapabilityProtocol.AttemptContainment, identity, enforced,
            "container-mode-off: operator rollback to the process executor.", ChosenAt);

    private static TaskServerStore Store(string path, TimeProvider clock)
        => new(Options.Create(new TaskServerOptions { DataDirectory = path }), clock);

    [Fact]
    public async Task Coding_attempt_records_its_choice_once_per_fence_and_older_runs_load_without_it()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(new CreateWorkspaceRequest("Workspace"), "test", default);
        var project = await store.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Project", "PROJ"), "test", default);
        var repositoryUrl = "https://github.com/example/execution-choice.git";
        await store.RegisterProjectRepositoryAsync(new RegisterProjectRepositoryRequest(
            project.ProjectId, project.WorkspaceId, project.Name, project.TaskKeyPrefix,
            repositoryUrl, "develop"), "test", default);
        var task = await store.CreateTaskAsync(project.ProjectId,
            new CreateTaskRequest("Task", "work", "2-ready"), "test", default);
        await store.RegisterRunnerAsync("runner", new RegisterRunnerRequest("runner", "host", "instance", "1.0",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]), "test", default);
        await store.RecordProjectRepositoryProbeAsync(project.ProjectId, "runner",
            new ProjectRepositoryProbeRequest(repositoryUrl, repositoryUrl, true, true, false), default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner", "instance"), "test", default);
        var run = claim.Run!.RunId;
        var lease = claim.Lease!;

        // A run without a recorded choice (every run before AGT-5038) still loads.
        var before = Assert.Single(await store.ListAttemptsAsync(project.ProjectId, task.TaskId, default));
        Assert.Null(before.Run.Execution);

        var request = new AttemptExecutionChoiceRequest("runner", "instance", lease.LeaseId, lease.Fence, Choice());
        var recorded = await store.RecordAttemptExecutionChoiceAsync(AttemptExecutionRoles.Coding, run, request, default);
        Assert.False(recorded.Replay);
        var replay = await store.RecordAttemptExecutionChoiceAsync(AttemptExecutionRoles.Coding, run,
            request with { Choice = Choice() with { Reason = "lost reply retried", ChosenAt = ChosenAt.AddSeconds(5) } }, default);
        Assert.True(replay.Replay);
        Assert.Equal(recorded.Execution, replay.Execution);

        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.RecordAttemptExecutionChoiceAsync(
            AttemptExecutionRoles.Coding, run, request with { Choice = Choice("container", enforced: true) }, default));
        Assert.Equal(AttemptExecutionContract.ChoiceConflictCode, conflict.Code);
        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.RecordAttemptExecutionChoiceAsync(
            AttemptExecutionRoles.Coding, run, request with { Fence = lease.Fence + 1 }, default));
        Assert.Equal("stale-fence", stale.Code);
        await Assert.ThrowsAsync<TaskServerConflictException>(() => store.RecordAttemptExecutionChoiceAsync(
            AttemptExecutionRoles.Coding, run, request with { InstanceId = "other-instance" }, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.RecordAttemptExecutionChoiceAsync(
            AttemptExecutionRoles.Coding, "missing-run", request, default));

        var after = Assert.Single(await store.ListAttemptsAsync(project.ProjectId, task.TaskId, default));
        Assert.Equal(AttemptExecutorKinds.Process, after.Run.Execution!.Choice.Executor);
        Assert.Equal(CapabilityProtocol.AttemptContainment, after.Run.Execution.Choice.Capability);
        Assert.Equal(lease.Fence, after.Run.Execution.Fence);

        // A restarted Task Server reads the same record.
        var restarted = Store(temp.Path, clock);
        await restarted.InitializeAsync();
        var reloaded = Assert.Single(await restarted.ListAttemptsAsync(project.ProjectId, task.TaskId, default));
        Assert.Equal(after.Run.Execution, reloaded.Run.Execution);
    }

    [Fact]
    public async Task Review_attempt_records_its_choice_only_for_its_live_lease()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-07T03:10:00Z"));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        await RemoteReviewAuthorityTests.SeedReviewSubjectAsync(store);
        await RemoteReviewAuthorityTests.RegisterReviewerAsync(store, "review-a", "review-instance-a", "review-host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "review-instance-a"), "review-a", default);
        var attempt = claim.Attempt!.AttemptId;
        Assert.Null((await store.GetReviewAttemptAsync(attempt, default))!.Execution);

        var request = new AttemptExecutionChoiceRequest("review-a", "review-instance-a",
            claim.Lease!.LeaseId, claim.Lease.Fence, Choice("container", enforced: true));
        await Assert.ThrowsAsync<TaskServerConflictException>(() => store.RecordAttemptExecutionChoiceAsync(
            AttemptExecutionRoles.Review, attempt, request with { ExecutorId = "review-b" }, default));
        await store.RecordAttemptExecutionChoiceAsync(AttemptExecutionRoles.Review, attempt, request, default);

        var recorded = (await store.GetReviewAttemptAsync(attempt, default))!.Execution!;
        Assert.Equal("container", recorded.Choice.CapabilityIdentity);
        Assert.True(recorded.Choice.Enforced);

        // After the lease expired a lost reply can still replay, but no new choice is accepted.
        clock.Advance(TimeSpan.FromHours(2));
        Assert.True((await store.RecordAttemptExecutionChoiceAsync(
            AttemptExecutionRoles.Review, attempt, request, default)).Replay);
    }

    [Fact]
    public async Task Verification_attempt_records_its_choice_and_reports_it_with_the_gate_status()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-25T12:00:00Z"));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var merge = await GateVerificationAuthorityTests.CreateMergeAsync(store, clock, 1);
        await GateVerificationAuthorityTests.RegisterGateAsync(store, clock, "gate-a", "instance-a", "host-a");
        var claim = await store.ClaimGateAsync(new GateClaimRequest("gate-a", "instance-a"), "gate-a", default);
        var lease = claim.Lease!;
        var request = new AttemptExecutionChoiceRequest(lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, Choice());

        await store.RecordAttemptExecutionChoiceAsync(AttemptExecutionRoles.Verification, lease.AttemptId, request, default);

        var status = await store.GetGateStatusAsync(merge.Subject.SubjectId, default);
        var attempt = Assert.Single(status!.Attempts);
        Assert.Equal(AttemptExecutorKinds.Process, attempt.Execution!.Choice.Executor);
        Assert.Equal(lease.LeaseId, attempt.Execution.LeaseId);
    }

    [Fact]
    public async Task Expired_attempt_lease_cannot_record_a_first_choice()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-25T12:00:00Z"));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        await GateVerificationAuthorityTests.CreateMergeAsync(store, clock, 1);
        await GateVerificationAuthorityTests.RegisterGateAsync(store, clock, "gate-a", "instance-a", "host-a");
        var lease = (await store.ClaimGateAsync(new GateClaimRequest("gate-a", "instance-a"), "gate-a", default)).Lease!;
        clock.Advance(TimeSpan.FromHours(2));

        var refused = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.RecordAttemptExecutionChoiceAsync(
            AttemptExecutionRoles.Verification, lease.AttemptId,
            new AttemptExecutionChoiceRequest(lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, Choice()), default));
        Assert.Equal("stale-fence", refused.Code);
    }

    [Fact]
    public void Attempt_records_serialized_before_the_field_existed_still_deserialize()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var run = JsonSerializer.Deserialize<RunDto>(
            """{"runId":"run-1","taskId":"task-1","status":"running","runnerId":"runner","fence":3,"createdAt":"2026-12-01T00:00:00Z"}""",
            web)!;
        var gate = JsonSerializer.Deserialize<GateAttempt>(
            """{"attemptId":"gat-1","subjectId":"sub-1","attemptNumber":1,"state":"running","createdAt":"2026-12-01T00:00:00Z","fence":2}""",
            web)!;

        Assert.Null(run.Execution);
        Assert.Null(gate.Execution);
    }
}
