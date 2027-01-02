using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

public abstract class TaskServerStoreTestBase(InitializedStoreFixture fixture) : IClassFixture<InitializedStoreFixture>
{
    private protected readonly InitializedStoreFixture _fixture = fixture;

    private protected static Task AcceptSonnet55Async(TaskServerStore store, DateTime now)
        => store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", CapabilityProtocol.CurrentSchemaVersion, now, 900, 2,
            [
                new(CapabilityProtocol.CliExecution("claude"), "cli-execution", Version: "2.1.293"),
                new(CapabilityProtocol.ModelAcceptance("claude", ClaudeCliRelease.Sonnet55),
                    "model-acceptance", "ready", CredentialGeneration: "login-1",
                    CredentialObservedAt: now, ProbeSequence: 2),
            ]), "runner-a", default);

    private protected sealed class RejectCodingQuota : IWorkspaceQuotaAdmission
    {
        public Task<WorkspaceQuotaVerdict> AdmitAsync(string projectId, CancellationToken ct)
            => Task.FromResult(new WorkspaceQuotaVerdict(false, "Workspace quota reached."));
    }

    private protected sealed class SwitchableQuota(WorkspaceQuotaVerdict verdict) : IWorkspaceQuotaAdmission
    {
        public WorkspaceQuotaVerdict Verdict { get; set; } = verdict;
        public List<string> Asked { get; } = [];
        public Task<WorkspaceQuotaVerdict> AdmitAsync(string projectId, CancellationToken ct)
        {
            Asked.Add(projectId);
            return Task.FromResult(Verdict);
        }
    }

    private protected sealed class BlockingQuota : IWorkspaceQuotaAdmission
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<WorkspaceQuotaVerdict> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<WorkspaceQuotaVerdict> AdmitAsync(string projectId, CancellationToken ct)
        {
            Entered.TrySetResult();
            return Release.Task;
        }
    }

    private protected sealed class RecordingQuotaEvents : ITaskServerEventPublisher
    {
        public List<TaskServerOperationalEvent> Published { get; } = [];
        public Task PublishAsync(TaskServerOperationalEvent message, CancellationToken ct)
        {
            Published.Add(message);
            return Task.CompletedTask;
        }
    }

    private protected static Task<RunnerCapabilitySnapshotDto> AdvertiseModelsAsync(
        TaskServerStore store, ManualTimeProvider clock, long generation, long probeSequence,
        params (string Provider, string Model, string Status)[] models)
        => AdvertiseModelsAsync(store, clock, generation, probeSequence, TimeSpan.Zero, models);

    private protected static Task<RunnerCapabilitySnapshotDto> AdvertiseModelsAsync(
        TaskServerStore store, ManualTimeProvider clock, long generation, long probeSequence,
        TimeSpan runnerClockOffset, params (string Provider, string Model, string Status)[] models)
        => store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", 2, clock.GetUtcNow().UtcDateTime, 180, generation,
            models.Select(item => new AdvertisedCapabilityDto(
                CapabilityProtocol.ModelAcceptance(item.Provider, item.Model),
                "model-acceptance", item.Status, CredentialGeneration: "login-1",
                CredentialObservedAt: clock.GetUtcNow().UtcDateTime + runnerClockOffset,
                ProbeSequence: probeSequence)).ToArray()), "runner-a", default);

    private protected static Task CompleteWithModelRefusalAsync(
        TaskServerStore store, ClaimResponse claim, string idempotency)
        => CompleteWithModelRefusalAsync(
            store, claim.Run!.RunId, claim.Lease!.LeaseId, claim.Lease.Fence, idempotency);

    private protected static async Task CompleteWithModelRefusalAsync(
        TaskServerStore store, string runId, string leaseId, long fence, string idempotency)
    {
        const string frame = """
            {"type":"turn.failed","error":{"type":"invalid_request_error","message":"The gpt-6-sol model is not supported when using Codex with a ChatGPT account","status":400}}
            """;
        var decision = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
            runId, ExecutionAttemptKind.Coding, ProviderTerminalEvent: frame,
            ExitCode: 1, DurableOutputState: DurableOutputState.Missing,
            EffectiveCliType: "codex", EffectiveModel: "gpt-6-sol", EffectiveThinkingLevel: "medium"));
        Assert.Equal(ExecutionOutcomeKind.ProviderRejectedRequest, decision.Outcome);
        await store.CompleteRunAsync(runId,
            new CompleteRunRequest("runner-a", "instance-a", leaseId,
                fence, decision.Outcome.ToString(),
                IdempotencyKey: $"completion:{runId}:{idempotency}",
                Sequence: 1, OutcomeDecision: decision), "runner-a", default);
    }

    private protected static async Task HoldPrimaryOnRunnerAAsync(TaskServerStore store, string model)
    {
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", claim.Status);
        var frame = $$$"""
            {"type":"turn.failed","error":{"type":"invalid_request_error","message":"The {{{model}}} model is not supported when using Codex with a ChatGPT account","status":400}}
            """;
        var decision = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
            claim.Run!.RunId, ExecutionAttemptKind.Coding, ProviderTerminalEvent: frame,
            ExitCode: 1, DurableOutputState: DurableOutputState.Missing,
            EffectiveCliType: "codex", EffectiveModel: model, EffectiveThinkingLevel: "high"));
        await store.CompleteRunAsync(claim.Run.RunId,
            new CompleteRunRequest("runner-a", "instance-a", claim.Lease!.LeaseId,
                claim.Lease.Fence, decision.Outcome.ToString(),
                IdempotencyKey: $"completion:{claim.Run.RunId}:model-refusal",
                Sequence: 1, OutcomeDecision: decision), "runner-a", default);
        Assert.Contains(await store.ListEventsAsync(claim.Run.RunId, 0, default),
            item => item.Kind == "execution.model-capability-held");
    }

    private protected static ExecutionOutcomeDecision ProviderRefusalDecision(string runId, string model)
    {
        const string frame = """
            {"type":"turn.failed","error":{"type":"error","error":{"type":"invalid_request_error","code":"unsupported_parameter","message":"The access_programs parameter is not enabled for this organization.","param":"access_programs.cyber"},"status":400}}
            """;
        return ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
            runId,
            ExecutionAttemptKind.Coding,
            ProviderTerminalEvent: frame,
            ExitCode: 1,
            DurableOutputState: DurableOutputState.Published,
            DurableOutputReference: "refs/heads/runner/salvage/AGT-2874",
            EffectiveCliType: "codex",
            EffectiveModel: model,
            EffectiveThinkingLevel: "high"));
    }

    private protected static ResultHandoffRequest Handoff(string runId, LeaseDto lease, long sequence)
    {
        var envelope = new ImmutableResultEnvelope(
            "repo-project",
            runId,
            new string('1', 40),
            new string('2', 40),
            FencedGitRefs.ImmutableResult(runId, lease.Fence, new string('2', 40)),
            null,
            new string('3', 64));
        var digest = ResultEnvelopeDigest.Compute(envelope);
        return new ResultHandoffRequest(
            lease.RunnerId,
            lease.InstanceId,
            lease.LeaseId,
            lease.Fence,
            sequence,
            $"handoff:{runId}:{digest}",
            digest,
            envelope);
    }

    private protected static TaskServerStore Store(
        string dataDirectory,
        TimeProvider? clock = null,
        int resultRetentionDays = 30)
        => new(
            Options.Create(new TaskServerOptions
            {
                DataDirectory = dataDirectory,
                ResultRetentionDays = resultRetentionDays,
            }),
            clock ?? TimeProvider.System);

    private protected static RegisterRunnerRequest Runner(string instance)
        => new(
            "runner",
            "host-a",
            instance,
            "1.0.0",
            TaskServerProtocol.Current,
            [ReviewCapabilities.CodingExecutor]);

    private protected static void AssertCanOpenExclusively(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(stream.CanRead);
        Assert.True(stream.CanWrite);
    }

    private protected static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private protected static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var directory in Directory.EnumerateDirectories(source))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    private protected static async Task<(WorkspaceDto Workspace, ProjectDto Project, TaskDto Task)> SeedReadyTaskAsync(TaskServerStore store)
    {
        var workspace = await store.CreateWorkspaceAsync(new CreateWorkspaceRequest("Workspace"), "test", default);
        var project = await store.CreateProjectAsync(new CreateProjectRequest(workspace.WorkspaceId, "Project", "TS"), "test", default);
        var task = await store.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("Task", "Do the work", "2-ready"), "test", default);
        return (workspace, project, task);
    }
}

public sealed partial class TaskServerStoreTests(InitializedStoreFixture fixture) : TaskServerStoreTestBase(fixture)
{
}

public sealed class TaskServerModelAdmissionStoreTests(InitializedStoreFixture fixture) : TaskServerStoreTestBase(fixture)
{
    [Fact]
    public async Task Expired_Claude_sign_in_refunds_the_round_and_only_holds_that_provider_until_a_canary_passes()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 7, 9, 14, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        var round = await store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "retry-sign-in", task.Version,
                "Continue this round.", "claude-sonnet-5", "claude", "high", "continue", "automatic review follow-up"),
            "system", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, clock.GetUtcNow().UtcDateTime);
        var capability = CapabilityProtocol.ProviderAuthentication("claude");

        Task AdvertiseHealthyAsync(long generation)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            return store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
                "runner-a", "instance-a", 2, now, 900, generation,
                [new AdvertisedCapabilityDto(capability, "provider-auth", "ready",
                    CredentialGeneration: "login-1", CredentialObservedAt: now, LastRealSuccessAt: now,
                    EffectiveSource: "environment-file", HealthOutcome: "healthy",
                    CredentialHealth: "valid", ServiceAvailability: "available"),
                 new AdvertisedCapabilityDto(CapabilityProtocol.CliExecution("codex"), "cli-execution", "ready"),
                 new AdvertisedCapabilityDto(CapabilityProtocol.ProviderAuthentication("codex"), "provider-auth", "ready",
                    CredentialGeneration: "codex-login-1", CredentialObservedAt: now, LastRealSuccessAt: now,
                    EffectiveSource: "native-cli-store", HealthOutcome: "healthy",
                    CredentialHealth: "valid", ServiceAvailability: "available")],
                CredentialHealthVersion: 2), "runner-a", default);
        }

        await AdvertiseHealthyAsync(2);
        var first = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", first.Status);
        Assert.Equal(round.CommandId, first.ContinuationIntent?.Receipt.CommandId);
        await store.RenewLeaseAsync(first.Run!.RunId,
            new LeaseRenewRequest("runner-a", "instance-a", first.Lease!.LeaseId, first.Lease.Fence,
                StartedPromptSha256: first.FollowUp!.PromptSha256), "runner-a", default);
        Assert.Equal("consumed", (await store.GetContinuationIntentAsync(
            project.ProjectId, task.TaskId, round.CommandId, default))!.Status);

        clock.Advance(TimeSpan.FromSeconds(1));
        var decision = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
            first.Run.RunId, ExecutionAttemptKind.Coding, ExitCode: 1,
            StdErr: "OAuth session expired and could not be refreshed", EffectiveCliType: "claude"));
        Assert.Equal(ExecutionOutcomeKind.ProviderSignInExpired, decision.Outcome);
        await store.ReportCapabilityFailureAsync(new CapabilityFailureRequest(
            "runner-a", "instance-a", capability, decision.Outcome.ToString(), decision.Detail!,
            clock.GetUtcNow().UtcDateTime, "claude-expired", "run", first.Run.RunId, first.Lease.Fence),
            "runner-a", default);
        var completion = new CompleteRunRequest("runner-a", "instance-a", first.Lease.LeaseId,
            first.Lease.Fence, decision.Outcome.ToString(), decision.Detail,
            Sequence: 1, IdempotencyKey: "expired-sign-in", OutcomeDecision: decision);
        await store.CompleteRunAsync(first.Run.RunId, completion, "test", default);
        await store.CompleteRunAsync(first.Run.RunId, completion, "test", default);
        Assert.Equal("2-ready", (await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!.State);
        var refunded = (await store.GetContinuationIntentAsync(
            project.ProjectId, task.TaskId, round.CommandId, default))!;
        Assert.Equal("queued", refunded.Status);
        Assert.Null(refunded.ConsumedAt);
        Assert.Null(refunded.Fence);
        var inventory = await store.GetCredentialInventoryAsync("owner", default);
        Assert.Contains(inventory.Items, item => item.State == "missing" && item.Label.Contains("claude sign-in expired"));

        var codex = await store.CreateTaskAsync(project.ProjectId,
            new CreateTaskRequest("Independent Codex task", "Do the work", "2-ready"), "test", default);
        await store.SetTaskCliTypeAsync(project.ProjectId, codex.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "test", default);
        var other = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal(codex.TaskId, other.Task?.TaskId);
        Assert.NotEqual("claimed", (await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);

        clock.Advance(TimeSpan.FromSeconds(75));
        Assert.Equal("canary", (await store.ReserveProviderCanaryAsync("runner-a", "instance-a", "claude", default)).Reason);
        clock.Advance(TimeSpan.FromSeconds(1));
        await AdvertiseHealthyAsync(3);
        var resumed = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal(task.TaskId, resumed.Task?.TaskId);
        Assert.Equal(round.CommandId, resumed.ContinuationIntent?.Receipt.CommandId);
        Assert.Equal(first.FollowUp.Prompt, resumed.FollowUp!.Prompt);
    }

    [Theory]
    [InlineData(false, "claude-sonnet-5")]
    [InlineData(true, ClaudeCliRelease.Sonnet55)]
    public async Task Capacity_on_one_host_switches_to_sibling_then_cross_provider_equivalent(
        bool acceptsSonnet55, string expectedEquivalent)
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 2, 15, 37, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest("gpt-6-sol", 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, clock.GetUtcNow().UtcDateTime);
        if (acceptsSonnet55) await AcceptSonnet55Async(store, clock.GetUtcNow().UtcDateTime);

        async Task CompleteCapacityAsync(ClaimResponse claim, string model, int round)
        {
            var decision = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
                claim.Run!.RunId, ExecutionAttemptKind.Coding,
                StdErr: "Selected model is at capacity.\nRetry failed: too many requests (HTTP 429).",
                ExitCode: 1, SessionState: ExecutionSessionState.Resumable,
                SessionId: $"thread-{round}", EffectiveCliType: "codex", EffectiveModel: model,
                EffectiveThinkingLevel: "medium",
                ModelCapacityRetryAttempts: ExecutionOutcomeAdapter.MaxModelCapacityRetryAttempts));
            Assert.Equal(ExecutionOutcomeKind.TransientModelCapacity, decision.Outcome);
            var captured = new SessionContinuationLedgerEntry(
                claim.Run.RunId, task.TaskKey, "codex", "repo", "tree", "branch",
                null, null, null, null, $"thread-{round}", "fresh-run", null, false, 0,
                null, null, null, null, null, clock.GetUtcNow().UtcDateTime, Model: model, ThinkingLevel: "medium");
            await store.CompleteRunAsync(claim.Run.RunId, new CompleteRunRequest(
                "runner-a", "instance-a", claim.Lease!.LeaseId, claim.Lease.Fence,
                decision.Outcome.ToString(),
                IdempotencyKey: $"capacity-{round}", Sequence: 1, OutcomeDecision: decision, SessionContinuation: captured,
                SalvageBranch: $"refs/heads/agent-studio/salvage/capacity-{round}",
                SalvageCommitSha: new string((char)('a' + round), 40)), "test", default);
        }

        var first = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", first.Status);
        await CompleteCapacityAsync(first, "gpt-6-sol", 0);
        var sibling = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", sibling.Status);
        Assert.Equal(CodexRoutingPolicy.StandardModel, sibling.ModelFallback?.To);
        await CompleteCapacityAsync(sibling, CodexRoutingPolicy.StandardModel, 1);
        var equivalent = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", equivalent.Status);
        Assert.Equal("claude", equivalent.ModelFallback?.CliType);
        Assert.Equal(expectedEquivalent, equivalent.ModelFallback?.To);
        Assert.Null(equivalent.PreviousSession);
    }

    [Theory]
    [InlineData(false, "claude-sonnet-5")]
    [InlineData(true, ClaudeCliRelease.Sonnet55)]
    public async Task Unauthorized_provider_switches_only_claims_on_that_host(
        bool acceptsSonnet55, string expectedEquivalent)
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 2, 16, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, firstTask) = await SeedReadyTaskAsync(store);
        var secondTask = await store.CreateTaskAsync(project.ProjectId,
            new CreateTaskRequest("Second task", "Do the work", "2-ready"), "test", default);
        foreach (var task in new[] { firstTask, secondTask })
        {
            await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
                new SetTaskCliTypeRequest("codex", 0), "operator", default);
            await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
                new SetTaskModelRequest("gpt-6-sol", 1), "operator", default);
        }
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await store.RegisterRunnerAsync("runner-b", Runner("instance-b") with { HostId = "host-b" },
            "test", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, clock.GetUtcNow().UtcDateTime);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, clock.GetUtcNow().UtcDateTime,
            "runner-b", "instance-b");
        var providerKey = CapabilityProtocol.ProviderAuthentication("codex");
        if (acceptsSonnet55) await AcceptSonnet55Async(store, clock.GetUtcNow().UtcDateTime);
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", 2, clock.GetUtcNow().UtcDateTime, 900, 3,
            [new AdvertisedCapabilityDto(providerKey, "provider-auth", "ready", Signal: "ok")]),
            "runner-a", default);
        await store.ReportCapabilityFailureAsync(new CapabilityFailureRequest(
            "runner-a", "instance-a", providerKey, "ProviderUnauthorized",
            "Codex returned 401", clock.GetUtcNow().UtcDateTime, "unauthorized-a"),
            "runner-a", default);

        var healthyHost = await store.ClaimAsync(new ClaimRequest("runner-b", "instance-b"),
            "test", default);
        Assert.Equal("claimed", healthyHost.Status);
        Assert.Null(healthyHost.ModelFallback);
        var affectedHost = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"),
            "test", default);
        Assert.Equal("claimed", affectedHost.Status);
        Assert.Equal("claude", affectedHost.ModelFallback?.CliType);
        Assert.Equal(expectedEquivalent, affectedHost.ModelFallback?.To);
    }

    [Fact]
    public async Task Haiku55_low_capacity_falls_back_to_accepted_Haiku45_at_low_effort()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("claude", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest(ClaudeCliRelease.Haiku55, 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var now = clock.GetUtcNow().UtcDateTime;
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", CapabilityProtocol.CurrentSchemaVersion, now, 900, 1,
            [
                new(CapabilityProtocol.CliExecution("claude"), "cli-execution", Version: "2.1.293"),
                .. new[] { ClaudeCliRelease.Haiku55, "claude-haiku-4-5" }.Select(model =>
                    new AdvertisedCapabilityDto(CapabilityProtocol.ModelAcceptance("claude", model),
                        "model-acceptance", "ready", CredentialGeneration: "login-1",
                        CredentialObservedAt: now, ProbeSequence: 1)),
            ]), "runner-a", default);

        var request = new ClaimRequest("runner-a", "instance-a");
        var first = await store.ClaimAsync(request, "test", default);
        Assert.Equal("claimed", first.Status);
        var outcome = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(first.Run!.RunId,
            ExecutionAttemptKind.Coding, StdErr: "Selected model is at capacity. Please try a different model.",
            ExitCode: 1, EffectiveCliType: "claude", EffectiveModel: ClaudeCliRelease.Haiku55,
            EffectiveThinkingLevel: "low", ModelCapacityRetryAttempts: ExecutionOutcomeAdapter.MaxModelCapacityRetryAttempts));
        Assert.Equal(ExecutionOutcomeKind.TransientModelCapacity, outcome.Outcome);
        await store.CompleteRunAsync(first.Run.RunId, new CompleteRunRequest(
            "runner-a", "instance-a", first.Lease!.LeaseId, first.Lease.Fence, outcome.Outcome.ToString(),
            IdempotencyKey: "haiku-capacity", Sequence: 1, OutcomeDecision: outcome,
            SalvageBranch: "refs/heads/agent-studio/salvage/haiku-capacity",
            SalvageCommitSha: new string('a', 40)), "test", default);

        var fallback = await store.ClaimAsync(request, "test", default);
        Assert.Equal("claimed", fallback.Status);
        Assert.Equal("claude-haiku-4-5", fallback.ModelFallback?.To);
        Assert.Equal("low", fallback.ModelFallback?.ThinkingLevel);
    }

    [Fact]
    public async Task Exhausted_model_capacity_requeues_from_salvage_without_a_capability_hold()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", claim.Status);
        var salvageSha = new string('a', 40);
        const string salvageRef = "refs/heads/agent-studio/salvage/capacity-test";
        var decision = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
            claim.Run!.RunId,
            ExecutionAttemptKind.Coding,
            StdErr: "Selected model is at capacity. Please try a different model.",
            ExitCode: 1,
            SessionState: ExecutionSessionState.Resumable,
            SessionId: "thread-capacity",
            ModelCapacityRetryAttempts: ExecutionOutcomeAdapter.MaxModelCapacityRetryAttempts));
        Assert.Equal(ExecutionOutcomeKind.TransientModelCapacity, decision.Outcome);
        await store.CompleteRunAsync(claim.Run.RunId, new CompleteRunRequest(
            "runner-a", "instance-a", claim.Lease!.LeaseId, claim.Lease.Fence,
            decision.Outcome.ToString(),
            IdempotencyKey: "completion-capacity", Sequence: 1,
            OutcomeDecision: decision,
            SalvageBranch: salvageRef, SalvageCommitSha: salvageSha), "test", default);

        Assert.Equal("2-ready", (await store.GetTaskAsync(project.ProjectId, task.TaskKey, default))!.State);
        var next = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", next.Status);
        Assert.Equal(salvageRef, next.ContinuationBaseRef);
        Assert.Equal(salvageSha, next.ContinuationBaseSha);
    }

    [Fact]
    public async Task Quota_refusal_blocks_new_coding_claim_without_changing_ready_task()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 27, 12, 0, 0, TimeSpan.Zero));
        var seed = Store(temp.Path, clock);
        await seed.InitializeAsync();
        await SeedReadyTaskAsync(seed);
        await seed.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var guarded = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            clock, new ApplicationResultFinalizationSummaryGenerator(), null, null, new RejectCodingQuota());
        await guarded.InitializeAsync();
        // The startup warm-up fills the verdict cache; claims read only the cache.
        await guarded.StartWorkspaceQuotaRefreshesAsync("test");
        await guarded.WorkspaceQuotaRefreshesIdle();
        var refused = await guarded.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        await guarded.WorkspaceQuotaRefreshesIdle();
        Assert.Equal("empty", refused.Status);
        Assert.Contains("quota", refused.PlacementReason!, StringComparison.OrdinalIgnoreCase);
        var resumed = Store(temp.Path, clock);
        await resumed.InitializeAsync();
        Assert.Equal("claimed", (await resumed.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);
    }

    [Fact]
    public async Task Unconfigured_meter_claims_without_quota_events_and_reports_admission_off()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 27, 12, 0, 0, TimeSpan.Zero));
        var seed = Store(temp.Path, clock);
        await seed.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(seed);
        await seed.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var events = new RecordingQuotaEvents();
        var unmetered = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            clock, new ApplicationResultFinalizationSummaryGenerator(), events, null);
        await unmetered.InitializeAsync();
        var claim = await unmetered.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", claim.Status);
        Assert.Null(claim.Message);
        var timeline = await unmetered.GetTaskTimelineAsync(project.ProjectId, task.TaskId, default);
        Assert.DoesNotContain(timeline.Entries, entry => entry.EventKind?.StartsWith("quota.") == true);
        Assert.DoesNotContain(events.Published, evt => evt.Kind.StartsWith("quota.", StringComparison.Ordinal));
        Assert.Equal(WorkspaceQuotaAdmissionStates.Off, unmetered.Status().QuotaAdmission);
    }

    [Fact]
    public async Task Unreachable_meter_raises_one_event_per_outage_and_one_on_recovery()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 27, 12, 0, 0, TimeSpan.Zero));
        var seed = Store(temp.Path, clock);
        await seed.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(seed);
        await seed.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var events = new RecordingQuotaEvents();
        // The backend answers an unresolved project the same way: allowed, meter unavailable.
        var meter = new SwitchableQuota(new WorkspaceQuotaVerdict(true, "Project is unknown to the quota meter.", true));
        var guarded = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            clock, new ApplicationResultFinalizationSummaryGenerator(), events, null, meter);
        await guarded.InitializeAsync();
        await guarded.StartWorkspaceQuotaRefreshesAsync("test");
        await guarded.WorkspaceQuotaRefreshesIdle();

        var claim = await guarded.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        await guarded.WorkspaceQuotaRefreshesIdle();
        Assert.Equal("claimed", claim.Status);
        Assert.Contains("unknown", claim.Message!, StringComparison.Ordinal);
        Assert.Equal(["Project"], meter.Asked);
        Assert.Single(events.Published, evt => evt.Kind == "quota.meter-unavailable");
        Assert.Single((await guarded.GetTaskTimelineAsync(project.ProjectId, task.TaskId, default)).Entries,
            entry => entry.EventKind == "quota.meter-unavailable");
        Assert.Equal(WorkspaceQuotaAdmissionStates.Unreachable, guarded.Status().QuotaAdmission);

        // Still down after the TTL: asked again in the background, no second event.
        await seed.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("Next", "More work", "2-ready"), "test", default);
        clock.Advance(TimeSpan.FromSeconds(31));
        await guarded.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        await guarded.WorkspaceQuotaRefreshesIdle();
        Assert.Equal(2, meter.Asked.Count);
        Assert.Single(events.Published, evt => evt.Kind == "quota.meter-unavailable");

        await seed.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("Last", "More work", "2-ready"), "test", default);
        meter.Verdict = new WorkspaceQuotaVerdict(true, null);
        clock.Advance(TimeSpan.FromSeconds(31));
        await guarded.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        await guarded.WorkspaceQuotaRefreshesIdle();
        await guarded.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        await guarded.WorkspaceQuotaRefreshesIdle();
        Assert.Equal(3, meter.Asked.Count);
        Assert.Single(events.Published, evt => evt.Kind == "quota.meter-recovered");
        Assert.Equal(WorkspaceQuotaAdmissionStates.On, guarded.Status().QuotaAdmission);
    }

    [Fact]
    public async Task Slow_quota_admission_does_not_hold_the_write_gate()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 27, 12, 0, 0, TimeSpan.Zero));
        var seed = Store(temp.Path, clock);
        await seed.InitializeAsync();
        await SeedReadyTaskAsync(seed);
        await seed.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var meter = new BlockingQuota();
        var guarded = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            clock, new ApplicationResultFinalizationSummaryGenerator(), null, null, meter);
        await guarded.InitializeAsync();

        // The claim starts the verdict refresh and completes while the meter is still answering.
        var claim = await guarded.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default)
            .WaitAsync(TimeSpan.FromSeconds(30));
        await meter.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("claimed", claim.Status);
        Assert.Null(claim.Message);
        // A write on the same store also finishes while the meter is blocked.
        await guarded.RegisterRunnerAsync("runner-b", Runner("instance-b"), "test", default)
            .WaitAsync(TimeSpan.FromSeconds(30));
        var refresh = guarded.WorkspaceQuotaRefreshesIdle();
        Assert.False(refresh.IsCompleted);
        meter.Release.SetResult(new WorkspaceQuotaVerdict(true, null));
        await refresh.WaitAsync(TimeSpan.FromSeconds(30));
    }
}

