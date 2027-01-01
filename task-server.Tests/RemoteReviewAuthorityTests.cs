using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using TaskStates = AgentStudio.Shared.TaskStates;

namespace TaskServer.Tests;

public abstract class RemoteReviewAuthorityTestBase(InitializedStoreFixture fixture) : IClassFixture<InitializedStoreFixture>
{
    private protected readonly InitializedStoreFixture _fixture = fixture;

    private protected static readonly DateTimeOffset CheckoutFixtureAt = DateTimeOffset.UnixEpoch.AddDays(20000);

    private protected const string ResultSha = "589c462f589c462f589c462f589c462f589c462f";

    private protected const string TreeSha = "0123456789abcdef0123456789abcdef01234567";

    private protected const string RepositoryId = "repo_0123456789abcdef";

    private protected const string RepositoryUrl = "https://example.invalid/product.git";

    private protected const string ReviewHttpToken = "review-http-token-000000000000000000000000000001";

    private protected sealed class RejectReviewQuota : IWorkspaceQuotaAdmission
    {
        public Task<WorkspaceQuotaVerdict> AdmitAsync(string projectId, CancellationToken ct)
            => Task.FromResult(new WorkspaceQuotaVerdict(false, "Workspace quota reached."));
    }

    private protected sealed class UnreachableReviewQuota : IWorkspaceQuotaAdmission
    {
        public Task<WorkspaceQuotaVerdict> AdmitAsync(string projectId, CancellationToken ct)
            => Task.FromResult(new WorkspaceQuotaVerdict(true, "Quota admission is temporarily unavailable.", true));
    }

    private protected static Task<RunnerCapabilitySnapshotDto> AdvertiseCheckoutAsync(
        TaskServerStore store, string runner, string instance, string status)
        => store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            runner, instance, CapabilityProtocol.CurrentSchemaVersion, CheckoutFixtureAt.UtcDateTime, 300, 1,
            [new AdvertisedCapabilityDto(ReviewCapabilities.CodexCheckoutRead, "review", status)]), runner, default);

    private protected sealed class CapturingStoreLogger : Microsoft.Extensions.Logging.ILogger<TaskServerStore>
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get { lock (_messages) return _messages.ToArray(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_messages) _messages.Add(formatter(state, exception));
        }
    }

    private protected static TaskServerStore Store(string dataDirectory, TimeProvider? timeProvider = null)
        => new(
            Options.Create(new TaskServerOptions { DataDirectory = dataDirectory }),
            timeProvider ?? TimeProvider.System);

    internal static async Task<ReviewSubjectDto> SeedReviewSubjectAsync(
        TaskServerStore store,
        string title = "Task",
        bool policyDifferentHost = false,
        string codingHost = "coding-host",
        ReviewPlanDto? plan = null,
        string? codingPrincipal = null,
        string? fullPrompt = null,
        string? authoredVersion = null,
        (string Id, string Url)? registeredRepository = null)
    {
        var workspaces = await store.ListWorkspacesAsync(default);
        var workspace = workspaces.FirstOrDefault()
            ?? await store.CreateWorkspaceAsync(new CreateWorkspaceRequest("Workspace"), "test", default);
        var projects = await store.ListProjectsAsync(workspace.WorkspaceId, default);
        var project = projects.FirstOrDefault()
            ?? await store.CreateProjectAsync(
                new CreateProjectRequest(workspace.WorkspaceId, "Project", "TS"), "test", default);
        var task = await store.CreateTaskAsync(
            project.ProjectId, new CreateTaskRequest(title, "Do the work", "2-ready"), "test", default);
        if (fullPrompt is not null && authoredVersion is not null)
        {
            await TaskArtifactsContentTests.MirrorAsync(store, project.Name, task.TaskKey,
                "prompt.md", Encoding.UTF8.GetBytes(fullPrompt));
            await TaskArtifactsContentTests.MirrorAsync(store, project.Name, task.TaskKey,
                ".metadata/brief-version", Encoding.UTF8.GetBytes(authoredVersion));
        }
        var codingId = "coding-" + task.TaskId;
        var codingInstance = "instance-" + task.TaskId;
        await store.RegisterRunnerAsync(
            codingId,
            new RegisterRunnerRequest(
                codingId, codingHost, codingInstance, "1.0.0", TaskServerProtocol.Current,
                [ReviewCapabilities.CodingExecutor]),
            "test",
            default);
        if (registeredRepository is { } registered)
            await store.RecordProjectRepositoryProbeAsync(project.ProjectId, codingId,
                new(registered.Url, registered.Url, true, true, false), default);
        var coding = await store.ClaimAsync(
            new ClaimRequest(codingId, codingInstance), codingId, default, codingPrincipal);
        var resultRef = FencedGitRefs.ImmutableResult(
            coding.Run!.RunId,
            coding.Lease!.Fence,
            ResultSha);
        var envelope = new ImmutableResultEnvelope(
            registeredRepository?.Id ?? RepositoryId,
            coding.Run.RunId,
            new string('1', 40),
            ResultSha,
            resultRef,
            null,
            new string('2', 64),
            RepositoryUrl: registeredRepository?.Url ?? RepositoryUrl);
        var envelopeDigest = ResultEnvelopeDigest.Compute(envelope);
        await store.AcknowledgeResultHandoffAsync(
            coding.Run.RunId,
            new ResultHandoffRequest(
                codingId,
                codingInstance,
                coding.Lease!.LeaseId,
                coding.Lease.Fence,
                1,
                $"handoff:{coding.Run.RunId}:{envelopeDigest}",
                envelopeDigest,
                envelope),
            codingId,
            default);
        await store.CompleteRunAsync(
            coding.Run.RunId,
            new CompleteRunRequest(
                codingId,
                codingInstance,
                coding.Lease.LeaseId,
                coding.Lease.Fence,
                "success",
                "done",
                envelopeDigest,
                $"completion:{coding.Run.RunId}:{envelopeDigest}",
                2),
            codingId,
            default);
        return await store.CreateReviewSubjectAsync(
            new CreateReviewSubjectRequest(
                task.TaskId, coding.Run.RunId, registeredRepository?.Id ?? RepositoryId,
                registeredRepository?.Url ?? RepositoryUrl, ResultSha,
                resultRef, null, null, codingHost,
                "policy-v1", plan ?? Plan(policyDifferentHost), $"subject-{task.TaskId}"),
            "orchestrator",
            default);
    }

    private protected static ReviewPlanDto Plan(bool differentHost = false)
    {
        string[] aspects =
        [
            "completion",
            "build-tests",
            "requirements",
            "code-quality",
            "documentation",
            "evidence",
            "artifacts",
            "visual",
        ];
        return new ReviewPlanDto(
            aspects.Select(aspect => new ReviewCommandDto(
                $"step-{aspect}", aspect, "review-tool", [aspect])).ToArray(),
            aspects,
            RequiresVisualReview: true,
            RequireDifferentHostFailureDomain: differentHost);
    }

    internal static async Task RegisterReviewerAsync(
        TaskServerStore store,
        string id,
        string instance,
        string host,
        int maxParallelism = 2)
        => await store.RegisterRunnerAsync(
            id,
            new RegisterRunnerRequest(
                id, host, instance, "1.0.0", TaskServerProtocol.Current,
                [
                    ReviewCapabilities.ReviewExecutor,
                    ReviewCapabilities.GitMaterialization,
                    ReviewCapabilities.SemanticReview,
                    ReviewCapabilities.VisionReview,
                    ReviewCapabilities.BaselineComparison,
                    ReviewCapabilities.DependencyPreparation,
                    ReviewCapabilities.LibraryStepV1,
                    CapabilityProtocol.CliExecution("codex"),
                    CapabilityProtocol.ProviderAuthentication("codex"),
                ], BootstrapMaxParallelism: maxParallelism),
            id,
            default);

    private protected static ReviewReportRequest PassingReport(ReviewClaimResponse claim)
    {
        var subject = claim.Subject!;
        var lease = claim.Lease!;
        var workspacePath = $"/review/{lease.ResourceNamespace}";
        var commands = subject.Plan.Commands.Select(command => new ReviewCommandEvidenceDto(
            command.StepId, command.Aspect, command.FileName, command.Arguments,
            ResultSha, ResultSha, TreeSha,
            DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow, 0, null,
            new string('a', 64), new string('b', 64),
            ExecutionKind: command.ExecutionKind,
            ExecutionLocation: "remote",
            ExecutorId: lease.ExecutorId,
            HostId: lease.HostId,
            AttemptId: claim.Attempt!.AttemptId,
            Model: command.Model,
            ThinkingLevel: command.ThinkingLevel,
            LibraryStep: command.LibraryStep))
            .Concat((subject.Plan.Preparation ?? []).Select(command => new ReviewCommandEvidenceDto(
                command.StepId, "preparation", command.FileName, command.Arguments,
                ResultSha, ResultSha, TreeSha,
                DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow, 0, null,
                new string('a', 64), new string('b', 64),
                Phase: "preparation",
                WorkspaceRole: "candidate",
                Budget: new ReviewCommandBudgetEvidenceDto(
                    "review-command", command.TimeoutSeconds * 1000L, 1_000, false),
                ExecutionLocation: "remote",
                ExecutorId: lease.ExecutorId,
                HostId: lease.HostId,
                AttemptId: claim.Attempt!.AttemptId,
                LibraryStep: command.LibraryStep)))
            .ToArray();
        var verdicts = subject.Plan.RequiredAspects.Select(aspect =>
            new ReviewVerdictDto(aspect, "pass", "Verified", $"{aspect} passed")).ToArray();
        var toolchain = new Dictionary<string, string>
        {
            ["runtime"] = ".NET 10",
            ["git"] = "git;sha256=" + new string('d', 64),
        };
        foreach (var command in subject.Plan.Commands)
            toolchain[$"command:{command.StepId}"] = command.FileName + ";sha256=" + new string('e', 64);
        foreach (var command in subject.Plan.Preparation ?? [])
            toolchain[$"command:{command.StepId}"] = command.FileName + ";sha256=" + new string('e', 64);
        var artifacts = commands.SelectMany(command => new[]
        {
            new ReviewArtifactEvidenceDto(
                $"{command.StepId}.stdout.log", "text/plain", command.StdoutSha256, 1),
            new ReviewArtifactEvidenceDto(
                $"{command.StepId}.stderr.log", "text/plain", command.StderrSha256, 1),
        }).ToArray();
        return new ReviewReportRequest(
            lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence,
            $"report-{claim.Attempt!.AttemptId}", "Pass", null, "all review aspects passed",
            new ReviewWorkspaceProofDto(
                RepositoryId, ResultSha, ResultSha, TreeSha, false, false,
                Hash(workspacePath), lease.ResourceNamespace),
            new ReviewEnvironmentDto(
                lease.HostId, lease.ExecutorId, lease.InstanceId, "linux", "x64", "10.0",
                toolchain,
                new Dictionary<string, string>
                {
                    ["workspace"] = workspacePath,
                    ["cache"] = $"{workspacePath}/cache",
                    ["temp"] = $"/tmp/{ReviewTemporaryDirectory.Name(workspacePath)}/{ReviewTemporaryDirectory.Candidate}",
                    ["ports"] = $"{lease.PortBase}-{lease.PortBase + 7}",
                    ["containers"] = lease.ResourceNamespace,
                    ["databases"] = lease.ResourceNamespace,
                    ["credentials"] = "review-read-only",
                }),
            commands,
            artifacts,
            verdicts);
    }

    private protected static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private protected static async Task<string> ReviewAttemptIdAsync(TaskServerStore store, string taskId)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = store.DatabasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM review_attempts WHERE task_id = $task ORDER BY attempt_number LIMIT 1;";
        command.Parameters.AddWithValue("$task", taskId);
        return Assert.IsType<string>(await command.ExecuteScalarAsync());
    }

    private protected static async Task SetTaskStateOutsideAuthorityAsync(
        TaskServerStore store,
        string taskId,
        string state)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = store.DatabasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE tasks SET state = $state WHERE id = $task;";
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$task", taskId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private protected static async Task SetReviewLeaseExpiryAsync(
        TaskServerStore store,
        string attemptId,
        DateTime expiresAt)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = store.DatabasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE review_attempts SET expires_at = $expires WHERE id = $attempt;";
        command.Parameters.AddWithValue("$expires", expiresAt.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$attempt", attemptId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private protected static async Task<TaskDto> TaskAsync(TaskServerStore store, string taskId)
    {
        var project = Assert.Single(await store.ListProjectsAsync(null, default));
        return (await store.GetTaskAsync(project.ProjectId, taskId, default))!;
    }

    private protected static async Task CompletePassingOrchestrationAsync(
        TaskServerStore store,
        OrchestrationRunDto run)
    {
        while (run.Status == "pending")
        {
            var claim = await store.ClaimOrchestrationAsync(
                new OrchestrationClaimRequest(
                    "engine-a", "engine-instance-a", [run.CurrentStage]),
                "engine-a",
                default);
            var action = run.CurrentStage == OrchestrationStage.CompletionJudge
                ? OrchestrationAction.Complete
                : OrchestrationAction.Continue;
            run = await store.CompleteOrchestrationStageAsync(
                run.RunId,
                new CompleteOrchestrationStageRequest(
                    "engine-a",
                    "engine-instance-a",
                    claim.Lease!.LeaseId,
                    claim.Lease.Fence,
                    run.CurrentStage,
                    action,
                    "{}",
                    $"settle:{run.RunId}:{run.CurrentStage}"),
                "engine-a",
                default);
        }

        Assert.Equal("completed", run.Status);
    }

    private protected sealed class ReviewApiFactory(string dataDirectory) : InitializedTaskServerFactory(dataDirectory)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskServer:DataDirectory"] = DataDirectory,
                    ["TaskServer:ListenUrl"] = string.Empty,
                    ["TaskServer:RetentionSchedulerEnabled"] = "false",
                    ["AUTH"] = "bearer",
                    ["BOOTSTRAP_RUNNER_ID"] = "review-http",
                    ["BOOTSTRAP_RUNNER_AUTH_TOKEN"] = ReviewHttpToken,
                }));
        }
    }
}

public sealed partial class RemoteReviewAuthorityTests(InitializedStoreFixture fixture) : RemoteReviewAuthorityTestBase(fixture)
{
}

