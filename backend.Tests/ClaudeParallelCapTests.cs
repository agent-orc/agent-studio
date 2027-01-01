extern alias Runner;

using System.Net.Http.Json;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;
using RClaim = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimRequest;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;
using RClient = Runner::AgentRunner.TaskServerClient;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5225: a shared limit of heavy Claude attempts per Claude sign-in, counted over
/// the leases of every host, coding runs and reviews together. Six is the default; the
/// Owner sets another value or no shared limit (AGT-5482).
/// </summary>
public sealed partial class ClaudeParallelCapTests : IDisposable
{
    private const string ProjectName = "claude-cap";
    private const string RunnerId = "cap-runner-01";
    private const string OtherRunnerId = "cap-kori";
    private const string ReviewRunnerId = "cap-review";
    private const string Repository = "https://github.com/example/claude-cap.git";
    private static readonly ProviderLeaseUse Claude = new(CliTypes.Claude, null);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "atp-claude-cap-" + Guid.NewGuid().ToString("N"));
    private readonly string _watchPath;

    public ClaudeParallelCapTests()
    {
        AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    // ── The count in the lease authority ──

    [Theory]
    [InlineData(RunnerId)]
    [InlineData(OtherRunnerId)]
    public void Seventh_claude_lease_is_refused_on_either_runner_until_one_ends(string claimant)
    {
        var authority = NewAuthority();
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority);
        var held = TakeSix(leases);

        var refused = Acquire(leases, "CAP-7", claimant, Claude);
        var codex = Acquire(leases, "CAP-CODEX", claimant, new(CliTypes.Codex, null));

        Assert.False(refused.Granted);
        Assert.Equal("claude-parallel-cap", refused.Outcome);
        Assert.Null(authority.GetTaskProjection("CAP-7").CurrentRunAttempt);
        Assert.True(codex.Granted);

        Release(leases, held);
        Assert.True(Acquire(leases, "CAP-7", claimant, Claude).Granted);
        Assert.Equal("claude-parallel-cap", Acquire(leases, "CAP-8", claimant, Claude).Outcome);
    }

    [Fact]
    public void An_expired_lease_frees_its_place()
    {
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, NewAuthority());
        TakeSix(leases);
        Assert.False(leases.HasClaudeRoom(Claude));
        _clock.Advance(TimeSpan.FromMinutes(11));
        Assert.True(leases.HasClaudeRoom(Claude));
    }

    [Fact]
    public void The_count_survives_a_restart_of_the_backend()
    {
        TakeSix(new RunLeaseService(NullLogger<RunLeaseService>.Instance, NewAuthority()));
        Assert.False(NewAuthority().HasClaudeRoom(Claude));
    }

    [Fact]
    public void A_replayed_claim_keeps_its_own_lease_at_the_cap()
    {
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, NewAuthority());
        TakeSix(leases);
        Assert.Equal("AlreadyOwn", Acquire(leases, "CAP-1", OtherRunnerId, Claude).Outcome);
    }

    [Fact]
    public void Only_two_identified_different_sign_ins_are_counted_apart()
    {
        var signIns = new RunnerSignInRegistry();
        signIns.Observe(RunnerId, CliTypes.Claude, Contract.ProviderAccountDigest.Create(CliTypes.Claude, "account-a"));
        signIns.Observe(OtherRunnerId, CliTypes.Claude, Contract.ProviderAccountDigest.Create(CliTypes.Claude, "account-b"));
        var first = signIns.Use(RunnerId, CliTypes.Claude);
        var second = signIns.Use(OtherRunnerId, CliTypes.Claude);
        var six = Enumerable.Repeat(first, 6).ToArray();

        Assert.NotNull(ClaudeParallelCap.Refusal(six, first, 6));
        Assert.Null(ClaudeParallelCap.Refusal(six, second, 6));

        // A managed host's environment token names no account: it may be the same one.
        signIns.Observe(OtherRunnerId, CliTypes.Claude, Contract.ProviderAccountDigest.Create(CliTypes.Claude, null));
        Assert.Null(signIns.Use(OtherRunnerId, CliTypes.Claude).SignIn);
        Assert.NotNull(ClaudeParallelCap.Refusal(six, signIns.Use(OtherRunnerId, CliTypes.Claude), 6));
    }

    [Fact]
    public void A_review_re_claimed_after_a_restart_keeps_its_place()
    {
        var authority = NewAuthority();
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority);
        var attemptId = CreateReview(authority, "CAP-REVIEW", CliTypes.Claude, ModelIds.ClaudeSonnet5, 'a');
        var claimed = authority.ClaimReview(attemptId, ReviewRunnerId, "review-host", 60, "claim", "instance-1").ReviewAttempt!;
        Assert.Null(authority.BookClaudeReview(attemptId, claimed.LastFence, Claude));
        Assert.NotNull(authority.BookClaudeReview(attemptId, claimed.LastFence + 1, Claude));
        for (var index = 1; index <= 5; index++)
            Assert.True(Acquire(leases, $"CAP-{index}", RunnerId, Claude).Granted);
        Assert.False(leases.HasClaudeRoom(Claude));

        _clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(leases.HasClaudeRoom(Claude));
        var again = authority.ReClaimReview(attemptId, ReviewRunnerId, "review-host", "instance-2", claimed.Lease!.LeaseId,
            claimed.LastFence, 60, "re-claim");

        Assert.Equal(AttemptWriteStatus.Accepted, again.Status);
        Assert.False(leases.HasClaudeRoom(Claude));
    }

    // ── The claim endpoints ──

    [Fact]
    public async Task Coding_claim_holds_the_seventh_claude_card_and_admits_codex_and_chat()
    {
        SeedTask(TaskStates.Ready, "cap-six", CliTypes.Claude, ModelIds.ClaudeSonnet5, 1);
        SeedTask(TaskStates.Ready, "cap-seven", CliTypes.Claude, ModelIds.ClaudeSonnet5, 2);
        SeedTask(TaskStates.Ready, "cap-codex", CliTypes.Codex, ModelIds.Gpt6Sol, 3);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId, runnerInstanceId: "coding-1");
        await client.RegisterAsync(ProjectName, "service", CancellationToken.None);
        await AdvertiseAsync(factory, http, RunnerId, "runner-host", "coding-1",
            Contract.ReviewCapabilities.CodingExecutor, Contract.CapabilityProtocol.CodingExecutor);
        (await http.PutAsJsonAsync($"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true })).EnsureSuccessStatusCode();
        (await http.PutAsJsonAsync($"/api/projects/{ProjectName}/max-parallelism", new { maxParallelism = 3 }))
            .EnsureSuccessStatusCode();
        (await http.PostAsJsonAsync("/api/projects/PROJ-001/urls", new { label = "repo", url = Repository }))
            .EnsureSuccessStatusCode();
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        RunLeaseResponse first = null!;
        for (var index = 1; index <= 5; index++)
        {
            var held = Acquire(leases, $"OTHER-{index}", OtherRunnerId, Claude);
            Assert.True(held.Granted);
            if (index == 1) first = held;
        }

        RClaim Request(string key) => new(RunnerId, ProjectName, "host", 1, "remote-runner",
            IdempotencyKey: key, AvailableSlots: 4);
        var offered = await client.ClaimAsync(Request("six"), CancellationToken.None);
        Assert.True(offered.Status == RClaimStatus.PreflightRequired,
            $"{offered.Status}: {offered.Message} {RemoteDispatchRejectionStore.Read(CardFolder(TaskStates.Ready, "cap-six"))?.Reason}");
        var sixth = await client.ClaimAsync(Request("six") with
        {
            ProjectPreflight = new(offered.ProjectId!, offered.RegistrationFingerprint!, true, "ok",
                factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime,
                offered.RepositoryUrl!, offered.RepositoryUrl!),
        }, CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, sixth.Status);
        Assert.Equal(CliTypes.Claude, sixth.RunSpec?.CliType);
        Assert.True(Directory.Exists(CardFolder(TaskStates.Progress, "cap-six")));

        // The claude card is next in the queue; the codex card behind it is claimed.
        var codex = await client.ClaimAsync(Request("codex"), CancellationToken.None);
        Assert.True(codex.Status == RClaimStatus.Claimed,
            $"{codex.Status}: {codex.Message} {RemoteDispatchRejectionStore.Read(CardFolder(TaskStates.Ready, "cap-codex"))?.Reason}");
        Assert.Equal(CliTypes.Codex, codex.RunSpec?.CliType);
        var held7 = CardFolder(TaskStates.Ready, "cap-seven");
        Assert.Equal("claude-parallel-cap", RemoteDispatchRejectionStore.Read(held7)?.Code);

        var refused = await client.ClaimAsync(Request("seven-refused"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, refused.Status);
        Assert.Contains("claude-parallel-cap", refused.Message, StringComparison.Ordinal);
        var decision = Assert.Single(factory.Services.GetRequiredService<TimelineLog>().ReadAll(held7),
            entry => entry.Kind == TimelineEventKinds.QuotaAdmissionDecision);
        Assert.Equal("remote-claim", decision.Details!["source"]);
        Assert.Equal("claude-parallel-cap", decision.Details["reasonCode"]);

        // A chat turn on Claude has its own brake and never waits here.
        var chat = factory.Services.GetRequiredService<RemoteChatWorkBroker>();
        _ = chat.EnqueueTurnAsync(new RemoteChatWorkRoute(RunnerId, "PROJ-001", ProjectName, Repository, "main"),
            "hello", ModelIds.ClaudeSonnet5, null, CancellationToken.None, CliTypes.Claude);
        var turn = await http.PostAsJsonAsync("/api/runner/project-chat/claim",
            new RemoteChatWorkClaimRequest(RunnerId, ProjectName, "host", "coding-1"));
        turn.EnsureSuccessStatusCode();
        Assert.Equal(CliTypes.Claude, (await turn.Content.ReadFromJsonAsync<RemoteChatWorkClaimResponse>())!.Work?.CliType);

        Release(leases, first);
        var seventh = await client.ClaimAsync(Request("seven"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, seventh.Status);
        Assert.Equal(CliTypes.Claude, seventh.RunSpec?.CliType);
        Assert.True(Directory.Exists(CardFolder(TaskStates.Progress, "cap-seven")));
    }

    [Fact]
    public async Task Review_claim_holds_a_claude_review_and_hands_out_the_codex_review_behind_it()
    {
        SeedTask(TaskStates.AutoReview, "CAP-R1", CliTypes.Claude, ModelIds.ClaudeSonnet5, 1);
        SeedTask(TaskStates.AutoReview, "CAP-R2", CliTypes.Codex, ModelIds.Gpt6Sol, 2);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        await AdvertiseReviewerAsync(factory, http);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        var claudeReview = CreateReview(authority, "CAP-R1", CliTypes.Claude, ModelIds.ClaudeSonnet5, 'a');
        _clock.Advance(TimeSpan.FromSeconds(1));
        CreateReview(authority, "CAP-R2", CliTypes.Codex, ModelIds.Gpt6Sol, 'b');
        var held = TakeSix(leases);

        var codex = await ClaimReviewAsync(http);
        var refused = await ClaimReviewAsync(http);

        Assert.Equal("claimed", codex.Status);
        Assert.Equal("CAP-R2", codex.Attempt!.TaskId);
        Assert.Equal("empty", refused.Status);
        var waiting = authority.GetReview(claudeReview)!;
        Assert.Equal(AttemptLifecycleState.Pending, waiting.State);
        Assert.Null(waiting.Lease);
        var decision = Assert.Single(
            factory.Services.GetRequiredService<TimelineLog>().ReadAll(CardFolder(TaskStates.AutoReview, "CAP-R1")),
            entry => entry.Kind == TimelineEventKinds.QuotaAdmissionDecision);
        Assert.Equal("review-claim", decision.Details!["source"]);
        Assert.Equal("claude-parallel-cap", decision.Details["reasonCode"]);

        _clock.Advance(TimeSpan.FromMinutes(1));
        refused = await ClaimReviewAsync(http);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.ClaudeParallelCap, refused.Reason);

        Release(leases, held);
        _clock.Advance(TimeSpan.FromMinutes(1));
        var admitted = await ClaimReviewAsync(http);
        Assert.Equal("claimed", admitted.Status);
        Assert.Equal("CAP-R1", admitted.Attempt!.TaskId);
        // The admitted review took the freed place.
        Assert.False(leases.HasClaudeRoom(Claude));
    }

    [Fact]
    public void A_capped_card_shows_a_capacity_wait_and_no_runner_refusal()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var card = new TaskInfo
        {
            Id = "cap", State = TaskStates.Ready, ProjectName = ProjectName, EnteredLaneAt = now,
            RemoteDispatchRejection = new RemoteDispatchRejection
            {
                Code = ClaudeParallelCap.Code, Reason = ClaudeParallelCap.Reason(6), RunnerId = RunnerId,
                RunnerName = RunnerId, RejectedAtUtc = now,
            },
        };
        var hold = PickupHoldPolicy.Evaluate(new PickupHoldFacts
        {
            Task = card, NowUtc = now, Rejection = card.RemoteDispatchRejection,
        });

        Assert.Equal(PickupHoldMechanisms.ClaudeParallelCap, hold!.Mechanism);
        Assert.StartsWith("Waiting for a free Claude slot", hold.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("refused", hold.Reason, StringComparison.Ordinal);
        Assert.Equal(hold.Reason, CardWaitingReason.Select(card with { PickupHold = hold }));
        Assert.Contains("claude-parallel-cap", hold.Reason, StringComparison.Ordinal);
        Assert.Equal(PickupHoldResolutionKinds.RetryDispatch, Assert.Single(hold.Resolutions).Kind);
    }

    // ── Helpers ──

    /// <summary>Five heavy Claude leases on one runner, one on the other; returns the first.</summary>
    private static RunLeaseResponse TakeSix(RunLeaseService leases)
    {
        var first = Acquire(leases, "CAP-1", OtherRunnerId, Claude);
        Assert.True(first.Granted);
        for (var index = 2; index <= 5; index++)
            Assert.True(Acquire(leases, $"CAP-{index}", OtherRunnerId, Claude).Granted);
        Assert.True(Acquire(leases, "CAP-6", RunnerId, Claude).Granted);
        return first;
    }

    private static RunLeaseResponse Acquire(RunLeaseService leases, string taskKey, string runner, ProviderLeaseUse use)
        => leases.TryAcquire(new RunLeaseAcquireRequest(taskKey, runner, runner, runner + "-host", 1, "remote",
            600, IdempotencyKey: "acquire-" + taskKey), null, use);

    private static void Release(RunLeaseService leases, RunLeaseResponse held)
    {
        var lease = held.Lease!;
        Assert.Equal("Released", leases.Release(new RunLeaseReleaseRequest(lease.TaskKey, lease.LeaseId,
            lease.FencingToken, lease.RunnerId, lease.AttemptId, lease.AuthorityEpoch, "release-" + lease.LeaseId)).Outcome);
    }

    private AttemptAuthorityService NewAuthority(ModelSelectionPolicyStore? policy = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace,
        }).Build();
        return new AttemptAuthorityService(config, NullLogger<AttemptAuthorityService>.Instance,
            () => _clock.GetUtcNow().UtcDateTime, policy: policy);
    }

    private static string CreateReview(AttemptAuthorityService authority, string taskKey, string cli, string model, char sha)
    {
        var resultSha = new string(sha, 40);
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(Repository)!;
        var run = authority.AcquireRun(taskKey, repositoryId, null, "coder", "coding-host", 60, "run-" + taskKey).RunAttempt!;
        Assert.True(authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle-" + taskKey),
            Outcome = "done",
            ResultSha = resultSha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(repositoryId, run.AttemptId, resultSha, resultSha,
                "refs/heads/main", null, new string('a', 64), RepositoryUrl: Repository),
        }).Accepted);
        string[] aspects = ["requirement-fit", "code-quality", "documentation-impact", "tests-and-evidence", "code-review-grade"];
        var plan = Contract.ReviewLibraryStepPolicy.Seal(new Contract.ReviewPlanDto(
            aspects.Select(aspect => new Contract.ReviewCommandDto(
                aspect == "code-review-grade" ? "post-code-review-grade" : "aspect-" + aspect, aspect, cli, [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect, CliType: cli, Model: model,
                ThinkingLevel: "medium")).ToArray(),
            aspects, LibraryVersion: 1), resultSha);
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(taskKey, repositoryId, resultSha,
            run.AttemptId, "requirements", "policy", [], "review-" + taskKey, RepositoryUrl: Repository,
            ResultRef: "refs/heads/main", Plan: plan));
        Assert.True(created.Accepted, created.Message);
        return created.ReviewAttempt!.AttemptId;
    }

    private static async Task<Contract.ReviewClaimResponse> ClaimReviewAsync(HttpClient http)
    {
        var response = await http.PostAsJsonAsync($"/api/v1/runners/{ReviewRunnerId}/review-claims",
            new Contract.ReviewClaimRequest(ReviewRunnerId, "review-1", 120, 1));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
    }

    private static Task AdvertiseReviewerAsync(WebApplicationFactory<Program> factory, HttpClient http)
        => AdvertiseAsync(factory, http, ReviewRunnerId, "review-host", "review-1",
            Contract.ReviewCapabilities.ReviewExecutor, Contract.ReviewCapabilities.BaselineComparison,
            Contract.ReviewCapabilities.DependencyPreparation, Contract.ReviewCapabilities.GitMaterialization,
            Contract.ReviewCapabilities.SemanticReview, Contract.ReviewCapabilities.LibraryStepV1,
            Contract.ReviewCapabilities.ToolStepDependencies, Contract.ReviewCapabilities.CodexCheckoutRead);

    private static async Task AdvertiseAsync(WebApplicationFactory<Program> factory, HttpClient http,
        string runnerId, string host, string instance, params string[] role)
    {
        string[] keys =
        [
            .. role, Contract.CapabilityProtocol.GitFetch, Contract.CapabilityProtocol.GitPush,
            Contract.CapabilityProtocol.RepositoryAccess, Contract.CapabilityProtocol.Disk,
            Contract.CapabilityProtocol.TaskServerConnectivity,
            Contract.CapabilityProtocol.CliExecution(CliTypes.Claude), Contract.CapabilityProtocol.CliExecution(CliTypes.Codex),
            Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Claude),
            Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Codex),
            Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Claude, ModelIds.ClaudeSonnet5),
            Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Codex, ModelIds.Gpt6Sol),
            Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Codex, ModelIds.Gpt62Sol),
        ];
        (await http.PutAsJsonAsync($"/api/v1/runners/{runnerId}", new Contract.RegisterRunnerRequest(
            runnerId == RunnerId ? ProjectName : runnerId, host, instance, "1.0.0",
            Contract.TaskServerProtocol.Current, keys))).EnsureSuccessStatusCode();
        var observedAt = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        (await http.PutAsJsonAsync($"/api/v1/runners/{runnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(runnerId, instance, Contract.CapabilityProtocol.CurrentSchemaVersion,
                observedAt, 180, observedAt.Ticks,
                [.. keys.Select(key => new Contract.AdvertisedCapabilityDto(key, "test", "ready"))])))
            .EnsureSuccessStatusCode();
    }

    private string CardFolder(string state, string id) => Path.Combine(_watchPath, state, id);

    private void SeedTask(string state, string id, string cliType, string model, int order)
    {
        var folder = CardFolder(state, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            id, title = id, state, order, agent = cliType, kind = TaskKinds.Task, cliType, model, thinkingLevel = "medium",
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Do the configured thing.");
        File.WriteAllText(Path.Combine(folder, "status.md"), "Result: pending.");
    }

    private WebApplicationFactory<Program> BuildFactory() => new TestHostFactory().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Test");
        builder.WithoutAutomaticCheckout();
        builder.ConfigureTestServices(services =>
        {
            TestHostFactory.RemoveBackgroundHostedServices(services);
            services.AddSingleton(sp => new AttemptAuthorityService(sp.GetRequiredService<IConfiguration>(),
                NullLogger<AttemptAuthorityService>.Instance, () => _clock.GetUtcNow().UtcDateTime,
                policy: sp.GetRequiredService<ModelSelectionPolicyStore>()));
        });
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace,
            [AgentStudio.Cli.DemoQuotaSnapshots.ModeKey] = AgentStudio.Cli.DemoQuotaSnapshots.EmptyFixtureMode,
            ["WatchPaths:0:Name"] = ProjectName,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = _watchPath,
            ["WatchPaths:0:RepositoryPath"] = _watchPath,
            ["ReviewDecisionOrchestrator:Enabled"] = "false",
        }));
    });
}