public sealed class TaskServerContinuationStoreTests(InitializedStoreFixture fixture) : TaskServerStoreTestBase(fixture)
{
    [Fact]
    public async Task Steering_feedback_rebuilds_the_same_command_and_attempt_in_all_read_views_after_restart()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        var instruction = new ContinuationIntentRequest(1, "receipt-round-1", task.Version,
            "Continue this task", null, null, null, "continue", "operator correction");
        await store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            instruction, "human:owner", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        await store.RenewLeaseAsync(claim.Run!.RunId,
            new LeaseRenewRequest("runner-a", "instance-a", claim.Lease!.LeaseId,
                claim.Lease.Fence, StartedPromptSha256: claim.FollowUp!.PromptSha256),
            "runner-a", default);

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        var feedback = (await restarted.GetSteeringFeedbackAsync(project.ProjectId, task.TaskId, default))!;
        var receipt = Assert.Single(feedback.History, fact => fact.CommandId == instruction.CommandId);
        Assert.Equal("consumed", receipt.State);
        Assert.Equal(claim.Run.RunId, receipt.AttemptId);
        Assert.Equal(receipt, feedback.Current);
        var timeline = await restarted.GetTaskTimelineAsync(project.ProjectId, task.TaskId, default);
        Assert.Single(timeline.Entries, entry => entry.SteeringFeedback?.CommandId == instruction.CommandId);
        var feed = await restarted.GetOrchestratorFeedAsync(500, default);
        Assert.Single(feed.Entries, entry => entry.SteeringFeedback?.CommandId == instruction.CommandId);