public sealed class RemoteReviewQuotaAuthorityTests(InitializedStoreFixture fixture) : RemoteReviewAuthorityTestBase(fixture)
{
    [Fact]
    public async Task Quota_refusal_keeps_review_attempt_queued()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 27, 12, 0, 0, TimeSpan.Zero));
        var seed = Store(temp.Path, clock);
        await seed.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(seed);
        await RegisterReviewerAsync(seed, "review-a", "instance-a", "host-a");
        var guarded = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            clock, new ApplicationResultFinalizationSummaryGenerator(), null, null, new RejectReviewQuota());
        await guarded.InitializeAsync();
        await guarded.StartWorkspaceQuotaRefreshesAsync("test");
        await guarded.WorkspaceQuotaRefreshesIdle();
        var claim = await guarded.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        await guarded.WorkspaceQuotaRefreshesIdle();
        Assert.Equal("empty", claim.Status);
        Assert.Contains("quota", claim.Message!, StringComparison.OrdinalIgnoreCase);
        var resumed = Store(temp.Path, clock);
        await resumed.InitializeAsync();
        Assert.Equal(subject.SubjectId, (await resumed.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default)).Subject!.SubjectId);
    }

    [Fact]
    public async Task Unreachable_meter_warns_on_review_claim_and_keeps_review_moving()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 27, 12, 0, 0, TimeSpan.Zero));
        var seed = Store(temp.Path, clock);
        await seed.InitializeAsync();
        await SeedReviewSubjectAsync(seed);
        await RegisterReviewerAsync(seed, "review-a", "instance-a", "host-a");
        var guarded = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            clock, new ApplicationResultFinalizationSummaryGenerator(), null, null, new UnreachableReviewQuota());
        await guarded.InitializeAsync();
        await guarded.StartWorkspaceQuotaRefreshesAsync("test");
        await guarded.WorkspaceQuotaRefreshesIdle();
        var claim = await guarded.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        await guarded.WorkspaceQuotaRefreshesIdle();
        Assert.Equal("claimed", claim.Status);
        Assert.Contains("unavailable", claim.Message!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unconfigured_meter_claims_review_without_quota_message()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 27, 12, 0, 0, TimeSpan.Zero));
        var seed = Store(temp.Path, clock);
        await seed.InitializeAsync();
        await SeedReviewSubjectAsync(seed);
        await RegisterReviewerAsync(seed, "review-a", "instance-a", "host-a");
        var claim = await seed.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        Assert.Equal("claimed", claim.Status);
        Assert.Null(claim.Message);
    }

    [Theory]
    [InlineData("host-a", "host-b", false, true, ReviewHostPlacementDecision.Admit)]
    [InlineData("host-a", "host-a", false, false, ReviewHostPlacementDecision.Admit)]
    [InlineData("host-a", "host-a", false, true, ReviewHostPlacementDecision.YieldToOtherHost)]
    [InlineData("host-a", "host-a", true, false, ReviewHostPlacementDecision.WaitForRequiredHost)]
    [InlineData("host-a", "host-b", true, false, ReviewHostPlacementDecision.Admit)]
    public void Review_host_placement_policy_has_bounded_claim_decisions(
        string codingHost, string reviewHost, bool required, bool otherIdle,
        ReviewHostPlacementDecision expected)
        => Assert.Equal(expected, ReviewHostPlacementPolicy.Decide(
            codingHost, reviewHost, required, otherIdle));

    [Fact]
    public async Task Versioned_library_step_is_fenced_to_its_digest_on_either_review_host()
    {
        var digests = new List<string>();
        foreach (var host in new[] { "review-host-a", "review-host-b" })
        {
            using var temp = _fixture.CreateDirectory();
            var store = Store(temp.Path);
            await store.InitializeAsync();
            var plan = new ReviewPlanDto(
                [new ReviewCommandDto("verify-subject", "completion", "git", ["rev-parse", "HEAD"])],
                ["completion"], LibraryVersion: ReviewLibraryStepPolicy.Version);
            var subject = await SeedReviewSubjectAsync(store, plan: plan);
            await RegisterReviewerAsync(store, "review-a", "instance-a", host);
            var claim = await store.ClaimReviewAsync(
                new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
            Assert.Equal("claimed", claim.Status);
            Assert.Equal(host, claim.Lease!.HostId);
            var step = Assert.Single(subject.Plan.Commands).LibraryStep!;
            Assert.Equal(ResultSha, step.InputSubjectSha);
            digests.Add(step.Digest);

            var report = PassingReport(claim);
            var changed = report with
            {
                Commands = report.Commands.Select(command => command with
                {
                    LibraryStep = command.LibraryStep! with { Digest = new string('0', 64) },
                }).ToArray(),
            };
            var error = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
                store.ReportReviewAsync(claim.Attempt!.AttemptId, changed, "review-a", default));
            Assert.Equal("review-step-digest-mismatch", error.Code);
            var accepted = await store.ReportReviewAsync(
                claim.Attempt!.AttemptId, report, "review-a", default);
            Assert.Equal(accepted, await store.ReportReviewAsync(
                claim.Attempt.AttemptId, report, "review-a", default));
        }
        Assert.Equal(digests[0], digests[1]);
    }

    [Fact]
    public async Task Every_unclaimable_attempt_is_logged_once_even_beyond_the_named_and_claim_page_caps()
    {
        using var temp = _fixture.CreateDirectory();
        var logs = new CapturingStoreLogger();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 27, 15, 8, 0, TimeSpan.Zero));
        var store = new TaskServerStore(
            Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            clock,
            new ApplicationResultFinalizationSummaryGenerator(),
            operationalEvents: null,
            logs);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("verify-subject", "completion", "git", ["rev-parse", "HEAD"])],
            ["completion"], LibraryVersion: ReviewLibraryStepPolicy.Version);
        const int backlog = 34;
        for (var index = 0; index < backlog; index++)
            await SeedReviewSubjectAsync(store, title: $"Task {index}", plan: plan);
        await store.RegisterRunnerAsync(
            "legacy-review",
            new RegisterRunnerRequest(
                "legacy-review", "host-legacy", "instance-legacy", "1.0.0",
                TaskServerProtocol.Current,
                [ReviewCapabilities.ReviewExecutor, ReviewCapabilities.GitMaterialization,
                    ReviewCapabilities.SemanticReview]),
            "legacy-review", default);

        var empty = await store.ClaimReviewAsync(
            new ReviewClaimRequest("legacy-review", "instance-legacy"), "legacy-review", default);

        Assert.Equal(ReviewClaimEmptyReasons.UnclaimablePlanRequirements, empty.Reason);
        Assert.Equal(ReviewClaimEmptyResponses.MaxNamedAttempts, empty.UnclaimableAttempts!.Count);
        Assert.StartsWith($"{backlog} pending ReviewAttempt(s)", empty.Message);
        var logged = logs.Messages.Where(message => message.StartsWith("review-claim-unclaimable")).ToArray();
        Assert.Equal(backlog, logged.Length);
        Assert.Equal(backlog, logged.Select(message => message.Split(" attempt=")[1].Split(' ')[0]).Distinct().Count());

        await store.ClaimReviewAsync(
            new ReviewClaimRequest("legacy-review", "instance-legacy"), "legacy-review", default);
        Assert.Equal(backlog, logs.Messages.Count(message => message.StartsWith("review-claim-unclaimable")));

        clock.Advance(TimeSpan.FromHours(1));
        await store.ClaimReviewAsync(
            new ReviewClaimRequest("legacy-review", "instance-legacy"), "legacy-review", default);
        Assert.Equal(2 * backlog, logs.Messages.Count(message => message.StartsWith("review-claim-unclaimable")));
    }

    [Fact]
    public async Task Claim_finds_capable_attempt_after_a_full_page_of_unclaimable_plans()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 27, 15, 8, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var needsDotNet = new ReviewPlanDto(
            [new ReviewCommandDto("verify-subject", "completion", "dotnet", ["--info"])],
            ["completion"], LibraryVersion: ReviewLibraryStepPolicy.Version);
        for (var index = 0; index < 33; index++)
        {
            await SeedReviewSubjectAsync(store, title: $"Needs dotnet {index}", plan: needsDotNet);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        var eligible = await SeedReviewSubjectAsync(store, title: "Git review", plan: new ReviewPlanDto(
            [new ReviewCommandDto("verify-subject", "completion", "git", ["rev-parse", "HEAD"])],
            ["completion"], LibraryVersion: ReviewLibraryStepPolicy.Version));
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");

        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        Assert.Equal("claimed", claim.Status);
        Assert.Equal(eligible.SubjectId, claim.Subject!.SubjectId);
        Assert.Null(claim.Reason);
    }

    [Fact]
    public void Concurrent_unclaimable_log_calls_emit_one_warning_per_interval()
    {
        using var temp = _fixture.CreateDirectory();
        var logs = new CapturingStoreLogger();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 27, 15, 8, 0, TimeSpan.Zero));
        var store = new TaskServerStore(
            Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            clock,
            new ApplicationResultFinalizationSummaryGenerator(),
            operationalEvents: null,
            logs);
        var method = typeof(TaskServerStore).GetMethod(
            "LogUnclaimableReviews", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        ReviewUnclaimableAttemptDto[] attempts =
            [new("review-parallel", "AGT-1", clock.GetUtcNow().UtcDateTime, [CapabilityProtocol.DotNet])];

        Parallel.For(0, 64, _ => method.Invoke(store, ["reviewer", attempts]));
        Assert.Single(logs.Messages, message => message.StartsWith("review-claim-unclaimable", StringComparison.Ordinal));

        clock.Advance(TimeSpan.FromHours(1));
        Parallel.For(0, 64, _ => method.Invoke(store, ["reviewer", attempts]));
        Assert.Equal(2, logs.Messages.Count(message => message.StartsWith("review-claim-unclaimable", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Versioned_review_retry_can_move_to_another_capable_host_without_changing_the_step()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("verify-subject", "completion", "git", ["rev-parse", "HEAD"])],
            ["completion"], LibraryVersion: ReviewLibraryStepPolicy.Version);
        await SeedReviewSubjectAsync(store, plan: plan);
        await store.RegisterRunnerAsync(
            "legacy-review",
            new RegisterRunnerRequest(
                "legacy-review", "host-legacy", "instance-legacy", "1.0.0",
                TaskServerProtocol.Current,
                [ReviewCapabilities.ReviewExecutor, ReviewCapabilities.GitMaterialization,
                    ReviewCapabilities.SemanticReview]),
            "legacy-review", default);
        var legacy = await store.ClaimReviewAsync(
            new ReviewClaimRequest("legacy-review", "instance-legacy"),
            "legacy-review", default);
        Assert.Equal("empty", legacy.Status);
        // AGT-2987: the skipped subject is named with the keys it needs.
        Assert.Equal(ReviewClaimEmptyReasons.UnclaimablePlanRequirements, legacy.Reason);
        Assert.Contains(ReviewCapabilities.LibraryStepV1, legacy.MissingCapabilities!);
        Assert.Single(legacy.UnclaimableAttempts!);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        await RegisterReviewerAsync(store, "review-b", "instance-b", "host-b");

        var first = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var firstStep = Assert.Single(first.Subject!.Plan.Commands).LibraryStep!;
        var failed = PassingReport(first) with
        {
            Outcome = "ReviewInfra",
            FailureClassification = "SnapshotUnavailable",
        };
        var firstReport = await store.ReportReviewAsync(
            first.Attempt!.AttemptId, failed, "review-a", default);
        Assert.True(firstReport.RetryScheduled);

        var second = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-b", "instance-b"), "review-b", default);
        Assert.Equal("claimed", second.Status);
        Assert.Equal("host-b", second.Lease!.HostId);
        Assert.Equal(first.Subject.SubjectId, second.Subject!.SubjectId);
        Assert.Equal(firstStep.Digest, Assert.Single(second.Subject.Plan.Commands).LibraryStep!.Digest);
        Assert.Equal("Pass", (await store.ReportReviewAsync(
            second.Attempt!.AttemptId, PassingReport(second), "review-b", default)).Outcome);
    }

    [Fact]
    public async Task Code_quality_settlement_preserves_per_finding_receipts_and_prices_both_calls()
    {
        using var temp = _fixture.CreateDirectory();
        var pricing = new TokenEconomyPriceProvider();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            clock, new ApplicationResultFinalizationSummaryGenerator(), null, null, reviewPricing: pricing);
        await store.InitializeAsync();
        const string finderModel = "gpt-6.2-sol";
        const string verifierModel = "claude-opus-5-5";
        var command = new ReviewCommandDto("aspect-code-quality", "code-quality", "codex", [],
            ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Find defects.",
            CliType: "codex", Model: finderModel, ThinkingLevel: "high")
        {
            FindingVerifier = new("claude", verifierModel, "medium", true),
        };
        await SeedReviewSubjectAsync(store, plan: new([command], ["code-quality"], IntegrationRef: "refs/heads/develop"));
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        await AdvertiseCheckoutAsync(store, "review-a", "instance-a", "ready");
        var claim = await store.ClaimReviewAsync(new("review-a", "instance-a"), "review-a", default);
        var report = PassingReport(claim);
        var at = clock.GetUtcNow().UtcDateTime;
        var proposed = new ReviewFindingClaim("feature.txt", "A feature needs a header", "The first feature is skipped", "feature.txt:1");
        var falseAlarm = new ReviewFindingClaim("feature.txt", "A feature needs a name", "The name is not validated", "feature.txt:2");
        report = report with
        {
            Outcome = "ProductFailure",
            Workspace = report.Workspace with { ChangedPaths = ["feature.txt"] },
            Commands = [Assert.Single(report.Commands) with
            {
                StartedAt = at.AddSeconds(-1),
                FinishedAt = at,
                ModelUsage = [new(null, 1000, 200, 300, 0, false, finderModel, ModelSource: "requested-fallback")],
            }],
            Verdicts = [new("code-quality", "block", CodeQualityReviewPolicy.Confirmed, "Finder summary", "feature.txt:1", "header")
            {
                FindingVerification = new("block", CodeQualityReviewPolicy.Confirmed, "Finder summary", "feature.txt:1", "header", null,
                    [new(proposed, "confirmed", "feature.txt:1", "The reader skips the first feature", "block"),
                     new(falseAlarm, "unconfirmed", "feature.txt:2", "The parser checks the name", "block")],
                    new(at, [new(verifierModel, 2000, 100, 50, 25, false)])),
            }],
        };

        var attemptId = claim.Attempt!.AttemptId;
        var settled = await store.ReportReviewAsync(attemptId, report, "review-a", default);
        Assert.Equal("ProductFailure", settled.Outcome);
        Assert.Equal(settled, await store.ReportReviewAsync(attemptId, report, "review-a", default));
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        await using var sql = connection.CreateCommand();
        sql.CommandText = "SELECT report_json FROM review_attempts WHERE id = $id";
        sql.Parameters.AddWithValue("$id", attemptId);
        var json = Assert.IsType<string>(await sql.ExecuteScalarAsync());
        var stored = JsonSerializer.Deserialize<ReviewReportRequest>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var verification = Assert.Single(stored.Verdicts).FindingVerification!;
        Assert.Equal("Finder summary", verification.FinderSummary);
        Assert.Equal(["block", "concern"], verification.Findings.Select(finding => finding.Disposition));
        Assert.Equal(proposed.Violation, Assert.Single(stored.FindingRound!.OpenFindings).Violation);
        var expected = pricing.Estimate(finderModel, 1000, 200, 300, 0, at).Total
            + pricing.Estimate(verifierModel, 2000, 100, 50, 25, at).Total;
        Assert.True(expected > 0);
        Assert.Equal(expected, stored.Cost?.EstimatedUsd);
        Assert.Equal(expected, stored.Cost?.CodeQualityEstimatedUsd);
        Assert.True(stored.Cost?.UsesPinnedModel);
        var project = Assert.Single(await store.ListProjectsAsync(null, default));
        var ledgerSettlement = await store.ReadReviewModelCallSettlementAsync(project.ProjectId, attemptId, default);
        var discovery = Assert.Single(ledgerSettlement!.Discoveries!);
        Assert.Equal(Assert.Single(stored.FindingRound.OpenFindings).Id, discovery.FindingId);
        Assert.Equal("code-quality", discovery.Aspect);
        Assert.Contains(ledgerSettlement.Controls, control => control.StepId == ReviewFindingVerificationPolicy.StepId);
    }

    [Fact]
    public async Task Stored_review_subject_limits_dotnet_test_cpu_before_it_becomes_immutable()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto(
                "verify-2",
                "build-tests",
                "sh",
                ["-lc", "dotnet test"],
                CompareToBaseline: true)],
            ["build-tests"],
            IntegrationRef: "refs/heads/develop");

        var subject = await SeedReviewSubjectAsync(store, plan: plan);

        Assert.Equal(
            "dotnet test -maxcpucount:2 -nodeReuse:false " +
            "--logger \"console;verbosity=normal\" --logger \"trx;LogFilePrefix=review-timing\" --blame-hang-timeout 10m " +
            "--blame-hang-dump-type none",
            Assert.Single(subject.Plan.Commands).Arguments[1]);
    }

    [Fact]
    public async Task Late_ordinary_heartbeat_cannot_shorten_the_final_handoff_lease()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-07T03:10:00Z"));
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "review-instance-a", "review-host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "review-instance-a"), "review-a", default);

        var handoff = await store.RenewReviewLeaseAsync(
            claim.Attempt!.AttemptId,
            new ReviewLeaseRenewRequest(
                "review-a", "review-instance-a", claim.Lease!.LeaseId,
                claim.Lease.Fence, "final-handoff-renew", RequestedTtlSeconds: 600),
            "review-a",
            default);
        clock.Advance(TimeSpan.FromSeconds(120));
        var lateHeartbeat = await store.RenewReviewLeaseAsync(
            claim.Attempt.AttemptId,
            new ReviewLeaseRenewRequest(
                "review-a", "review-instance-a", claim.Lease.LeaseId,
                claim.Lease.Fence, "late-ordinary-renew", RequestedTtlSeconds: 120),
            "review-a",
            default);

        Assert.Equal(handoff.ExpiresAt, lateHeartbeat.ExpiresAt);
    }
}