        var current = (await restarted.GetTaskAsync(project.ProjectId, task.TaskId, default))!;
        await restarted.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            instruction with { CommandId = "receipt-round-2", ExpectedTaskVersion = current.Version,
                Prompt = "Later correction" }, "human:owner", default);
        feedback = (await restarted.GetSteeringFeedbackAsync(project.ProjectId, task.TaskId, default))!;
        Assert.Equal("receipt-round-2", feedback.Current?.CommandId);
    }

    [Fact]
    public async Task Follow_up_is_reserved_on_claim_and_consumed_only_after_worker_start_acknowledgement()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        const string prompt = "Apply the operator's final correction.";
        await store.ContinueTaskAsync(
            project.ProjectId,
            task.TaskId,
            new ContinueTaskRequest(prompt, Mode: "steer"),
            "human:owner",
            default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);

        var claim = await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default);

        Assert.Equal("claimed", claim.Status);
        Assert.Equal(prompt, claim.FollowUp!.Prompt);
        Assert.Equal("steer", claim.FollowUp.Mode);
        Assert.Equal(FollowUpPromptDigest.Compute(prompt), claim.FollowUp.PromptSha256);
        Assert.Equal(claim.Run!.RunId, claim.FollowUp.ClaimId);

        await store.RenewLeaseAsync(
            claim.Run!.RunId,
            new LeaseRenewRequest(
                "runner-a",
                "instance-a",
                claim.Lease!.LeaseId,
                claim.Lease.Fence,
                StartedPromptSha256: claim.FollowUp.PromptSha256),
            "runner-a",
            default);

        var history = await store.GetTaskHistoryAsync(project.ProjectId, task.TaskId, 0, default);
        var delivered = Assert.Single(history!.Audit, row => row.Action == "follow-up.delivered");
        Assert.Equal(claim.Run.RunId, delivered.TargetId);
        Assert.Contains(claim.FollowUp.PromptSha256, delivered.DetailJson, StringComparison.Ordinal);
        Assert.Contains("steer", delivered.DetailJson, StringComparison.Ordinal);
        Assert.Contains("human:owner", delivered.DetailJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Follow_up_saved_before_continuation_intents_is_still_delivered_on_worker_start()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        const string prompt = "Follow-up saved by an older server.";
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO pending_follow_ups(task_id, state, prompt, mode, prompt_sha256, saved_at, saved_reason, author)
                VALUES ($task, 'queued', $prompt, 'continue', $sha, '2026-09-20T10:00:00.0000000+00:00', 'operator', 'human:owner');
                """;
            command.Parameters.AddWithValue("$task", task.TaskId);
            command.Parameters.AddWithValue("$prompt", prompt);
            command.Parameters.AddWithValue("$sha", FollowUpPromptDigest.Compute(prompt));
            await command.ExecuteNonQueryAsync();
        }
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Null(claim.ContinuationIntent);
        Assert.Equal(prompt, claim.FollowUp!.Prompt);

        await store.RenewLeaseAsync(
            claim.Run!.RunId,
            new LeaseRenewRequest("runner-a", "instance-a", claim.Lease!.LeaseId, claim.Lease.Fence,
                StartedPromptSha256: claim.FollowUp.PromptSha256),
            "runner-a",
            default);

        var history = await store.GetTaskHistoryAsync(project.ProjectId, task.TaskId, 0, default);
        var delivered = Assert.Single(history!.Audit, row => row.Action == "follow-up.delivered");
        Assert.Equal(claim.Run.RunId, delivered.TargetId);
        Assert.DoesNotContain(history.Audit, row => row.Action == "continuation.consumed");
        await using var verify = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await verify.OpenAsync();
        Assert.Equal(0L, Scalar(verify, "SELECT count(*) FROM pending_follow_ups;"));
    }

    [Fact]
    public async Task Follow_up_is_restored_when_claimed_worker_is_lost_before_start()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        const string prompt = "Retry this exact follow-up.";
        await store.ContinueTaskAsync(
            project.ProjectId,
            task.TaskId,
            new ContinueTaskRequest(prompt),
            "human:owner",
            default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var first = await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default);

        await store.ReleaseLeaseAsync(
            first.Run!.RunId,
            new LeaseReleaseRequest(
                "runner-a", "instance-a", first.Lease!.LeaseId, first.Lease.Fence,
                "runner-process-missing"),
            "runner-a",
            default);
        var retry = await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default);

        Assert.Equal("claimed", retry.Status);
        Assert.Equal(prompt, retry.FollowUp!.Prompt);
        Assert.Equal(FollowUpPromptDigest.Compute(prompt), retry.FollowUp.PromptSha256);
        Assert.Equal(retry.Run!.RunId, retry.FollowUp.ClaimId);
        Assert.NotEqual(first.FollowUp!.ClaimId, retry.FollowUp.ClaimId);
    }

    [Fact]
    public async Task Terminal_move_supersedes_a_queued_follow_up()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.ContinueTaskAsync(
            project.ProjectId,
            task.TaskId,
            new ContinueTaskRequest("No longer needed."),
            "human:owner",
            default);

        await store.MoveTaskAsync(
            project.ProjectId,
            task.TaskId,
            new MoveTaskRequest("6-completed"),
            "human:owner",
            default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default);

        Assert.Equal("empty", claim.Status);
        var history = await store.GetTaskHistoryAsync(project.ProjectId, task.TaskId, 0, default);
        Assert.Contains(history!.Audit, row => row.Action == "follow-up.superseded");
    }

    [Theory]
    [InlineData(CodexCliRelease.Gpt62Sol, "low")]
    [InlineData(CodexCliRelease.Gpt62Sol, "xhigh")]
    [InlineData(CodexCliRelease.Gpt62Sol, "max")]
    [InlineData(CodexCliRelease.Gpt62Sol, "ultra")]
    [InlineData(CodexCliRelease.Gpt62Astra, "high")]
    [InlineData(CodexCliRelease.Gpt62Astra, "ultra")]
    public async Task Gpt62Continuation_KeepsExplicitModelAndEffort(string model, string level)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        var receipt = await store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "gpt62-continue", task.Version,
                "Continue the design comparison", model, "codex", level, "continue", "operator"),
            "operator", default);
        var intent = await store.GetContinuationIntentAsync(project.ProjectId, task.TaskId, "gpt62-continue", default);
        Assert.NotNull(intent);
        Assert.True(receipt.ExplicitSelection);
        Assert.Equal(model, intent.Model);
        Assert.Equal("codex", intent.CliType);
        Assert.Equal(level, intent.ThinkingLevel);
        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        Assert.Equal(intent, await restarted.GetContinuationIntentAsync(
            project.ProjectId, task.TaskId, "gpt62-continue", default));
    }

    [Theory]
    [InlineData("claude-fable-5-2", "low")]
    [InlineData("claude-fable-5-2", "medium")]
    [InlineData("claude-fable-5-2", "high")]
    [InlineData("claude-fable-5-2", "xhigh")]
    [InlineData("claude-fable-5-2", "max")]
    [InlineData(ClaudeCliRelease.Haiku55, "low")]
    public async Task ClaudeContinuation_KeepsExplicitModelAndEffort(string model, string level)
    {
        using var temp = new TempDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        var receipt = await store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "claude-continue", task.Version,
                "Continue the deployment view", model, "claude", level, "continue", "operator"),
            "operator", default);
        var intent = await store.GetContinuationIntentAsync(project.ProjectId, task.TaskId, "claude-continue", default);
        Assert.NotNull(intent);
        Assert.True(receipt.ExplicitSelection);
        Assert.Equal(model, intent.Model);
        Assert.Equal("claude", intent.CliType);
        Assert.Equal(level, intent.ThinkingLevel);
        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        var durable = await restarted.GetContinuationIntentAsync(project.ProjectId, task.TaskId, "claude-continue", default);
        Assert.Equal(intent, durable);
    }

    [Fact]
    public async Task Continuation_rounds_are_ordered_idempotent_and_bound_to_one_run()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SubmitContinuationIntentAsync(
            project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "invalid-thinking", task.Version,
                "Instruction", "gpt-5.6-sol", "codex", "unbounded", "continue", "operator"),
            "operator", default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SubmitContinuationIntentAsync(
            project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "invalid-model", task.Version,
                "Instruction", "not-in-policy", "codex", null, "continue", "operator"),
            "operator", default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SubmitContinuationIntentAsync(
            project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "invalid-cli", task.Version,
                "Instruction", "gpt-5.6-sol", "gemini", null, "continue", "operator"),
            "operator", default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SubmitContinuationIntentAsync(
            project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "mismatched-cli", task.Version,
                "Instruction", "gpt-5.6-sol", "claude", null, "continue", "operator"),
            "operator", default));
        Assert.Null(await store.GetContinuationIntentAsync(project.ProjectId, task.TaskId,
            "invalid-thinking", default));
        var first = new ContinuationIntentRequest(1, "continue-1", task.Version,
            "First instruction", "gpt-5.6-sol", "codex", "xhigh", "continue", "operator follow-up");
        var receipt1 = await store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            first, "operator", default);
        var receipt2 = await store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            first with { CommandId = "continue-2", ExpectedTaskVersion = receipt1.ResultTaskVersion,
                Prompt = "Second instruction", Model = null, CliType = null, ThinkingLevel = null },
            "operator", default);
        Assert.Equal(1, receipt1.Round);
        Assert.Equal(2, receipt2.Round);
        Assert.True(receipt1.ExplicitSelection);
        Assert.False(receipt2.ExplicitSelection);
        Assert.False(string.IsNullOrWhiteSpace(receipt1.PolicyVersion));
        Assert.Equal(new[] { "continue-1", "continue-2" },
            (await store.ListContinuationIntentsAsync(project.ProjectId, task.TaskId, default))
                .Select(item => item.Receipt.CommandId));
        Assert.Equal(receipt1, await store.SubmitContinuationIntentAsync(
            project.ProjectId, task.TaskId, first, "operator", default));
        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
                first with { Prompt = "Different" }, "operator", default));
        Assert.Equal("continuation-command-conflict", conflict.Code);
        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
                first with { CommandId = "continue-stale" }, "operator", default));
        Assert.Equal("continuation-task-stale", stale.Code);

        // A restart after acceptance retains both ordered rounds.
        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        Assert.Equal("queued", (await restarted.GetContinuationIntentAsync(
            project.ProjectId, task.TaskId, "continue-2", default))!.Status);
        await restarted.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(restarted, task.CreatedAt);
        var claim = await restarted.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("continue-1", claim.ContinuationIntent?.Receipt.CommandId);
        Assert.Equal("First instruction", claim.FollowUp!.Prompt);
        Assert.Equal(claim.Run!.RunId, claim.FollowUp.ClaimId);
        // The explicit selection is delivered exactly as submitted.
        Assert.Equal("gpt-5.6-sol", claim.ContinuationIntent!.Model);
        Assert.Equal("xhigh", claim.ContinuationIntent.ThinkingLevel);
        Assert.Equal(new ContinuationSelectionMask(true, true, true), claim.ContinuationIntent.Selection);

        // Only the prompt reserved by this run can consume the round.
        var mismatch = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            restarted.RenewLeaseAsync(claim.Run.RunId,
                new LeaseRenewRequest("runner-a", "instance-a", claim.Lease!.LeaseId, claim.Lease.Fence,
                    StartedPromptSha256: FollowUpPromptDigest.Compute("Second instruction")),
                "runner-a", default));
        Assert.Equal("follow-up-prompt-mismatch", mismatch.Code);
        Assert.Equal("claimed", (await restarted.GetContinuationIntentAsync(
            project.ProjectId, task.TaskId, "continue-1", default))!.Status);

        // A typed prelaunch failure preserves the unconsumed continuation.
        await restarted.ReleaseLeaseAsync(claim.Run.RunId,
            new LeaseReleaseRequest("runner-a", "instance-a", claim.Lease!.LeaseId,
                claim.Lease.Fence, "runner-environment-preparation-failed",
                Detail: "fatal: not a git repository"), "runner-a", default);
        Assert.Equal("2-ready", (await restarted.GetTaskAsync(
            project.ProjectId, task.TaskId, default))!.State);
        Assert.Equal("queued", (await restarted.GetContinuationIntentAsync(
            project.ProjectId, task.TaskId, "continue-1", default))!.Status);
        var retryClaim = await restarted.ClaimAsync(new ClaimRequest("runner-a", "instance-a"),
            "test", default);
        Assert.Equal("continue-1", retryClaim.ContinuationIntent?.Receipt.CommandId);
        Assert.Equal(retryClaim.Run!.RunId, retryClaim.FollowUp!.ClaimId);
        // The released run no longer holds authority to consume it.
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            restarted.RenewLeaseAsync(claim.Run.RunId,
                new LeaseRenewRequest("runner-a", "instance-a", claim.Lease.LeaseId, claim.Lease.Fence,
                    StartedPromptSha256: claim.FollowUp.PromptSha256), "runner-a", default));

        var acknowledgement = new LeaseRenewRequest("runner-a", "instance-a",
            retryClaim.Lease!.LeaseId, retryClaim.Lease.Fence,
            StartedPromptSha256: retryClaim.FollowUp.PromptSha256);
        await restarted.RenewLeaseAsync(retryClaim.Run.RunId, acknowledgement, "runner-a", default);
        var consumed = (await restarted.GetContinuationIntentAsync(
            project.ProjectId, task.TaskId, "continue-1", default))!;
        Assert.Equal("consumed", consumed.Status);
        Assert.Equal(retryClaim.Run.RunId, consumed.RunId);
        Assert.Equal(retryClaim.Lease.Fence, consumed.Fence);
        Assert.NotNull(consumed.ConsumedAt);
        // A repeated start acknowledgement keeps the first receipt.
        await restarted.RenewLeaseAsync(retryClaim.Run.RunId, acknowledgement, "runner-a", default);
        Assert.Equal(consumed, await restarted.GetContinuationIntentAsync(
            project.ProjectId, task.TaskId, "continue-1", default));
        var history = await restarted.GetTaskHistoryAsync(project.ProjectId, task.TaskId, 0, default);
        Assert.Single(history!.Audit, row => row.Action == "continuation.consumed");

        Assert.Equal("queued", (await restarted.GetContinuationIntentAsync(
            project.ProjectId, task.TaskId, "continue-2", default))!.Status);
        await restarted.CompleteRunAsync(retryClaim.Run.RunId,
            new CompleteRunRequest("runner-a", "instance-a", retryClaim.Lease.LeaseId,
                retryClaim.Lease.Fence, ExecutionOutcomeKind.LaunchFailure.ToString(),
                IdempotencyKey: "continuation-first-complete", Sequence: 1), "runner-a", default);
        var secondClaim = await restarted.ClaimAsync(new ClaimRequest("runner-a", "instance-a"),
            "test", default);
        Assert.Equal("continue-2", secondClaim.ContinuationIntent?.Receipt.CommandId);
        Assert.Equal("Second instruction", secondClaim.FollowUp!.Prompt);
        Assert.Equal(new ContinuationSelectionMask(false, false, false), secondClaim.ContinuationIntent!.Selection);
        Assert.Equal("consumed", (await restarted.GetContinuationIntentAsync(
            project.ProjectId, task.TaskId, "continue-1", default))!.Status);
    }

    [Fact]
    public async Task Untiered_known_model_can_be_explicitly_pinned_without_policy_rewriting()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("claude", 0), "operator", default);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SubmitContinuationIntentAsync(
            project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "implicit-cli-mismatch", task.Version,
                "Continue", "gpt-6-sol", null, null, "continue", "operator"),
            "operator", default));

        var receipt = await store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "explicit-untiered", task.Version,
                "Continue", "gpt-6-sol", "codex", null, "continue", "operator"),
            "operator", default);
        var projection = await store.GetContinuationIntentAsync(project.ProjectId, task.TaskId,
            receipt.CommandId, default);

        Assert.Equal("gpt-6-sol", projection!.Model);
        Assert.Equal(new ContinuationSelectionMask(true, true, false), projection.Selection);
        Assert.True(receipt.ExplicitSelection);
    }

    [Theory]
    [InlineData("gpt-6-sol")]
    public async Task Model_only_continuation_without_a_studio_cli_snapshots_its_policy_provider(string model)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);

        var receipt = await store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "model-only-provider", task.Version,
                "Continue", model, null, null, "continue", "operator"),
            "operator", default);
        var projection = await store.GetContinuationIntentAsync(project.ProjectId, task.TaskId,
            receipt.CommandId, default);

        Assert.Equal("codex", projection!.CliType);
        Assert.Equal(new ContinuationSelectionMask(true, false, false), projection.Selection);
    }

    [Fact]
    public async Task Thinking_only_continuation_without_a_studio_cli_requires_one_policy_provider()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);

        var receipt = await store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "thinking-only-provider", task.Version,
                "Continue", null, null, "ultra", "continue", "operator"),
            "operator", default);
        var projection = await store.GetContinuationIntentAsync(project.ProjectId, task.TaskId,
            receipt.CommandId, default);

        Assert.Equal("codex", projection!.CliType);
        Assert.Equal(new ContinuationSelectionMask(false, false, true), projection.Selection);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SubmitContinuationIntentAsync(
            project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "ambiguous-thinking-provider", receipt.ResultTaskVersion,
                "Continue again", null, null, "xhigh", "continue", "operator"),
            "operator", default));
    }

    [Fact]
    public async Task Continuation_claim_survives_server_restart_without_false_consumption()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "restart-claim", task.Version,
                "Recover this instruction", null, null, null, "continue", "operator"),
            "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"),
            "runner-a", default);

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        var projection = await restarted.GetContinuationIntentAsync(project.ProjectId,
            task.TaskId, "restart-claim", default);
        Assert.Equal("claimed", projection!.Status);
        Assert.Equal(claim.Run!.RunId, projection.RunId);
        Assert.Equal(claim.Lease!.Fence, projection.Fence);
        Assert.Null(projection.ConsumedAt);
    }

    [Fact]
    public async Task Terminal_move_explicitly_supersedes_every_waiting_continuation_round()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        var first = await store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "late-1", task.Version,
                "First late round", null, null, null, "continue", "operator"),
            "operator", default);
        await store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "late-2", first.ResultTaskVersion,
                "Second late round", null, null, null, "continue", "operator"),
            "operator", default);

        await store.MoveTaskAsync(project.ProjectId, task.TaskId,
            new MoveTaskRequest("6-completed"), "human:owner", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);

        Assert.Equal("empty", (await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);
        Assert.All(await store.ListContinuationIntentsAsync(project.ProjectId, task.TaskId, default),
            round => Assert.Equal("superseded", round.Status));
        var history = await store.GetTaskHistoryAsync(project.ProjectId, task.TaskId, 0, default);
        var superseded = Assert.Single(history!.Audit, row => row.Action == "follow-up.superseded");
        Assert.Contains("late-1", superseded.DetailJson, StringComparison.Ordinal);
        Assert.Contains("late-2", superseded.DetailJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Steering_rejects_stale_generation_without_mutation_and_preserves_actor_reason()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        var accepted = await store.ApplySteeringActionAsync(project.ProjectId, task.TaskId,
            new SteeringActionRequest(1, "park-1", "park", task.Version, 0, "operator hold"),
            "engine-a", default);
        Assert.Equal("0-backlog", accepted.ResultState);
        Assert.Equal("engine-a", accepted.Actor);
        Assert.Equal("operator hold", accepted.Reason);
        Assert.Equal(accepted, await store.GetSteeringActionAsync(project.ProjectId, task.TaskId, "park-1", default));

        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ApplySteeringActionAsync(project.ProjectId, task.TaskId,
                new SteeringActionRequest(1, "queue-stale", "queue", task.Version, 0, "old view"),
                "engine-a", default));
        Assert.Equal("steering-generation-stale", stale.Code);
        var current = await store.GetTaskAsync(project.ProjectId, task.TaskId, default);
        Assert.Equal("0-backlog", current!.State);
        Assert.Equal(task.Version + 1, current.Version);
        Assert.Null(await store.GetSteeringActionAsync(project.ProjectId, task.TaskId, "queue-stale", default));

        var replay = await store.ApplySteeringActionAsync(project.ProjectId, task.TaskId,
            new SteeringActionRequest(1, "park-1", "park", task.Version, 0, "operator hold"),
            "engine-a", default);
        Assert.Equal(accepted, replay);

        await store.ApplySteeringActionAsync(project.ProjectId, task.TaskId,
            new SteeringActionRequest(1, "queue-1", "queue", current.Version, 0, "resume"),
            "engine-a", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "runner-a", default);
        Assert.Equal("claimed", claim.Status);
        var duringRun = await store.GetTaskAsync(project.ProjectId, task.TaskId, default);
        var beforeHistory = await store.GetTaskHistoryAsync(project.ProjectId, task.TaskId, 0, default);
        var staleFence = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ApplySteeringActionAsync(project.ProjectId, task.TaskId,
                new SteeringActionRequest(1, "park-old-fence", "park", duringRun!.Version, 0, "stale fence"),
                "engine-a", default));
        Assert.Equal("steering-generation-stale", staleFence.Code);
        var active = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ApplySteeringActionAsync(project.ProjectId, task.TaskId,
                new SteeringActionRequest(1, "park-active", "park", duringRun!.Version, claim.Lease!.Fence, "active run"),
                "engine-a", default));
        Assert.Equal("task-attempt-active", active.Code);
        Assert.Equal(duringRun, await store.GetTaskAsync(project.ProjectId, task.TaskId, default));
        var afterHistory = await store.GetTaskHistoryAsync(project.ProjectId, task.TaskId, 0, default);
        Assert.Equal(beforeHistory!.Runs, afterHistory!.Runs);
    }

    [Fact]
    public async Task Completed_session_evidence_survives_restart_and_reaches_the_next_claim()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, task.CreatedAt);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var run = claim.Run!;
        var lease = claim.Lease!;
        var evidence = new SessionContinuationLedgerEntry(
            run.RunId, task.TaskKey, "codex", "https://example.test/repo.git",
            "/work/task", "runner/task", "refs/heads/result", new string('a', 40),
            "host|/clean/task", null, "session-1", "fresh-run", null, false, 0,
            100, 20, 0, 120, 45, DateTime.UtcNow);
        await store.CompleteRunAsync(run.RunId, new CompleteRunRequest(
            "runner-a", "instance-a", lease.LeaseId, lease.Fence,
            ExecutionOutcomeKind.LaunchFailure.ToString(),
            IdempotencyKey: "completion-session-ledger", Sequence: 1,
            SessionContinuation: evidence), "test", default);
        var current = await store.GetTaskAsync(project.ProjectId, task.TaskKey, default);
        var delta = new MechanicalRoundDelta(new string('b', 40),
            "refs/heads/result", new string('a', 40), ["src/Feature.cs"],
            "Resolve the conflict.", "Run focused tests.", ParentRunId: run.RunId);
        await store.UpdateTaskAsync(project.ProjectId, task.TaskKey,
            new UpdateTaskRequest(null, null, "2-ready", current!.Version, delta), "test", default);

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        const string principal = "runner:runner-a";
        var next = await restarted.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default, principal);
        Assert.Equal("session-1", next.PreviousSession?.CapturedSessionId);
        Assert.Equal(120, next.PreviousSession?.TotalTokens);
        Assert.False(next.PreviousSession?.RouteOrigin?.IsFallback);
        Assert.Equal("claude", next.PreviousSession?.RouteOrigin?.CardRoute.CliType);
        Assert.Equal(delta.DeliverySha, next.MechanicalDelta?.DeliverySha);
        Assert.Equal(delta.ConflictPaths, next.MechanicalDelta?.ConflictPaths);
        Assert.Equal("pending-mechanical-continuation", next.MechanicalFreshRoute?.Reason);
        Assert.Equal(CodexRoutingPolicy.StandardModel, next.MechanicalFreshRoute?.Model);
        var launch = new CodexCallLaunch(new string('f', 64), project.ProjectId, next.Run!.RunId,
            next.Lease!.LeaseId, next.Lease.InstanceId, "host-a", next.Lease.Fence,
            new DateTimeOffset(next.Lease.AcquiredAt).ToUnixTimeMilliseconds(), null, null, ConflictResolution: true);
        var authority = await restarted.AuthorizeCodexCaptureAsync(new(principal, TaskServerPrincipalKinds.Runner,
            new HashSet<string> { TaskServerScopes.RunsClaim }, "runner-a"), launch, default);
        var cause = Assert.IsType<ModelCallProvenance>(authority.Provenance);
        Assert.Equal(ModelCallCause.MergeConflict, cause.Trigger.Cause);
        Assert.Equal(run.RunId, cause.Trigger.ParentRunId);
        Assert.Equal(delta.DeliverySha, cause.DeliverySha);

        await restarted.CompleteRunAsync(next.Run!.RunId, new CompleteRunRequest(
            "runner-a", "instance-a", next.Lease!.LeaseId, next.Lease.Fence,
            ExecutionOutcomeKind.LaunchFailure.ToString(),
            IdempotencyKey: "completion-after-delta", Sequence: 2), "test", default);
        var after = await restarted.GetTaskAsync(project.ProjectId, task.TaskKey, default);
        await restarted.UpdateTaskAsync(project.ProjectId, task.TaskKey,
            new UpdateTaskRequest(null, null, "2-ready", after!.Version), "test", default);
        var later = await restarted.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Null(later.MechanicalDelta);
    }

    [Fact]
    public async Task Resumed_mechanical_fallback_requeues_with_reason_and_qualifies_the_next_fresh_claim()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, task.CreatedAt);
        var first = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var prior = new SessionContinuationLedgerEntry(
            first.Run!.RunId, task.TaskKey, "codex", "https://example.test/repo.git",
            "/work/task", "runner/task", "refs/heads/result", new string('a', 40),
            "host|/clean/task", null, "session-1", "fresh-run", null, false, 0,
            100, 20, 0, 120, 45, DateTime.UtcNow);
        await store.CompleteRunAsync(first.Run.RunId, new CompleteRunRequest(
            "runner-a", "instance-a", first.Lease!.LeaseId, first.Lease.Fence,
            ExecutionOutcomeKind.LaunchFailure.ToString(),
            IdempotencyKey: "first-completion", Sequence: 1,
            SessionContinuation: prior), "test", default);
        var current = await store.GetTaskAsync(project.ProjectId, task.TaskKey, default);
        var delta = new MechanicalRoundDelta(new string('b', 40),
            "refs/heads/result", new string('a', 40), ["src/Feature.cs"],
            "Resolve the conflict.", "Run focused tests.");
        await store.UpdateTaskAsync(project.ProjectId, task.TaskKey,
            new UpdateTaskRequest(null, null, "2-ready", current!.Version, delta), "test", default);
        var resumed = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("pending-mechanical-continuation", resumed.MechanicalFreshRoute?.Reason);

        var fallbackEvidence = prior with
        {
            AttemptId = resumed.Run!.RunId,
            InputSessionId = "session-1",
            CapturedSessionId = "session-1",
            ResumeDecision = "resumed-mechanical",
            MechanicalRound = true,
            MechanicalResumesUsed = 1,
            FallbackReason = "semantic-conflict",
        };
        var decision = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
            resumed.Run.RunId, ExecutionAttemptKind.Coding, LaunchFailed: true)) with
        {
            Outcome = ExecutionOutcomeKind.MechanicalFallback,
            RecoveryAction = ExecutionRecoveryAction.StartFreshAttemptFromSalvage,
        };
        await store.CompleteRunAsync(resumed.Run.RunId, new CompleteRunRequest(
            "runner-a", "instance-a", resumed.Lease!.LeaseId, resumed.Lease.Fence,
            ExecutionOutcomeKind.MechanicalFallback.ToString(),
            IdempotencyKey: "fallback-completion", Sequence: 1,
            OutcomeDecision: decision,
            SessionContinuation: fallbackEvidence), "test", default);

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        var ready = await restarted.GetTaskAsync(project.ProjectId, task.TaskKey, default);
        Assert.Equal("2-ready", ready!.State);
        var fresh = await restarted.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Null(fresh.MechanicalDelta);
        Assert.Equal("semantic-conflict", fresh.MechanicalFreshRoute?.Reason);
        Assert.Equal(CodexRoutingPolicy.StandardModel, fresh.MechanicalFreshRoute?.Model);
        Assert.Equal("medium", fresh.MechanicalFreshRoute?.ThinkingLevel);
        Assert.Equal("semantic-conflict", fresh.PreviousSession?.FallbackReason);
        Assert.Equal("refs/heads/result", fresh.ContinuationBaseRef);
        Assert.Equal(new string('a', 40), fresh.ContinuationBaseSha);
    }

    [Fact]
    public async Task Mechanical_fallback_without_resumed_evidence_is_rejected()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, _, _) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var error = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.CompleteRunAsync(
            claim.Run!.RunId, new CompleteRunRequest(
                "runner-a", "instance-a", claim.Lease!.LeaseId, claim.Lease.Fence,
                ExecutionOutcomeKind.MechanicalFallback.ToString(),
                IdempotencyKey: "invalid-fallback", Sequence: 1), "test", default));
        Assert.Equal("mechanical-fallback-evidence-required", error.Code);
    }

    [Theory]
    [InlineData("Resolve a public protocol conflict.", "medium")]
    [InlineData("Resolve a security boundary conflict.", "high")]
    public async Task Mechanical_claim_respects_the_task_text_correctness_floor(
        string body, string expectedThinking)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        var delta = new MechanicalRoundDelta(new string('b', 40),
            "refs/heads/result", new string('a', 40), ["src/Feature.cs"],
            "Resolve the conflict.", "Run focused tests.");
        await store.UpdateTaskAsync(project.ProjectId, task.TaskKey,
            new UpdateTaskRequest(null, body, "2-ready", task.Version, delta), "test", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, task.CreatedAt);

        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal(CodexRoutingPolicy.StandardModel, claim.MechanicalFreshRoute?.Model);
        Assert.Equal(expectedThinking, claim.MechanicalFreshRoute?.ThinkingLevel);
    }
}

public sealed class TaskServerPreparationStoreTests(InitializedStoreFixture fixture) : TaskServerStoreTestBase(fixture)
{
    [Fact]
    public async Task Releasing_a_dead_runner_attempt_returns_its_progress_task_to_ready()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);

        await store.ReleaseLeaseAsync(
            claim.Run!.RunId,
            new LeaseReleaseRequest(
                "runner-a", "instance-a", claim.Lease!.LeaseId, claim.Lease.Fence,
                "runner-process-missing"),
            "runner-a",
            default);

        var released = await store.GetTaskAsync(project.ProjectId, task.TaskId, default);
        Assert.Equal("2-ready", released!.State);
        var replacement = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", replacement.Status);
        Assert.Equal(task.TaskId, replacement.Task!.TaskId);
        Assert.True(replacement.Lease!.Fence > claim.Lease.Fence);
    }

    [Theory]
    [InlineData("runner-environment-preparation-failed")]
    [InlineData("runner-salvage-failed")]
    public async Task Three_identical_prelaunch_failures_escalate_and_stop_claiming(string failureCode)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
            Assert.Equal("claimed", claim.Status);
            await store.ReleaseLeaseAsync(claim.Run!.RunId,
                new LeaseReleaseRequest("runner-a", "instance-a", claim.Lease!.LeaseId,
                    claim.Lease.Fence, failureCode,
                    Detail: "fatal: not a git repository"), "runner-a", default);
            var current = await store.GetTaskAsync(project.ProjectId, task.TaskId, default);
            Assert.Equal(attempt == 3 ? "5e-escalated" : "2-ready", current!.State);
            Assert.Equal(attempt, current.RemoteClaimFailure?.Attempts);
            Assert.Equal("fatal: not a git repository", current.RemoteClaimFailure?.Reason);
        }

        var next = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.NotEqual("claimed", next.Status);
        var failure = Assert.Single(await store.ListRunnerInfrastructureFailuresAsync(default));
        Assert.Equal(task.TaskKey, failure.TaskKey);
        Assert.Equal(3, failure.Attempts);
        Assert.Equal("host-a", failure.Host);
        Assert.Equal("fatal: not a git repository", failure.LastError);
        Assert.Equal(16, failure.Fingerprint.Length);

        var escalated = (await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!;
        await store.UpdateTaskAsync(project.ProjectId, task.TaskId,
            new UpdateTaskRequest(null, null, "2-ready", escalated.Version), "operator", default);
        Assert.Empty(await store.ListRunnerInfrastructureFailuresAsync(default));
        Assert.Null((await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!.RemoteClaimFailure);
        var retried = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", retried.Status);
        await store.ReleaseLeaseAsync(retried.Run!.RunId,
            new LeaseReleaseRequest("runner-a", "instance-a", retried.Lease!.LeaseId,
                retried.Lease.Fence, failureCode,
                Detail: "fatal: not a git repository"), "runner-a", default);
        Assert.Equal("2-ready", (await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!.State);
    }

    /// <summary>AGT-5478: the run id and the checkout path differ on every attempt; the defect is the same.</summary>
    [Fact]
    public async Task Failures_that_differ_only_in_card_run_and_path_spend_one_budget()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var detail = "";
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
            detail = $"fatal: Unable to create '/srv/worktrees/AGT-{attempt}/index.lock' for run_{attempt}a2b3c4d5e6f7081";
            await store.ReleaseLeaseAsync(claim.Run!.RunId, new LeaseReleaseRequest("runner-a", "instance-a",
                claim.Lease!.LeaseId, claim.Lease.Fence, "runner-environment-preparation-failed", Detail: detail), "runner-a", default);
        }

        Assert.Equal("5e-escalated", (await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!.State);
        var failure = Assert.Single(await store.ListRunnerInfrastructureFailuresAsync(default));
        Assert.Equal((3, detail), (failure.Attempts, failure.LastError));
    }

    [Fact]
    public async Task An_expired_sign_in_wait_returns_the_task_and_leaves_its_failure_budget_unchanged()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);

        const string failed = "runner-environment-preparation-failed";
        string[] outcomes = [failed, AgentStudio.TaskServer.Contracts.RunnerWire.RunCapacityWaitReasons.Expired, failed, failed];
        for (var run = 0; run < outcomes.Length; run++)
        {
            var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
            Assert.Equal("claimed", claim.Status);
            await store.ReleaseLeaseAsync(claim.Run!.RunId,
                new LeaseReleaseRequest("runner-a", "instance-a", claim.Lease!.LeaseId,
                    claim.Lease.Fence, outcomes[run], Detail: "fatal: not a git repository"), "runner-a", default);
            // The wait neither counts as a failure nor resets the count: the third failure escalates.
            Assert.Equal(run == 3 ? "5e-escalated" : "2-ready",
                (await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!.State);
        }
        Assert.Equal(3, Assert.Single(await store.ListRunnerInfrastructureFailuresAsync(default)).Attempts);
    }

    [Fact]
    public async Task Incompatible_project_definition_parks_on_first_release_and_replays_without_host_failure()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var run = claim.Run!.RunId;
        var release = new LeaseReleaseRequest("runner-a", "instance-a", claim.Lease!.LeaseId,
            claim.Lease.Fence, ProjectDefinitionIssueText.Incompatibility, Detail: "futureStageResources [unknown-field]");
        Assert.Equal("released", (await store.ReleaseLeaseAsync(run, release, "runner-a", default)).Status);

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        Assert.Equal("released", (await restarted.ReleaseLeaseAsync(run, release, "runner-a", default)).Status);
        Assert.Equal("5e-escalated", (await restarted.GetTaskAsync(project.ProjectId, task.TaskId, default))!.State);
        Assert.Empty(await restarted.ListRunnerInfrastructureFailuresAsync(default));
        var audit = await restarted.ListAuditAsync(0, default);
        Assert.Single(audit, item => item.Action == ProjectDefinitionIssueText.Incompatibility);
        Assert.DoesNotContain(audit, item => item.Action == "runner-environment-broken");
    }

    /// <summary>
    /// AGT-4822: an invalid definition on the card's own branch parks the card
    /// on the first release with its own cause and continue-round recovery. It
    /// never enters the host's environment budget, and a replay is idempotent.
    /// </summary>
    [Fact]
    public async Task Invalid_card_definition_parks_on_first_release_as_a_card_fault_not_a_host_failure()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var run = claim.Run!.RunId;
        var release = new LeaseReleaseRequest("runner-a", "instance-a", claim.Lease!.LeaseId,
            claim.Lease.Fence, ProjectDefinitionIssueText.CardDefinitionInvalid,
            Detail: "stages[4] (line 254) [stage-invalid] Each stage must bind a distinct command");
        Assert.Equal("released", (await store.ReleaseLeaseAsync(run, release, "runner-a", default)).Status);

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        Assert.Equal("released", (await restarted.ReleaseLeaseAsync(run, release, "runner-a", default)).Status);
        Assert.Equal("5e-escalated", (await restarted.GetTaskAsync(project.ProjectId, task.TaskId, default))!.State);
        Assert.Empty(await restarted.ListRunnerInfrastructureFailuresAsync(default));
        var audit = await restarted.ListAuditAsync(0, default);
        var parked = Assert.Single(audit, item => item.Action == ProjectDefinitionIssueText.CardDefinitionInvalid);
        Assert.Contains("send a continue round", parked.DetailJson);
        Assert.Contains("[stage-invalid]", parked.DetailJson);
        Assert.DoesNotContain(audit, item => item.Action == "runner-environment-broken");
    }

    [Theory]
    [InlineData("continuation-base-missing")]
    [InlineData("continuation-base-moved")]
    [InlineData("continuation-base-incomplete")]
    [InlineData("continuation-base-unreadable")]
    public async Task Unavailable_review_base_escalates_on_the_first_release(string reason)
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 13, 8, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        await store.ReleaseLeaseAsync(claim.Run!.RunId,
            new LeaseReleaseRequest("runner-a", "instance-a", claim.Lease!.LeaseId,
                claim.Lease.Fence, reason, Detail: "Reviewed delivery unavailable."), "runner-a", default);
        Assert.Equal("5e-escalated", (await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!.State);
        Assert.Contains(await store.ListAuditAsync(0, default), entry => entry.Action == reason);
        Assert.NotEqual("claimed", (await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);
    }

    [Fact]
    public async Task Repository_preparation_failures_wait_by_host_and_survive_restart_until_an_operator_moves_the_card()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 9, 11, 18, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await store.RegisterRunnerAsync("same-host", Runner("instance-sibling"), "test", default);
        await store.RegisterRunnerAsync("other-host", Runner("instance-other") with { HostId = "host-b" }, "test", default);
        var request = new ClaimRequest("runner-a", "instance-a");
        var sibling = new ClaimRequest("same-host", "instance-sibling");
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var claim = await store.ClaimAsync(request, "test", default);
            Assert.Equal("claimed", claim.Status);
            var lastRun = claim.Run!.RunId;
            var release = new LeaseReleaseRequest(request.RunnerId, request.InstanceId, claim.Lease!.LeaseId,
                claim.Lease.Fence, "runner-environment-preparation-failed",
                Detail: $"Repository preparation failed (command:1:attempt-{attempt}): restore failed.");
            Assert.Equal("released", (await store.ReleaseLeaseAsync(lastRun, release, "test", default)).Status);
            Assert.Equal("released", (await store.ReleaseLeaseAsync(lastRun, release, "test", default)).Status);
            Assert.Equal("2-ready", (await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!.State);
            Assert.Equal("empty", (await store.ClaimAsync(request, "test", default)).Status);
            Assert.Equal("empty", (await store.ClaimAsync(sibling, "test", default)).Status);
            var events = await store.ListEventsAsync(lastRun, 0, default);
            if (attempt < 3)
                Assert.DoesNotContain(events, evt => evt.Kind == AgentStudio.Shared.TimelineEventKinds.CodingPreparationHeld);
            else
                Assert.Single(events, evt => evt.Kind == AgentStudio.Shared.TimelineEventKinds.CodingPreparationHeld);

            clock.Advance(TimeSpan.FromMinutes(attempt == 1 ? 1 : 5));
        }

        var timeline = await store.GetTaskTimelineAsync(project.ProjectId, task.TaskId, default);
        var hold = Assert.Single(timeline.Entries,
            entry => entry.EventKind == AgentStudio.Shared.TimelineEventKinds.CodingPreparationHeld);
        Assert.Contains("host-a", hold.Summary, StringComparison.Ordinal);

        clock.Advance(TimeSpan.FromDays(1));
        store = Store(temp.Path, clock);
        await store.InitializeAsync();
        Assert.Equal("empty", (await store.ClaimAsync(request, "test", default)).Status);
        Assert.Equal("empty", (await store.ClaimAsync(sibling, "test", default)).Status);
        var alternate = await store.ClaimAsync(new ClaimRequest("other-host", "instance-other"), "test", default);
        Assert.Equal("claimed", alternate.Status);
        await store.MoveTaskAsync(project.ProjectId, task.TaskId,
            new MoveTaskRequest("5-human-review", RunIntent: "revoke"), "human:owner", default);
        await store.MoveTaskAsync(project.ProjectId, task.TaskId, new MoveTaskRequest("2-ready"), "human:owner", default);
        Assert.Equal("claimed", (await store.ClaimAsync(request, "test", default)).Status);
    }

    [Fact]
    public async Task Lost_worker_release_after_prelaunch_failures_keeps_release_semantics_and_breaks_the_chain()
    {
        // The durable plane never opened lost-worker continuation rounds (AGT-2870):
        // a runner-process-missing release returns the card to Ready, restores the
        // stashed follow-up and records the salvage ref. The failure budget must
        // leave that path unchanged and only reset the consecutive-failure chain.
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var failed = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
            await store.ReleaseLeaseAsync(failed.Run!.RunId,
                new LeaseReleaseRequest("runner-a", "instance-a", failed.Lease!.LeaseId,
                    failed.Lease.Fence, "runner-environment-preparation-failed",
                    Detail: "fatal: not a git repository"), "runner-a", default);
        }
        const string prompt = "Resume from the salvage ref.";
        await store.ContinueTaskAsync(project.ProjectId, task.TaskId,
            new ContinueTaskRequest(prompt), "human:owner", default);
        var started = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal(prompt, started.FollowUp!.Prompt);

        await store.ReleaseLeaseAsync(started.Run!.RunId,
            new LeaseReleaseRequest("runner-a", "instance-a", started.Lease!.LeaseId,
                started.Lease.Fence, "runner-process-missing",
                new LeaseReleaseSalvage("agent-studio/salvage/r/AGT-1/run/fence-3/abc", "abc")),
            "runner-a", default);

        Assert.Equal("2-ready", (await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!.State);
        var released = Assert.Single(await store.ListAuditAsync(0, default),
            record => record.Action == "lease.released" && record.TargetId == started.Run.RunId);
        Assert.Contains("agent-studio/salvage/r/AGT-1/run/fence-3/abc", released.DetailJson);
        Assert.Contains("\"infrastructureFailure\":null", released.DetailJson);
        var resumed = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal(prompt, resumed.FollowUp!.Prompt);
        await store.ReleaseLeaseAsync(resumed.Run!.RunId,
            new LeaseReleaseRequest("runner-a", "instance-a", resumed.Lease!.LeaseId,
                resumed.Lease.Fence, "runner-environment-preparation-failed",
                Detail: "fatal: not a git repository"), "runner-a", default);
        Assert.Equal("2-ready", (await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!.State);
        Assert.DoesNotContain(await store.ListAuditAsync(0, default),
            record => record.Action == "runner-environment-broken");
    }

    [Fact]
    public async Task Prelaunch_release_for_a_card_moved_out_of_progress_spends_no_budget_and_records_no_escalation()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var failed = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
            await store.ReleaseLeaseAsync(failed.Run!.RunId,
                new LeaseReleaseRequest("runner-a", "instance-a", failed.Lease!.LeaseId,
                    failed.Lease.Fence, "runner-environment-preparation-failed",
                    Detail: "fatal: not a git repository"), "runner-a", default);
        }
        var third = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        await store.MoveTaskAsync(project.ProjectId, task.TaskId,
            new MoveTaskRequest("5-human-review", RunIntent: "revoke"), "operator", default);

        var denied = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.ReleaseLeaseAsync(third.Run!.RunId,
            new LeaseReleaseRequest("runner-a", "instance-a", third.Lease!.LeaseId,
                third.Lease.Fence, "runner-environment-preparation-failed",
                Detail: "fatal: not a git repository"), "runner-a", default));

        Assert.Equal("lease-not-active", denied.Code);
        Assert.Equal("5-human-review", (await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!.State);
        Assert.Empty(await store.ListRunnerInfrastructureFailuresAsync(default));
        var audit = await store.ListAuditAsync(0, default);
        Assert.DoesNotContain(audit, record => record.Action == "runner-environment-broken");
        Assert.Contains(audit, record => record.Action == "run.revoked" && record.TargetId == third.Run!.RunId);
        Assert.DoesNotContain(audit, record => record.Action == "lease.released" && record.TargetId == third.Run!.RunId);
    }
}

public sealed class TaskServerMigrationStoreTests(InitializedStoreFixture fixture) : TaskServerStoreTestBase(fixture)
{
    [Fact]
    public async Task Schema_migration_is_recorded_and_a_newer_store_fails_closed()
    {
        using var temp = new TempDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        Assert.Equal(TaskServerStore.CurrentSchemaVersion, store.Status().SchemaVersion);

        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT count(*) FROM schema_migrations WHERE version = {TaskServerStore.CurrentSchemaVersion};";
            Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
            command.CommandText = $"UPDATE meta SET value = '{TaskServerStore.CurrentSchemaVersion + 1}' WHERE key = 'schema_version';";
            await command.ExecuteNonQueryAsync();
        }

        var olderBinary = Store(temp.Path);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => olderBinary.InitializeAsync());
        Assert.Contains("newer than this service supports", error.Message);
        Assert.False(olderBinary.AuthorityReady);
    }

    [Fact]
    public async Task Repeated_startup_applies_each_schema_migration_once()
    {
        using var temp = new TempDirectory();
        var first = Store(temp.Path);
        await first.InitializeAsync();
        var second = Store(temp.Path);
        await second.InitializeAsync();

        await using var connection = new SqliteConnection(
            $"Data Source={first.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT count(*) FROM schema_migrations WHERE version = {TaskServerStore.CurrentSchemaVersion};";
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Version_twenty_five_store_adds_ordered_continuation_intents()
    {
        using var temp = new TempDirectory();
        var first = Store(temp.Path);
        await first.InitializeAsync();
        await using (var connection = new SqliteConnection($"Data Source={first.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TABLE continuation_intents;
                DELETE FROM schema_migrations WHERE version = 26;
                UPDATE meta SET value = '25' WHERE key = 'schema_version';
                """;
            await command.ExecuteNonQueryAsync();
        }

        var upgraded = Store(temp.Path);
        await upgraded.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(upgraded);
        var receipt = await upgraded.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "upgraded-round", task.Version,
                "Keep going", null, null, null, "continue", "operator"), "operator", default);
        Assert.Equal(1, receipt.Round);
        Assert.Equal(TaskServerStore.CurrentSchemaVersion, upgraded.Status().SchemaVersion);
    }

    [Theory]
    [InlineData(27, "project_repositories")]
    [InlineData(28, "continuation_intents")]
    [InlineData(30, "provider_health_circuits")]
    [InlineData(30, "older_brief_deliveries")]
    [InlineData(33, "credential_reminder_items")]
    [InlineData(33, "credential_runbook_operations")]
    public async Task Merged_schema_upgrades_stores_from_either_delivery_branch(
        int previousVersion, string missingTable)
    {
        using var temp = new TempDirectory();
        var first = Store(temp.Path);
        await first.InitializeAsync();
        await using (var connection = new SqliteConnection($"Data Source={first.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP TABLE {missingTable}; UPDATE meta SET value = '{previousVersion}' WHERE key = 'schema_version';";
            await command.ExecuteNonQueryAsync();
        }

        var upgraded = Store(temp.Path);
        await upgraded.InitializeAsync();
        Assert.True(TaskServerStore.CurrentSchemaVersion > previousVersion);
        Assert.Equal(TaskServerStore.CurrentSchemaVersion, upgraded.Status().SchemaVersion);
        await using var verification = new SqliteConnection($"Data Source={first.DatabasePath};Pooling=False");
        await verification.OpenAsync();
        await using var query = verification.CreateCommand();
        query.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name IN ('project_repositories', 'continuation_intents', 'provider_health_circuits', 'older_brief_deliveries', 'credential_reminder_items', 'credential_runbook_operations');";
        Assert.Equal(6L, (long)(await query.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Task_row_mapping_accepts_the_legacy_nine_column_projection()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 'task-1' AS id, 'project-1' AS project_id, 'TS-1' AS task_key,
                   'Legacy projection' AS title, '6-completed' AS state, 3 AS version,
                   '2026-09-01T01:02:03.0000000Z' AS created_at,
                   '2026-09-02T01:02:03.0000000Z' AS updated_at,
                   'body' AS body;
            """;
        await using var reader = await command.ExecuteReaderAsync();

        Assert.True(await reader.ReadAsync());
        var task = TaskServerStore.ReadTask(reader);

        Assert.Equal("TS-1", task.TaskKey);
        Assert.Equal("body", task.Body);
        Assert.Null(task.ArchiveState);
        Assert.Null(task.ArchivedAt);
    }

    [Fact]
    public async Task Task_row_mapping_retains_archive_metadata_from_the_extended_projection()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 'task-2' AS id, 'project-1' AS project_id, 'TS-2' AS task_key,
                   'Extended projection' AS title, '7-archive' AS state, 4 AS version,
                   '2026-09-01T01:02:03.0000000Z' AS created_at,
                   '2026-09-02T01:02:03.0000000Z' AS updated_at,
                   NULL AS body, 'archived' AS archive_state,
                   '2026-09-03T04:05:06.0000000Z' AS archived_at;
            """;
        await using var reader = await command.ExecuteReaderAsync();

        Assert.True(await reader.ReadAsync());
        var task = TaskServerStore.ReadTask(reader);

        Assert.Equal("TS-2", task.TaskKey);
        Assert.Null(task.Body);
        Assert.Equal("archived", task.ArchiveState);
        Assert.Equal(
            DateTime.Parse("2026-09-03T04:05:06.0000000Z").ToUniversalTime(),
            task.ArchivedAt);
    }

    [Fact]
    public async Task Version_fourteen_store_upgrades_to_legacy_migration_ledger_and_artifact_pointers()
    {
        using var temp = new TempDirectory();
        var first = Store(temp.Path);
        await first.InitializeAsync();

        await using (var connection = new SqliteConnection(
                         $"Data Source={first.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                DROP TABLE legacy_migration_reports;
                DROP TABLE legacy_migration_orphans;
                DROP TABLE legacy_migration_entities;
                ALTER TABLE artifacts DROP COLUMN source_path;
                ALTER TABLE artifacts DROP COLUMN pointer_only;
                DELETE FROM schema_migrations WHERE version = {TaskServerStore.CurrentSchemaVersion};
                UPDATE meta SET value = '14' WHERE key = 'schema_version';
                """;
            await command.ExecuteNonQueryAsync();
        }

        var upgraded = Store(temp.Path);
        await upgraded.InitializeForBackupAsync();

        await using var upgradedConnection = new SqliteConnection(
            $"Data Source={upgraded.DatabasePath};Pooling=False");
        await upgradedConnection.OpenAsync();
        await using var query = upgradedConnection.CreateCommand();
        query.CommandText = """
            SELECT count(*) FROM sqlite_master
             WHERE type = 'table'
               AND name IN ('legacy_migration_entities',
                            'legacy_migration_orphans',
                            'legacy_migration_reports');
            """;
        Assert.Equal(3L, (long)(await query.ExecuteScalarAsync())!);
        query.CommandText = """
            SELECT count(*) FROM pragma_table_info('artifacts')
             WHERE name IN ('source_path', 'pointer_only');
            """;
        Assert.Equal(2L, (long)(await query.ExecuteScalarAsync())!);
        query.CommandText = "SELECT value FROM meta WHERE key = 'schema_version';";
        Assert.Equal(
            TaskServerStore.CurrentSchemaVersion.ToString(),
            (string)(await query.ExecuteScalarAsync())!);
        query.CommandText = $"SELECT count(*) FROM schema_migrations WHERE version = {TaskServerStore.CurrentSchemaVersion};";
        Assert.Equal(1L, (long)(await query.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Version_ten_adds_durable_result_finalization_state_and_reaches_current_schema()
    {
        using var temp = new TempDirectory();
        var first = Store(temp.Path);
        await first.InitializeAsync();

        await using (var connection = new SqliteConnection(
                         $"Data Source={first.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TABLE result_finalizations;
                DELETE FROM schema_migrations WHERE version = 11;
                UPDATE meta SET value = '10' WHERE key = 'schema_version';
                """;
            await command.ExecuteNonQueryAsync();
        }

        var upgraded = Store(temp.Path);
        await upgraded.InitializeAsync();

        await using var upgradedConnection = new SqliteConnection(
            $"Data Source={upgraded.DatabasePath};Pooling=False");
        await upgradedConnection.OpenAsync();
        await using var table = upgradedConnection.CreateCommand();
        table.CommandText = """
            SELECT count(*) FROM sqlite_master
             WHERE type = 'table' AND name = 'result_finalizations';
            """;
        Assert.Equal(1L, (long)(await table.ExecuteScalarAsync())!);
        table.CommandText = "SELECT value FROM meta WHERE key = 'schema_version';";
        Assert.Equal(
            TaskServerStore.CurrentSchemaVersion.ToString(),
            (string)(await table.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Version_nine_seeds_default_flow_and_adds_task_version_fence()
    {
        using var temp = new TempDirectory();
        var first = Store(temp.Path);
        await first.InitializeAsync();
        var workspace = await first.CreateWorkspaceAsync(
            new CreateWorkspaceRequest("Migration"), "test", default);
        var project = await first.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Migration", "MIG"),
            "test",
            default);

        await using (var connection = new SqliteConnection(
                         $"Data Source={first.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM flow_definitions;
                ALTER TABLE orchestration_runs DROP COLUMN task_version;
                DELETE FROM schema_migrations WHERE version = 9;
                UPDATE meta SET value = '8' WHERE key = 'schema_version';
                """;
            await command.ExecuteNonQueryAsync();
        }

        var upgraded = Store(temp.Path);
        await upgraded.InitializeAsync();

        var definition = await upgraded.GetFlowDefinitionAsync(project.ProjectId, default);
        Assert.NotNull(definition);
        Assert.Equal(0, definition.Version);
        Assert.Equal(OrchestrationDefaults.CreateStages(), definition.Stages);
        await using var upgradedConnection = new SqliteConnection(
            $"Data Source={upgraded.DatabasePath};Pooling=False");
        await upgradedConnection.OpenAsync();
        await using var column = upgradedConnection.CreateCommand();
        column.CommandText = """
            SELECT count(*) FROM pragma_table_info('orchestration_runs')
             WHERE name = 'task_version';
            """;
        Assert.Equal(1L, (long)(await column.ExecuteScalarAsync())!);
    }
}

public sealed class TaskServerPersistenceStoreTests(InitializedStoreFixture fixture) : TaskServerStoreTestBase(fixture)
{
    [Fact]
    public async Task Backup_initialization_does_not_quarantine_live_authority()
    {
        using var temp = _fixture.CreateDirectory();
        var servingStore = Store(temp.Path);
        await servingStore.InitializeAsync();
        await SeedReadyTaskAsync(servingStore);
        await servingStore.RegisterRunnerAsync(
            "runner-a",
            Runner("instance-a"),
            "test",
            default);
        var claim = await servingStore.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"),
            "test",
            default);

        var backupProcessStore = Store(temp.Path);
        await backupProcessStore.InitializeForBackupAsync();
        await backupProcessStore.CreateBackupAsync(
            new BackupRequest("timer"),
            "timer",
            default);

        var renewed = await servingStore.RenewLeaseAsync(
            claim.Run!.RunId,
            new LeaseRenewRequest(
                "runner-a",
                "instance-a",
                claim.Lease!.LeaseId,
                claim.Lease.Fence),
            "runner-a",
            default);
        Assert.Equal("active", renewed.Lease!.Status);
    }

    [Fact]
    public async Task Restart_restores_fence_authority_and_quarantines_the_attempt()
    {
        using var temp = _fixture.CreateDirectory();
        var first = Store(temp.Path);
        await first.InitializeAsync();
        var (_, _, task) = await SeedReadyTaskAsync(first);
        await first.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await first.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);

        Assert.Equal("claimed", claim.Status);
        Assert.NotNull(claim.Lease);
        var run = claim.Run!;
        var lease = claim.Lease!;

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        Assert.True(restarted.AuthorityReady);
        Assert.Equal(first.ServerId, restarted.ServerId);

        await restarted.RegisterRunnerAsync("runner-b", Runner("instance-b"), "test", default);
        var contender = await restarted.ClaimAsync(new ClaimRequest("runner-b", "instance-b"), "test", default);
        Assert.Equal("empty", contender.Status);

        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() => restarted.IngestEventAsync(
            run.RunId,
            new EventIngestRequest("evt-stale", "test", "{}", "stale-1", lease.Fence),
            "runner-a",
            default));
        Assert.Equal("lease-not-active", stale.Code);

        var staleDecision = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
            run.RunId,
            ExecutionAttemptKind.Coding,
            ExitCode: -1,
            StdErr: "provider process terminated during Task Server restart"));
        var staleCompletion = await Assert.ThrowsAsync<TaskServerConflictException>(() => restarted.CompleteRunAsync(
            run.RunId,
            new CompleteRunRequest(
                "runner-a",
                "instance-stale",
                lease.LeaseId,
                lease.Fence,
                staleDecision.Outcome.ToString(),
                IdempotencyKey: $"completion:{run.RunId}:stale",
                Sequence: 1,
                OutcomeDecision: staleDecision),
            "runner-a",
            default));
        Assert.Equal("stale-fence", staleCompletion.Code);

        await restarted.ResolveUnknownAttemptAsync(
            run.RunId,
            new ResolveUnknownAttemptRequest("systemd unit is inactive and the cgroup is empty"),
            "operator",
            default);
        var replacement = await restarted.ClaimAsync(new ClaimRequest("runner-b", "instance-b"), "test", default);
        Assert.Equal("claimed", replacement.Status);
        Assert.True(replacement.Lease!.Fence > lease.Fence);
        Assert.Equal(task.TaskId, replacement.Task!.TaskId);
    }

    [Fact]
    public async Task Restart_registration_re_adopts_coding_attempt_and_accepts_completion()
    {
        using var temp = _fixture.CreateDirectory();
        var first = Store(temp.Path);
        await first.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(first);
        await first.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await first.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "runner-a", default);

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        var registered = await restarted.RegisterRunnerAsync(
            "runner-a",
            Runner("replacement-instance") with
            {
                ActiveAttempts =
                [
                    new RunnerActiveAttempt(
                        RunnerAttemptKinds.Coding,
                        claim.Run!.RunId,
                        task.TaskKey,
                        claim.Lease!.LeaseId,
                        claim.Lease.Fence,
                        LeaseInstanceId: claim.Lease.InstanceId),
                ],
            },
            "runner-a",
            default);

        Assert.Equal("adopted", Assert.Single(registered.AttemptAdoptions!).Status);
        var duplicate = await restarted.RegisterRunnerAsync(
            "runner-a",
            Runner("replacement-instance") with { ActiveAttempts = registered.AttemptAdoptions!
                .Select(adoption => new RunnerActiveAttempt(
                    adoption.Kind,
                    adoption.AttemptId,
                    task.TaskKey,
                    claim.Lease!.LeaseId,
                    claim.Lease.Fence,
                    LeaseInstanceId: claim.Lease.InstanceId))
                .ToArray() },
            "runner-a",
            default);
        Assert.Equal("adopted", Assert.Single(duplicate.AttemptAdoptions!).Status);
        Assert.Single(
            await restarted.ListRunnerCapabilitySnapshotsAsync(default),
            snapshot => snapshot.RunnerId == "runner-a");
        Assert.Equal(1, Assert.Single(
            await restarted.ListRunnerCapabilitySnapshotsAsync(default),
            snapshot => snapshot.RunnerId == "runner-a").Telemetry!.ActiveSlots);
        var completed = await restarted.CompleteRunAsync(
            claim.Run.RunId,
            new CompleteRunRequest(
                "runner-a",
                claim.Lease.InstanceId,
                claim.Lease.LeaseId,
                claim.Lease.Fence,
                "blocked",
                IdempotencyKey: $"completion:{claim.Run.RunId}:after-restart",
                Sequence: 1),
            "runner-a",
            default);

        Assert.Equal("blocked", completed.Status);
        Assert.Equal("4-auto-review", (await restarted.GetTaskAsync(
            project.ProjectId, task.TaskKey, default))!.State);
    }

    [Fact]
    public async Task Task_Server_restart_gap_inside_grace_re_adopts_and_renews_same_lease()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2026, 9, 12, 10, 0, 0, TimeSpan.Zero));
        var first = Store(temp.Path, clock);
        await first.InitializeAsync();
        var (_, _, task) = await SeedReadyTaskAsync(first);
        await first.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await first.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a", RequestedTtlSeconds: 120),
            "runner-a",
            default);

        clock.Advance(TimeSpan.FromSeconds(45));
        var restarted = Store(temp.Path, clock);
        await restarted.InitializeAsync();
        var registration = await restarted.RegisterRunnerAsync(
            "runner-a",
            Runner("replacement-instance") with
            {
                ActiveAttempts =
                [
                    new RunnerActiveAttempt(
                        RunnerAttemptKinds.Coding,
                        claim.Run!.RunId,
                        task.TaskKey,
                        claim.Lease!.LeaseId,
                        claim.Lease.Fence,
                        LeaseInstanceId: claim.Lease.InstanceId),
                ],
            },
            "runner-a",
            default);
        Assert.Equal("adopted", Assert.Single(registration.AttemptAdoptions!).Status);

        var renewed = await restarted.RenewLeaseAsync(
            claim.Run.RunId,
            new LeaseRenewRequest(
                "runner-a",
                claim.Lease.InstanceId,
                claim.Lease.LeaseId,
                claim.Lease.Fence,
                RequestedTtlSeconds: 120),
            "runner-a",
            default);

        Assert.Equal(claim.Lease.LeaseId, renewed.Lease!.LeaseId);
        Assert.Equal(claim.Lease.Fence, renewed.Lease.Fence);
        Assert.True(renewed.Lease.ExpiresAt > claim.Lease.ExpiresAt);
    }

    [Fact]
    public async Task Backup_restore_preserves_resources_events_artifacts_audit_identity_and_fences()
    {
        await TempDirectory.RunAsync(async temp =>
        {
            var store = Store(temp.Path);
            await store.InitializeAsync();
            var (_, project, task) = await SeedReadyTaskAsync(store);
            await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
            var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
            var lease = claim.Lease!;
            var runId = claim.Run!.RunId;

            await store.IngestEventAsync(runId, new EventIngestRequest("evt-1", "runner.output", "{\"text\":\"hello\"}", "event-1", lease.Fence), "runner-a", default);
            var bytes = Encoding.UTF8.GetBytes("evidence");
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            await store.IngestArtifactAsync(runId, new ArtifactIngestRequest("art-1", "result.txt", "text/plain", Convert.ToBase64String(bytes), sha, "artifact-1", lease.Fence), "runner-a", default);
            var handoff = await store.AcknowledgeResultHandoffAsync(
                runId, Handoff(runId, lease, sequence: 3), "runner-a", default);
            await store.CompleteRunAsync(runId, new CompleteRunRequest(
                "runner-a", "instance-a", lease.LeaseId, lease.Fence, "success",
                ResultEnvelopeDigest: handoff.EnvelopeDigest,
                IdempotencyKey: $"completion:{runId}",
                Sequence: 4), "runner-a", default);

            var serverId = store.ServerId;
            var backup = await store.CreateBackupAsync(new BackupRequest("acceptance"), "operator", default);
            await store.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("must disappear after restore"), "test", default);
            await store.ChangeModeAsync(new ChangeModeRequest(TaskServerMode.Maintenance, "restore rehearsal"), "operator", default);
            var restored = await store.RestoreBackupAsync(new RestoreRequest(backup.BackupId), "operator", default);

            Assert.True(restored.Verified);
            Assert.True(restored.Restored);
            Assert.Equal(TaskServerMode.Maintenance, store.Mode);
            Assert.Equal(serverId, store.ServerId);
            Assert.Single(await store.ListTasksAsync(project.ProjectId, default));
            var restoredEvents = await store.ListEventsAsync(runId, 0, default);
            Assert.Equal(3, restoredEvents.Count);
            Assert.Contains(restoredEvents, item => item.Kind == LifecycleEventKinds.RunCompleted);
            Assert.Contains(restoredEvents, item => item.Kind == LifecycleEventKinds.PostProcessingCompleted);
            Assert.Single(await store.ListArtifactsAsync(runId, default));
            Assert.Contains(await store.ListAuditAsync(0, default), record => record.Action == "run.claimed");
            Assert.Equal(task.TaskId, (await store.GetTaskAsync(project.ProjectId, task.TaskKey, default))!.TaskId);
            var history = await store.GetTaskHistoryAsync(project.ProjectId, task.TaskKey, 0, default);
            Assert.NotNull(history);
            Assert.Single(history.Runs);
            Assert.Equal(restoredEvents, history.Events);
            Assert.Single(history.Artifacts);
            Assert.Contains(history.Audit, record => record.Action == "run.completed");
            Assert.Equal(restoredEvents[^1].Cursor, history.LastCursor);

            var incremental = await store.GetTaskHistoryAsync(
                project.ProjectId,
                task.TaskKey,
                restoredEvents[0].Cursor,
                default);
            Assert.NotNull(incremental);
            Assert.All(incremental.Events, item => Assert.True(item.Cursor > restoredEvents[0].Cursor));
        });
    }

    [Fact]
    public async Task Backup_and_restore_release_database_file_handles_before_cleanup()
    {
        await TempDirectory.RunAsync(async temp =>
        {
            var store = Store(temp.Path);
            await store.InitializeAsync();
            await SeedReadyTaskAsync(store);

            var backup = await store.CreateBackupAsync(new BackupRequest("handle-check"), "operator", default);
            AssertCanOpenExclusively(backup.Path);

            await store.ChangeModeAsync(new ChangeModeRequest(TaskServerMode.Maintenance, "restore handle check"), "operator", default);
            var restored = await store.RestoreBackupAsync(new RestoreRequest(backup.BackupId), "operator", default);

            Assert.True(restored.Restored);
            AssertCanOpenExclusively(backup.Path);
            AssertCanOpenExclusively(store.DatabasePath);
        });
    }
}

public sealed class TaskServerLegacyImportStoreTests(InitializedStoreFixture fixture) : TaskServerStoreTestBase(fixture)
{
    [Fact]
    public async Task Legacy_migration_rehearses_inventory_freeze_import_integrity_and_evidence_git_preservation()
    {
        await TempDirectory.RunAsync(async data =>
        {
            await TempDirectory.RunAsync(async legacy =>
            {
                var taskDirectory = Path.Combine(legacy.Path, "projects", "agent-studio", "2-ready", "AGT-1");
                Directory.CreateDirectory(Path.Combine(taskDirectory, "results"));
                Directory.CreateDirectory(Path.Combine(legacy.Path, ".git"));
                Directory.CreateDirectory(Path.Combine(legacy.Path, ".metadata"));
                Directory.CreateDirectory(Path.Combine(legacy.Path, "identities"));
                await File.WriteAllTextAsync(Path.Combine(legacy.Path, ".git", "HEAD"), "ref: refs/heads/main\n");
                await File.WriteAllTextAsync(Path.Combine(taskDirectory, "job.json"), """
                    {"id":"AGT-1","title":"Migrated task","state":"2-ready","projectName":"Agent Studio"}
                    """);
                await File.WriteAllTextAsync(Path.Combine(taskDirectory, "prompt.md"), "Migrated prompt");
                await File.WriteAllTextAsync(Path.Combine(taskDirectory, "timeline.jsonl"), "{\"kind\":\"created\",\"timestamp\":\"2026-07-17T10:00:00Z\"}\n");
                await File.WriteAllTextAsync(Path.Combine(taskDirectory, "results", "evidence.txt"), "proof");
                await File.WriteAllTextAsync(Path.Combine(legacy.Path, "identities", "idle-runner.json"), """
                    {
                      "id": "idle-runner",
                      "displayName": "Idle Runner",
                      "kind": "service",
                      "registeredAt": "2026-07-16T09:00:00Z",
                      "lastSeenAt": "2026-07-17T09:59:00Z"
                    }
                    """);
                await File.WriteAllTextAsync(Path.Combine(legacy.Path, ".metadata", "attempt-authority.json"), """
                    {
                      "schemaVersion": 4,
                      "authorityEpoch": 7,
                      "lastFenceByTask": { "AGT-1": 9 },
                      "runAttempts": [
                        {
                          "attemptId": "run_legacy_1",
                          "taskKey": "AGT-1",
                          "repositoryId": "repo_legacy",
                          "state": 2,
                          "lastFence": 8,
                          "authorityEpoch": 7,
                          "createdAt": "2026-07-17T10:01:00Z",
                          "terminalAt": "2026-07-17T10:03:00Z",
                          "resultSha": "1111111111111111111111111111111111111111",
                          "lease": {
                            "leaseId": "lease_coding_1",
                            "fence": 8,
                            "authorityEpoch": 7,
                            "executorId": "coding-runner",
                            "hostId": "windows-host",
                            "leaseInstanceId": "coding-instance",
                            "acquiredAt": "2026-07-17T10:01:00Z",
                            "expiresAt": "2026-07-17T10:02:00Z"
                          }
                        }
                      ],
                      "reviewAttempts": [
                        {
                          "attemptId": "review_legacy_1",
                          "taskKey": "AGT-1",
                          "repositoryId": "repo_legacy",
                          "sourceRunAttemptId": "run_legacy_1",
                          "state": 1,
                          "lastFence": 3,
                          "authorityEpoch": 7,
                          "createdAt": "2026-07-17T10:04:00Z",
                          "lease": {
                            "leaseId": "lease_review_1",
                            "fence": 3,
                            "authorityEpoch": 7,
                            "executorId": "review-runner",
                            "hostId": "windows-host",
                            "leaseInstanceId": "review-instance",
                            "acquiredAt": "2026-07-17T10:04:00Z",
                            "expiresAt": "2026-07-17T10:05:00Z"
                          },
                          "subject": {
                            "subjectId": "subject_legacy_1",
                            "repositoryId": "repo_legacy",
                            "expectedResultSha": "1111111111111111111111111111111111111111",
                            "sourceRunAttemptId": "run_legacy_1",
                            "reviewPolicyHash": "policy-legacy",
                            "createdAt": "2026-07-17T10:03:30Z",
                            "plan": { "commands": [], "requiredAspects": [] }
                          }
                        }
                      ]
                    }
                    """);
                await File.WriteAllTextAsync(Path.Combine(legacy.Path, ".metadata", "attempt-authority.archive-2026-07-16.json"), """
                    {
                      "schemaVersion": 1,
                      "archivedAt": "2026-07-16T12:00:00Z",
                      "runAttempts": [
                        {
                          "attemptId": "run_legacy_archived",
                          "taskKey": "AGT-1",
                          "repositoryId": "repo_legacy",
                          "state": 2,
                          "lastFence": 4,
                          "authorityEpoch": 6,
                          "createdAt": "2026-07-16T10:01:00Z",
                          "terminalAt": "2026-07-16T10:03:00Z",
                          "resultSha": "2222222222222222222222222222222222222222"
                        }
                      ],
                      "reviewAttempts": []
                    }
                    """);

                var store = Store(data.Path);
                await store.InitializeAsync();
                var migration = new LegacyMigrationService(store);
                var request = new LegacyMigrationRequest(
                    legacy.Path,
                    "Agent Studio for Software",
                    true,
                    RequireAttemptAuthority: true);
                var inventory = await migration.InventoryAsync(request, default);
                Assert.Equal(1, inventory.Projects);
                Assert.Equal(1, inventory.Tasks);
                Assert.Equal(1, inventory.Events);
                Assert.Equal(1, inventory.Artifacts);
                Assert.Equal(2, inventory.CodingAttempts);
                Assert.Equal(1, inventory.RunnerIdentities);
                Assert.Equal(1, inventory.ReviewAttempts);
                Assert.Equal(2, inventory.Leases);
                Assert.Equal(7, inventory.AuthorityEpoch);

                request = request with { ExpectedMigrationId = inventory.MigrationId };
                await store.ChangeModeAsync(new ChangeModeRequest(TaskServerMode.Maintenance, "single-writer cutover"), "operator", default);
                var result = await migration.ImportAsync(request, "operator", default);
                Assert.True(result.Imported);
                Assert.Equal(2, result.CodingAttempts);
                Assert.Equal(1, result.RunnerIdentities);
                Assert.Equal(1, result.ReviewAttempts);
                Assert.Equal(2, result.Leases);
                Assert.False(string.IsNullOrWhiteSpace(result.IntegritySha256));
                Assert.Contains("Restore backup", result.RollbackBoundary);
                Assert.True(Directory.Exists(Path.Combine(data.Path, "migration-evidence", result.MigrationId)));

                var project = Assert.Single(await store.ListProjectsAsync(null, default));
                var migrated = Assert.Single(await store.ListTasksAsync(project.ProjectId, default));
                Assert.Equal("AGT-1", migrated.TaskKey);
                Assert.Equal("Migrated prompt", migrated.Body);
                Assert.Single(await store.ListEventsAsync(string.Empty, 0, default));
                Assert.Single(await store.ListArtifactsAsync(string.Empty, default));

                var migrationBackup = Assert.Single(Directory.EnumerateFiles(
                    store.BackupDirectory,
                    "*-before-legacy-import-*.db",
                    SearchOption.TopDirectoryOnly));
                AssertCanOpenExclusively(migrationBackup);
                AssertCanOpenExclusively(store.DatabasePath);

                await using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
                await connection.OpenAsync();
                Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM runs WHERE id = 'run_legacy_1' AND status = 'completed';"));
                Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM runs WHERE id = 'run_legacy_archived' AND status = 'completed';"));
                Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM leases WHERE lease_id = 'lease_coding_1' AND fence = 8;"));
                Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM review_attempts WHERE id = 'review_legacy_1' AND status = 'process-unknown' AND fence = 3;"));
                Assert.Equal(1L, Scalar(connection, """
                    SELECT count(*) FROM review_attempts
                     WHERE id = 'review_legacy_1'
                       AND resource_namespace = 'review-review_legacy_1-f3'
                       AND port_base BETWEEN 24000 AND 55992;
                    """));
                Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM runners WHERE id = 'idle-runner' AND name = 'Idle Runner';"));
                Assert.Equal(9L, Scalar(connection, "SELECT last_fence FROM fence_counters WHERE task_id = (SELECT id FROM tasks WHERE task_key = 'AGT-1');"));
            });
        });
    }

    [Fact]
    public async Task Legacy_migration_imports_the_current_task_layout_and_uses_the_stable_task_key()
    {
        await TempDirectory.RunAsync(async data =>
        {
            await TempDirectory.RunAsync(async legacy =>
            {
                var taskDirectory = Path.Combine(legacy.Path, "projects", "PROJ-002", "tasks", "002", "AGT-2663");
                Directory.CreateDirectory(taskDirectory);
                Directory.CreateDirectory(Path.Combine(legacy.Path, ".metadata"));
                await File.WriteAllTextAsync(Path.Combine(taskDirectory, "task.json"), """
                    {
                      "id": "task-server-cutover",
                      "key": "AGT-2663",
                      "title": "Cut over the local task server",
                      "state": "3-progress",
                      "createdAt": "2026-08-16T18:01:28Z"
                    }
                    """);
                await File.WriteAllTextAsync(Path.Combine(taskDirectory, "job.json"), """
                    {"id":"WRONG-LEGACY-DUPLICATE","title":"Must not win","state":"2-ready"}
                    """);
                await File.WriteAllTextAsync(Path.Combine(legacy.Path, ".metadata", "attempt-authority.json"), """
                    {"schemaVersion":4,"authorityEpoch":11,"lastFenceByTask":{"AGT-2663":14},"runAttempts":[],"reviewAttempts":[]}
                    """);

                var store = Store(data.Path);
                await store.InitializeAsync();
                var migration = new LegacyMigrationService(store);
                var request = new LegacyMigrationRequest(
                    legacy.Path,
                    "Agent Studio",
                    true,
                    RequireAttemptAuthority: true);
                var inventory = await migration.InventoryAsync(request, default);
                Assert.Equal(1, inventory.Projects);
                Assert.Equal(1, inventory.Tasks);
                Assert.Equal(11, inventory.AuthorityEpoch);

                await store.ChangeModeAsync(new ChangeModeRequest(TaskServerMode.Maintenance, "current-layout rehearsal"), "operator", default);
                var result = await migration.ImportAsync(
                    request with { ExpectedMigrationId = inventory.MigrationId },
                    "operator",
                    default);

                Assert.True(result.Imported);
                var project = Assert.Single(await store.ListProjectsAsync(null, default));
                var task = Assert.Single(await store.ListTasksAsync(project.ProjectId, default));
                Assert.Equal("AGT-2663", task.TaskKey);
                Assert.Equal("Cut over the local task server", task.Title);

                await using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
                await connection.OpenAsync();
                Assert.Equal(14L, Scalar(connection, "SELECT last_fence FROM fence_counters WHERE task_id = (SELECT id FROM tasks WHERE task_key = 'AGT-2663');"));
            });
        });
    }

    [Fact]
    public async Task Legacy_import_rejects_a_source_that_changed_after_inventory()
    {
        using var data = new TempDirectory();
        using var legacy = new TempDirectory();
        var taskDirectory = Path.Combine(legacy.Path, "projects", "agent-studio", "2-ready", "AGT-1");
        Directory.CreateDirectory(taskDirectory);
        await File.WriteAllTextAsync(Path.Combine(taskDirectory, "job.json"), """
            {"id":"AGT-1","title":"Migrated task","state":"2-ready","projectName":"Agent Studio"}
            """);
        var prompt = Path.Combine(taskDirectory, "prompt.md");
        await File.WriteAllTextAsync(prompt, "Original prompt");

        var store = Store(data.Path);
        await store.InitializeAsync();
        var migration = new LegacyMigrationService(store);
        var request = new LegacyMigrationRequest(legacy.Path, "Agent Studio for Software", true);
        var inventory = await migration.InventoryAsync(request, default);
        var invalidInventory = Assert.Throws<TaskServerConflictException>(
            () => LegacyMigrationService.ValidateInventoryHash(inventory with { Tasks = inventory.Tasks + 1 }));
        Assert.Equal("legacy-inventory-invalid", invalidInventory.Code);
        await File.WriteAllTextAsync(prompt, "Changed prompt with a different length");

        await store.ChangeModeAsync(new ChangeModeRequest(TaskServerMode.Maintenance, "single-writer cutover"), "operator", default);
        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(() => migration.ImportAsync(
            request with { ExpectedMigrationId = inventory.MigrationId },
            "operator",
            default));

        Assert.Equal("legacy-inventory-mismatch", conflict.Code);
        Assert.Empty(await store.ListProjectsAsync(null, default));
    }

    [Fact]
    public async Task Legacy_cutover_can_require_attempt_authority_to_prevent_fence_reset()
    {
        using var data = new TempDirectory();
        using var legacy = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(legacy.Path, "projects"));
        var store = Store(data.Path);
        await store.InitializeAsync();
        var migration = new LegacyMigrationService(store);
        var request = new LegacyMigrationRequest(
            legacy.Path,
            "Workspace",
            true,
            RequireAttemptAuthority: true);

        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(
            () => migration.InventoryAsync(request, default));

        Assert.Equal("legacy-attempt-authority-required", conflict.Code);
    }

    [Fact]
    public async Task Legacy_cutover_refuses_an_uncheckpointed_authority_journal()
    {
        using var data = new TempDirectory();
        using var legacy = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(legacy.Path, "projects"));
        var metadata = Path.Combine(legacy.Path, ".metadata");
        Directory.CreateDirectory(metadata);
        await File.WriteAllTextAsync(Path.Combine(metadata, "attempt-authority.json"),
            """{"schemaVersion":6,"authorityEpoch":1,"lastFenceByTask":{},"runAttempts":[],"reviewAttempts":[]}""");
        await File.WriteAllTextAsync(Path.Combine(metadata, "attempt-authority.json.journal"), "uncheckpointed");
        var store = Store(data.Path);
        await store.InitializeAsync();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new LegacyMigrationService(store).InventoryAsync(
                new LegacyMigrationRequest(legacy.Path, "Workspace", true, RequireAttemptAuthority: true), default));
        Assert.Contains("uncheckpointed mutations", error.Message);
    }

    [Fact]
    public async Task Legacy_cutover_inventories_every_entity_is_idempotent_and_restores_the_same_inventory_hash()
    {
        using var source = new TempDirectory();
        using var data = new TempDirectory();
        var ready = Path.Combine(source.Path, "projects", "PROJ-001", "tasks", "2-ready", "AGT-1");
        var archived = Path.Combine(source.Path, "projects", "PROJ-001", "tasks", "7-archive", "AGT-2");
        Directory.CreateDirectory(Path.Combine(ready, "results"));
        Directory.CreateDirectory(Path.Combine(ready, "logs"));
        Directory.CreateDirectory(archived);
        Directory.CreateDirectory(Path.Combine(source.Path, ".metadata", "orchestrator-sessions", "global"));
        Directory.CreateDirectory(Path.Combine(source.Path, "projects", "PROJ-001", ".orchestrator", "context-chats"));
        Directory.CreateDirectory(Path.Combine(source.Path, "logs", "bus", "Agent Studio"));
        Directory.CreateDirectory(Path.Combine(source.Path, "docs", "cutover"));
        await File.WriteAllTextAsync(Path.Combine(source.Path, ".metadata", "projects.json"), $$"""
            {"projects":[{"id":"PROJ-001","displayName":"Agent Studio","shortCode":"AGT","nextTaskKeySeq":3,"storageLocation":"{{Path.Combine(source.Path, "projects", "PROJ-001", "tasks").Replace("\\", "\\\\")}}"}]}
            """);
        await File.WriteAllTextAsync(Path.Combine(ready, "task.json"), """
            {
              "id":"task-cutover","key":"AGT-1","title":"Cutover task","state":"2-ready","kind":"task",
              "tags":["integrationpending"],
              "commits":[{"sha":"1111111"},{"sha":"2222222"}],
              "integrationRecords":[{"id":"integration-1","classification":"integrated-verified"}],
              "delivery":{"resultRef":"refs/agent-studio/result/1","deliveryRef":"refs/heads/task/agt-1"}
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(archived, "task.json"), """
            {"id":"archived-task","key":"AGT-2","title":"Archived","state":"7-archive"}
            """);
        await File.WriteAllTextAsync(Path.Combine(ready, "prompt.md"), "Migrate every entity.");
        await File.WriteAllTextAsync(Path.Combine(ready, "logs", "timeline.jsonl"),
            "{\"kind\":\"created\",\"timestamp\":\"2026-09-01T10:00:00Z\"}\n");
        await File.WriteAllTextAsync(Path.Combine(archived, "timeline.jsonl"),
            "{\"kind\":\"archived\",\"timestamp\":\"2026-09-02T10:00:00Z\"}\n");
        await File.WriteAllTextAsync(Path.Combine(ready, "results", "report.txt"), "review evidence");
        await File.WriteAllTextAsync(
            Path.Combine(ready, "logs", "cli-output.log"),
            new string('x', 10 * 1024 * 1024 + 1024));
        await File.WriteAllTextAsync(Path.Combine(source.Path, "docs", "cutover", "workbench.json"),
            "{\"schemaVersion\":2,\"pageKind\":\"workbench\",\"id\":\"cutover\"}");
        await File.WriteAllTextAsync(Path.Combine(source.Path, ".metadata", "orchestrator-sessions", "global", "session.json"),
            "{\"contextKey\":\"global\",\"kind\":\"global\"}");
        await File.WriteAllTextAsync(Path.Combine(source.Path, ".metadata", "orchestrator-sessions", "global", "history.jsonl"),
            "{\"kind\":\"boot\"}\n");
        await File.WriteAllTextAsync(Path.Combine(source.Path, "projects", "PROJ-001", "orchestrator-chat.jsonl"),
            "{\"ts\":\"2026-09-01T12:00:00Z\",\"role\":\"user\",\"text\":\"project\"}\n");
        await File.WriteAllTextAsync(Path.Combine(source.Path, "projects", "PROJ-001", ".orchestrator", "context-chats", "task.jsonl"),
            "{\"ts\":\"2026-09-01T12:01:00Z\",\"role\":\"user\",\"text\":\"task\"}\n");
        await File.WriteAllTextAsync(Path.Combine(source.Path, "logs", "bus", "Agent Studio", "2026-09-01.jsonl"),
            "{\"kind\":\"task-event\"}\n");
        await File.WriteAllTextAsync(Path.Combine(source.Path, ".metadata", "pending-integration-records.json"), """
            {"pendingIntegrations":[
              {"id":"integration-orphan","taskKey":"GONE-9","classification":"integrated-historical"},
              {"id":"integration-known","taskKey":"AGT-1","classification":"integrated-verified"}
            ]}
            """);
        await File.WriteAllTextAsync(Path.Combine(source.Path, ".metadata", "attempt-authority.json"), """
            {
              "authorityEpoch":4,"lastFenceByTask":{"AGT-1":5,"GONE-9":12},
              "runAttempts":[
                {"attemptId":"run-open","taskKey":"AGT-1","repositoryId":"repo","state":1,"lastFence":5,"createdAt":"2026-09-01T10:00:00Z","lease":{"leaseId":"lease-open","fence":5,"executorId":"runner-1","hostId":"host-1","acquiredAt":"2026-09-01T10:00:00Z","expiresAt":"2026-09-01T10:05:00Z"}},
                {"attemptId":"run-closed","taskKey":"AGT-2","repositoryId":"repo","state":2,"lastFence":2,"createdAt":"2026-08-01T10:00:00Z","terminalAt":"2026-08-01T10:05:00Z"},
                {"attemptId":"run-orphan","taskKey":"GONE-9","repositoryId":"repo","state":1,"lastFence":12,"createdAt":"2026-07-01T10:00:00Z","lease":{"leaseId":"lease-orphan","fence":12,"executorId":"runner-orphan","hostId":"host-old","acquiredAt":"2026-07-01T10:00:00Z","expiresAt":"2026-07-01T10:05:00Z"}}
              ],
              "reviewAttempts":[
                {"attemptId":"review-open","taskKey":"AGT-1","repositoryId":"repo","sourceRunAttemptId":"run-open","state":1,"lastFence":3,"createdAt":"2026-09-01T10:06:00Z","lease":{"leaseId":"review-lease","fence":3,"executorId":"reviewer-1","hostId":"host-1","acquiredAt":"2026-09-01T10:06:00Z","expiresAt":"2026-09-01T10:10:00Z"},"subject":{"subjectId":"subject-1","repositoryId":"repo","expectedResultSha":"1111111111111111111111111111111111111111","sourceRunAttemptId":"run-open","resultRef":"refs/agent-studio/result/1"}},
                {"attemptId":"review-orphan","taskKey":"GONE-9","repositoryId":"repo","sourceRunAttemptId":"run-orphan","state":2,"lastFence":2,"createdAt":"2026-07-01T10:06:00Z","terminalAt":"2026-07-01T10:10:00Z","subject":{"subjectId":"subject-orphan","repositoryId":"repo","expectedResultSha":"2222222222222222222222222222222222222222","sourceRunAttemptId":"run-orphan"}}
              ]
            }
            """);

        var store = Store(data.Path);
        await store.InitializeAsync();
        var service = new LegacyMigrationService(store);
        var request = new LegacyMigrationRequest(source.Path, "Workspace", true, RequireAttemptAuthority: true);
        var inventory = await service.InventoryAsync(request, default);
        Assert.Equal(2, inventory.Tasks);
        Assert.Equal(1, inventory.Dossiers);
        Assert.Equal(1, inventory.OrchestratorSessions);
        Assert.Equal(2, inventory.ContextChats);
        Assert.Equal(2, inventory.ContextChatTurns);
        Assert.Equal(1, inventory.PendingIntegrationRecords);
        Assert.Equal(2, inventory.GitCommits);
        Assert.Equal(1, inventory.IntegrationRecords);
        Assert.Equal(1, inventory.ResultRefs);
        Assert.Equal(1, inventory.DeliveryRefs);
        Assert.Equal(1, inventory.BusLogFiles);
        Assert.Equal(3, inventory.CodingAttempts);
        Assert.Equal(2, inventory.ReviewAttempts);
        Assert.Equal(3, inventory.Leases);
        var orphaned = Assert.IsType<LegacyMigrationOrphanCounts>(inventory.OrphanedReferences);
        Assert.Equal(1, orphaned.CodingAttempts);
        Assert.Equal(1, orphaned.ReviewAttempts);
        Assert.Equal(1, orphaned.Leases);
        Assert.Equal(1, orphaned.FenceCounters);
        Assert.Equal(1, orphaned.IntegrationRecords);
        Assert.Equal(5, orphaned.Total);
        Assert.Contains(inventory.Warnings, warning => warning.Contains("removed tasks", StringComparison.Ordinal));
        var projectCounts = Assert.Single(inventory.ProjectCounts!);
        Assert.Equal(1, projectCounts.States["2-ready"]);
        Assert.Equal(1, projectCounts.States["7-archive"]);

        using var frozen = new TempDirectory();
        CopyDirectory(source.Path, frozen.Path);
        var frozenRequest = request with { LegacyRoot = frozen.Path };
        var frozenInventory = await service.InventoryAsync(frozenRequest, default);
        Assert.Equal(inventory.MigrationId, frozenInventory.MigrationId);
        Assert.Equal(inventory.InventorySha256, frozenInventory.InventorySha256);

        await store.ChangeModeAsync(new ChangeModeRequest(TaskServerMode.Maintenance, "cutover"), "operator", default);
        var imported = await service.ImportAsync(
            frozenRequest with { ExpectedMigrationId = inventory.MigrationId }, inventory, "operator", default);
        Assert.False(imported.Idempotent);
        Assert.Equal(inventory.InventorySha256, imported.AfterInventorySha256);
        Assert.NotEmpty(imported.ReportSignature!);
        Assert.True(File.Exists(Path.Combine(store.DataDirectory, imported.ReportPath!)));
        Assert.Single(await store.ListLegacyMigrationReportsAsync(default));
        var artifactReferences = await store.ListArtifactsAsync(string.Empty, default);
        Assert.Equal(2, artifactReferences.Count);
        Assert.All(artifactReferences, artifact =>
        {
            Assert.True(artifact.PointerOnly);
            Assert.StartsWith(frozen.Path, artifact.SourcePath!, StringComparison.Ordinal);
        });
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM runs WHERE id = 'run-open' AND status = 'process-unknown';"));
            Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM runs WHERE id = 'run-closed' AND status = 'completed';"));
            Assert.Equal(2L, Scalar(connection, "SELECT count(*) FROM artifacts WHERE pointer_only = 1 AND length(content) = 0;"));
            Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM legacy_migration_entities WHERE entity_kind = 'bus-log-reference';"));
            Assert.Equal(5L, Scalar(connection, "SELECT count(*) FROM legacy_migration_orphans;"));
            Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM legacy_migration_orphans WHERE entity_kind = 'coding-attempt' AND orphaned_task_key = 'GONE-9' AND status = 'process-unknown';"));
            Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM legacy_migration_orphans WHERE entity_kind = 'lease' AND entity_key = 'lease-orphan' AND status = 'process-unknown';"));
            Assert.Equal(0L, Scalar(connection, "SELECT count(*) FROM runs WHERE id = 'run-orphan';"));
        }
        var preImportBackupCount = Directory.EnumerateFiles(store.BackupDirectory, "*.db").Count();
        var repeated = await service.ImportAsync(
            frozenRequest with { ExpectedMigrationId = inventory.MigrationId }, inventory, "operator", default);
        Assert.True(repeated.Idempotent);
        Assert.Equal(preImportBackupCount, Directory.EnumerateFiles(store.BackupDirectory, "*.db").Count());

        var backup = await store.CreateBackupAsync(new BackupRequest("post-import"), "operator", default);
        Assert.Equal(inventory.InventorySha256, backup.InventorySha256);
        using var restoredData = new TempDirectory();
        var restoredStore = Store(restoredData.Path);
        await restoredStore.InitializeAsync();
        await restoredStore.ChangeModeAsync(new ChangeModeRequest(TaskServerMode.Maintenance, "restore rehearsal"), "operator", default);
        var copiedBackup = Path.Combine(restoredStore.BackupDirectory, Path.GetFileName(backup.Path));
        File.Copy(backup.Path, copiedBackup);
        var restored = await restoredStore.RestoreBackupAsync(new RestoreRequest(backup.BackupId), "operator", default);
        Assert.True(restored.Restored);
        Assert.Equal(inventory.InventorySha256, restored.InventorySha256);
        var restoredReport = await restoredStore.GetLegacyMigrationReportAsync(inventory.MigrationId, default);
        Assert.NotNull(restoredReport);
        Assert.Equal(inventory.InventorySha256, restoredReport!.AfterInventorySha256);
        Assert.True(File.Exists(Path.Combine(restoredStore.DataDirectory, restoredReport.ReportPath)));
        await using var restoredConnection = new SqliteConnection($"Data Source={restoredStore.DatabasePath};Pooling=False");
        await restoredConnection.OpenAsync();
        Assert.Equal(5L, Scalar(restoredConnection, "SELECT count(*) FROM legacy_migration_orphans;"));
    }

    [Fact]
    public async Task Legacy_inventory_does_not_treat_task_result_workbench_as_a_dossier()
    {
        using var source = new TempDirectory();
        using var data = new TempDirectory();
        var task = Path.Combine(source.Path, "projects", "PROJ-001", "tasks", "2-ready", "AGT-1");
        var results = Path.Combine(task, "results");
        var docs = Path.Combine(source.Path, "docs", "cutover");
        Directory.CreateDirectory(results);
        Directory.CreateDirectory(docs);
        await File.WriteAllTextAsync(Path.Combine(task, "task.json"),
            """{"key":"AGT-1","title":"Task with evidence","state":"2-ready"}""");
        await File.WriteAllTextAsync(Path.Combine(results, "workbench.json"),
            """{"id":"task-result"}""");
        await File.WriteAllTextAsync(Path.Combine(docs, "workbench.json"),
            """{"id":"real-dossier"}""");

        var store = Store(data.Path);
        await store.InitializeAsync();
        var inventory = await new LegacyMigrationService(store).InventoryAsync(
            new LegacyMigrationRequest(source.Path, "Workspace", true), default);

        Assert.Equal(1, inventory.Dossiers);
        Assert.Equal(1, inventory.Artifacts);
    }

    [Fact]
    public async Task Legacy_inventory_counts_a_dossier_once_when_a_registered_repository_is_nested_in_the_root()
    {
        using var source = new TempDirectory();
        using var data = new TempDirectory();
        var repository = Path.Combine(source.Path, "repos", "product");
        Directory.CreateDirectory(Path.Combine(repository, "docs"));
        Directory.CreateDirectory(Path.Combine(source.Path, "projects", "PROJ-001", "tasks", "2-ready", "AGT-1"));
        Directory.CreateDirectory(Path.Combine(source.Path, ".metadata"));
        await File.WriteAllTextAsync(Path.Combine(source.Path, ".metadata", "projects.json"), $$"""
            {"projects":[{"id":"PROJ-001","displayName":"Agent Studio","shortCode":"AGT","nextTaskKeySeq":2,
              "storageLocation":"{{Path.Combine(source.Path, "projects", "PROJ-001", "tasks").Replace("\\", "\\\\")}}",
              "repositoryPath":"{{repository.Replace("\\", "\\\\")}}"}]}
            """);
        await File.WriteAllTextAsync(
            Path.Combine(source.Path, "projects", "PROJ-001", "tasks", "2-ready", "AGT-1", "task.json"),
            """{"key":"AGT-1","title":"Nested repository","state":"2-ready"}""");
        await File.WriteAllTextAsync(Path.Combine(repository, "docs", "workbench.json"),
            """{"schemaVersion":2,"pageKind":"workbench","id":"nested"}""");

        var store = Store(data.Path);
        await store.InitializeAsync();
        var service = new LegacyMigrationService(store);
        var request = new LegacyMigrationRequest(source.Path, "Workspace", true);
        var inventory = await service.InventoryAsync(request, default);

        // The descriptor is reachable from both the legacy root and the registered repository
        // root. Counting it twice would exceed the rows the ledger can hold and abort the import.
        Assert.Equal(1, inventory.Dossiers);

        await store.ChangeModeAsync(new ChangeModeRequest(TaskServerMode.Maintenance, "cutover"), "operator", default);
        var imported = await service.ImportAsync(
            request with { ExpectedMigrationId = inventory.MigrationId }, inventory, "operator", default);
        Assert.True(imported.Imported);
    }

    [Fact]
    public async Task Legacy_import_disambiguates_duplicate_task_key_prefixes_and_reports_them()
    {
        using var source = new TempDirectory();
        using var data = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(source.Path, ".metadata"));
        foreach (var (project, key) in new[] { ("P1", "A-1"), ("P2", "B-1") })
        {
            Directory.CreateDirectory(Path.Combine(source.Path, "projects", project, "tasks", "2-ready", key));
            await File.WriteAllTextAsync(
                Path.Combine(source.Path, "projects", project, "tasks", "2-ready", key, "task.json"),
                $$"""{"key":"{{key}}","title":"{{project}}","state":"2-ready"}""");
        }
        // Neither registered project declares a shortCode, so both fall back to the same literal.
        await File.WriteAllTextAsync(Path.Combine(source.Path, ".metadata", "projects.json"), $$"""
            {"projects":[
              {"id":"P1","displayName":"One","nextTaskKeySeq":2,"storageLocation":"{{Path.Combine(source.Path, "projects", "P1", "tasks").Replace("\\", "\\\\")}}"},
              {"id":"P2","displayName":"Two","nextTaskKeySeq":2,"storageLocation":"{{Path.Combine(source.Path, "projects", "P2", "tasks").Replace("\\", "\\\\")}}"}]}
            """);

        var store = Store(data.Path);
        await store.InitializeAsync();
        var service = new LegacyMigrationService(store);
        var request = new LegacyMigrationRequest(source.Path, "Workspace", true);
        var inventory = await service.InventoryAsync(request, default);
        Assert.Contains(inventory.Warnings, warning => warning.Contains("shares task key prefix", StringComparison.Ordinal));

        await store.ChangeModeAsync(new ChangeModeRequest(TaskServerMode.Maintenance, "cutover"), "operator", default);
        var imported = await service.ImportAsync(
            request with { ExpectedMigrationId = inventory.MigrationId }, inventory, "operator", default);
        Assert.True(imported.Imported);

        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        Assert.Equal(2L, Scalar(connection, "SELECT count(DISTINCT task_key_prefix) FROM projects;"));
    }

    [Fact]
    public async Task Legacy_inventory_degrades_an_unreadable_integration_file_to_a_warning()
    {
        using var source = new TempDirectory();
        using var data = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(source.Path, "projects", "PROJ-001", "tasks", "2-ready", "AGT-1"));
        Directory.CreateDirectory(Path.Combine(source.Path, ".metadata"));
        await File.WriteAllTextAsync(Path.Combine(source.Path, ".metadata", "projects.json"), $$"""
            {"projects":[{"id":"PROJ-001","displayName":"Agent Studio","shortCode":"AGT","nextTaskKeySeq":2,
              "storageLocation":"{{Path.Combine(source.Path, "projects", "PROJ-001", "tasks").Replace("\\", "\\\\")}}"}]}
            """);
        await File.WriteAllTextAsync(
            Path.Combine(source.Path, "projects", "PROJ-001", "tasks", "2-ready", "AGT-1", "task.json"),
            """{"key":"AGT-1","title":"Live","state":"2-ready"}""");
        await File.WriteAllTextAsync(
            Path.Combine(source.Path, ".metadata", "pending-integration-records.json"),
            """{"pendingIntegrations":[{"id":"int-orphan","taskKey":"GONE-9","classification":"integrated-historical"}]}""");
        await File.WriteAllTextAsync(
            Path.Combine(source.Path, ".metadata", "integration-records.json"), "not json at all");

        var store = Store(data.Path);
        await store.InitializeAsync();
        var service = new LegacyMigrationService(store);
        var inventory = await service.InventoryAsync(
            new LegacyMigrationRequest(source.Path, "Workspace", true), default);

        // One corrupt file must not cost the operator the whole inventory run.
        Assert.Contains(inventory.Warnings, warning =>
            warning.Contains("Skipped unreadable integration records", StringComparison.Ordinal));
        Assert.Equal(1, inventory.OrphanedReferences!.IntegrationRecords);
    }

    [Fact]
    public async Task Failed_restore_rolls_back_to_the_live_store_and_remains_ready_in_maintenance()
    {
        await TempDirectory.RunAsync(async temp =>
        {
            var store = Store(temp.Path);
            await store.InitializeAsync();
            var (_, project, _) = await SeedReadyTaskAsync(store);
            var backup = await store.CreateBackupAsync(new BackupRequest("future-schema"), "operator", default);
            await store.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("must survive failed restore"), "test", default);

            await using (var connection = new SqliteConnection($"Data Source={backup.Path};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE meta SET value = '999' WHERE key = 'schema_version';";
                await command.ExecuteNonQueryAsync();
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await command.ExecuteNonQueryAsync();
            }

            var serverId = store.ServerId;
            await store.ChangeModeAsync(new ChangeModeRequest(TaskServerMode.Maintenance, "restore rehearsal"), "operator", default);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.RestoreBackupAsync(new RestoreRequest(backup.BackupId), "operator", default));

            Assert.Contains("newer than this service supports", error.Message);
            Assert.True(store.AuthorityReady);
            Assert.Equal(TaskServerMode.Maintenance, store.Mode);
            Assert.Equal(serverId, store.ServerId);
            Assert.Equal(2, (await store.ListTasksAsync(project.ProjectId, default)).Count);
            AssertCanOpenExclusively(backup.Path);
            AssertCanOpenExclusively(store.DatabasePath);
        });
    }
}

public sealed class TaskServerRunDeliveryStoreTests(InitializedStoreFixture fixture) : TaskServerStoreTestBase(fixture)
{
    [Fact]
    public async Task Result_push_events_bind_to_the_fenced_run_and_replay_through_project_cursor()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var run = claim.Run!;
        var lease = claim.Lease!;
        var receipt = new ResultPushReceipt(run.RunId, "git.test/org/repo", "git.test/org/repo",
            "refs/heads/runner/card", new string('a', 40), new DateTime(2026, 11, 29, 19, 27, 12, DateTimeKind.Utc),
            ResultPushCustody.LocalWorktreeRetained, ResultPushRefusal.RemoteRejected, 1);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var request = new EventIngestRequest("event-push", ResultPushReceipt.EventKind,
            JsonSerializer.Serialize(receipt, json), "push-receipt", lease.Fence,
            receipt.AtUtc, "runner-a", "instance-a", lease.LeaseId, 1);

        await Assert.ThrowsAsync<ArgumentException>(() => store.IngestEventAsync(run.RunId,
            request with { PayloadJson = JsonSerializer.Serialize(receipt with { AttemptId = "other" }, json) },
            "runner-a", default));
        var created = await store.IngestEventAsync(run.RunId, request, "runner-a", default);
        var replay = await store.IngestEventAsync(run.RunId, request, "runner-a", default);
        Assert.Equal(created.Cursor, replay.Cursor);
        var entry = Assert.Single(await store.ListProjectResultPushEventsAsync(project.ProjectId, 0, default));
        Assert.Equal(new ProjectResultPushEvent(created.Cursor, task.TaskKey, receipt), entry);
        Assert.Empty(await store.ListProjectResultPushEventsAsync(project.Name, entry.Cursor, default));
        Assert.Empty(await store.ListProjectResultPushEventsAsync("other-project", 0, default));
    }

    [Fact]
    public async Task Idempotency_keys_replay_the_same_ingest_and_reject_cross_run_aliases()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, _) = await SeedReadyTaskAsync(store);
        await store.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("Second task", "Do more work", "2-ready"), "test", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var first = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var second = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var firstRun = first.Run!;
        var firstLease = first.Lease!;
        var secondRun = second.Run!;
        var secondLease = second.Lease!;

        var eventRequest = new EventIngestRequest("evt-1", "runner.output", "{\"text\":\"hello\"}", "shared-event-key", firstLease.Fence);
        var eventCreated = await store.IngestEventAsync(firstRun.RunId, eventRequest, "runner-a", default);
        var eventReplay = await store.IngestEventAsync(firstRun.RunId, eventRequest with { EventId = "evt-retry" }, "runner-a", default);
        Assert.Equal(eventCreated.EventId, eventReplay.EventId);
        var eventConflict = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.IngestEventAsync(
            secondRun.RunId,
            eventRequest with { EventId = "evt-other", Fence = secondLease.Fence },
            "runner-a",
            default));
        Assert.Equal("idempotency-conflict", eventConflict.Code);

        var bytes = Encoding.UTF8.GetBytes("evidence");
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var artifactRequest = new ArtifactIngestRequest(
            "art-1", "result.txt", "text/plain", Convert.ToBase64String(bytes), sha, "shared-artifact-key", firstLease.Fence);
        var artifactCreated = await store.IngestArtifactAsync(firstRun.RunId, artifactRequest, "runner-a", default);
        var artifactReplay = await store.IngestArtifactAsync(firstRun.RunId, artifactRequest with { ArtifactId = "art-retry" }, "runner-a", default);
        Assert.Equal(artifactCreated.ArtifactId, artifactReplay.ArtifactId);
        var artifactConflict = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.IngestArtifactAsync(
            secondRun.RunId,
            artifactRequest with { ArtifactId = "art-other", Fence = secondLease.Fence },
            "runner-a",
            default));
        Assert.Equal("idempotency-conflict", artifactConflict.Code);

        var audit = await store.ListAuditAsync(0, default);
        Assert.Single(audit, record => record.Action == "event.ingested");
        Assert.Single(audit, record => record.Action == "artifact.ingested");
    }

    [Fact]
    public async Task Exact_run_authority_can_upload_artifacts_after_completion()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var run = claim.Run!;
        var lease = claim.Lease!;
        await store.CompleteRunAsync(
            run.RunId,
            new CompleteRunRequest(
                "runner-a",
                "instance-a",
                lease.LeaseId,
                lease.Fence,
                ExecutionOutcomeKind.LaunchFailure.ToString(),
                "code delivery report precedes optional evidence",
                IdempotencyKey: "completion-before-artifact",
                Sequence: 1),
            "runner-a",
            default);

        var bytes = Encoding.UTF8.GetBytes("bounded evidence");
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var artifact = await store.IngestArtifactAsync(
            run.RunId,
            new ArtifactIngestRequest(
                "artifact-after-completion",
                "results/proof.txt",
                "text/plain",
                Convert.ToBase64String(bytes),
                sha,
                "artifact-after-completion",
                lease.Fence,
                "runner-a",
                "instance-a",
                lease.LeaseId,
                Sequence: 2),
            "runner-a",
            default);

        Assert.Equal("results/proof.txt", artifact.Name);
        Assert.Equal(bytes.LongLength, artifact.SizeBytes);
    }

    [Fact]
    public async Task Typed_outcome_completion_is_fenced_idempotent_and_survives_restart_with_raw_facts()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var run = claim.Run!;
        var lease = claim.Lease!;

        var wrongIdentity = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
            "run-other",
            ExecutionAttemptKind.Coding,
            StdErr: "HTTP 401 Missing bearer authentication",
            ExitCode: 1,
            DurableOutputState: DurableOutputState.Published,
            DurableOutputReference: "refs/heads/runner/test"));
        var identityConflict = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.CompleteRunAsync(
            run.RunId,
            new CompleteRunRequest(
                "runner-a",
                "instance-a",
                lease.LeaseId,
                lease.Fence,
                ExecutionOutcomeKind.AuthenticationFailure.ToString(),
                IdempotencyKey: $"completion:{run.RunId}:wrong-attempt",
                Sequence: 1,
                OutcomeDecision: wrongIdentity),
            "runner-a",
            default));
        Assert.Equal("attempt-identity-mismatch", identityConflict.Code);

        var decision = ExecutionOutcomeAdapter.Classify(wrongIdentity.RawFacts with { AttemptId = run.RunId });
        var outcomeConflict = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.CompleteRunAsync(
            run.RunId,
            new CompleteRunRequest(
                "runner-a",
                "instance-a",
                lease.LeaseId,
                lease.Fence,
                ExecutionOutcomeKind.SuccessfulCompletion.ToString(),
                IdempotencyKey: $"completion:{run.RunId}:outcome-mismatch",
                Sequence: 1,
                OutcomeDecision: decision),
            "runner-a",
            default));
        Assert.Equal("outcome-decision-mismatch", outcomeConflict.Code);

        var request = new CompleteRunRequest(
            "runner-a",
            "instance-a",
            lease.LeaseId,
            lease.Fence,
            decision.Outcome.ToString(),
            "provider capability is unavailable",
            IdempotencyKey: $"completion:{run.RunId}:typed-outcome",
            Sequence: 1,
            OutcomeDecision: decision);

        var completed = await store.CompleteRunAsync(run.RunId, request, "runner-a", default);
        var replay = await store.CompleteRunAsync(run.RunId, request, "runner-a", default);
        var conflictingReplay = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.CompleteRunAsync(
            run.RunId,
            request with
            {
                OutcomeDecision = ExecutionOutcomeAdapter.Classify(
                    decision.RawFacts with { StdErr = "HTTP 401 different replay facts" }),
            },
            "runner-a",
            default));

        Assert.Equal(ExecutionOutcomeKind.AuthenticationFailure.ToString(), completed.Status);
        Assert.Equal(completed, replay);
        Assert.Equal("completion-conflict", conflictingReplay.Code);
        var firstEvents = await store.ListEventsAsync(run.RunId, 0, default);
        var classified = Assert.Single(firstEvents, item => item.Kind == "execution.outcome.classified");
        using (var payload = JsonDocument.Parse(classified.PayloadJson))
        {
            Assert.Equal(ExecutionOutcomeAdapter.Version, payload.RootElement.GetProperty("classifierVersion").GetString());
            Assert.Equal("authenticationFailure", payload.RootElement.GetProperty("outcome").GetString());
            Assert.Equal("waitForCapabilityRecovery", payload.RootElement.GetProperty("recoveryAction").GetString());
            Assert.Equal("high", payload.RootElement.GetProperty("confidence").GetString());
            Assert.Equal(
                "HTTP 401 Missing bearer authentication",
                payload.RootElement.GetProperty("rawFacts").GetProperty("stdErr").GetString());
        }

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        var replayedEvents = await restarted.ListEventsAsync(run.RunId, 0, default);
        Assert.Equal(classified, Assert.Single(replayedEvents, item => item.Kind == "execution.outcome.classified"));
        var timeline = Assert.Single(await restarted.ListAttemptsAsync(project.ProjectId, task.TaskKey, default));
        Assert.Equal(run.RunId, timeline.Run.RunId);
        Assert.Equal(ExecutionOutcomeKind.AuthenticationFailure, timeline.OutcomeDecision!.Outcome);
        Assert.Equal(ExecutionRecoveryAction.WaitForCapabilityRecovery, timeline.OutcomeDecision.RecoveryAction);
        Assert.Equal("HTTP 401 Missing bearer authentication", timeline.OutcomeDecision.RawFacts.StdErr);
    }
}

public sealed class TaskServerModelCapabilityStoreTests(InitializedStoreFixture fixture) : TaskServerStoreTestBase(fixture)
{
    [Fact]
    public async Task Provider_rejection_with_salvage_returns_task_ready_on_declared_sibling_route()
    {
        const string salvageRef = "refs/heads/agent-studio/salvage/runner/AGT-2874/run-1/fence-1/1111111";
        const string salvageSha = "1111111111111111111111111111111111111111";
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, task.CreatedAt);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var decision = ProviderRefusalDecision(claim.Run!.RunId, "gpt-6-astra");

        await store.CompleteRunAsync(
            claim.Run.RunId,
            new CompleteRunRequest(
                "runner-a",
                "instance-a",
                claim.Lease!.LeaseId,
                claim.Lease.Fence,
                decision.Outcome.ToString(),
                IdempotencyKey: $"completion:{claim.Run.RunId}:provider-refusal",
                Sequence: 1,
                OutcomeDecision: decision,
                SalvageBranch: salvageRef,
                SalvageCommitSha: salvageSha),
            "runner-a",
            default);

        Assert.Equal("2-ready", (await store.GetTaskAsync(project.ProjectId, task.TaskKey, default))!.State);
        var continuation = await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("gpt-6-astra", continuation.ModelFallback!.From);
        Assert.Equal(CodexRoutingPolicy.StandardModel, continuation.ModelFallback.To);
        Assert.Equal("high", continuation.ModelFallback.ThinkingLevel);
        Assert.False(continuation.ModelFallback.CardPinned);
        Assert.Equal(salvageRef, continuation.ContinuationBaseRef);
        Assert.Equal(salvageSha, continuation.ContinuationBaseSha);
        var fleet = Assert.Single(await store.ListProviderRejectionCountsAsync(14, default));
        Assert.Equal("gpt-6-astra", fleet.Model);
        Assert.Equal(1, fleet.Count);
        Assert.Equal("unsupported_parameter access_programs.cyber", Assert.Single(fleet.Refusals));
    }

    [Fact]
    public async Task Provider_rejection_without_declared_sibling_escalates_instead_of_retrying_same_model()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var decision = ProviderRefusalDecision(claim.Run!.RunId, CodexRoutingPolicy.StandardModel);

        await store.CompleteRunAsync(
            claim.Run.RunId,
            new CompleteRunRequest(
                "runner-a",
                "instance-a",
                claim.Lease!.LeaseId,
                claim.Lease.Fence,
                decision.Outcome.ToString(),
                IdempotencyKey: $"completion:{claim.Run.RunId}:provider-refusal",
                Sequence: 1,
                OutcomeDecision: decision,
                SalvageBranch: "refs/heads/runner/salvage/AGT-2874",
                SalvageCommitSha: "2222222222222222222222222222222222222222"),
            "runner-a",
            default);

        Assert.Equal("5-human-review", (await store.GetTaskAsync(project.ProjectId, task.TaskKey, default))!.State);
    }

    [Fact]
    public async Task Claim_requires_fresh_host_acceptance_of_the_primary_named_model()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("claude", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest("claude-opus-5", 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await AdvertiseModelsAsync(store, clock, 1, 1, ("codex", "gpt-6-sol", "ready"));

        var unverified = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("empty", unverified.Status);

        clock.Advance(TimeSpan.FromSeconds(1));
        await AdvertiseModelsAsync(store, clock, 2, 2,
            ("codex", "gpt-6-sol", "ready"), ("claude", "claude-opus-5", "ready"));
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", claim.Status);
        Assert.Equal(task.TaskId, claim.Task?.TaskId);
    }

    [Fact]
    public async Task Legacy_host_without_model_acceptance_can_claim_named_primary()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest("gpt-6-sol", 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);

        Assert.Equal("claimed", (await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);
    }

    [Fact]
    public async Task Legacy_executor_is_marked_for_upgrade_in_execution_host_snapshot()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", 2, clock.GetUtcNow().UtcDateTime, 180, 1,
            [new AdvertisedCapabilityDto(CapabilityProtocol.CodingExecutor, "executor", "ready")]),
            "runner-a", default);

        var legacy = Assert.Single((await store.ListRunnerCapabilitySnapshotsAsync(default))
            .Single().Capabilities, item => item.Key == "host-upgrade:model-acceptance");
        Assert.Contains("Upgrade required for model acceptance", legacy.Reason);

        await AdvertiseModelsAsync(store, clock, 2, 1, ("codex", "gpt-6-sol", "ready"));
        Assert.DoesNotContain((await store.ListRunnerCapabilitySnapshotsAsync(default))
            .Single().Capabilities, item => item.Key == "host-upgrade:model-acceptance");
    }

    [Fact]
    public async Task Advertised_unavailable_model_refuses_claim()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest("gpt-6-sol", 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await AdvertiseModelsAsync(store, clock, 1, 1, ("codex", "gpt-6-sol", "unavailable"));

        var refusal = await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("empty", refusal.Status);
        Assert.Contains("Host model unavailable on", refusal.Message);
        Assert.Contains("model-acceptance:codex:gpt-6-sol", refusal.Message);
    }

    [Theory]
    [InlineData(CodexCliRelease.Gpt61Sol)]
    [InlineData(CodexCliRelease.Gpt61Terra)]
    [InlineData(CodexCliRelease.Gpt62Sol)]
    [InlineData(CodexCliRelease.Gpt62Astra)]
    [InlineData(CodexCliRelease.Gpt63Astra)]
    public async Task Version_gated_codex_claim_below_cli_floor_reports_version_instead_of_account(string model)
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest(model, 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", 2, clock.GetUtcNow().UtcDateTime, 180, 1,
            [
                new(CapabilityProtocol.CliExecution("codex"), "cli-execution", Version: "0.155.0"),
                new(CapabilityProtocol.ModelAcceptance("codex", model), "model-acceptance", "unavailable"),
            ]), "runner-a", default);

        var refusal = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("empty", refusal.Status);
        Assert.Contains($"This CLI version does not offer {model}", refusal.Message);
        Assert.Contains($"codex-cli 0.155.0 requires {CodexCliRelease.MinimumVersionForModel(model)}", refusal.Message);
        Assert.DoesNotContain("login", refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("0.177.0", "empty")]
    [InlineData("0.177.4", "claimed")]
    public async Task Gpt63Astra_pin_is_claimed_only_by_a_host_at_or_above_codex_cli_0177_1(
        string installed, string expected)
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest(CodexCliRelease.Gpt63Astra, 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        // Even a stale "ready" acceptance from a too-old CLI must not admit the model.
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", 2, clock.GetUtcNow().UtcDateTime, 180, 1,
            [
                new(CapabilityProtocol.CliExecution("codex"), "cli-execution", Version: installed),
                new(CapabilityProtocol.ModelAcceptance("codex", CodexCliRelease.Gpt63Astra), "model-acceptance", "ready",
                    CredentialGeneration: "login-1", CredentialObservedAt: clock.GetUtcNow().UtcDateTime, ProbeSequence: 1),
            ]), "runner-a", default);

        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal(expected, claim.Status);
        if (expected == "claimed") Assert.Equal(task.TaskId, claim.Task?.TaskId);
        else Assert.Contains($"codex-cli {installed} requires 0.177.1 or newer", claim.Message);
    }

    [Theory]
    [InlineData(CodexCliRelease.Gpt62Sol)]
    [InlineData(CodexCliRelease.Gpt62Astra)]
    public async Task Gpt62_pin_is_claimed_by_a_host_at_the_cli_floor_that_accepted_it(string model)
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest(model, 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", 2, clock.GetUtcNow().UtcDateTime, 180, 1,
            [
                new(CapabilityProtocol.CliExecution("codex"), "cli-execution", Version: CodexCliRelease.Gpt62MinimumVersion),
                new(CapabilityProtocol.ModelAcceptance("codex", model), "model-acceptance", "ready",
                    CredentialGeneration: "login-1", CredentialObservedAt: clock.GetUtcNow().UtcDateTime, ProbeSequence: 1),
            ]), "runner-a", default);

        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", claim.Status);
        Assert.Equal(task.TaskId, claim.Task?.TaskId);
    }

    [Theory]
    [InlineData("2.1.292", "ready", "empty")]
    [InlineData(null, "ready", "empty")]
    [InlineData("2.1.293", "unavailable", "empty")]
    [InlineData("2.1.293", null, "empty")]
    [InlineData("2.1.293", "ready", "claimed")]
    public async Task Haiku55_claim_requires_both_the_cli_floor_and_host_acceptance(
        string? version, string? status, string expected)
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("claude", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest(ClaudeCliRelease.Haiku55, 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var key = CapabilityProtocol.ModelAcceptance("claude", ClaudeCliRelease.Haiku55);
        List<AdvertisedCapabilityDto> capabilities =
            [new(CapabilityProtocol.CliExecution("claude"), "cli-execution", Version: version)];
        if (status is not null)
            capabilities.Add(new(key, "model-acceptance", status, CredentialGeneration: "login-1",
                CredentialObservedAt: clock.GetUtcNow().UtcDateTime, ProbeSequence: 1));
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", 2, clock.GetUtcNow().UtcDateTime, 180, 1, capabilities),
            "runner-a", default);
        var snapshot = Assert.Single(await store.ListRunnerCapabilitySnapshotsAsync(default));
        var evidence = snapshot.Capabilities.FirstOrDefault(item => item.Key == key);
        Assert.Equal(status is null ? null : expected == "claimed" ? "ready" : "unavailable",
            evidence?.AdvertisedStatus);

        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal(expected, claim.Status);
        if (version != "2.1.293") Assert.Contains("2.1.293", claim.Message);
    }

    [Fact]
    public async Task Unknown_model_waits_during_grace_then_names_host_capability()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest("gpt-6-sol", 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await AdvertiseModelsAsync(store, clock, 1, 1, ("codex", "gpt-6-sol", "unknown"));

        var pending = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("empty", pending.Status);
        Assert.Contains("verifying model-acceptance:codex:gpt-6-sol", pending.Message);
        Assert.DoesNotContain("reset", pending.Message, StringComparison.OrdinalIgnoreCase);

        clock.Advance(TimeSpan.FromMinutes(10));
        var refused = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("empty", refused.Status);
        Assert.Contains("Host capability missing on", refused.Message);
        Assert.Contains("model-acceptance:codex:gpt-6-sol", refused.Message);
    }

    [Fact]
    public async Task Claim_refuses_a_primary_model_whose_acceptance_went_stale()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest("gpt-6-sol", 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await AdvertiseModelsAsync(store, clock, 1, 1, ("codex", "gpt-6-sol", "ready"));

        clock.Advance(TimeSpan.FromSeconds(181));

        Assert.Equal("empty", (await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);
    }

    [Fact]
    public async Task Unsupported_host_model_returns_ready_and_holds_claim_until_causally_newer_acceptance()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest("gpt-6-sol", 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await AdvertiseModelsAsync(store, clock, 1, 4, ("codex", "gpt-6-sol", "ready"));
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", claim.Status);
        await CompleteWithModelRefusalAsync(store, claim, "model-refusal");

        Assert.Equal("2-ready", (await store.GetTaskAsync(project.ProjectId, task.TaskKey, default))!.State);
        Assert.Equal("empty", (await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);
        Assert.Contains(await store.ListEventsAsync(claim.Run!.RunId, 0, default),
            item => item.Kind == "execution.model-capability-held");

        // Delayed advertisement built before the rejection, with the runner
        // clock a minute ahead of the server: its observation time is later
        // than the rejection, but it is not causal evidence.
        clock.Advance(TimeSpan.FromSeconds(1));
        var runnerAhead = TimeSpan.FromMinutes(1);
        await AdvertiseModelsAsync(store, clock, 2, 4, runnerAhead, ("codex", "gpt-6-sol", "ready"));
        Assert.Equal("empty", (await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);
        Assert.Equal("unavailable", Assert.Single(
            (await store.ListRunnerCapabilitySnapshotsAsync(default)).Single().Capabilities).AdvertisedStatus);

        // The runner learns of the refusal, then a later probe succeeds.
        clock.Advance(TimeSpan.FromSeconds(1));
        await AdvertiseModelsAsync(store, clock, 3, 5, runnerAhead, ("codex", "gpt-6-sol", "unavailable"));
        clock.Advance(TimeSpan.FromSeconds(1));
        await AdvertiseModelsAsync(store, clock, 4, 5, runnerAhead, ("codex", "gpt-6-sol", "ready"));
        Assert.Equal("empty", (await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);

        clock.Advance(TimeSpan.FromSeconds(1));
        await AdvertiseModelsAsync(store, clock, 5, 6, runnerAhead, ("codex", "gpt-6-sol", "ready"));
        Assert.Equal("claimed", (await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);
    }

    [Fact]
    public async Task Rejected_fallback_does_not_hold_a_recovered_primary_route()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("claude", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest("claude-opus-5", 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await AdvertiseModelsAsync(store, clock, 1, 1, ("claude", "claude-opus-5", "ready"));

        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        await CompleteWithModelRefusalAsync(store, claim, "fallback-refusal");

        Assert.Equal("2-ready", (await store.GetTaskAsync(project.ProjectId, task.TaskKey, default))!.State);
        Assert.Contains(await store.ListEventsAsync(claim.Run!.RunId, 0, default),
            item => item.Kind == "execution.model-capability-held");
        Assert.Equal("claimed", (await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);
    }

    [Fact]
    public async Task Rejected_same_provider_fallback_does_not_hold_a_blank_primary_route()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", CapabilityProtocol.CurrentSchemaVersion, clock.GetUtcNow().UtcDateTime, 180, 1,
            [
                new(CapabilityProtocol.CliExecution("codex"), "cli-execution"),
                new(CapabilityProtocol.ProviderAuthentication("codex"), "provider-auth"),
            ]), "runner-a", default);

        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", claim.Status);
        await CompleteWithModelRefusalAsync(store, claim, "same-provider-refusal");

        Assert.Equal("2-ready", (await store.GetTaskAsync(project.ProjectId, task.TaskKey, default))!.State);
        Assert.Equal("claimed", (await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);
    }

    [Fact]
    public async Task Capability_response_names_configured_quota_routes_and_ready_card_models()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest("gpt-6.2-sol", 1), "operator", default);
        await store.SetQuotaModelRoutesAsync(new SetQuotaModelRoutesRequest("""
            {"claude":{"cliType":"claude","primaryModel":"claude-opus-5-5","fallbackCliType":"codex","fallbackModel":"gpt-6.3-sol"}}
            """), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);

        var snapshot = await AdvertiseModelsAsync(store, clock, 1, 1, ("codex", "gpt-6-sol", "ready"));

        Assert.Equal(
            [
                new ConfiguredModelRouteDto("codex", "gpt-6.2-sol"),
                new ConfiguredModelRouteDto("claude", "claude-opus-5-5"),
                new ConfiguredModelRouteDto("codex", "gpt-6.3-sol"),
            ],
            snapshot.ConfiguredModelRoutes);
    }

    [Fact]
    public async Task Permit_is_not_reoffered_or_accepted_without_fresh_causal_model_acceptance()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest("gpt-6-sol", 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", new RegisterRunnerRequest(
            "runner", "host-a", "instance-a", "1.0.0", TaskServerProtocol.Current,
            [ReviewCapabilities.CodingExecutor, "permits", "local-queue", "host-post-processing"],
            HostOrchestratorContract.MinimumSupported, HostOrchestratorContract.MaximumSupported),
            "runner-a", default);
        long reportSequence = 0;
        Task<HostReportResponse> ReportAsync() => store.AcceptHostReportAsync("runner-a", new HostReportRequest(
            HostOrchestratorContract.Current, "host-a", "instance-a", ++reportSequence,
            clock.GetUtcNow().UtcDateTime, new HostCapacityDto(2, 2, 0, 0, 2),
            [new HostCapabilityDto("git-push", "ready", ObservedAt: clock.GetUtcNow().UtcDateTime)],
            [], [], []), "runner-a", default);
        Task<WorkPermitAcceptanceDto> AcceptAsync(HostReportResponse report, string key)
            => store.AcceptWorkPermitAsync(Assert.Single(report.AvailableWork).PermitId,
                new WorkPermitAcceptRequest(HostOrchestratorContract.Current, "host-a", "instance-a",
                    "runner-a", report.AcceptedSequence, report.PolicyVersion, key), "runner-a", default);

        await AdvertiseModelsAsync(store, clock, 1, 1, ("codex", "gpt-6-sol", "ready"));
        var offered = await ReportAsync();
        Assert.Single(offered.AvailableWork);

        // The offer was valid; acceptance after the probe went stale is not.
        clock.Advance(TimeSpan.FromSeconds(181));
        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() => AcceptAsync(offered, "accept-stale"));
        Assert.Equal("work-permit-model-unverified", stale.Code);

        // The launch on this host is refused while the permit stays available.
        await AdvertiseModelsAsync(store, clock, 2, 2, ("codex", "gpt-6-sol", "ready"));
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        Assert.Equal("claimed", claim.Status);
        await CompleteWithModelRefusalAsync(store, claim, "permit-refusal");
        Assert.Equal("2-ready", (await store.GetTaskAsync(project.ProjectId, task.TaskKey, default))!.State);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty((await ReportAsync()).AvailableWork);
        clock.Advance(TimeSpan.FromSeconds(1));
        await AdvertiseModelsAsync(store, clock, 3, 2, ("codex", "gpt-6-sol", "ready"));
        Assert.Empty((await ReportAsync()).AvailableWork);

        clock.Advance(TimeSpan.FromSeconds(1));
        await AdvertiseModelsAsync(store, clock, 4, 3, ("codex", "gpt-6-sol", "unavailable"));
        clock.Advance(TimeSpan.FromSeconds(1));
        await AdvertiseModelsAsync(store, clock, 5, 4, ("codex", "gpt-6-sol", "ready"));
        Assert.Equal("accepted", (await AcceptAsync(await ReportAsync(), "accept-recovered")).Status);
    }

    [Fact]
    public async Task Held_primary_model_does_not_hide_a_provider_refusal_sibling_route()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest("gpt-6-astra", 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await store.RegisterRunnerAsync("runner-b", Runner("instance-b") with { HostId = "host-b" }, "test", default);
        await AdvertiseModelsAsync(store, clock, 1, 1,
            ("codex", "gpt-6-astra", "ready"), ("codex", CodexRoutingPolicy.StandardModel, "ready"));
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-b", "instance-b", 2, clock.GetUtcNow().UtcDateTime, 180, 1,
            [new AdvertisedCapabilityDto(
                CapabilityProtocol.ModelAcceptance("codex", "gpt-6-astra"),
                "model-acceptance", "ready", CredentialGeneration: "login-1",
                CredentialObservedAt: clock.GetUtcNow().UtcDateTime, ProbeSequence: 1)]),
            "runner-b", default);
        await HoldPrimaryOnRunnerAAsync(store, "gpt-6-astra");
        Assert.NotEqual("claimed", (await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);

        var other = await store.ClaimAsync(new ClaimRequest("runner-b", "instance-b"), "test", default);
        var refusal = ProviderRefusalDecision(other.Run!.RunId, "gpt-6-astra");
        await store.CompleteRunAsync(other.Run.RunId,
            new CompleteRunRequest("runner-b", "instance-b", other.Lease!.LeaseId,
                other.Lease.Fence, refusal.Outcome.ToString(),
                IdempotencyKey: $"completion:{other.Run.RunId}:provider-refusal",
                Sequence: 1, OutcomeDecision: refusal,
                SalvageBranch: "refs/heads/agent-studio/salvage/runner/AGT-3258/run-1/fence-2/1111111",
                SalvageCommitSha: "1111111111111111111111111111111111111111"), "runner-b", default);

        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);

        Assert.Equal("claimed", claim.Status);
        Assert.Equal(CodexRoutingPolicy.StandardModel, claim.ModelFallback?.To);
    }

    [Fact]
    public async Task Held_primary_model_does_not_hide_an_operator_selected_route()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId,
            new SetTaskCliTypeRequest("codex", 0), "operator", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId,
            new SetTaskModelRequest("gpt-6-sol", 1), "operator", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await AdvertiseModelsAsync(store, clock, 1, 1,
            ("codex", "gpt-6-sol", "ready"), ("codex", "gpt-5.6-sol", "ready"));
        await HoldPrimaryOnRunnerAAsync(store, "gpt-6-sol");
        Assert.NotEqual("claimed", (await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"), "test", default)).Status);

        var held = (await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!;
        await store.SubmitContinuationIntentAsync(project.ProjectId, task.TaskId,
            new ContinuationIntentRequest(1, "other-model", held.Version,
                "Continue on the accepted model", "gpt-5.6-sol", "codex", null, "continue", "operator"),
            "operator", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);

        Assert.Equal("claimed", claim.Status);
        Assert.Equal("gpt-5.6-sol", claim.ContinuationIntent?.Model);
    }
}

public sealed class TaskServerCompletionStoreTests(InitializedStoreFixture fixture) : TaskServerStoreTestBase(fixture)
{
    [Fact]
    public async Task Needs_input_completion_persists_question_and_salvage_branch_and_routes_to_human_review()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var run = claim.Run!;
        var lease = claim.Lease!;
        const string question = "Which deployment strategy should I implement?\n\n"
            + "- Option A: managed connector. Recommended for simpler operations.\n"
            + "- Option B: direct LAN deployment. Requires customer network access.\n\n"
            + "Reply with A or B to continue.";
        const string salvageBranch = "runner/agent-runner-01/AGT-2736";
        var request = new CompleteRunRequest(
            "runner-a",
            "instance-a",
            lease.LeaseId,
            lease.Fence,
            ExecutionOutcomeKind.ExplicitAgentBlocker.ToString(),
            "choose-connector-vs-lan-deployment-strategy",
            IdempotencyKey: $"completion:{run.RunId}:needs-input",
            Sequence: 1,
            NeedsInputMessage: question,
            SalvageBranch: salvageBranch);

        await store.CompleteRunAsync(run.RunId, request, "runner-a", default);
        await store.CompleteRunAsync(run.RunId, request, "runner-a", default);

        Assert.Equal("5-human-review", (await store.GetTaskAsync(
            project.ProjectId, task.TaskKey, default))!.State);
        using var completion = JsonDocument.Parse(Assert.Single(
            await store.ListEventsAsync(run.RunId, 0, default),
            item => item.Kind == LifecycleEventKinds.RunCompleted).PayloadJson);
        Assert.Equal(
            "Which deployment strategy should I implement?",
            completion.RootElement.GetProperty("needsInputFirstLine").GetString());
        Assert.Equal(
            "results/needs-input.md",
            completion.RootElement.GetProperty("needsInputArtifact").GetString());
        Assert.Equal(salvageBranch, completion.RootElement.GetProperty("salvageBranch").GetString());

        var audit = Assert.Single(
            await store.ListAuditAsync(0, default),
            entry => entry.Action == "run.completed");
        using var auditPayload = JsonDocument.Parse(audit.DetailJson);
        Assert.Equal(question, auditPayload.RootElement.GetProperty("NeedsInputMessage").GetString());
        Assert.Equal(salvageBranch, auditPayload.RootElement.GetProperty("SalvageBranch").GetString());
    }

    [Fact]
    public async Task Typed_event_payloads_fail_before_persistence_when_the_bound_is_exceeded()
    {
        using var temp = _fixture.CreateDirectory();
        var store = new TaskServerStore(
            Options.Create(new TaskServerOptions
            {
                DataDirectory = temp.Path,
                MaximumEventPayloadBytes = 128,
            }),
            TimeProvider.System);
        await store.InitializeAsync();
        await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"),
            "test",
            default);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => store.IngestEventAsync(
            claim.Run!.RunId,
            new EventIngestRequest(
                "evt-oversized",
                LifecycleEventKinds.ToolTrace,
                new string('x', 129),
                "oversized-event",
                claim.Lease!.Fence),
            "runner-a",
            default));

        Assert.Contains("128-byte limit", error.Message);
        Assert.Empty(await store.ListEventsAsync(claim.Run!.RunId, 0, default));
    }

    [Fact]
    public async Task Protocol_novelty_event_remains_visible_in_run_and_task_history()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"),
            "test",
            default);
        var novelty = new ProtocolNoveltyTelemetry(
            "codex",
            "0.7.0",
            "item.completed/future_widget",
            1,
            1,
            new string('a', 64));

        var ingested = await store.IngestEventAsync(
            claim.Run!.RunId,
            new EventIngestRequest(
                "evt-protocol-novelty",
                LifecycleEventKinds.ProtocolUnknownFrame,
                JsonSerializer.Serialize(new { stream = "system", text = novelty.ToMarker() }),
                "protocol-novelty-1",
                claim.Lease!.Fence),
            "runner-a",
            default);

        Assert.Equal(LifecycleEventKinds.ProtocolUnknownFrame, ingested.Kind);
        var runJournal = await store.ListEventsAsync(claim.Run.RunId, 0, default);
        Assert.Equal(ingested, Assert.Single(runJournal));
        var taskHistory = await store.GetTaskHistoryAsync(project.ProjectId, task.TaskKey, 0, default);
        Assert.NotNull(taskHistory);
        Assert.Equal(ingested, Assert.Single(taskHistory!.Events));
    }

    [Fact]
    public async Task Drain_stops_new_admission_allows_completion_and_prepares_safe_shutdown()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        await store.ChangeModeAsync(new ChangeModeRequest(TaskServerMode.Draining, "upgrade"), "operator", default);

        var admission = await Assert.ThrowsAsync<TaskServerConflictException>(
            () => store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default));
        Assert.Equal("admission-closed", admission.Code);

        var lease = claim.Lease!;
        var inventoryPulse = await store.ClaimAsync(
            new ClaimRequest(
                "runner-a",
                "instance-a",
                AvailableSlots: 0,
                Inventory: new RunnerProcessInventory(
                    DateTime.UtcNow,
                    [new RunnerProcessInfo(
                        claim.Run!.RunId,
                        claim.Task!.TaskKey,
                        4242,
                        "/worktrees/active",
                        DateTime.UtcNow)])),
            "runner-a",
            default);
        Assert.Equal("empty", inventoryPulse.Status);
        var renewed = await store.RenewLeaseAsync(
            claim.Run!.RunId,
            new LeaseRenewRequest(
                "runner-a",
                "instance-a",
                lease.LeaseId,
                lease.Fence),
            "runner-a",
            default);
        Assert.Equal("renewed", renewed.Status);

        var handoff = await store.AcknowledgeResultHandoffAsync(
            claim.Run!.RunId,
            Handoff(claim.Run.RunId, lease, sequence: 1),
            "runner-a",
            default);
        await store.CompleteRunAsync(
            claim.Run.RunId,
            new CompleteRunRequest(
                "runner-a", "instance-a", lease.LeaseId, lease.Fence, "success",
                ResultEnvelopeDigest: handoff.EnvelopeDigest,
                IdempotencyKey: $"completion:{claim.Run.RunId}",
                Sequence: 2),
            "runner-a",
            default);
        var prepared = await store.PrepareShutdownAsync(new PrepareShutdownRequest("upgrade"), "operator", default);
        Assert.True(prepared.SafeToStop);
        Assert.Equal(TaskServerMode.Maintenance, prepared.Mode);
    }

    [Fact]
    public async Task Lost_handoff_ack_replays_one_envelope_and_one_lane_transition()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var run = claim.Run!;
        var lease = claim.Lease!;
        var request = Handoff(run.RunId, lease, sequence: 4);

        var first = await store.AcknowledgeResultHandoffAsync(run.RunId, request, "runner-a", default);
        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        var replay = await restarted.AcknowledgeResultHandoffAsync(
            run.RunId, request, "runner-a", default);

        Assert.False(first.Replay);
        Assert.True(replay.Replay);
        Assert.Equal(first.EnvelopeDigest, replay.EnvelopeDigest);
        Assert.Equal(first.AcknowledgedAt, replay.AcknowledgedAt);
        var reconstructable = await restarted.GetResultHandoffAsync(run.RunId, default);
        Assert.NotNull(reconstructable);
        Assert.Equal(request.Envelope.RepositoryId, reconstructable.Envelope.RepositoryId);
        Assert.Equal(request.Envelope.ResultSha, reconstructable.Envelope.ResultSha);
        Assert.Equal(request.Envelope.ImmutableRemoteRef, reconstructable.Envelope.ImmutableRemoteRef);

        var completion = new CompleteRunRequest(
            "runner-a", "instance-a", lease.LeaseId, lease.Fence, "success",
            ResultEnvelopeDigest: first.EnvelopeDigest,
            IdempotencyKey: $"completion:{run.RunId}",
            Sequence: 5);
        await restarted.CompleteRunAsync(run.RunId, completion, "runner-a", default);
        await restarted.CompleteRunAsync(run.RunId, completion, "runner-a", default);

        var attempt = Assert.Single(await restarted.ListAttemptsAsync(project.ProjectId, task.TaskId, default)).Run;
        Assert.Equal(lease.RunnerId, attempt.RunnerId);
        Assert.Equal(lease.Fence, attempt.Fence);
        Assert.Equal(request.Envelope.ResultSha, attempt.ResultSha);
        Assert.Equal(request.Envelope.RepositoryId, attempt.RepositoryId);

        var audit = await restarted.ListAuditAsync(0, default);
        Assert.Single(audit, record => record.Action == "result-handoff.acknowledged");
        Assert.Single(audit, record => record.Action == "run.completed");
    }

    [Fact]
    public async Task Restart_completes_from_a_locally_durable_handoff_ack_without_replaying_handoff()
    {
        using var temp = _fixture.CreateDirectory();
        var first = Store(temp.Path);
        await first.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(first);
        await first.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await first.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var run = claim.Run!;
        var lease = claim.Lease!;
        var acknowledgement = await first.AcknowledgeResultHandoffAsync(
            run.RunId,
            Handoff(run.RunId, lease, sequence: 4),
            "runner-a",
            default);

        // The runner persisted the acknowledgement before both processes
        // restarted. Recovery must continue directly with the journaled
        // completion instead of requiring a duplicate handoff request merely
        // to reactivate the process-unknown lease.
        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        var refused = await Assert.ThrowsAsync<TaskServerConflictException>(() => restarted.ResolveUnknownAttemptAsync(
            run.RunId, new ResolveUnknownAttemptRequest("Worker exited before completion reply."), "operator", default));
        Assert.Equal("completion-pending", refused.Code);
        var completion = new CompleteRunRequest(
            lease.RunnerId,
            lease.InstanceId,
            lease.LeaseId,
            lease.Fence,
            "success",
            ResultEnvelopeDigest: acknowledgement.EnvelopeDigest,
            IdempotencyKey: $"completion:{run.RunId}",
            Sequence: 5);

        await restarted.CompleteRunAsync(run.RunId, completion, "runner-a", default);
        await restarted.CompleteRunAsync(run.RunId, completion, "runner-a", default);

        var recovered = await restarted.GetTaskAsync(project.ProjectId, task.TaskKey, default);
        Assert.Equal("4-auto-review", recovered!.State);
        var audit = await restarted.ListAuditAsync(0, default);
        Assert.Single(audit, record => record.Action == "result-handoff.acknowledged");
        Assert.Single(audit, record => record.Action == "run.completed");
    }

    [Fact]
    public async Task Restart_accepts_unacknowledged_handoff_from_the_exact_process_unknown_authority()
    {
        using var temp = _fixture.CreateDirectory();
        var first = Store(temp.Path);
        await first.InitializeAsync();
        await SeedReadyTaskAsync(first);
        await first.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await first.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            restarted.AcknowledgeResultHandoffAsync(
                claim.Run!.RunId,
                Handoff(claim.Run.RunId, claim.Lease! with { Fence = claim.Lease.Fence + 1 }, sequence: 8),
                "runner-a",
                default));
        Assert.Equal("stale-fence", stale.Code);
        var ack = await restarted.AcknowledgeResultHandoffAsync(
            claim.Run!.RunId,
            Handoff(claim.Run.RunId, claim.Lease!, sequence: 7),
            "runner-a",
            default);

        Assert.Equal("acknowledged", ack.State);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("SuccessfulCompletion")]
    public async Task Successful_completion_requires_the_matching_durable_envelope(string outcome)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);

        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.CompleteRunAsync(
            claim.Run!.RunId,
            new CompleteRunRequest(
                "runner-a", "instance-a", claim.Lease!.LeaseId, claim.Lease.Fence, outcome,
                ResultEnvelopeDigest: new string('a', 64),
                IdempotencyKey: $"completion:{claim.Run.RunId}",
                Sequence: 2),
            "runner-a",
            default));

        Assert.Equal("result-handoff-required", conflict.Code);
    }

    [Fact]
    public async Task Outbox_observability_reports_backlog_oldest_sequence_and_final_state()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await store.ReportRunnerOutboxAsync(
            "runner-a",
            new RunnerOutboxStatusRequest(
                "instance-a", 12, 8, 4, 9, "transfer-recovery", "run-1", null, DateTime.UtcNow),
            "runner-a",
            default);

        var rows = await store.ListRunnerOutboxesAsync(default);
        var row = Assert.Single(rows);
        Assert.Equal(4, row.BacklogCount);
        Assert.Equal(9, row.OldestUnacknowledgedSequence);
        Assert.Equal("transfer-recovery", row.FinalHandoffState);
        Assert.Equal(4, store.Status().OutboxBacklog);
        Assert.Equal(9, store.Status().OldestUnacknowledgedSequence);
    }

    [Fact]
    public async Task Outbox_sequence_is_persisted_and_rejects_a_late_new_fact()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var run = claim.Run!;
        var lease = claim.Lease!;
        await store.IngestEventAsync(
            run.RunId,
            new EventIngestRequest(
                "event-2",
                "runner.status",
                "{}",
                "event-key-2",
                lease.Fence,
                RunnerId: lease.RunnerId,
                InstanceId: lease.InstanceId,
                LeaseId: lease.LeaseId,
                Sequence: 2),
            "runner-a",
            default);

        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.IngestEventAsync(
                run.RunId,
                new EventIngestRequest(
                    "event-1",
                    "runner.status",
                    "{}",
                    "event-key-1",
                    lease.Fence,
                    RunnerId: lease.RunnerId,
                    InstanceId: lease.InstanceId,
                    LeaseId: lease.LeaseId,
                    Sequence: 1),
                "runner-a",
                default));

        Assert.Equal("stale-outbox-sequence", stale.Code);
        var stored = Assert.Single(await store.ListEventsAsync(run.RunId, 0, default));
        Assert.Equal(2, stored.Sequence);
    }

    [Fact]
    public async Task Completed_task_extends_result_retention_from_the_terminal_transition()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock, resultRetentionDays: 30);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync(
            "runner-a",
            Runner("instance-a"),
            "test",
            default);
        var claim = await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"),
            "test",
            default);
        var request = Handoff(
            claim.Run!.RunId,
            claim.Lease!,
            sequence: 1);
        var acknowledgement = await store.AcknowledgeResultHandoffAsync(
            claim.Run.RunId,
            request,
            "runner-a",
            default);
        Assert.Equal(
            clock.GetUtcNow().AddDays(30).UtcDateTime,
            acknowledgement.RetainUntil);

        clock.Advance(TimeSpan.FromDays(10));
        await store.CompleteRunAsync(claim.Run.RunId,
            new CompleteRunRequest("runner-a", "instance-a", claim.Lease!.LeaseId,
                claim.Lease.Fence, "success", ResultEnvelopeDigest: acknowledgement.EnvelopeDigest,
                IdempotencyKey: "retention-completion", Sequence: 2), "runner-a", default);
        var current = await store.GetTaskAsync(
            project.ProjectId,
            task.TaskKey,
            default);
        await store.UpdateTaskAsync(
            project.ProjectId,
            task.TaskKey,
            new UpdateTaskRequest(
                null,
                null,
                "6-completed",
                current!.Version),
            "test",
            default);

        var retained = await store.GetResultHandoffAsync(
            claim.Run.RunId,
            default);
        Assert.Equal(
            clock.GetUtcNow().AddDays(30).UtcDateTime,
            retained!.RetainUntil);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_reconciliation_preserves_a_worker_until_exact_adoption(bool queuedBeforeUpgrade)
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero));
        var first = Store(temp.Path, clock);
        await first.InitializeAsync();
        var (_, _, task) = await SeedReadyTaskAsync(first);
        await first.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await first.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a", RequestedTtlSeconds: 300), "runner-a", default);
        var lease = claim.Lease!;
        var process = new RunnerProcessInfo(
            lease.RunId, task.TaskKey, 4242, "/worktrees/TS-1", clock.GetUtcNow().UtcDateTime);
        var renewal = new LeaseRenewRequest("runner-a", "instance-a", lease.LeaseId, lease.Fence);
        clock.Advance(TimeSpan.FromSeconds(121));
        await first.RenewLeaseAsync(lease.RunId, renewal with
        {
            Inventory = new RunnerProcessInventory(clock.GetUtcNow().UtcDateTime, [process]),
        }, "runner-a", default);

        var restarted = Store(temp.Path, clock);
        await restarted.InitializeAsync();
        clock.Advance(TimeSpan.FromSeconds(31));
        await restarted.ReconcileInvariantsAsync(default);
        var pendingBeforeAdoption = (await restarted.GetInvariantRegistryAsync(default)).PendingRunnerActions;

        if (queuedBeforeUpgrade)
        {
            // Model an action persisted by the older reconciler during the restart window.
            await using var database = new SqliteConnection($"Data Source={restarted.DatabasePath}");
            await database.OpenAsync();
            await using var insert = database.CreateCommand();
            insert.CommandText = """
                INSERT INTO runner_reconciliation_actions(
                    action_id, runner_id, instance_id, category, action, detail, pid, run_id, task_key, created_at)
                VALUES ('previously-queued', 'runner-a', 'instance-a', 'run-inventory', 'terminate-process',
                        'Orphan action queued before upgrade', $pid, $run, $task, $at);
                """;
            insert.Parameters.AddWithValue("$pid", process.Pid);
            insert.Parameters.AddWithValue("$run", lease.RunId);
            insert.Parameters.AddWithValue("$task", task.TaskKey);
            insert.Parameters.AddWithValue("$at", clock.GetUtcNow().UtcDateTime.ToString("O"));
            await insert.ExecuteNonQueryAsync();
        }

        var registration = await restarted.RegisterRunnerAsync("runner-a", Runner("instance-a") with
        {
            ActiveAttempts =
            [
                new RunnerActiveAttempt(
                    RunnerAttemptKinds.Coding, lease.RunId, task.TaskKey, lease.LeaseId, lease.Fence,
                    LeaseInstanceId: lease.InstanceId),
            ],
        }, "runner-a", default);
        Assert.Equal("adopted", Assert.Single(registration.AttemptAdoptions!).Status);
        var pendingAfterAdoption = (await restarted.GetInvariantRegistryAsync(default)).PendingRunnerActions;

        var renewed = await restarted.RenewLeaseAsync(lease.RunId, renewal, "runner-a", default);
        Assert.Empty(renewed.ReconciliationActions!);
        Assert.Equal(0, pendingBeforeAdoption);
        Assert.Equal(0, pendingAfterAdoption);
    }
}