public sealed class RemoteReviewSettlementAuthorityTests(InitializedStoreFixture fixture) : RemoteReviewAuthorityTestBase(fixture)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Review_measurement_is_optional_and_part_of_the_replayed_report(bool measured)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "review-instance-a", "review-host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "review-instance-a"), "review-a", default);
        var attempt = claim.Attempt!.AttemptId;
        var request = PassingReport(claim) with
        {
            WorkerResources = measured ? new(2.5, 16777216, "process-tree") : null,
        };
        var json = JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(measured, json.Contains("workerResources", StringComparison.Ordinal));
        var accepted = await store.ReportReviewAsync(attempt, request, "review-a", default);
        Assert.Equal(accepted, await store.ReportReviewAsync(attempt, request, "review-a", default));
        var changed = request with { WorkerResources = new(3.5, 16777216, "process-tree") };
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ReportReviewAsync(attempt, changed, "review-a", default));
    }

    [Fact]
    public async Task Fenced_review_cleanup_queues_full_envelope_decision_and_reaches_human_review_idempotently()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var source = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "review-instance-a", "review-host-a");

        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "review-instance-a"), "review-a", default);
        Assert.Equal(source.SubjectId, claim.Subject!.SubjectId);
        Assert.Equal(new ReviewDeliveryRange(new string('1', 40)), claim.Subject.DeliveryRange);
        Assert.Equal(ResultSha, claim.Subject.ExpectedResultSha);
        Assert.NotEqual(source.SourceRunId, claim.Attempt!.AttemptId);

        var renewed = await store.RenewReviewLeaseAsync(
            claim.Attempt.AttemptId,
            new ReviewLeaseRenewRequest(
                "review-a", "review-instance-a", claim.Lease!.LeaseId,
                claim.Lease.Fence, "renew-1"),
            "review-a",
            default);
        Assert.True(renewed.ExpiresAt >= claim.Lease.ExpiresAt);

        var request = PassingReport(claim);
        var report = await store.ReportReviewAsync(claim.Attempt.AttemptId, request, "review-a", default);
        var replay = await store.ReportReviewAsync(claim.Attempt.AttemptId, request, "review-a", default);
        Assert.Equal(report, replay);
        Assert.False(report.RetryScheduled);
        Assert.Equal("4-auto-review", report.TaskState);

        var cleanupRequest = new ReviewCleanupRequest(
            "review-a", "review-instance-a", claim.Lease.LeaseId,
            claim.Lease.Fence, "cleanup-1", true);
        var cleanup = await store.CleanupReviewAsync(
            claim.Attempt.AttemptId, cleanupRequest, "review-a", default);
        var cleanupReplay = await store.CleanupReviewAsync(
            claim.Attempt.AttemptId, cleanupRequest, "review-a", default);
        Assert.Equal("cleaned", cleanup.Status);
        Assert.Equal("duplicate", cleanupReplay.Status);
        Assert.Equal("4-auto-review", (await TaskAsync(store, source.TaskId)).State);
        var orchestration = Assert.Single(await store.ListOrchestrationRunsAsync(
            null, "pending", default));
        Assert.Equal(source.TaskId, orchestration.TaskId);
        var payload = JsonSerializer.Deserialize<ReviewOrchestrationPayloadDto>(
            orchestration.PayloadJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(payload);
        Assert.Equal(source.SourceRunId, payload.RunAttemptId);
        Assert.Equal(source.SubjectId, payload.ReviewSubjectId);
        Assert.Equal(claim.Attempt.AttemptId, payload.ReviewAttemptId);
        Assert.Equal(ResultSha, payload.ResultSha);
        Assert.Equal(source.ReviewPolicyHash, payload.ReviewPolicyHash);
        Assert.Equal(report.ReportSha256, payload.ReviewReportSha256);
        Assert.Equal("Pass", payload.ReviewOutcome);
        Assert.All(payload.Verdicts, verdict => Assert.Equal("pass", verdict.Status));
        Assert.All(payload.Gates, gate => Assert.Equal("passed", gate.Status));

        await CompletePassingOrchestrationAsync(store, orchestration);

        var task = await TaskAsync(store, source.TaskId);
        Assert.Equal("5-human-review", task.State);
        var audit = await store.ListAuditAsync(0, default);
        Assert.Contains(audit, record => record.Action == "review.claimed");
        Assert.Contains(audit, record => record.Action == "review.reported"
                                         && record.DetailJson.Contains(ResultSha, StringComparison.Ordinal));
        Assert.Contains(audit, record => record.Action == "review.cleaned");
        Assert.Contains(audit, record => record.Action == "orchestration.run-created");
    }

    [Fact]
    public async Task Product_failure_cleanup_preserves_the_full_envelope_and_reissues_server_side()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var source = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "review-instance-a", "review-host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "review-instance-a"), "review-a", default);
        var passing = PassingReport(claim);
        var failedStep = passing.Commands[0].StepId;
        var failedAspect = passing.Commands[0].Aspect;
        var productFailure = passing with
        {
            Commands = passing.Commands.Select(command =>
                command.StepId == failedStep
                    ? command with
                    {
                        ExitCode = 1,
                        BaselineSha = new string('c', 40),
                        BaselineExitCode = 0,
                        Diagnosis = new DeliveryFailureDiagnosisResult(
                            DeliveryFailureDiagnosis.Product, 1, ["clean repeat reproduced card-specific failure"]),
                    }
                    : command).Concat(
                [passing.Commands[0] with
                {
                    ExitCode = 1,
                    Phase = "clean-repeat",
                    WorkspaceRole = "clean-repeat",
                }]).ToArray(),
            Verdicts = passing.Verdicts.Select(verdict =>
                verdict.Aspect == failedAspect
                    ? verdict with
                    {
                        Status = "block",
                        Classification = "ReviewCommandFailed",
                        Summary = "The declared command failed.",
                    }
                    : verdict).ToArray(),
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId, productFailure, "review-a", default);
        Assert.Equal("ProductFailure", report.Outcome);
        Assert.Equal("4-auto-review", report.TaskState);
        await store.CleanupReviewAsync(
            claim.Attempt.AttemptId,
            new ReviewCleanupRequest(
                "review-a", "review-instance-a", claim.Lease!.LeaseId,
                claim.Lease.Fence, "cleanup-product-failure", true),
            "review-a",
            default);

        var orchestration = Assert.Single(await store.ListOrchestrationRunsAsync(
            null, "pending", default));
        var payload = JsonSerializer.Deserialize<ReviewOrchestrationPayloadDto>(
            orchestration.PayloadJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(payload);
        Assert.Equal(source.SourceRunId, payload.RunAttemptId);
        Assert.Equal(source.SubjectId, payload.ReviewSubjectId);
        Assert.Equal(claim.Attempt.AttemptId, payload.ReviewAttemptId);
        Assert.Equal(ResultSha, payload.ResultSha);
        Assert.Equal(report.ReportSha256, payload.ReviewReportSha256);
        Assert.Equal("ProductFailure", payload.ReviewOutcome);
        Assert.Contains(payload.Gates,
            gate => gate.StepId == failedStep && gate.Status == "failed");

        var engineClaim = await store.ClaimOrchestrationAsync(
            new OrchestrationClaimRequest(
                "engine-a", "engine-instance-a", [OrchestrationStage.ReviewDecision]),
            "engine-a",
            default);
        var settled = await store.CompleteOrchestrationStageAsync(
            orchestration.RunId,
            new CompleteOrchestrationStageRequest(
                "engine-a",
                "engine-instance-a",
                engineClaim.Lease!.LeaseId,
                engineClaim.Lease.Fence,
                OrchestrationStage.ReviewDecision,
                OrchestrationAction.Reissue,
                "{}",
                "settle-product-failure"),
            "engine-a",
            default);

        Assert.Equal("reissued", settled.Status);
        Assert.Equal(1, settled.ReissueAttempts);
        Assert.Equal("2-ready", (await TaskAsync(store, source.TaskId)).State);
    }

    [Fact]
    public async Task Cleanup_does_not_reopen_an_operator_lane_move_or_leave_review_authority_active()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var source = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "review-instance-a", "review-host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "review-instance-a"), "review-a", default);
        await store.ReportReviewAsync(
            claim.Attempt!.AttemptId, PassingReport(claim), "review-a", default);
        var beforeMove = await TaskAsync(store, source.TaskId);
        var project = Assert.Single(await store.ListProjectsAsync(null, default));
        await store.UpdateTaskAsync(
            project.ProjectId,
            source.TaskId,
            new UpdateTaskRequest(null, null, "5-human-review", beforeMove.Version),
            "operator",
            default);

        var cleanup = await store.CleanupReviewAsync(
            claim.Attempt.AttemptId,
            new ReviewCleanupRequest(
                "review-a", "review-instance-a", claim.Lease!.LeaseId,
                claim.Lease.Fence, "cleanup-after-operator-move", true),
            "review-a",
            default);

        Assert.Equal("cleaned", cleanup.Status);
        Assert.Equal("5-human-review", (await TaskAsync(store, source.TaskId)).State);
        Assert.Empty(await store.ListOrchestrationRunsAsync(null, null, default));
        Assert.Contains(
            await store.ListAuditAsync(0, default),
            record => record.Action == "review.orchestration-superseded");
    }

    [Fact]
    public async Task Failed_workspace_cleanup_is_audited_and_retries_the_same_subject()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var first = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        await store.ReportReviewAsync(
            first.Attempt!.AttemptId, PassingReport(first), "review-a", default);

        var cleanupRequest = new ReviewCleanupRequest(
            "review-a", "instance-a", first.Lease!.LeaseId, first.Lease.Fence,
            "cleanup-failed-1", false, "WorkspaceCleanupFailed");
        var cleanup = await store.CleanupReviewAsync(
            first.Attempt.AttemptId, cleanupRequest, "review-a", default);
        var replay = await store.CleanupReviewAsync(
            first.Attempt.AttemptId, cleanupRequest, "review-a", default);

        Assert.Equal("cleanup-failed", cleanup.Status);
        Assert.True(cleanup.RetryScheduled);
        Assert.Equal("duplicate", replay.Status);
        Assert.True(replay.RetryScheduled);
        Assert.Equal("4-auto-review", (await TaskAsync(store, subject.TaskId)).State);
        Assert.Contains(
            await store.ListAuditAsync(0, default),
            record => record.Action == "review.cleanup-failed"
                      && record.DetailJson.Contains("WorkspaceCleanupFailed", StringComparison.Ordinal));

        var retry = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        Assert.Equal(subject.SubjectId, retry.Subject!.SubjectId);
        Assert.NotEqual(first.Attempt.AttemptId, retry.Attempt!.AttemptId);
        Assert.Equal(first.Attempt.AttemptNumber + 1, retry.Attempt.AttemptNumber);
    }

    [Theory]
    [InlineData("RepositoryMismatch")]
    [InlineData("ShaMismatch")]
    [InlineData("DirtyBefore")]
    [InlineData("MutatedAfter")]
    [InlineData("SnapshotUnavailable")]
    public async Task Typed_infrastructure_outcomes_stay_in_auto_review_and_retry_the_same_subject(
        string classification)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var first = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(first) with
        {
            Outcome = classification == "SnapshotUnavailable" ? "ReviewInfra" : "Pass",
            FailureClassification = classification == "SnapshotUnavailable" ? classification : null,
            Workspace = PassingReport(first).Workspace with
            {
                RepositoryId = classification == "RepositoryMismatch" ? "repo_wrong" : RepositoryId,
                ActualHead = classification == "ShaMismatch"
                    ? "6130634361306343613063436130634361306343"
                    : ResultSha,
                DirtyBefore = classification == "DirtyBefore",
                DirtyAfter = classification == "MutatedAfter",
            },
        };

        var report = await store.ReportReviewAsync(
            first.Attempt!.AttemptId, request, "review-a", default);

        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal(classification, report.FailureClassification);
        Assert.True(report.RetryScheduled);
        Assert.Equal("4-auto-review", (await TaskAsync(store, subject.TaskId)).State);

        var retry = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        Assert.Equal("claimed", retry.Status);
        Assert.Equal(subject.SubjectId, retry.Subject!.SubjectId);
        Assert.NotEqual(first.Attempt.AttemptId, retry.Attempt!.AttemptId);
        Assert.Equal(first.Attempt.AttemptNumber + 1, retry.Attempt.AttemptNumber);
    }
}

public sealed class RemoteReviewRestartAuthorityTests(InitializedStoreFixture fixture) : RemoteReviewAuthorityTestBase(fixture)
{
    [Fact]
    public async Task Restart_takeover_raises_review_fence_and_rejects_stale_report()
    {
        using var temp = _fixture.CreateDirectory();
        var firstStore = Store(temp.Path);
        await firstStore.InitializeAsync();
        await SeedReviewSubjectAsync(firstStore);
        await RegisterReviewerAsync(firstStore, "review-a", "instance-a", "host-a");
        var first = await firstStore.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        await RegisterReviewerAsync(restarted, "review-b", "instance-b", "host-b");
        var takeover = await restarted.ClaimReviewAsync(
            new ReviewClaimRequest("review-b", "instance-b"), "review-b", default);

        Assert.Equal(first.Attempt!.AttemptId, takeover.Attempt!.AttemptId);
        Assert.True(takeover.Lease!.Fence > first.Lease!.Fence);
        Assert.NotEqual(first.Lease.ResourceNamespace, takeover.Lease.ResourceNamespace);
        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            restarted.ReportReviewAsync(first.Attempt.AttemptId, PassingReport(first), "review-a", default));
        Assert.Equal("stale-review-fence", stale.Code);