public sealed class TaskServerReconciliationStoreTests(InitializedStoreFixture fixture) : TaskServerStoreTestBase(fixture)
{
    [Fact]
    public async Task Invariant_reconciliation_schedules_orphan_process_termination()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2026, 7, 25, 0, 40, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        await store.RegisterRunnerAsync(
            "runner-a", Runner("instance-a"), "test", default);

        var started = clock.GetUtcNow().UtcDateTime;
        clock.Advance(TimeSpan.FromSeconds(121));
        await store.ClaimAsync(
            new ClaimRequest(
                "runner-a",
                "instance-a",
                AvailableSlots: 0,
                Inventory: new RunnerProcessInventory(
                    clock.GetUtcNow().UtcDateTime,
                    [new RunnerProcessInfo(
                        "run-without-lease", "TS-404", 4242,
                        "/worktrees/TS-404", started)])),
            "runner-a",
            default);

        Assert.Equal(1, await store.ReconcileInvariantsAsync(default));
        var response = await store.ClaimAsync(
            new ClaimRequest(
                "runner-a",
                "instance-a",
                AvailableSlots: 0,
                Inventory: new RunnerProcessInventory(
                    clock.GetUtcNow().UtcDateTime,
                    [new RunnerProcessInfo(
                        "run-without-lease", "TS-404", 4242,
                        "/worktrees/TS-404", started)])),
            "runner-a",
            default);

        var action = Assert.Single(response.ReconciliationActions!);
        Assert.Equal("run-inventory", action.Category);
        Assert.Equal("terminate-process", action.Action);
        Assert.Equal(4242, action.Pid);
        Assert.Contains(
            await store.ListAuditAsync(0, default),
            record => record.Action == "invariant.orphan-process");
        var registry = await store.GetInvariantRegistryAsync(default);
        Assert.Equal(4, registry.Definitions.Count);
        Assert.Equal(1, registry.PendingRunnerActions);
        Assert.Contains(
            registry.RecentViolations,
            record => record.Action == "invariant.orphan-process");

        var retry = await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a", AvailableSlots: 0), "runner-a", default);
        Assert.Equal(action, Assert.Single(retry.ReconciliationActions!));
        await store.RegisterRunnerAsync("runner-b", Runner("instance-b"), "test", default);
        var otherRunner = await store.ClaimAsync(
            new ClaimRequest("runner-b", "instance-b", AvailableSlots: 0), "runner-b", default);
        Assert.Empty(otherRunner.ReconciliationActions!);

        clock.Advance(TimeSpan.FromSeconds(2));
        var replacement = new RunnerProcessInfo(
            "run-without-lease", "TS-404", 4242, "/worktrees/TS-404", started.AddSeconds(1));
        var refreshed = new ClaimRequest("runner-a", "instance-a", AvailableSlots: 0,
            Inventory: new RunnerProcessInventory(clock.GetUtcNow().UtcDateTime, [replacement]));
        var reusedPid = await store.ClaimAsync(refreshed, "runner-a", default);
        Assert.Empty(reusedPid.ReconciliationActions!);
        Assert.Equal(0, (await store.GetInvariantRegistryAsync(default)).PendingRunnerActions);