        var accepted = await restarted.ReportReviewAsync(
            takeover.Attempt.AttemptId, PassingReport(takeover), "review-b", default);
        Assert.Equal("Pass", accepted.Outcome);
    }

    [Fact]
    public async Task Restart_registration_re_adopts_active_review_and_accepts_report()
    {
        using var temp = _fixture.CreateDirectory();
        var firstStore = Store(temp.Path);
        await firstStore.InitializeAsync();
        await SeedReviewSubjectAsync(firstStore);
        await RegisterReviewerAsync(firstStore, "review-a", "instance-a", "host-a");
        var claim = await firstStore.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        var registered = await restarted.RegisterRunnerAsync(
            "review-a",
            new RegisterRunnerRequest(
                "review-a",
                "host-a",
                "replacement-instance",
                "1.0.0",
                TaskServerProtocol.Current,
                [
                    ReviewCapabilities.ReviewExecutor,
                    ReviewCapabilities.GitMaterialization,
                    ReviewCapabilities.SemanticReview,
                    ReviewCapabilities.VisionReview,
                    ReviewCapabilities.BaselineComparison,
                    ReviewCapabilities.DependencyPreparation,
                    ReviewCapabilities.LibraryStepV1,
                ],
                ActiveAttempts:
                [
                    new RunnerActiveAttempt(
                        RunnerAttemptKinds.Review,
                        claim.Attempt!.AttemptId,
                        claim.Attempt.TaskId,
                        claim.Lease!.LeaseId,
                        claim.Lease.Fence,
                        LeaseInstanceId: claim.Lease.InstanceId),
                ]),
            "review-a",
            default);

        Assert.Equal("adopted", Assert.Single(registered.AttemptAdoptions!).Status);
        Assert.Equal(1, Assert.Single(
            await restarted.ListRunnerCapabilitySnapshotsAsync(default),
            snapshot => snapshot.RunnerId == "review-a").Telemetry!.ActiveSlots);
        var renewed = await restarted.RenewReviewLeaseAsync(
            claim.Attempt!.AttemptId,
            new ReviewLeaseRenewRequest(
                "review-a",
                claim.Lease!.InstanceId,
                claim.Lease.LeaseId,
                claim.Lease.Fence,
                "renew-after-handoff"),
            "review-a",
            default);
        Assert.Equal(claim.Lease.LeaseId, renewed.LeaseId);
        Assert.Equal(claim.Lease.ResourceNamespace, renewed.ResourceNamespace);
        Assert.Equal(claim.Lease.PortBase, renewed.PortBase);
        var accepted = await restarted.ReportReviewAsync(
            claim.Attempt.AttemptId,
            PassingReport(claim),
            "review-a",
            default);
        Assert.Equal("Pass", accepted.Outcome);
    }

    [Fact]
    public async Task Restart_registration_adoption_does_not_shorten_a_longer_handoff_lease()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-07T03:10:00Z"));
        using var temp = _fixture.CreateDirectory();
        var firstStore = Store(temp.Path, clock);
        await firstStore.InitializeAsync();
        await SeedReviewSubjectAsync(firstStore);
        await RegisterReviewerAsync(firstStore, "review-a", "instance-a", "host-a");
        var claim = await firstStore.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var handoff = await firstStore.RenewReviewLeaseAsync(
            claim.Attempt!.AttemptId,
            new ReviewLeaseRenewRequest(
                "review-a",
                "instance-a",
                claim.Lease!.LeaseId,
                claim.Lease.Fence,
                "handoff-renew",
                RequestedTtlSeconds: 900),
            "review-a",
            default);

        clock.Advance(TimeSpan.FromSeconds(30));
        var restarted = Store(temp.Path, clock);
        await restarted.InitializeAsync();
        var registered = await restarted.RegisterRunnerAsync(
            "review-a",
            new RegisterRunnerRequest(
                "review-a",
                "host-a",
                "replacement-instance",
                "1.0.0",
                TaskServerProtocol.Current,
                [ReviewCapabilities.ReviewExecutor],
                ActiveAttempts:
                [
                    new RunnerActiveAttempt(
                        RunnerAttemptKinds.Review,
                        claim.Attempt.AttemptId,
                        claim.Attempt.TaskId,
                        claim.Lease.LeaseId,
                        claim.Lease.Fence,
                        LeaseInstanceId: claim.Lease.InstanceId),
                ],
                AttemptLeaseTtlSeconds: 120),
            "review-a",
            default);

        var adoption = Assert.Single(registered.AttemptAdoptions!);
        Assert.Equal("adopted", adoption.Status);
        Assert.Equal(handoff.ExpiresAt, adoption.ExpiresAt);
    }

    [Fact]
    public async Task Second_restart_counts_a_missing_worker_from_the_original_lease_generation()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var task = await TaskAsync(store, subject.TaskId);

        var firstRestart = await store.RegisterRunnerAsync(
            "review-a",
            new RegisterRunnerRequest(
                "review-a",
                "host-a",
                "replacement-instance",
                "1.0.0",
                TaskServerProtocol.Current,
                [ReviewCapabilities.ReviewExecutor],
                ActiveAttempts:
                [
                    new RunnerActiveAttempt(
                        RunnerAttemptKinds.Review,
                        claim.Attempt!.AttemptId,
                        claim.Attempt.TaskId,
                        claim.Lease!.LeaseId,
                        claim.Lease.Fence,
                        LeaseInstanceId: claim.Lease.InstanceId),
                ]),
            "review-a",
            default);
        Assert.Equal("adopted", Assert.Single(firstRestart.AttemptAdoptions!).Status);
        Assert.Equal(
            0,
            Assert.Single(
                await store.ListRunnerCapabilitySnapshotsAsync(default),
                item => item.RunnerId == "review-a").ReviewsLost);

        var registered = await store.RegisterRunnerAsync(
            "review-a",
            new RegisterRunnerRequest(
                "review-a",
                "host-a",
                "successor-instance",
                "1.0.0",
                TaskServerProtocol.Current,
                [ReviewCapabilities.ReviewExecutor],
                ActiveAttempts: []),
            "review-a",
            default);

        Assert.Empty(registered.AttemptAdoptions!);
        var snapshot = Assert.Single(
            await store.ListRunnerCapabilitySnapshotsAsync(default),
            item => item.RunnerId == "review-a");
        Assert.Equal(1, snapshot.ReviewsLost);

        var loss = Assert.Single(
            await store.ListAuditAsync(0, default),
            item => item.Action == "review-attempt.lost-on-restart");
        Assert.Equal(claim.Attempt!.AttemptId, loss.TargetId);
        var detail = JsonDocument.Parse(loss.DetailJson).RootElement;
        Assert.Equal(task.TaskKey, detail.GetProperty("taskKey").GetString());
        Assert.Equal("worker-not-reported", detail.GetProperty("status").GetString());
        Assert.Contains("replacement ActiveAttempts", detail.GetProperty("cause").GetString());
        Assert.Contains(claim.Attempt.AttemptId, detail.GetProperty("message").GetString());
        Assert.Contains(task.TaskKey, detail.GetProperty("message").GetString());

        var lossEvent = Assert.Single(
            await store.ListStudioStreamEventsSinceAsync(0, default),
            item => item.Kind == "review-attempt.lost-on-restart");
        Assert.Equal(subject.TaskId, lossEvent.TaskId);
    }

    [Fact]
    public async Task Restart_reclaim_preserves_physical_isolation_replays_and_accepts_the_report()
    {
        using var temp = _fixture.CreateDirectory();
        var firstStore = Store(temp.Path);
        await firstStore.InitializeAsync();
        await SeedReviewSubjectAsync(firstStore);
        await RegisterReviewerAsync(firstStore, "review-a", "instance-a", "host-a");
        var first = await firstStore.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        await RegisterReviewerAsync(restarted, "review-a", "replacement-instance", "host-a");
        var request = new ReviewReClaimRequest(
            "review-a",
            "replacement-instance",
            first.Lease!.LeaseId,
            first.Lease.Fence,
            "reclaim-after-restart");

        var reclaimed = await restarted.ReClaimReviewAsync(
            first.Attempt!.AttemptId, request, "review-a", default);
        var replay = await restarted.ReClaimReviewAsync(
            first.Attempt.AttemptId, request, "review-a", default);

        Assert.Equal("claimed", reclaimed.Status);
        Assert.Equal(reclaimed, replay);
        Assert.True(reclaimed.Lease!.Fence > first.Lease.Fence);
        Assert.NotEqual(first.Lease.LeaseId, reclaimed.Lease.LeaseId);
        Assert.Equal("replacement-instance", reclaimed.Lease.InstanceId);
        Assert.Equal(first.Lease.ResourceNamespace, reclaimed.Lease.ResourceNamespace);
        Assert.Equal(first.Lease.PortBase, reclaimed.Lease.PortBase);
        var mismatch = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            restarted.ReClaimReviewAsync(
                first.Attempt.AttemptId,
                request with { RequestedTtlSeconds = request.RequestedTtlSeconds + 1 },
                "review-a",
                default));
        Assert.Equal("idempotency-conflict", mismatch.Code);

        // A second server restart proves that the preserved physical facts are
        // durable, rather than being reconstructed from the new fence.
        var secondRestart = Store(temp.Path);
        await secondRestart.InitializeAsync();
        var registered = await secondRestart.RegisterRunnerAsync(
            "review-a",
            new RegisterRunnerRequest(
                "review-a",
                "host-a",
                "replacement-instance",
                "1.0.0",
                TaskServerProtocol.Current,
                [
                    ReviewCapabilities.ReviewExecutor,
                    ReviewCapabilities.GitMaterialization,
                    ReviewCapabilities.SemanticReview,
                    ReviewCapabilities.VisionReview,
                    ReviewCapabilities.BaselineComparison,
                    ReviewCapabilities.DependencyPreparation,
                ],
                ActiveAttempts:
                [
                    new RunnerActiveAttempt(
                        RunnerAttemptKinds.Review,
                        reclaimed.Attempt!.AttemptId,
                        reclaimed.Attempt.TaskId,
                        reclaimed.Lease.LeaseId,
                        reclaimed.Lease.Fence,
                        LeaseInstanceId: reclaimed.Lease.InstanceId),
                ]),
            "review-a",
            default);
        Assert.Equal("adopted", Assert.Single(registered.AttemptAdoptions!).Status);

        var report = await secondRestart.ReportReviewAsync(
            reclaimed.Attempt.AttemptId,
            PassingReport(reclaimed with { Subject = first.Subject }),
            "review-a",
            default);
        Assert.Equal("Pass", report.Outcome);
        Assert.Single(
            await secondRestart.ListAuditAsync(0, default),
            record => record.Action == "review.re-claimed");
    }

    [Fact]
    public async Task Ambiguous_reclaim_recovery_reports_success_without_a_false_restart_loss()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-07T03:10:00Z"));
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var original = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        var firstRestart = await store.RegisterRunnerAsync(
            "review-a",
            new RegisterRunnerRequest(
                "review-a",
                "host-a",
                "replacement-instance",
                "1.0.0",
                TaskServerProtocol.Current,
                [ReviewCapabilities.ReviewExecutor],
                ActiveAttempts:
                [
                    new RunnerActiveAttempt(
                        RunnerAttemptKinds.Review,
                        original.Attempt!.AttemptId,
                        original.Attempt.TaskId,
                        original.Lease!.LeaseId,
                        original.Lease.Fence,
                        LeaseInstanceId: original.Lease.InstanceId),
                ]),
            "review-a",
            default);
        Assert.Equal("adopted", Assert.Single(firstRestart.AttemptAdoptions!).Status);

        clock.Advance(TimeSpan.FromMinutes(11));
        var request = new ReviewReClaimRequest(
            "review-a",
            "replacement-instance",
            original.Lease!.LeaseId,
            original.Lease.Fence,
            "ambiguous-reclaim");
        var committed = await store.ReClaimReviewAsync(
            original.Attempt!.AttemptId,
            request,
            "review-a",
            default);

        // The response is lost. The next daemon still reports the old durable
        // slot while registration observes the already-advanced server fence.
        var secondRestart = await store.RegisterRunnerAsync(
            "review-a",
            new RegisterRunnerRequest(
                "review-a",
                "host-a",
                "successor-instance",
                "1.0.0",
                TaskServerProtocol.Current,
                [ReviewCapabilities.ReviewExecutor],
                ActiveAttempts:
                [
                    new RunnerActiveAttempt(
                        RunnerAttemptKinds.Review,
                        original.Attempt.AttemptId,
                        original.Attempt.TaskId,
                        original.Lease.LeaseId,
                        original.Lease.Fence,
                        LeaseInstanceId: original.Lease.InstanceId),
                ]),
            "review-a",
            default);
        Assert.Equal("stale-authority", Assert.Single(secondRestart.AttemptAdoptions!).Status);

        var replay = await store.ReClaimReviewAsync(
            original.Attempt.AttemptId,
            request,
            "review-a",
            default);
        Assert.Equal(committed, replay);
        var report = await store.ReportReviewAsync(
            replay.Attempt!.AttemptId,
            PassingReport(replay with { Subject = original.Subject }),
            "review-a",
            default);
        Assert.Equal("Pass", report.Outcome);

        var snapshot = Assert.Single(
            await store.ListRunnerCapabilitySnapshotsAsync(default),
            item => item.RunnerId == "review-a");
        Assert.Equal(0, snapshot.ReviewsLost);
        var audits = await store.ListAuditAsync(0, default);
        Assert.DoesNotContain(
            audits,
            item => item.Action == "review-attempt.lost-on-restart");
        var latestRestart = audits
            .Where(item => item.Action == "review-daemon.restarted")
            .OrderByDescending(item => item.OccurredAt)
            .First();
        var detail = JsonDocument.Parse(latestRestart.DetailJson).RootElement;
        Assert.Equal(0, detail.GetProperty("reviewsLost").GetInt32());
        Assert.Equal(
            "stale-authority",
            detail.GetProperty("attempts")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Reclaim_never_steals_an_unexpired_live_review_lease()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        await RegisterReviewerAsync(store, "review-a", "replacement-instance", "host-a");

        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ReClaimReviewAsync(
                claim.Attempt!.AttemptId,
                new ReviewReClaimRequest(
                    "review-a",
                    "replacement-instance",
                    claim.Lease!.LeaseId,
                    claim.Lease.Fence,
                    "must-not-steal"),
                "review-a",
                default));

        Assert.Equal("review-lease-active", conflict.Code);
        var current = await store.GetReviewAttemptAsync(claim.Attempt!.AttemptId, default);
        Assert.Equal(claim.Lease!.Fence, current!.Fence);
    }

    [Fact]
    public async Task Reclaim_repairs_an_expired_matching_lease()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        await SetReviewLeaseExpiryAsync(store, claim.Attempt!.AttemptId, DateTime.UtcNow.AddMinutes(-1));
        await RegisterReviewerAsync(store, "review-a", "replacement-instance", "host-a");

        var reclaimed = await store.ReClaimReviewAsync(
            claim.Attempt.AttemptId,
            new ReviewReClaimRequest(
                "review-a",
                "replacement-instance",
                claim.Lease!.LeaseId,
                claim.Lease.Fence,
                "reclaim-expired"),
            "review-a",
            default);

        Assert.True(reclaimed.Lease!.Fence > claim.Lease.Fence);
        Assert.Equal(claim.Lease.ResourceNamespace, reclaimed.Lease.ResourceNamespace);
        Assert.Equal(claim.Lease.PortBase, reclaimed.Lease.PortBase);
    }

    [Fact]
    public async Task Reclaim_repairs_in_flight_work_and_counts_against_the_enrolled_host_budget_again()
    {
        // AGT-W63 I03: reclaim repairs authority for a worker that is still
        // running (or delivers its loss report), so the envelope does not refuse
        // it. The repaired attempt counts again at once, and fresh claims stay
        // refused until the host is back inside its envelope.
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 5, 9, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        await store.EnrolHostAsync(
            "host-a",
            new EnrolHostRequest(
                "linux", [new HostRolePrincipalDto(HostRoles.Review, "review-a")], new HostEnvelopeDto(1, 0, 1), 0),
            "admin",
            default);
        await SeedReviewSubjectAsync(store, "First");
        await SeedReviewSubjectAsync(store, "Second");
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var first = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        Assert.Equal("claimed", first.Status);
        await SetReviewLeaseExpiryAsync(store, first.Attempt!.AttemptId, clock.GetUtcNow().UtcDateTime.AddMinutes(-1));

        var reclaimed = await store.ReClaimReviewAsync(
            first.Attempt.AttemptId,
            new ReviewReClaimRequest(
                "review-a", "instance-a", first.Lease!.LeaseId, first.Lease.Fence, "reclaim-in-flight"),
            "review-a",
            default);
        Assert.True(reclaimed.Lease!.Fence > first.Lease.Fence);

        var fresh = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        Assert.Equal("empty", fresh.Status);
        Assert.Equal(HostAdmissionReasons.SlotBudgetFull, fresh.AdmissionReason);
    }

    [Fact]
    public async Task Uncommitted_stale_generation_reclaim_can_rotate_to_the_current_instance()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        await SetReviewLeaseExpiryAsync(
            store,
            claim.Attempt!.AttemptId,
            DateTime.UtcNow.AddMinutes(-1));
        await RegisterReviewerAsync(store, "review-a", "replacement-instance", "host-a");
        await RegisterReviewerAsync(store, "review-a", "successor-instance", "host-a");

        var staleRequest = new ReviewReClaimRequest(
            "review-a",
            "replacement-instance",
            claim.Lease!.LeaseId,
            claim.Lease.Fence,
            "uncommitted-replacement-request");
        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ReClaimReviewAsync(
                claim.Attempt.AttemptId,
                staleRequest,
                "review-a",
                default));
        Assert.Equal("runner-instance-stale", stale.Code);
        Assert.Equal(
            claim.Lease.Fence,
            (await store.GetReviewAttemptAsync(claim.Attempt.AttemptId, default))!.Fence);

        var reclaimed = await store.ReClaimReviewAsync(
            claim.Attempt.AttemptId,
            staleRequest with
            {
                InstanceId = "successor-instance",
                IdempotencyKey = "current-successor-request",
            },
            "review-a",
            default);
        Assert.True(reclaimed.Lease!.Fence > claim.Lease.Fence);
        Assert.Equal("successor-instance", reclaimed.Lease.InstanceId);
        Assert.Equal(claim.Lease.ResourceNamespace, reclaimed.Lease.ResourceNamespace);
        Assert.Equal(claim.Lease.PortBase, reclaimed.Lease.PortBase);
    }

    [Fact]
    public async Task Schema_upgrade_backfills_and_persists_review_physical_isolation()
    {
        using var temp = new TempDirectory();
        var first = Store(temp.Path);
        await first.InitializeAsync();
        await SeedReviewSubjectAsync(first);
        await RegisterReviewerAsync(first, "review-a", "instance-a", "host-a");
        var claim = await first.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        await using (var connection = new SqliteConnection(
                         $"Data Source={first.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE review_attempts DROP COLUMN resource_namespace;
                DELETE FROM schema_migrations WHERE version > 15;
                UPDATE meta SET value = '15' WHERE key = 'schema_version';
                """;
            await command.ExecuteNonQueryAsync();
        }

        var upgraded = Store(temp.Path);
        await upgraded.InitializeAsync();
        await using var upgradedConnection = new SqliteConnection(
            $"Data Source={upgraded.DatabasePath};Pooling=False");
        await upgradedConnection.OpenAsync();
        await using var read = upgradedConnection.CreateCommand();
        read.CommandText = """
            SELECT resource_namespace, port_base
              FROM review_attempts
             WHERE id = $attempt;
            """;
        read.Parameters.AddWithValue("$attempt", claim.Attempt!.AttemptId);
        await using var reader = await read.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(claim.Lease!.ResourceNamespace, reader.GetString(0));
        Assert.Equal(claim.Lease.PortBase, reader.GetInt32(1));
    }
}

public sealed class RemoteReviewCheckoutAuthorityTests(InitializedStoreFixture fixture) : RemoteReviewAuthorityTestBase(fixture)
{
    [Fact]
    public async Task Reclaim_http_endpoint_requires_a_key_and_replays_the_durable_response()
    {
        using var temp = _fixture.CreateDirectory();
        ReviewClaimResponse claim;
        await using (var firstFactory = new ReviewApiFactory(temp.Path))
        {
            var firstStore = firstFactory.Services.GetRequiredService<TaskServerStore>();
            // SM-9: an authenticated Task Server admits claims only on hosts with a project policy.
            foreach (var host in new[] { "coding-host", "host-a" })
                await firstStore.UpdateHostProjectPolicyAsync(host, new UpdateHostProjectPolicyRequest(true, [], 0), "owner", default);
            await SeedReviewSubjectAsync(firstStore);
            await RegisterReviewerAsync(firstStore, "review-http", "instance-a", "host-a");
            claim = await firstStore.ClaimReviewAsync(
                new ReviewClaimRequest("review-http", "instance-a"), "review-http", default);
        }

        await using var factory = new ReviewApiFactory(temp.Path);
        var store = factory.Services.GetRequiredService<TaskServerStore>();
        await RegisterReviewerAsync(store, "review-http", "replacement-instance", "host-a");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ReviewHttpToken);
        client.DefaultRequestHeaders.Add(TaskServerProtocol.HeaderName, TaskServerProtocol.Current.ToString());
        client.DefaultRequestHeaders.Add("X-Client-Id", "review-http");
        var path = $"/api/v1/reviews/attempts/{claim.Attempt!.AttemptId}/reclaim";
        var request = new ReviewReClaimRequest(
            "review-http",
            "replacement-instance",
            claim.Lease!.LeaseId,
            claim.Lease.Fence,
            "http-reclaim");

        var invalid = await client.PostAsJsonAsync(path, request with { IdempotencyKey = "" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("invalid-request", (await invalid.Content.ReadFromJsonAsync<ApiError>())!.Code);

        var response = await client.PostAsJsonAsync(path, request);
        response.EnsureSuccessStatusCode();
        var reclaimed = (await response.Content.ReadFromJsonAsync<ReviewClaimResponse>())!;
        await RegisterReviewerAsync(store, "review-http", "successor-instance", "host-a");

        // The response was committed by replacement-instance. Once a newer
        // daemon generation is current, only the authenticated executor's
        // exact delivery may still replay it.
        var replayResponse = await client.PostAsJsonAsync(path, request);
        replayResponse.EnsureSuccessStatusCode();
        var replay = (await replayResponse.Content.ReadFromJsonAsync<ReviewClaimResponse>())!;
        Assert.Equal(reclaimed, replay);
        Assert.Equal(claim.Lease.ResourceNamespace, reclaimed.Lease!.ResourceNamespace);
        Assert.Equal(claim.Lease.PortBase, reclaimed.Lease.PortBase);

        var mismatch = await client.PostAsJsonAsync(
            path,
            request with { RequestedTtlSeconds = request.RequestedTtlSeconds + 1 });
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        Assert.Equal("idempotency-conflict", (await mismatch.Content.ReadFromJsonAsync<ApiError>())!.Code);

        var staleMutation = await client.PostAsJsonAsync(
            path,
            request with { IdempotencyKey = "http-reclaim-new-mutation" });
        Assert.Equal(HttpStatusCode.Conflict, staleMutation.StatusCode);
        Assert.Equal(
            "runner-instance-stale",
            (await staleMutation.Content.ReadFromJsonAsync<ApiError>())!.Code);
    }

    [Fact]
    public async Task Coding_and_review_capabilities_require_separate_registered_identities()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();

        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.RegisterRunnerAsync(
                "mixed-executor",
                new RegisterRunnerRequest(
                    "mixed-executor", "host-a", "instance-a", "1.0.0",
                    TaskServerProtocol.Current,
                    [ReviewCapabilities.CodingExecutor, ReviewCapabilities.ReviewExecutor]),
                "test",
                default));

        Assert.Equal("runner-role-conflict", conflict.Code);

        await store.RegisterRunnerAsync(
            "coding-only",
            new RegisterRunnerRequest(
                "coding-only", "host-a", "coding-instance", "1.0.0",
                TaskServerProtocol.Current,
                [ReviewCapabilities.CodingExecutor]),
            "test",
            default);

        var capabilityReset = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.RegisterRunnerAsync(
                "coding-only",
                new RegisterRunnerRequest(
                    "coding-only", "host-a", "reset-instance", "1.0.0",
                    TaskServerProtocol.Current,
                    []),
                "test",
                default));
        Assert.Equal("runner-role-conflict", capabilityReset.Code);

        var roleSwap = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.RegisterRunnerAsync(
                "coding-only",
                new RegisterRunnerRequest(
                    "coding-only", "host-a", "review-instance", "1.0.0",
                    TaskServerProtocol.Current,
                    [ReviewCapabilities.ReviewExecutor]),
                "test",
                default));
        Assert.Equal("runner-role-conflict", roleSwap.Code);

        await store.RegisterRunnerAsync(
            "capability-less",
            new RegisterRunnerRequest(
                "capability-less", "host-a", "capability-less-instance", "1.0.0",
                TaskServerProtocol.Current,
                []),
            "test",
            default);
        var codingClaim = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ClaimAsync(
                new ClaimRequest("capability-less", "capability-less-instance"),
                "test",
                default));
        Assert.Equal("coding-capability-required", codingClaim.Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task Codex_review_uses_a_fresh_checkout_read_proof_when_the_plan_needs_it(bool? checkoutReads)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path, new ManualTimeProvider(CheckoutFixtureAt));
        await store.InitializeAsync();
        var aspect = checkoutReads == false ? "code-quality" : "concept-fit";
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto($"aspect-{aspect}", aspect, "codex", [],
                ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Review the delivery.",
                CliType: "codex", Model: "gpt-5.4-mini", RequiresCheckoutReads: checkoutReads)],
            [aspect], IntegrationRef: "refs/heads/develop", LibraryVersion: ReviewLibraryStepPolicy.Version);
        var subject = await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        await RegisterReviewerAsync(store, "review-b", "instance-b", "host-b");
        await AdvertiseCheckoutAsync(store, "review-a", "instance-a", "unavailable");
        await AdvertiseCheckoutAsync(store, "review-b", "instance-b", "ready");

        var first = await store.ClaimReviewAsync(new("review-a", "instance-a"), "review-a", default);
        if (checkoutReads == false)
        {
            Assert.Equal(subject.SubjectId, first.Subject!.SubjectId);
            return;
        }
        Assert.Equal(ReviewClaimEmptyReasons.UnclaimablePlanRequirements, first.Reason);
        Assert.Contains(ReviewCapabilities.CodexCheckoutRead, first.MissingCapabilities!);

        var second = await store.ClaimReviewAsync(new("review-b", "instance-b"), "review-b", default);
        Assert.Equal(subject.SubjectId, second.Subject!.SubjectId);
        Assert.Equal("host-b", second.Lease!.HostId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Checkout_read_failure_keeps_its_host_diagnostic_and_retries_on_another_host(bool partial)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path, new ManualTimeProvider(CheckoutFixtureAt));
        await store.InitializeAsync();
        const string brief = "Review the delivered Dossier.";
        var version = Hash(brief);
        await SeedReviewSubjectAsync(store, plan: new ReviewPlanDto(
            [new ReviewCommandDto("verify", "build-tests", "review-tool", []),
             new ReviewCommandDto("concept-fit", "concept-fit", "codex", [],
                ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: brief, CliType: "codex", Model: "gpt-5.4-mini")],
            ["concept-fit"], IntegrationRef: "refs/heads/develop",
            LibraryVersion: ReviewLibraryStepPolicy.Version, BriefSha256: version),
            fullPrompt: brief, authoredVersion: version);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        await RegisterReviewerAsync(store, "review-b", "instance-b", "host-a");
        await RegisterReviewerAsync(store, "review-c", "instance-c", "host-c");
        await RegisterReviewerAsync(store, "review-d", "instance-d", "host-d");
        await AdvertiseCheckoutAsync(store, "review-a", "instance-a", "ready");
        await AdvertiseCheckoutAsync(store, "review-b", "instance-b", "ready");
        await AdvertiseCheckoutAsync(store, "review-c", "instance-c", "ready");
        await AdvertiseCheckoutAsync(store, "review-d", "instance-d", "ready");
        var first = await store.ClaimReviewAsync(new("review-a", "instance-a"), "review-a", default);
        const string summary = "The reviewer could not read the checkout on host 'host-a': bwrap: Operation not permitted";
        ReviewReportRequest Failure(ReviewClaimResponse claim)
        {
            var report = PassingReport(claim);
            return report with
            {
                Outcome = "ReviewInfra",
                FailureClassification = ReviewCheckoutReadPolicy.FailureClassification,
                Summary = summary.Replace("host-a", claim.Lease!.HostId, StringComparison.Ordinal),
                Verdicts = [],
                Commands = partial ? report.Commands.Where(command => command.StepId == "concept-fit").ToArray() : report.Commands,
                Artifacts = partial ? [] : report.Artifacts,
            };
        }
        var report = await store.ReportReviewAsync(first.Attempt!.AttemptId, Failure(first), "review-a", default);

        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal(ReviewCheckoutReadPolicy.FailureClassification, report.FailureClassification);
        Assert.Equal(summary, report.Summary);
        Assert.True(report.RetryScheduled);
        var sameHost = await store.ClaimReviewAsync(new("review-b", "instance-b"), "review-b", default);
        Assert.Equal(ReviewClaimEmptyReasons.CheckoutRetryDifferentHostRequired, sameHost.Reason);
        var retry = await store.ClaimReviewAsync(new("review-c", "instance-c"), "review-c", default);
        Assert.Equal(first.Subject!.SubjectId, retry.Subject!.SubjectId);
        Assert.Equal("host-c", retry.Lease!.HostId);
        Assert.Equal(2, retry.Attempt!.AttemptNumber);
        Assert.True((await store.ReportReviewAsync(retry.Attempt.AttemptId, Failure(retry), "review-c", default)).RetryScheduled);
        var final = await store.ClaimReviewAsync(new("review-d", "instance-d"), "review-d", default);
        var finalFailure = Failure(final);
        var exhausted = await store.ReportReviewAsync(final.Attempt!.AttemptId, finalFailure, "review-d", default);
        Assert.False(exhausted.RetryScheduled);
        Assert.Equal(TaskStates.Escalated, exhausted.TaskState);
        Assert.Equal(exhausted, await store.ReportReviewAsync(final.Attempt.AttemptId, finalFailure, "review-d", default));
    }
}

public sealed class RemoteReviewOutcomeAuthorityTests(InitializedStoreFixture fixture) : RemoteReviewAuthorityTestBase(fixture)
{
    [Theory]
    [InlineData("ToolUnavailable")]
    [InlineData("ProjectPreparationFailed")]
    public async Task Tool_unavailable_is_retained_as_a_typed_infrastructure_outcome(string classification)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var unavailable = PassingReport(claim) with
        {
            Outcome = "ReviewInfra",
            FailureClassification = classification,
            Summary = "The declared review tool could not be started.",
            Commands = [],
            Artifacts = [],
            Verdicts = [],
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId, unavailable, "review-a", default);

        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal(classification, report.FailureClassification);
        Assert.True(report.RetryScheduled);
        Assert.Equal("4-auto-review", (await TaskAsync(store, subject.TaskId)).State);
    }

    [Fact]
    public async Task Plan_skew_settles_without_spending_an_infrastructure_retry()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        const string requiredClass = "Example.RequiredTests";
        const string filter = "FullyQualifiedName~" + requiredClass + ".";
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("verify-2", "build-tests", "sh",
                ["-lc", "node scripts/lint-repository.mjs"]),
             new ReviewCommandDto("verify-required", "build-tests", "sh",
                ["-lc", $"dotnet test --no-build --filter \"{filter}\""],
                RequiredTests: new(filter, [requiredClass]))],
            ["build-tests"], IntegrationRef: "refs/heads/main",
            PlanCommitSha: new string('a', 40));
        var subject = await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var skew = PassingReport(claim) with
        {
            Outcome = ReviewOutcomeKinds.DeliveryPredatesReviewPlan,
            Summary = "Review plan needs scripts/lint-repository.mjs, which this delivery predates; merge round sent.",
            Commands = [],
            Artifacts = [],
            Verdicts = [],
        };

        var report = await store.ReportReviewAsync(claim.Attempt!.AttemptId, skew, "review-a", default);

        Assert.Equal(ReviewOutcomeKinds.DeliveryPredatesReviewPlan, report.Outcome);
        Assert.False(report.RetryScheduled);
        Assert.Equal("4-auto-review", (await TaskAsync(store, subject.TaskId)).State);
        var replay = await store.ReportReviewAsync(
            claim.Attempt.AttemptId, skew, "review-a", default);
        Assert.Equal(report, replay);
    }

    /// <summary>
    /// AGT-5044: a target merge conflict discards the measurements, so the
    /// required step has no result. It settles as the merge round, not as
    /// RequiredTestEvidenceIncomplete with "needs one candidate result".
    /// </summary>
    [Fact]
    public async Task Target_merge_conflict_settles_as_merge_round_without_required_test_evidence()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        const string requiredClass = "Example.RequiredTests";
        const string filter = "FullyQualifiedName~" + requiredClass + ".";
        const string integrationRef = "refs/heads/main";
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("verify-1", "build-tests", "sh", ["-lc", "dotnet test --no-build"]),
             new ReviewCommandDto("verify-required", "build-tests", "sh",
                ["-lc", $"dotnet test --no-build --filter \"{filter}\""],
                RequiredTests: new(filter, [requiredClass]))],
            ["build-tests"], IntegrationRef: integrationRef);
        var subject = await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var tip = new string('f', 40);
        var passing = PassingReport(claim);
        var conflict = new ReviewTargetMergeConflictDto(tip, ["docs/operations/production-configuration.md"]);
        var request = passing with
        {
            Outcome = ReviewOutcomeKinds.DeliveryMergeConflict,
            Summary = conflict.Summary() + " Step 'verify-1' stopped the review while measuring the merge with the integration tip; the report keeps no step results.",
            Workspace = passing.Workspace with { IntegrationRef = integrationRef, IntegrationTipSha = tip },
            Commands = [],
            Artifacts = [],
            Verdicts = [],
            TargetMergeConflict = conflict,
        };

        var report = await store.ReportReviewAsync(claim.Attempt!.AttemptId, request, "review-a", default);

        Assert.Equal(ReviewOutcomeKinds.DeliveryMergeConflict, report.Outcome);
        Assert.Null(report.FailureClassification);
        Assert.False(report.RetryScheduled);
        var replay = await store.ReportReviewAsync(claim.Attempt.AttemptId, request, "review-a", default);
        Assert.Equal(report, replay);
    }

    [Theory]
    [InlineData(127, false)]
    [InlineData(1, true)]
    public async Task Missing_verification_toolchain_cannot_be_accepted_as_a_product_failure(
        int exitCode,
        bool angularModuleEvidence)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim);
        var toolchainFailure = Encoding.UTF8.GetBytes(
            "Cannot find module '/review/frontend/node_modules/@angular/cli/bin/ng.js'\n");
        var toolchainFailureDigest = Convert.ToHexString(SHA256.HashData(toolchainFailure))
            .ToLowerInvariant();
        request = request with
        {
            Outcome = "ProductFailure",
            FailureClassification = "ReviewFinding",
            Commands = request.Commands
                .Select((command, index) => index == 0
                    ? command with
                    {
                        ExitCode = exitCode,
                        StderrSha256 = angularModuleEvidence
                            ? toolchainFailureDigest
                            : command.StderrSha256,
                    }
                    : command)
                .ToArray(),
            Artifacts = angularModuleEvidence
                ? request.Artifacts.Append(new ReviewArtifactEvidenceDto(
                    "candidate.verify.stderr.log",
                    "text/plain; charset=utf-8",
                    toolchainFailureDigest,
                    toolchainFailure.LongLength,
                    Convert.ToBase64String(toolchainFailure))).ToArray()
                : request.Artifacts,
            Verdicts = request.Verdicts
                .Select((verdict, index) => index == 0
                    ? verdict with { Status = "block", Classification = "CommandFailed" }
                    : verdict)
                .ToArray(),
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId, request, "review-a", default);

        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal("ToolUnavailable", report.FailureClassification);
        Assert.True(report.RetryScheduled);
        Assert.Equal("4-auto-review", (await TaskAsync(store, subject.TaskId)).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preparation_failure_preserves_classification_when_report_artifacts_are_reduced(bool reduced)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var preparation = new ReviewPreparationCommandDto(
            "prepare-dependencies",
            "/bin/bash",
            ["-lc", "npm --prefix frontend ci"],
            TimeoutSeconds: 120,
            DependencyScopes:
            [
                new ReviewDependencyScopeDto("frontend", ["package-lock.json"]),
            ]);
        var subject = await SeedReviewSubjectAsync(
            store,
            plan: Plan() with
            {
                Preparation = [preparation],
                PreserveGlobs = ["frontend/node_modules", "frontend/.angular"],
            });
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var template = PassingReport(claim);
        var stdout = Encoding.UTF8.GetBytes("complete preparation stdout\n");
        var stderr = Encoding.UTF8.GetBytes("npm: dependency unavailable\n");
        var stdoutDigest = Convert.ToHexString(SHA256.HashData(stdout)).ToLowerInvariant();
        var stderrDigest = Convert.ToHexString(SHA256.HashData(stderr)).ToLowerInvariant();
        var failed = new ReviewCommandEvidenceDto(
            preparation.StepId,
            "preparation",
            preparation.FileName,
            preparation.Arguments,
            ResultSha,
            ResultSha,
            TreeSha,
            DateTime.UtcNow.AddSeconds(-2),
            DateTime.UtcNow,
            9,
            null,
            stdoutDigest,
            stderrDigest,
            Phase: "preparation",
            WorkspaceRole: "candidate",
            Budget: new ReviewCommandBudgetEvidenceDto("review-command", 120_000, 2_000, false),
            LibraryStep: preparation.LibraryStep);
        var unavailable = template with
        {
            Outcome = "ReviewInfra",
            FailureClassification = "PreparationFailed",
            Summary = "Preparation command 'prepare-dependencies' exited 9; budget=120000ms.",
            ArtifactsReduced = reduced,
            Commands = [failed],
            Artifacts =
            [
                new ReviewArtifactEvidenceDto(
                    "candidate.prepare-dependencies.stdout.log",
                    "text/plain; charset=utf-8",
                    stdoutDigest,
                    stdout.LongLength,
                    reduced ? null : Convert.ToBase64String(stdout)),
                new ReviewArtifactEvidenceDto(
                    "candidate.prepare-dependencies.stderr.log",
                    "text/plain; charset=utf-8",
                    stderrDigest,
                    stderr.LongLength,
                    reduced ? null : Convert.ToBase64String(stderr)),
            ],
            Verdicts = [],
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId, unavailable, "review-a", default);

        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal("PreparationFailed", report.FailureClassification);
        Assert.True(report.RetryScheduled);
        Assert.Equal("4-auto-review", (await TaskAsync(store, subject.TaskId)).State);
    }
}

public sealed class RemoteReviewDiagnosisAuthorityTests(InitializedStoreFixture fixture) : RemoteReviewAuthorityTestBase(fixture)
{
    [Fact]
    public async Task Report_with_shared_cache_or_unbound_command_tree_is_rejected_as_review_infrastructure()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var first = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var sharedCache = PassingReport(first);
        sharedCache = sharedCache with
        {
            Environment = sharedCache.Environment with
            {
                Isolation = new Dictionary<string, string>(sharedCache.Environment.Isolation)
                {
                    ["cache"] = $"{sharedCache.Environment.Isolation["workspace"]}/../shared-cache",
                },
            },
        };

        var containment = await store.ReportReviewAsync(
            first.Attempt!.AttemptId, sharedCache, "review-a", default);
        Assert.Equal("ReviewInfra", containment.Outcome);
        Assert.Equal("ContainmentMismatch", containment.FailureClassification);

        var retry = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var wrongTree = PassingReport(retry);
        wrongTree = wrongTree with
        {
            Commands = wrongTree.Commands
                .Select(command => command with { TreeBefore = new string('d', 40) })
                .ToArray(),
        };

        var subjectMismatch = await store.ReportReviewAsync(
            retry.Attempt!.AttemptId, wrongTree, "review-a", default);
        Assert.Equal("ReviewInfra", subjectMismatch.Outcome);
        Assert.Equal("CommandSubjectMismatch", subjectMismatch.FailureClassification);
    }

    // A red baseline can support environment attribution for shared failures.
    // A candidate-only assertion also needs the exact-test proof from AGT-4326.
    [Theory]
    [InlineData(false, DeliveryFailureDiagnosis.Environment)]
    [InlineData(true, "DiagnosisEvidenceInvalid")]
    public async Task Red_baseline_environment_attribution_requires_proof_for_a_candidate_only_failure(
        bool hasNewFailure,
        string expectedClassification)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto(
                "verify-2",
                "build-tests",
                "dotnet",
                ["test"],
                CompareToBaseline: true)],
            ["build-tests"],
            IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim);
        request = request with
        {
            Commands = request.Commands.Select(command => command with
            {
                ExitCode = 1,
                BaselineSha = new string('c', 40),
                BaselineExitCode = 1,
                NewFailures = hasNewFailure ? ["Product.NewFailure"] : [],
                PreExistingFailures = ["Product.ExistingFailure"],
                RetryPerformed = true,
                Diagnosis = new DeliveryFailureDiagnosisResult(
                    DeliveryFailureDiagnosis.Environment, 1, ["integration baseline is red"]),
            }).Concat([request.Commands[0] with
            {
                ExitCode = 1,
                Phase = "clean-repeat",
                WorkspaceRole = "clean-repeat",
            }]).ToArray(),
            Verdicts =
            [
                new ReviewVerdictDto(
                    "build-tests",
                    hasNewFailure ? "block" : "pass",
                    hasNewFailure ? "NewTestFailures" : "BaselineCompared",
                    hasNewFailure
                        ? "1 new failure: Product.NewFailure; 1 pre-existing failure."
                        : "0 new failures; 1 pre-existing failure.")
            ],
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId,
            request,
            "review-a",
            default);

        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal(expectedClassification, report.FailureClassification);
    }

    /// <summary>
    /// AGT-2819, the load-bearing case. <c>npm --prefix frontend run lint</c> was
    /// red on <c>develop</c> itself, so review step <c>verify-5</c> exited 1 for
    /// every delivery and every review graded <c>ProductFailure</c>. A lint gate
    /// is compared on exit status: red on both sides is the branch's defect, red
    /// only on the delivery is still the card's.
    /// </summary>
    [Theory]
    [InlineData(1, "IntegrationBranchDefect")]
    [InlineData(0, "ProductFailure")]
    public async Task A_lint_gate_failing_on_the_merge_base_is_an_integration_branch_defect(
        int baselineExitCode,
        string expectedOutcome)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto(
                "verify-5",
                "lint",
                "sh",
                ["-lc", "npm --prefix frontend run lint"],
                CompareToBaseline: true,
                BaselineMode: ReviewBaselineModes.ExitStatus)],
            ["lint"],
            IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim);
        request = request with
        {
            Commands = request.Commands.Select(command => command with
            {
                ExitCode = 1,
                BaselineSha = new string('c', 40),
                BaselineExitCode = baselineExitCode,
                NewFailures = [],
                PreExistingFailures = [],
                RetryPerformed = true,
                Diagnosis = new DeliveryFailureDiagnosisResult(
                    baselineExitCode == 0
                        ? DeliveryFailureDiagnosis.Product
                        : DeliveryFailureDiagnosis.Environment,
                    1, ["baseline and clean repeat compared"]),
            }).Concat([request.Commands[0] with
            {
                ExitCode = 1,
                Phase = "clean-repeat",
                WorkspaceRole = "clean-repeat",
            }]).ToArray(),
            Verdicts =
            [
                new ReviewVerdictDto(
                    "lint",
                    baselineExitCode == 0 ? "block" : "pass",
                    baselineExitCode == 0 ? "CommandFailed" : "IntegrationBranchDefect",
                    "0 new failures; the lint gate exited 1.")
            ],
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId,
            request,
            "review-a",
            default);

        Assert.Equal(expectedOutcome, report.Outcome);
    }

    [Theory]
    [InlineData(true, "ProductFailure")]
    [InlineData(false, "ReviewInfra")]
    public async Task Split_candidate_run_needs_the_same_failure_on_confirmation(bool reproduced, string expected)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto([new("tests", "build-tests", "sh", ["tests.sh"],
            CompareToBaseline: true, BaselineMode: ReviewBaselineModes.TestFailures)], ["build-tests"],
            IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(new("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim);
        var pass = request.Commands[0];
        var baseline = new string('c', 40);
        const string test = "Product.Tests.Candidate";
        var diagnosis = new DeliveryFailureDiagnosisResult(DeliveryFailureDiagnosis.Product, 1, [test]);
        var candidate = pass with
        {
            ExitCode = 1, BaselineSha = baseline, BaselineExitCode = 0, InitialFailures = [test],
            NewFailures = [test], PreExistingFailures = [], RetryPerformed = true, Diagnosis = diagnosis,
        };
        var receipt = await store.ReportReviewAsync(claim.Attempt!.AttemptId, request with
        {
            Outcome = "ProductFailure",
            Commands = [candidate, pass with { HeadBefore = baseline, BaselineSha = baseline, WorkspaceRole = "baseline-control" },
                pass with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat" },
                pass with { Phase = "clean-repeat", WorkspaceRole = ReviewRepeatFilterPolicy.ConfirmationRole,
                    ExitCode = 1, InitialFailures = [reproduced ? test : "Product.Tests.Other"] }],
            Verdicts = [new("build-tests", "block", DeliveryFailureDiagnosis.Product, test, "command:tests", test, diagnosis)],
        }, "review-a", default);
        Assert.Equal(expected, receipt.Outcome);
    }

    [Fact]
    public async Task Unattributed_test_concern_settles_pass_and_has_matching_delivery_admission()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto([new("tests", "build-tests", "sh", ["tests.sh"],
            CompareToBaseline: true, BaselineMode: ReviewBaselineModes.TestFailures)], ["build-tests"],
            IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(new("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim);
        var diagnosis = new DeliveryFailureDiagnosisResult(DeliveryFailureDiagnosis.Environment, 1,
            [ReviewUnattributedTestFailurePolicy.EvidencePrefix + "candidate and baseline failed different tests"]);
        var candidate = request.Commands[0] with
        {
            ExitCode = 1, BaselineSha = new string('c', 40), BaselineExitCode = 1,
            NewFailures = ["Product.Tests.Candidate"], PreExistingFailures = [],
            RetryPerformed = true, Diagnosis = diagnosis,
        };
        request = request with
        {
            Commands = [candidate, candidate with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat" }],
            Verdicts = [new("build-tests", "concerns", DeliveryFailureDiagnosis.Environment,
                "Candidate and baseline failed different tests; failed-tests=Product.Tests.Candidate",
                "command:tests", "none", diagnosis)],
        };
        var report = await store.ReportReviewAsync(claim.Attempt!.AttemptId, request, "review-a", default);
        Assert.Equal("Pass", report.Outcome);
        var admission = AgentStudio.OrchestrationDecisions.RemoteDeliveryIntegrationPolicy.Decide(
            true, report.Outcome, claim.Subject!.Plan, request.Verdicts);
        Assert.True(admission.ShouldIntegrate, admission.Reason);
        Assert.Equal(AgentStudio.OrchestrationDecisions.RemoteBuildTestGateClass.NonBlocking, admission.BuildTestGate);
        Assert.Contains("Product.Tests.Candidate", report.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("valid", "Pass")]
    [InlineData("resumed-without-global-tip", "Pass")]
    [InlineData("inconsistent-repeat", "ReviewInfra")]
    [InlineData("wrong-target", "ReviewInfra")]
    [InlineData("wrong-head", "ReviewInfra")]
    [InlineData("duplicate", "ReviewInfra")]
    [InlineData("candidate-role", "ReviewInfra")]
    public async Task Target_merge_evidence_keeps_the_delivery_head_and_binds_the_fetched_target(string variant, string expected)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto([new("lint", "lint", "sh", ["lint.sh"],
            CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus)], ["lint"],
            IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(new("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim);
        var target = new string('c', 40);
        var merge = request.Commands[0] with
        {
            Phase = "target-merge", WorkspaceRole = "target-merge",
            TreeBefore = new string('d', 40), BaselineSha = target,
        };
        merge = variant switch
        {
            "wrong-target" => merge with { BaselineSha = new string('f', 40) },
            "wrong-head" => merge with { HeadBefore = target },
            "candidate-role" => merge with { WorkspaceRole = "candidate" },
            _ => merge,
        };
        request = request with
        {
            Workspace = request.Workspace with { IntegrationTipSha = variant == "resumed-without-global-tip" ? null : target },
            Commands = [.. request.Commands, merge,
                merge with
                {
                    WorkspaceRole = variant == "duplicate" ? "target-merge" : "target-merge-repeat",
                    TreeBefore = variant == "inconsistent-repeat" ? new string('e', 40) : merge.TreeBefore,
                }],
        };
        var report = await store.ReportReviewAsync(claim.Attempt!.AttemptId, request, "review-a", default);
        Assert.Equal(expected, report.Outcome);
        if (variant == "duplicate") Assert.Equal("DuplicateCommandEvidence", report.FailureClassification);
        if (variant is "wrong-target" or "wrong-head" or "candidate-role" or "inconsistent-repeat")
            Assert.Equal("CommandSubjectMismatch", report.FailureClassification);
    }

    [Theory]
    [InlineData(false, "ProductFailure")]
    [InlineData(true, "IntegrationBranchDefect")]
    [InlineData(true, "IntegrationBranchDefect", true)]
    [InlineData(false, "ProductFailure", true)]
    public async Task Failed_isolated_build_retains_product_or_integration_branch_verdict(
        bool branchBuildRed, string expectedOutcome, bool frontend = false)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [
                new ReviewCommandDto("verify-build", "build", "sh",
                    ["-c", frontend ? "npm run build" : "dotnet build Fixture.csproj"], CompareToBaseline: true,
                    BaselineMode: ReviewBaselineModes.ExitStatus) { VerifyKind = "Build" },
                new ReviewCommandDto("verify-test", "test", "sh",
                    ["-c", frontend ? "npm test" : "dotnet test Fixture.csproj --no-build"], CompareToBaseline: true,
                    BaselineMode: ReviewBaselineModes.ExitStatus) { VerifyKind = "Test" },
            ],
            ["build", "test"], IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var template = PassingReport(claim);
        var baselineSha = new string('c', 40);
        var output = Encoding.UTF8.GetBytes("compiler error\n");
        var digest = Convert.ToHexString(SHA256.HashData(output)).ToLowerInvariant();
        var build = template.Commands[0] with
        {
            ExitCode = 1, BaselineSha = baselineSha,
            BaselineExitCode = branchBuildRed ? 1 : 0,
            NewFailures = [], PreExistingFailures = [], RetryPerformed = true,
            StdoutSha256 = digest, StderrSha256 = digest,
            Diagnosis = new DeliveryFailureDiagnosisResult(
                branchBuildRed ? "IntegrationBranchDefect" : DeliveryFailureDiagnosis.Product,
                1, ["isolated build compared"]),
        };
        var test = template.Commands[1] with
        {
            ExitCode = 1, BaselineSha = baselineSha,
            BaselineExitCode = branchBuildRed ? 1 : 0,
            NewFailures = [], PreExistingFailures = [],
            StdoutSha256 = digest, StderrSha256 = digest,
            Diagnosis = new DeliveryFailureDiagnosisResult(
                branchBuildRed ? "IntegrationBranchDefect" : DeliveryFailureDiagnosis.FirstOccurrence,
                1, ["isolated prerequisite build failed"]),
        };
        var cleanBuild = template.Commands[0] with
        {
            ExitCode = 1, Phase = "clean-repeat", WorkspaceRole = "clean-repeat",
            StdoutSha256 = digest, StderrSha256 = digest,
        };
        var baselineBuild = template.Commands[0] with
        {
            ExitCode = 1, Phase = "verification", WorkspaceRole = "baseline-build",
            HeadBefore = baselineSha, BaselineSha = baselineSha,
            StdoutSha256 = digest, StderrSha256 = digest,
        };
        var request = template with
        {
            Outcome = expectedOutcome,
            Commands = branchBuildRed
                ? [build, test, cleanBuild, baselineBuild]
                : [build, test, cleanBuild],
            Artifacts = [new ReviewArtifactEvidenceDto(
                "compiler.log", "text/plain", digest, output.Length,
                Convert.ToBase64String(output))],
            Verdicts =
            [
                new ReviewVerdictDto("build", branchBuildRed ? "pass" : "block",
                    branchBuildRed ? "IntegrationBranchDefect" : DeliveryFailureDiagnosis.Product,
                    "build compared"),
                new ReviewVerdictDto("test", "pass",
                    branchBuildRed ? "IntegrationBranchDefect" : DeliveryFailureDiagnosis.FirstOccurrence,
                    "test prerequisite build failed"),
            ],
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId, request, "review-a", default);

        Assert.Equal(expectedOutcome, report.Outcome);
        Assert.NotEqual("CleanRepeatMissing", report.FailureClassification);
    }

    /// <summary>
    /// A report that measured a baseline but withheld its exit code cannot be
    /// attributed, so it is incomplete evidence rather than a product finding.
    /// </summary>
    [Fact]
    public async Task Baseline_evidence_without_the_merge_base_exit_code_is_review_infrastructure()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto(
                "verify-5",
                "lint",
                "sh",
                ["-lc", "npm --prefix frontend run lint"],
                CompareToBaseline: true,
                BaselineMode: ReviewBaselineModes.ExitStatus)],
            ["lint"],
            IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim);
        request = request with
        {
            Commands = request.Commands.Select(command => command with
            {
                ExitCode = 1,
                BaselineSha = new string('c', 40),
                NewFailures = [],
                PreExistingFailures = [],
            }).ToArray(),
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId,
            request,
            "review-a",
            default);

        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal("BaselineEvidenceInvalid", report.FailureClassification);
    }

    /// <summary>
    /// AGT-2916 review finding (2026-09-27): the runner keeps the failed first
    /// candidate run as candidate evidence when the clean repeat passes. The
    /// Task Server must admit that shape, record the diagnosis, and not charge.
    /// </summary>
    [Fact]
    public async Task Failed_candidate_run_cleared_by_the_clean_repeat_is_diagnosed_and_not_charged()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto(
                "verify-2",
                "build-tests",
                "dotnet",
                ["test"],
                CompareToBaseline: true)],
            ["build-tests"],
            IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim);
        request = request with
        {
            Outcome = "ReviewInfra",
            Commands = request.Commands.Select(command => command with
            {
                ExitCode = 1,
                BaselineSha = new string('c', 40),
                BaselineExitCode = 0,
                NewFailures = [],
                PreExistingFailures = [],
                RetryPerformed = true,
                Diagnosis = new DeliveryFailureDiagnosisResult(
                    DeliveryFailureDiagnosis.FirstOccurrence, 0.5, ["clean-repeat=green"]),
            }).Concat([request.Commands[0] with
            {
                ExitCode = 0,
                Phase = "clean-repeat",
                WorkspaceRole = "clean-repeat",
            }]).ToArray(),
            Verdicts =
            [
                new ReviewVerdictDto(
                    "build-tests",
                    "pass",
                    DeliveryFailureDiagnosis.FirstOccurrence,
                    "clean-repeat=green; confidence=0.50")
            ],
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId,
            request,
            "review-a",
            default);

        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal(DeliveryFailureDiagnosis.FirstOccurrence, report.FailureClassification);
    }

    [Theory]
    [InlineData(false, "Pass")]
    [InlineData(true, "ReviewInfra")]
    public async Task Declared_quarantine_admission_requires_hits_for_every_original_failure(bool mixed, string expected)
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto([new ReviewCommandDto("verify-3", "build-tests", "dotnet", ["test"],
            CompareToBaseline: true)], ["build-tests"], IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim);
        request = request with
        {
            Commands = request.Commands.Select(command => command with
            {
                ExitCode = 1,
                InitialFailures = mixed ? ["Product.Tests.Isolated", "Product.Tests.RealFailure"] : ["Product.Tests.Isolated"],
                QuarantinedFailures = [new("Product.Tests.Isolated", "repair", new DateOnly(2026, 11, 27))],
            }).ToArray(),
            Verdicts = [new("build-tests", "pass", "TestQuarantine", "Product.Tests.Isolated (repair) did not block")],
        };
        var report = await store.ReportReviewAsync(claim.Attempt!.AttemptId, request, "review-a", default);
        Assert.Equal(expected, report.Outcome);
    }

    /// <summary>
    /// A legacy product failure without a diagnosis or clean repeat retains
    /// DiagnosisContractUnsupported. For a stalled review, a candidate-only
    /// assertion gets an incomplete diagnosis and admission reports the missing
    /// clean repeat. A shared failure or the absence of named failures still
    /// requires a worker diagnosis.
    /// </summary>
    [Theory]
    [InlineData("ProductFailure", null, null, ReviewReportDiagnosisPolicy.DiagnosisContractUnsupported)]
    [InlineData("ProductFailure", null, true, ReviewReportDiagnosisPolicy.DiagnosisContractUnsupported)]
    [InlineData("ReviewInfra", "CommandStalled", true, "CleanRepeatMissing")]
    [InlineData("ReviewInfra", "CommandStalled", null, "DiagnosisMissing")]
    [InlineData("ReviewInfra", "CommandStalled", false, "DiagnosisMissing")]
    public async Task Undiagnosed_failure_without_clean_repeat_is_classified_by_the_worker_outcome(
        string workerOutcome, string? workerClassification, bool? hasNewFailure, string expected)
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 12, 17, 31, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto(
                "verify-3",
                "build-tests",
                "dotnet",
                ["test"],
                CompareToBaseline: true)],
            ["build-tests"],
            IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim);
        request = request with
        {
            Outcome = workerOutcome,
            FailureClassification = workerClassification,
            Commands = request.Commands.Select(command => command with
            {
                ExitCode = 1,
                BaselineSha = new string('c', 40),
                BaselineExitCode = 1,
                NewFailures = hasNewFailure == true ? ["Product.NewFailure"] : [],
                PreExistingFailures = hasNewFailure == false ? ["Product.ExistingFailure"] : [],
                RetryPerformed = true,
            }).ToArray(),
            Verdicts =
            [
                new ReviewVerdictDto(
                    "build-tests",
                    "block",
                    hasNewFailure switch { true => "NewTestFailures", false => "BaselineCompared", null => "VerificationFailed" },
                    hasNewFailure == true
                        ? "1 new failure. Step verify-3 also exits 1 on the merge base."
                        : "Step verify-3 exits 1 on both the delivery and the merge base.")
            ],
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId,
            request,
            "review-a",
            default);

        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal(expected, report.FailureClassification);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Flake_grade_requires_passing_same_tree_repeat_and_counts_unproven_items(bool passingRepeat)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto(
                "verify-2",
                "build-tests",
                "dotnet",
                ["test"],
                CompareToBaseline: true)],
            ["build-tests"],
            IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim);
        request = request with
        {
            Commands = request.Commands.Select(command => command with
            {
                ExitCode = 0,
                BaselineSha = new string('c', 40),
                BaselineExitCode = 0,
                NewFailures = [],
                PreExistingFailures = [],
                RetryPerformed = true,
                FlakyQuarantinedFailures = ["Product.ProcessTiming"],
            }).ToArray(),
            Verdicts =
            [
                new ReviewVerdictDto(
                    "build-tests",
                    "pass",
                    "FlakyQuarantine",
                    "1 flaky quarantined failure: Product.ProcessTiming.")
            ],
        };

        if (passingRepeat)
            request = request with
            {
                Commands = request.Commands.Concat(request.Commands.Select(command => command with
                {
                    Phase = "clean-repeat", WorkspaceRole = "clean-repeat", FlakyQuarantinedFailures = [],
                })).ToArray(),
            };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId,
            request,
            "review-a",
            default);

        Assert.Equal(passingRepeat ? "Pass" : "ReviewInfra", report.Outcome);
        Assert.Equal(!passingRepeat, report.RetryScheduled);
        var history = await store.ReadFailureFingerprintsAsync(
            FailureItemFingerprint.Compute(["Product.ProcessTiming"]));
        if (passingRepeat) Assert.Empty(history);
        else
        {
            Assert.Equal(DeliveryFailureDiagnosis.FirstOccurrence, report.FailureClassification);
            Assert.Equal(1, Assert.Single(history).Count);
            await store.ReportReviewAsync(claim.Attempt!.AttemptId, request, "review-a", default);
            Assert.Equal(1, Assert.Single(await store.ReadFailureFingerprintsAsync(
                FailureItemFingerprint.Compute(["Product.ProcessTiming"]))).Count);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Report_admits_passing_candidate_retry_with_unreadable_baseline(bool isolatedPreparation)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("verify-2", "build-tests", "dotnet", ["test"], CompareToBaseline: true)],
            ["build-tests"], IntegrationRef: "refs/heads/develop",
            Preparation: [new ReviewPreparationCommandDto("prepare-dependencies", "dotnet", ["restore"])]);
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim);
        var candidate = Assert.Single(request.Commands, command => command.Phase == "verification");
        var preparation = Assert.Single(request.Commands, command => command.Phase == "preparation");
        ReviewCommandEvidenceDto[] retryPreparation = isolatedPreparation
            ? [preparation with { WorkspaceRole = ReviewRepeatFilterPolicy.CandidateReportRetryRolePrefix + candidate.StepId }]
            : [];
        var baselineSha = new string('c', 40);
        var baseline = candidate with
        {
            WorkspaceRole = "baseline-verify",
            HeadBefore = baselineSha,
            BaselineSha = baselineSha,
            ExitCode = 1,
        };
        request = request with
        {
            Commands =
            [
                preparation,
                ..retryPreparation,
                candidate with { WorkspaceRole = "candidate-report-first", ExitCode = 1 },
                baseline,
                baseline with { WorkspaceRole = "baseline-verify-report-retry", RetryPerformed = true },
                candidate with { RetryPerformed = true },
            ],
            Verdicts = [new("build-tests", "pass", "BaselineUnavailableCandidatePassed",
                "Baseline unavailable, candidate passed the full test selection on retry.", "command:verify-2")],
        };

        var report = await store.ReportReviewAsync(claim.Attempt!.AttemptId, request, "review-a", default);
        Assert.Equal("Pass", report.Outcome);
        Assert.Null(report.FailureClassification);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Report_admits_class_subset_repeat_with_planned_arguments_and_observed_test(bool observed)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("verify-2", "build-tests", "dotnet", ["test"], CompareToBaseline: true)],
            ["build-tests"], IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim);
        var candidate = request.Commands[0] with
        {
            ExitCode = 1,
            BaselineSha = new string('c', 40), BaselineExitCode = 0,
            NewFailures = [], PreExistingFailures = [], RetryPerformed = true,
            InitialFailures = ["Product.ProcessTiming"],
            Diagnosis = new DeliveryFailureDiagnosisResult(
                DeliveryFailureDiagnosis.Intermittent, 0.9, ["clean-repeat=green"]),
        };
        request = request with
        {
            Commands = [candidate, candidate with
            {
                Phase = "clean-repeat", WorkspaceRole = "clean-repeat", ExitCode = 0,
                FlakyQuarantinedFailures = [],
                RepeatFilter = "FullyQualifiedName~Product.",
                RepeatObservedTests = observed ? ["Product.ProcessTiming"] : [],
            }],
            Verdicts = [new ReviewVerdictDto("build-tests", "pass", "FlakyQuarantine",
                "1 flaky quarantined failure: Product.ProcessTiming.")],
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId, request, "review-a", default);
        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal(observed ? DeliveryFailureDiagnosis.Intermittent : "CommandPlanMismatch",
            report.FailureClassification);
    }

    [Fact]
    public async Task Semantic_block_without_citation_is_admitted_as_non_escalating_concern()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path, new ManualTimeProvider(CheckoutFixtureAt));
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto(
                "aspect-documentation-impact",
                "documentation-impact",
                "codex",
                [],
                ExecutionKind: ReviewCommandKinds.AgentAspect,
                Prompt: "Review the delivery documentation.",
                CliType: "codex",
                Model: "gpt-5.4-mini")],
            ["documentation-impact"],
            IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        await AdvertiseCheckoutAsync(store, "review-a", "instance-a", "ready");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim) with
        {
            Outcome = "ProductFailure",
            FailureClassification = "ReviewFinding",
            Verdicts =
            [
                new ReviewVerdictDto(
                    "documentation-impact",
                    "block",
                    "RemoteAspectVerdict",
                    "Required documentation was not evidenced.")
            ],
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId,
            request,
            "review-a",
            default);

        Assert.Equal("Pass", report.Outcome);
        Assert.Equal(ReviewVerdictCitationPolicy.BlockWithoutCitation, report.FailureClassification);
        Assert.False(report.RetryScheduled);
    }

    /// <summary>
    /// AGT-5491: this server has no repository, so it searches the file that the runner attached.
    /// An older runner attaches no file and names no item; its block is judged as before.
    /// A file that does not match its digest makes the whole report invalid evidence.
    /// </summary>
    [Theory]
    [InlineData("found", "Pass", ReviewContentClaimPolicy.BlockRefuted)]
    [InlineData("missing", "ProductFailure", "ReviewFinding")]
    [InlineData("tampered", "ReviewInfra", "ArtifactEvidenceInvalid")]
    [InlineData("older-runner", "ProductFailure", "ReviewFinding")]
    public async Task Content_block_is_checked_against_the_attached_file(
        string delivery, string outcome, string classification)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path, new ManualTimeProvider(CheckoutFixtureAt));
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store, fullPrompt: "Document `usage.key`.", authoredVersion: "v1",
            plan: new ReviewPlanDto(
                [new ReviewCommandDto("aspect-documentation-impact", "documentation-impact", "codex", [],
                    ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Review the documentation.",
                    CliType: "codex", Model: "gpt-5.4-mini")],
                ["documentation-impact"], IntegrationRef: "refs/heads/develop"));
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        await AdvertiseCheckoutAsync(store, "review-a", "instance-a", "ready");
        var claim = await store.ClaimReviewAsync(new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var older = delivery == "older-runner";
        var file = Encoding.UTF8.GetBytes(delivery == "missing" ? "# Usage" : "# Usage\n\n`usage.key` counts tokens.");
        var passing = PassingReport(claim);
        var request = passing with
        {
            Workspace = passing.Workspace with { ChangedPaths = ["docs/usage.md"] },
            Outcome = "ProductFailure",
            FailureClassification = "ReviewFinding",
            Verdicts =
            [
                new ReviewVerdictDto("documentation-impact", "block", older ? "RemoteAspectVerdict" : "missing-content",
                    "The document does not list the key.", "docs/usage.md:1", "usage.key")
                {
                    Expected = older ? null : ["usage.key"],
                    ExpectedIn = older ? null : "docs/usage.md",
                },
            ],
            Artifacts = older ? passing.Artifacts : [.. passing.Artifacts, new ReviewArtifactEvidenceDto(
                ReviewContentClaimPolicy.FileArtifactName("documentation-impact"), "text/plain",
                delivery == "tampered" ? new string('0', 64) : Convert.ToHexStringLower(SHA256.HashData(file)),
                file.Length, ContentBase64: Convert.ToBase64String(file))],
        };

        var report = await store.ReportReviewAsync(claim.Attempt!.AttemptId, request, "review-a", default);
        var replay = await store.ReportReviewAsync(claim.Attempt.AttemptId, request, "review-a", default);

        Assert.Equal(outcome, report.Outcome);
        Assert.Equal(classification, report.FailureClassification);
        Assert.Equal(outcome, replay.Outcome);
        Assert.Equal(classification, replay.FailureClassification);
    }

    [Theory]
    [InlineData(false, "RemoteAspectVerdict", "ProductFailure", "ReviewFinding", false, false)]
    [InlineData(true, CodeQualityReviewPolicy.Confirmed, "ProductFailure", "ReviewFinding", false, false)]
    [InlineData(true, "RemoteAspectVerdict", "Pass", CodeQualityReviewPolicy.Uncorroborated, false, false)]
    [InlineData(true, CodeQualityReviewPolicy.Rechecked, "Pass", CodeQualityReviewPolicy.Uncorroborated, false, false)]
    [InlineData(true, CodeQualityReviewPolicy.Independent, "Pass", CodeQualityReviewPolicy.Uncorroborated, false, false)]
    [InlineData(true, CodeQualityReviewPolicy.Independent, "ProductFailure", "ReviewFinding", true, false)]
    [InlineData(true, CodeQualityReviewPolicy.Independent, "Pass", CodeQualityReviewPolicy.Uncorroborated, true, true)]
    public async Task Cited_semantic_block_uses_shared_grade_even_without_delivery_diagnosis(
        bool currentPrompt, string classification, string expectedOutcome, string expectedClassification,
        bool previousRechecked, bool repeatPriorDefect)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path, new ManualTimeProvider(CheckoutFixtureAt));
        await store.InitializeAsync();
        const string previousEvidence = "docs/concept/workbench.json ResolveDefaultWorkspace";
        const string previousSummary = "A new workbench opens with the wrong default workspace.";
        const string previousGap = "The default workspace must match the active project.";
        var prompt = currentPrompt ? CodeQualityReviewPolicy.ProtocolHeading : "Review the delivered implementation.";
        if (classification is CodeQualityReviewPolicy.Rechecked or CodeQualityReviewPolicy.Independent)
            prompt = CodeQualityReviewPolicy.WithPreviousFinding(prompt, "previous-review", new ReviewVerdictDto(
                "code-quality", "block", CodeQualityReviewPolicy.Confirmed, previousSummary,
                previousEvidence, previousGap));
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto(
                "aspect-code-quality", "code-quality", "codex", [],
                ExecutionKind: ReviewCommandKinds.AgentAspect,
                Prompt: prompt,
                CliType: "codex", Model: "gpt-5.4-mini")],
            ["code-quality"], IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        await AdvertiseCheckoutAsync(store, "review-a", "instance-a", "ready");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim) with
        {
            Outcome = "ProductFailure",
            FailureClassification = "ReviewFinding",
            Workspace = PassingReport(claim).Workspace with
            {
                ChangedPaths = ["docs/concept/workbench.json"],
            },
            Verdicts = [new ReviewVerdictDto(
                "code-quality", "block", classification,
                repeatPriorDefect ? previousSummary : "Loading an existing workbench record discards its saved configuration.",
                EvidenceChecked: repeatPriorDefect
                    ? "docs/concept/workbench.json new workbench branch of ResolveDefaultWorkspace"
                    : "docs/concept/workbench.json LoadWorkspace",
                Missing: repeatPriorDefect ? previousGap : "The reader must preserve the saved configuration on load.")
            {
                PreviousEvidenceChecked = previousRechecked ? previousEvidence : null,
                PreviousRecheck = previousRechecked ? "A newly opened workbench uses the active project." : null,
                FindingClaims =
                [
                    new("docs/concept/workbench.json LoadWorkspace", "Preserve the saved configuration on load.",
                        "Loading an existing workbench drops saved layout settings.", "docs/concept/workbench.json:14"),
                    new("docs/concept/workbench.json LoadWorkspace", "Preserve the saved configuration on load.",
                        "Loading a legacy workbench overwrites its configured tools.", "docs/concept/workbench.json:29"),
                ],
            }],
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId, request, "review-a", default);

        Assert.Equal(expectedOutcome, report.Outcome);
        Assert.Equal(expectedClassification, report.FailureClassification);
        var restarted = Store(temp.Path, new ManualTimeProvider(CheckoutFixtureAt));
        await restarted.InitializeAsync();
        Assert.Equal(report, await restarted.ReportReviewAsync(
            claim.Attempt.AttemptId, request, "review-a", default));
        var subject = await restarted.GetReviewSubjectAsync(claim.Subject!.SubjectId, default);
        if (expectedOutcome == "ProductFailure")
        {
            var open = Assert.IsAssignableFrom<IReadOnlyList<ReviewFindingClaim>>(subject!.OpenFindings);
            Assert.Equal(2, open.Select(item => item.Id).Distinct().Count());
            Assert.All(open, item => Assert.True(ReviewFindingIdentity.IsId(item.Id)));
        }
        else
        {
            Assert.Null(subject!.OpenFindings);
        }
    }
}

public sealed class RemoteReviewGradeAuthorityTests(InitializedStoreFixture fixture) : RemoteReviewAuthorityTestBase(fixture)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concept_plan_without_brief_hash_cannot_settle_as_pass(bool hasModeMarker)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var aspect = hasModeMarker ? "build-tests" : "concept-fit";
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("verify-subject", aspect, "git", ["rev-parse", "HEAD"])],
            [aspect], TaskMode: hasModeMarker ? "concept" : null);
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId, PassingReport(claim), "review-a", default);

        Assert.Equal("Inconclusive", report.Outcome);
        Assert.Equal("ConceptReviewIncomplete", report.FailureClassification);
        Assert.Contains("brief version is unavailable", report.Summary);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concept_review_uses_mirrored_authored_version_after_two_follow_up_rounds(bool materialAvailable)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path, new ManualTimeProvider(CheckoutFixtureAt));
        await store.InitializeAsync();
        const string authored = "Deliver the team member team Dossier.";
        var version = Hash(authored);
        var fullPrompt = authored + "\nFollow-up round one.\nFollow-up round two.";
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("aspect-concept-fit", "concept-fit", "codex", [],
                ExecutionKind: ReviewCommandKinds.AgentAspect,
                Prompt: "Review the Dossier.", CliType: "codex", Model: "gpt-5.6-sol")],
            ["concept-fit"], IntegrationRef: "refs/heads/develop",
            BriefSha256: version, TaskMode: "concept");
        var subject = await SeedReviewSubjectAsync(store, plan: plan,
            fullPrompt: fullPrompt, authoredVersion: version);
        Assert.Equal(version, subject.Plan.BriefSha256);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        await AdvertiseCheckoutAsync(store, "review-a", "instance-a", "ready");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        var request = PassingReport(claim);
        if (!materialAvailable)
            request = request with
            {
                Outcome = "ReviewInfra", FailureClassification = ConceptRemoteReviewPolicy.MaterialUnavailable,
                Summary = "Cannot read docs/persona-team/index.html.", Verdicts = [],
            };
        var report = await store.ReportReviewAsync(claim.Attempt!.AttemptId, request, "review-a", default);

        Assert.Equal(materialAvailable ? "Pass" : "ReviewInfra", report.Outcome);
        Assert.Equal(!materialAvailable, report.RetryScheduled);
        if (!materialAvailable)
            Assert.Equal(ConceptRemoteReviewPolicy.MaterialUnavailable, report.FailureClassification);
    }

    [Theory]
    [InlineData("aspect-concept-fit", ConceptRemoteReviewPolicy.MaterialUnavailable)]
    [InlineData("aspect-documentation", "IncompleteReviewReport")]
    public async Task Interrupted_review_preserves_the_Dossier_read_failure_only_with_concept_fit_evidence(
        string executedStep, string expectedClassification)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path, new ManualTimeProvider(CheckoutFixtureAt));
        await store.InitializeAsync();
        const string brief = "Review the team member team Dossier.";
        var conceptFit = new ReviewCommandDto("aspect-concept-fit", "concept-fit", "codex", [],
            ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: brief, CliType: "codex", Model: "gpt-5.6-sol");
        var documentation = conceptFit with { StepId = "aspect-documentation", Aspect = "documentation" };
        var plan = new ReviewPlanDto([conceptFit, documentation], ["concept-fit", "documentation"],
            IntegrationRef: "refs/heads/develop", BriefSha256: Hash(brief), TaskMode: "concept");
        await SeedReviewSubjectAsync(store, plan: plan, fullPrompt: brief, authoredVersion: plan.BriefSha256);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        await AdvertiseCheckoutAsync(store, "review-a", "instance-a", "ready");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        var evidence = PassingReport(claim);
        var request = evidence with
        {
            Outcome = "ReviewInfra",
            FailureClassification = ConceptRemoteReviewPolicy.MaterialUnavailable,
            Summary = "Cannot read docs/persona-team/index.html.",
            Commands = [evidence.Commands.Single(command => command.StepId == executedStep)],
            Artifacts = evidence.Artifacts.Where(artifact =>
                artifact.Name.StartsWith(executedStep, StringComparison.Ordinal)).ToArray(),
            Verdicts = [],
        };
        var report = await store.ReportReviewAsync(claim.Attempt!.AttemptId, request, "review-a", default);

        Assert.Equal("ReviewInfra", report.Outcome);
        Assert.Equal(expectedClassification, report.FailureClassification);
        Assert.Equal(request.Summary, report.Summary);
        Assert.True(report.RetryScheduled);
    }

    [Fact]
    public async Task Repeat_claim_recovers_the_first_accepted_range_for_the_same_delivery()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path, new ManualTimeProvider(CheckoutFixtureAt));
        await store.InitializeAsync();
        var first = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(new("review-a", "instance-a"), "review-a", default);
        var report = PassingReport(claim);
        var priorBase = new string('b', 40);
        var tip = new string('c', 40);
        report = report with { Workspace = report.Workspace with
            { IntegrationRef = first.Plan.IntegrationRef, MergeBaseSha = priorBase, IntegrationTipSha = tip } };
        Assert.Equal("Pass", (await store.ReportReviewAsync(claim.Attempt!.AttemptId, report, "review-a", default)).Outcome);
        var repeat = await store.CreateReviewSubjectAsync(new(first.TaskId, first.SourceRunId, first.RepositoryId,
            first.RepositoryUrl, first.ExpectedResultSha, first.ResultRef, null, null, first.CodingHostId,
            first.ReviewPolicyHash, first.Plan, "repeat-review"), "orchestrator", default);
        var fresh = await store.ClaimReviewAsync(new("review-a", "instance-a"), "review-a", default);
        Assert.Equal(repeat.SubjectId, fresh.Subject!.SubjectId);
        Assert.Equal(new ReviewDeliveryRange(priorBase, claim.Attempt.AttemptId, tip), fresh.Subject.DeliveryRange);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Coding_review_grades_changed_paths_or_reports_the_missing_delivery_range(bool contained, bool unavailable)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path, new ManualTimeProvider(CheckoutFixtureAt));
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto(
                "aspect-requirements", "requirements", "codex", [],
                ExecutionKind: ReviewCommandKinds.AgentAspect,
                Prompt: "Review the implementation.",
                CliType: "codex", Model: "gpt-5.4-mini")],
            ["requirements"], IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        await AdvertiseCheckoutAsync(store, "review-a", "instance-a", "ready");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim) with
        {
            Workspace = PassingReport(claim).Workspace with
            {
                MergeBaseSha = contained ? ResultSha : new string('1', 40),
                ChangedPaths = contained ? [] : ["docs/implementation.md"],
                DeliveryChangedPaths = contained && !unavailable ? ["docs/implementation.md"] : null,
            },
            Verdicts = [new ReviewVerdictDto(
                "requirements", "block", "RemoteAspectVerdict",
                "The implementation needs another check.",
                EvidenceChecked: "docs/implementation.md",
                Missing: "specified behavior")],
        };

        if (unavailable)
            request = request with { Outcome = "ReviewInfra", FailureClassification = ReviewDeliveryRange.Unavailable,
                Commands = [], Artifacts = [], Verdicts = [], Summary = "Original delivery range unavailable." };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId, request, "review-a", default);

        Assert.Equal(unavailable ? "ReviewInfra" : "ProductFailure", report.Outcome);
        Assert.Equal(unavailable ? ReviewDeliveryRange.Unavailable : "ReviewFinding", report.FailureClassification);
    }

    [Fact]
    public async Task Charged_non_agent_verdict_still_counts_toward_coding_grade()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("verify-build", "build-tests", "git", ["rev-parse", "HEAD"])],
            ["build-tests"], IntegrationRef: "refs/heads/develop");
        await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var request = PassingReport(claim) with
        {
            Verdicts = [new ReviewVerdictDto(
                "build-tests", "block", "NewTestFailures", "A new test failed.",
                Diagnosis: new DeliveryFailureDiagnosisResult(
                    DeliveryFailureDiagnosis.Product, 1, ["new failure on delivery"]))],
        };

        var report = await store.ReportReviewAsync(
            claim.Attempt!.AttemptId, request, "review-a", default);

        Assert.Equal("ProductFailure", report.Outcome);
    }
}

public sealed class RemoteReviewLifecycleAuthorityTests(InitializedStoreFixture fixture) : RemoteReviewAuthorityTestBase(fixture)
{
    [Fact]
    public async Task Stale_review_subject_cannot_overwrite_a_newer_task_lifecycle()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var task = await TaskAsync(store, subject.TaskId);
        await store.UpdateTaskAsync(
            task.ProjectId,
            task.TaskId,
            new UpdateTaskRequest(null, null, "2-ready", task.Version),
            "operator",
            default);

        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ReportReviewAsync(
                claim.Attempt!.AttemptId, PassingReport(claim), "review-a", default));

        Assert.Equal("review-subject-not-current", stale.Code);
        Assert.Equal("2-ready", (await TaskAsync(store, subject.TaskId)).State);
    }

    [Theory]
    [InlineData("6-completed")]
    [InlineData("7-archive")]
    public async Task Terminal_task_transition_supersedes_open_review_authority(string terminalLane)
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var task = await TaskAsync(store, subject.TaskId);

        await store.UpdateTaskAsync(
            task.ProjectId,
            task.TaskId,
            new UpdateTaskRequest(null, null, terminalLane, task.Version),
            "operator",
            default);

        var attempt = await store.GetReviewAttemptAsync(claim.Attempt!.AttemptId, default);
        Assert.Equal("superseded", attempt!.Status);
        Assert.Equal("Superseded", attempt.Outcome);
        var next = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        Assert.Equal("empty", next.Status);
        Assert.Contains(
            await store.ListAuditAsync(0, default),
            record => record.Action == "review.superseded"
                      && record.TargetId == claim.Attempt.AttemptId
                      && record.DetailJson.Contains("\"authority\":\"Superseded\"", StringComparison.Ordinal)
                      && record.DetailJson.Contains("\"source\":\"lane-transition\"", StringComparison.Ordinal)
                      && record.DetailJson.Contains(terminalLane, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Claim_guard_supersedes_a_stale_terminal_attempt_instead_of_returning_it()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);
        var attemptId = await ReviewAttemptIdAsync(store, subject.TaskId);
        await SetTaskStateOutsideAuthorityAsync(store, subject.TaskId, "6-completed");
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");

        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        Assert.Equal("empty", claim.Status);
        var attempt = await store.GetReviewAttemptAsync(attemptId, default);
        Assert.Equal("superseded", attempt!.Status);
        Assert.Equal("Superseded", attempt.Outcome);
        Assert.Contains(
            await store.ListAuditAsync(0, default),
            record => record.Action == "review.superseded"
                      && record.TargetId == attemptId
                      && record.DetailJson.Contains("\"source\":\"claim-guard\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Boot_sweep_supersedes_terminal_attempts_left_by_an_older_server()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);
        var attemptId = await ReviewAttemptIdAsync(store, subject.TaskId);
        await SetTaskStateOutsideAuthorityAsync(store, subject.TaskId, "7-archive");

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();

        var attempt = await restarted.GetReviewAttemptAsync(attemptId, default);
        Assert.Equal("superseded", attempt!.Status);
        Assert.Equal("Superseded", attempt.Outcome);
        Assert.Contains(
            await restarted.ListAuditAsync(0, default),
            record => record.Action == "review.superseded"
                      && record.TargetId == attemptId
                      && record.DetailJson.Contains("\"source\":\"boot-sweep\"", StringComparison.Ordinal)
                      && record.DetailJson.Contains("\"lane\":\"7-archive\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Source_bundle_subject_requires_its_content_digest()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);

        var invalid = new CreateReviewSubjectRequest(
            subject.TaskId,
            subject.SourceRunId,
            subject.RepositoryId,
            null,
            subject.ExpectedResultSha,
            null,
            "artifact-without-digest",
            null,
            subject.CodingHostId,
            subject.ReviewPolicyHash,
            subject.Plan,
            "bundle-without-digest");

        await Assert.ThrowsAsync<ArgumentException>(
            () => store.CreateReviewSubjectAsync(invalid, "test", default));
    }

    [Fact]
    public async Task Three_parallel_reviews_of_one_repository_have_independent_subjects_fences_and_namespaces()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        for (var i = 0; i < 3; i++)
            await SeedReviewSubjectAsync(store, $"Task {i}");
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");

        var claims = new List<ReviewClaimResponse>();
        for (var i = 0; i < 3; i++)
            claims.Add(await store.ClaimReviewAsync(
                new ReviewClaimRequest("review-a", "instance-a", AvailableSlots: 3 - i),
                "review-a",
                default));

        Assert.Equal(3, claims.Select(claim => claim.Subject!.SubjectId).Distinct().Count());
        Assert.Equal(3, claims.Select(claim => claim.Attempt!.AttemptId).Distinct().Count());
        Assert.Equal(3, claims.Select(claim => claim.Lease!.ResourceNamespace).Distinct().Count());
        Assert.All(claims, claim => Assert.Equal(RepositoryId, claim.Subject!.RepositoryId));
    }

    [Fact]
    public async Task Different_host_policy_refuses_same_failure_domain_but_allows_another_review_host()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store, policyDifferentHost: true, codingHost: "host-a");
        await RegisterReviewerAsync(store, "same-host-review", "instance-a", "host-a");
        await RegisterReviewerAsync(store, "other-host-review", "instance-b", "host-b");

        var refused = await store.ClaimReviewAsync(
            new ReviewClaimRequest("same-host-review", "instance-a"), "same-host-review", default);
        var accepted = await store.ClaimReviewAsync(
            new ReviewClaimRequest("other-host-review", "instance-b"), "other-host-review", default);

        Assert.Equal("empty", refused.Status);
        Assert.Equal(ReviewClaimEmptyReasons.DifferentHostRequired, refused.Reason);
        Assert.Contains("host-a", refused.Message);
        Assert.Equal("claimed", accepted.Status);
        Assert.Equal("host-b", accepted.Lease!.HostId);
    }

    [Fact]
    public async Task Review_prefers_idle_eligible_other_host_and_records_both_hosts()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store, codingHost: "host-a");
        await RegisterReviewerAsync(store, "same-host-review", "instance-a", "host-a");
        await RegisterReviewerAsync(store, "other-host-review", "instance-b", "host-b");

        var deferred = await store.ClaimReviewAsync(
            new ReviewClaimRequest("same-host-review", "instance-a"), "same-host-review", default);
        Assert.Equal(ReviewClaimEmptyReasons.DifferentHostPreferred, deferred.Reason);
        var claimed = await store.ClaimReviewAsync(
            new ReviewClaimRequest("other-host-review", "instance-b"), "other-host-review", default);

        Assert.Equal("claimed", claimed.Status);
        Assert.Equal("host-a", subject.CodingHostId);
        Assert.Equal("host-a", claimed.Subject!.CodingHostId);
        Assert.Equal("host-b", claimed.Attempt!.HostId);
    }

    [Fact]
    public async Task Review_claims_on_the_coding_host_without_delay_when_it_is_the_only_host()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store, codingHost: "host-a");
        await RegisterReviewerAsync(store, "same-host-review", "instance-a", "host-a");

        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("same-host-review", "instance-a"), "same-host-review", default);

        Assert.Equal("claimed", claim.Status);
        Assert.Equal("host-a", claim.Attempt!.HostId);
    }

    [Fact]
    public async Task Busy_other_host_does_not_hold_a_same_host_review_claim()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store, codingHost: "host-b");
        await RegisterReviewerAsync(store, "other-host-review", "instance-b", "host-b", maxParallelism: 1);
        var occupied = await store.ClaimReviewAsync(
            new ReviewClaimRequest("other-host-review", "instance-b"), "other-host-review", default);
        Assert.Equal("claimed", occupied.Status);

        await SeedReviewSubjectAsync(store, title: "Next review", codingHost: "host-a");
        await RegisterReviewerAsync(store, "same-host-review", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("same-host-review", "instance-a"), "same-host-review", default);

        Assert.Equal("claimed", claim.Status);
        Assert.Equal("host-a", claim.Attempt!.HostId);
    }

    [Fact]
    public async Task Hard_host_requirement_names_the_wait_with_only_one_host()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store, policyDifferentHost: true, codingHost: "host-a");
        await RegisterReviewerAsync(store, "same-host-review", "instance-a", "host-a");

        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("same-host-review", "instance-a"), "same-host-review", default);

        Assert.Equal("empty", claim.Status);
        Assert.Equal(ReviewClaimEmptyReasons.DifferentHostRequired, claim.Reason);
        Assert.Contains("requires host separation", claim.Message);
    }

    [Fact]
    public async Task Review_subject_rejects_a_coding_host_that_disagrees_with_the_source_run()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store, codingHost: "host-a");
        var request = new CreateReviewSubjectRequest(
            subject.TaskId, subject.SourceRunId, subject.RepositoryId,
            subject.RepositoryUrl, subject.ExpectedResultSha, subject.ResultRef,
            subject.SourceBundleArtifactId, subject.SourceBundleSha256, "host-b",
            subject.ReviewPolicyHash, subject.Plan, "different-subject-key");

        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.CreateReviewSubjectAsync(request, "orchestrator", default));
        Assert.Equal("coding-host-mismatch", conflict.Code);
    }

    [Fact]
    public async Task Review_subject_replay_accepts_an_omitted_coding_host()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store, codingHost: "host-a");
        var replay = await store.CreateReviewSubjectAsync(new CreateReviewSubjectRequest(
            subject.TaskId, subject.SourceRunId, subject.RepositoryId,
            subject.RepositoryUrl, subject.ExpectedResultSha, subject.ResultRef,
            subject.SourceBundleArtifactId, subject.SourceBundleSha256, null,
            subject.ReviewPolicyHash, subject.Plan, $"subject-{subject.TaskId}"),
            "orchestrator", default);

        Assert.Equal(subject.SubjectId, replay.SubjectId);
        Assert.Equal("host-a", replay.CodingHostId);
    }

    [Fact]
    public async Task Review_infrastructure_failure_never_creates_a_coding_attempt_or_returns_to_ready()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var infra = PassingReport(claim) with
        {
            Outcome = "ReviewInfra",
            FailureClassification = "SnapshotUnavailable",
        };

        await store.ReportReviewAsync(claim.Attempt!.AttemptId, infra, "review-a", default);

        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM runs WHERE task_id = $task;";
        command.Parameters.AddWithValue("$task", subject.TaskId);
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
        Assert.Equal("4-auto-review", (await TaskAsync(store, subject.TaskId)).State);
    }

    [Fact]
    public async Task Remote_task_done_review_infra_retry_then_all_aspects_pass_reaches_human_review_without_ready()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");

        var first = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var unavailable = PassingReport(first) with
        {
            Outcome = "ReviewInfra",
            FailureClassification = "SnapshotUnavailable",
        };
        var infra = await store.ReportReviewAsync(
            first.Attempt!.AttemptId, unavailable, "review-a", default);
        Assert.Equal("4-auto-review", infra.TaskState);
        Assert.Equal("4-auto-review", (await TaskAsync(store, subject.TaskId)).State);

        var retry = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        var passed = await store.ReportReviewAsync(
            retry.Attempt!.AttemptId, PassingReport(retry), "review-a", default);

        Assert.Equal("4-auto-review", passed.TaskState);
        var cleanup = await store.CleanupReviewAsync(
            retry.Attempt.AttemptId,
            new ReviewCleanupRequest(
                "review-a", "instance-a", retry.Lease!.LeaseId, retry.Lease.Fence,
                "cleanup-passing-retry", true),
            "review-a",
            default);
        Assert.Equal("cleaned", cleanup.Status);
        Assert.Equal("4-auto-review", (await TaskAsync(store, subject.TaskId)).State);
        var orchestration = Assert.Single(await store.ListOrchestrationRunsAsync(
            null, "pending", default));
        await CompletePassingOrchestrationAsync(store, orchestration);
        Assert.Equal("5-human-review", (await TaskAsync(store, subject.TaskId)).State);
        Assert.Equal(8, PassingReport(retry).Verdicts.Count);
        Assert.Equal(
            new[]
            {
                "artifacts",
                "build-tests",
                "code-quality",
                "completion",
                "documentation",
                "evidence",
                "requirements",
                "visual",
            },
            PassingReport(retry).Verdicts.Select(verdict => verdict.Aspect).Order().ToArray());
        Assert.DoesNotContain(
            await store.ListAuditAsync(0, default),
            record => record.Action == "task.updated"
                      && record.DetailJson.Contains("2-ready", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Draining_allows_review_renew_report_and_cleanup_but_blocks_shutdown_while_authority_is_active()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        await store.ChangeModeAsync(
            new ChangeModeRequest(TaskServerMode.Draining, "review drain test"),
            "operator",
            default);

        var renewed = await store.RenewReviewLeaseAsync(
            claim.Attempt!.AttemptId,
            new ReviewLeaseRenewRequest(
                "review-a", "instance-a", claim.Lease!.LeaseId, claim.Lease.Fence,
                "renew-during-drain"),
            "review-a",
            default);
        Assert.True(renewed.ExpiresAt >= claim.Lease.ExpiresAt);

        var admission = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ClaimReviewAsync(
                new ReviewClaimRequest("review-a", "instance-a"), "review-a", default));
        Assert.Equal("admission-closed", admission.Code);

        var deferred = await store.PrepareShutdownAsync(
            new PrepareShutdownRequest("review drain test"), "operator", default);
        Assert.False(deferred.SafeToStop);
        Assert.Equal(1, deferred.UnresolvedAttempts);

        await store.ReportReviewAsync(
            claim.Attempt.AttemptId, PassingReport(claim), "review-a", default);
        await store.CleanupReviewAsync(
            claim.Attempt.AttemptId,
            new ReviewCleanupRequest(
                "review-a", "instance-a", claim.Lease.LeaseId, claim.Lease.Fence,
                "cleanup-during-drain", true),
            "review-a",
            default);

        var prepared = await store.PrepareShutdownAsync(
            new PrepareShutdownRequest("review drain test"), "operator", default);
        Assert.True(prepared.SafeToStop);
        Assert.Equal(TaskServerMode.Maintenance, prepared.Mode);
    }

    [Fact]
    public async Task Restore_is_blocked_while_review_attempt_authority_is_active()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var backup = await store.CreateBackupAsync(new BackupRequest("before-review-claim"), "operator", default);
        _ = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        await store.ChangeModeAsync(
            new ChangeModeRequest(TaskServerMode.Maintenance, "restore review authority test"),
            "operator",
            default);

        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.RestoreBackupAsync(new RestoreRequest(backup.BackupId), "operator", default));

        Assert.Equal("attempt-authority-unresolved", conflict.Code);
    }

    [Fact]
    public async Task Integrity_digest_includes_review_attempt_and_fence_state()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var beforeClaim = await store.ComputeIntegrityDigestAsync(default);

        _ = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        Assert.NotEqual(beforeClaim, await store.ComputeIntegrityDigestAsync(default));
    }
}