        Assert.Equal(1, await store.ReconcileInvariantsAsync(default));
        var newAction = Assert.Single((await store.ClaimAsync(refreshed, "runner-a", default)).ReconciliationActions!);
        Assert.NotEqual(action.ActionId, newAction.ActionId);
    }

    [Fact]
    public async Task Invariant_reconciliation_records_lease_without_process_for_backend_authority()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2026, 7, 25, 1, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync(
            "runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(
            new ClaimRequest(
                "runner-a",
                "instance-a",
                RequestedTtlSeconds: 180),
            "runner-a",
            default);

        clock.Advance(TimeSpan.FromSeconds(121));
        await store.RenewLeaseAsync(
            claim.Run!.RunId,
            new LeaseRenewRequest(
                "runner-a",
                "instance-a",
                claim.Lease!.LeaseId,
                claim.Lease.Fence,
                Inventory: new RunnerProcessInventory(
                    clock.GetUtcNow().UtcDateTime,
                    [])),
            "runner-a",
            default);

        Assert.Equal(1, await store.ReconcileInvariantsAsync(default));
        var retained = await store.GetTaskAsync(
            project.ProjectId, task.TaskKey, default);
        Assert.Equal("3-progress", retained!.State);
        var events = await store.ListEventsAsync(claim.Run.RunId, 0, default);
        var mismatch = Assert.Single(
            events,
            item => item.Kind == "invariant.lease-without-process");
        Assert.Contains("backend-authority", mismatch.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invariant_reconciliation_records_progress_without_run_without_requeueing()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2026, 7, 25, 1, 20, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(
            new CreateWorkspaceRequest("Workspace"), "test", default);
        var project = await store.CreateProjectAsync(
            new CreateProjectRequest(
                workspace.WorkspaceId, "Project", "TS"),
            "test",
            default);
        var task = await store.CreateTaskAsync(
            project.ProjectId,
            new CreateTaskRequest(
                "Stranded", "No run owns this card", "3-progress"),
            "test",
            default);

        clock.Advance(TimeSpan.FromSeconds(121));
        Assert.Equal(1, await store.ReconcileInvariantsAsync(default));

        var retained = await store.GetTaskAsync(
            project.ProjectId, task.TaskKey, default);
        Assert.Equal("3-progress", retained!.State);
        var audit = await store.ListAuditAsync(0, default);
        Assert.Contains(
            audit,
            record => record.Action == "invariant.lane-process-consistency");
    }

    [Fact]
    public async Task Lane_reconciliation_retains_process_unknown_authority()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2026, 7, 25, 1, 40, 0, TimeSpan.Zero));
        var first = Store(temp.Path, clock);
        await first.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(first);
        await first.RegisterRunnerAsync(
            "runner-a", Runner("instance-a"), "test", default);
        await first.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"),
            "runner-a",
            default);

        var restarted = Store(temp.Path, clock);
        await restarted.InitializeAsync();
        clock.Advance(TimeSpan.FromSeconds(121));

        Assert.Equal(1, await restarted.ReconcileInvariantsAsync(default));
        var contained = await restarted.GetTaskAsync(
            project.ProjectId, task.TaskKey, default);
        Assert.Equal("3-progress", contained!.State);
        var audit = await restarted.ListAuditAsync(0, default);
        Assert.Contains(
            audit,
            record => record.Action == "invariant.lane-process-consistency"
                      && record.DetailJson.Contains(
                          "containment-required",
                          StringComparison.Ordinal));
        Assert.Equal(0, await restarted.ReconcileInvariantsAsync(default));
    }

    [Fact]
    public async Task Result_handoff_rejects_a_ref_from_another_fence_generation()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync(
            "runner-a",
            Runner("instance-a"),
            "test",
            default);
        var claim = await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"),
            "test",
            default);
        var lease = claim.Lease!;
        var request = Handoff(claim.Run!.RunId, lease, sequence: 1);
        var staleEnvelope = request.Envelope with
        {
            ImmutableRemoteRef = FencedGitRefs.ImmutableResult(
                claim.Run.RunId,
                lease.Fence + 1,
                request.Envelope.ResultSha),
        };
        var staleRequest = request with
        {
            Envelope = staleEnvelope,
            EnvelopeDigest = ResultEnvelopeDigest.Compute(staleEnvelope),
        };

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            store.AcknowledgeResultHandoffAsync(
                claim.Run.RunId,
                staleRequest,
                "runner-a",
                default));

        Assert.Contains("Immutable result ref must be", error.Message);
        Assert.Contains($"fence-{lease.Fence}/", error.Message);
    }

    [Fact]
    public async Task Result_handoff_replays_an_already_acknowledged_legacy_ref_during_upgrade()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync(
            "runner-a",
            Runner("instance-a"),
            "test",
            default);
        var claim = await store.ClaimAsync(
            new ClaimRequest("runner-a", "instance-a"),
            "test",
            default);
        var request = Handoff(claim.Run!.RunId, claim.Lease!, sequence: 1);
        await store.AcknowledgeResultHandoffAsync(
            claim.Run.RunId,
            request,
            "runner-a",
            default);

        var legacyEnvelope = request.Envelope with
        {
            ImmutableRemoteRef =
                $"refs/heads/agent-studio/results/{claim.Run.RunId}/" +
                request.Envelope.ResultSha,
        };
        var legacyDigest = ResultEnvelopeDigest.Compute(legacyEnvelope);
        var legacyKey = $"handoff:{claim.Run.RunId}:{legacyDigest}";
        await using (var connection = new SqliteConnection(
                         $"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE result_handoffs
                   SET immutable_remote_ref = $ref,
                       envelope_digest = $digest,
                       idempotency_key = $key
                 WHERE run_id = $run;
                """;
            command.Parameters.AddWithValue("$ref", legacyEnvelope.ImmutableRemoteRef);
            command.Parameters.AddWithValue("$digest", legacyDigest);
            command.Parameters.AddWithValue("$key", legacyKey);
            command.Parameters.AddWithValue("$run", claim.Run.RunId);
            await command.ExecuteNonQueryAsync();
        }

        var replay = await store.AcknowledgeResultHandoffAsync(
            claim.Run.RunId,
            request with
            {
                Envelope = legacyEnvelope,
                EnvelopeDigest = legacyDigest,
                IdempotencyKey = legacyKey,
            },
            "runner-a",
            default);

        Assert.True(replay.Replay);
        Assert.Equal(legacyDigest, replay.EnvelopeDigest);
    }

    /// <summary>
    /// AGT-2820: a run that delivered without a terminal sentinel is an
    /// incident, and the durable plane is where the fleet reports it. The
    /// completion carries the incident line, the run reaches the review lane,
    /// and the line is on the run-completed lifecycle event rather than living
    /// only in the runner's log.
    /// </summary>
    [Fact]
    public async Task Completion_gate_items_reach_the_run_completed_lifecycle_event()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var run = claim.Run!;
        var lease = claim.Lease!;
        const string gateItem =
            "missing-terminal-sentinel: host=agent-runner-01; "
            + "delivery=refs/heads/agent-studio/results/r/1@abc; "
            + "cause=the worker exited cleanly but emitted no sentinel. "
            + "This run is an incident, not a completion.";

        await store.CompleteRunAsync(
            run.RunId,
            new CompleteRunRequest(
                "runner-a",
                "instance-a",
                lease.LeaseId,
                lease.Fence,
                ExecutionOutcomeKind.ProtocolInconclusive.ToString(),
                Summary: "The run delivered but never emitted a terminal sentinel.",
                IdempotencyKey: $"completion:{run.RunId}",
                Sequence: 1,
                GateItems: [gateItem, gateItem, "   "]),
            "runner-a",
            default);

        var completed = await store.GetTaskAsync(project.ProjectId, task.TaskId, default);
        Assert.Equal("4-auto-review", completed!.State);

        var events = await store.ListEventsAsync(run.RunId, 0, default);
        var runCompleted = Assert.Single(
            events,
            item => item.Kind == LifecycleEventKinds.RunCompleted);
        using var payload = JsonDocument.Parse(runCompleted.PayloadJson);
        var recorded = payload.RootElement.GetProperty("gateItems");
        // Blank and duplicate lines are dropped; the incident is recorded once.
        Assert.Equal(gateItem, Assert.Single(recorded.EnumerateArray()).GetString());

        var audit = await store.ListAuditAsync(0, default);
        var completion = Assert.Single(audit, record => record.Action == "run.completed");
        Assert.Contains("missing-terminal-sentinel", completion.DetailJson!, StringComparison.Ordinal);
    }

    /// <summary>
    /// The completion envelope is a bounded contract. A half-recorded incident
    /// reads as a complete one, so an oversized field is refused rather than
    /// silently truncated.
    /// </summary>
    [Fact]
    public async Task An_oversized_gate_item_is_refused_rather_than_truncated()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReadyTaskAsync(store);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "test", default);
        var lease = claim.Lease!;

        await Assert.ThrowsAsync<ArgumentException>(() => store.CompleteRunAsync(
            claim.Run!.RunId,
            new CompleteRunRequest(
                "runner-a",
                "instance-a",
                lease.LeaseId,
                lease.Fence,
                ExecutionOutcomeKind.ProtocolInconclusive.ToString(),
                IdempotencyKey: $"completion:{claim.Run.RunId}",
                Sequence: 1,
                GateItems: [new string('x', 8 * 1024)]),
            "runner-a",
            default));
    }
}

internal sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    private DateTimeOffset _utcNow = utcNow;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan duration) => _utcNow += duration;
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory(string prefix = "task-server-tests")
        => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix, Guid.NewGuid().ToString("N"));
    public string Path { get; }

    public static async Task RunAsync(Func<TempDirectory, Task> action)
    {
        var temp = new TempDirectory();
        Exception? failure = null;
        try
        {
            await action(temp);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        try
        {
            temp.Dispose();
        }
        catch (Exception cleanupException)
        {
            failure = failure is null
                ? cleanupException
                : new AggregateException(
                    "The test body and temporary-directory cleanup both failed.",
                    failure,
                    cleanupException);
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    public void Dispose()
    {
        if (!Directory.Exists(Path)) return;
        // AGT-2858: TryDelete clears the read-only attribute Git puts on objects
        // and retries a handle a still-unwinding child process has not released
        // yet (Windows enforces both, Linux neither). A directory that survives
        // all of that is a real leak and still fails loudly.
        if (!AgentStudio.TestSupport.TestTempRoot.TryDelete(Path))
            throw new IOException($"Failed to clean temporary test directory '{Path}'.");
    }
}
