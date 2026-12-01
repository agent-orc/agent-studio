using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

public sealed class HostPlacementTests
{
    private static readonly DateTime Queued = new(2026, 10, 27, 8, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("coding", "linux", "x64", "container", "sha256:a", "codex", "project", true)]
    [InlineData("review", "linux", "x64", "container", "sha256:a", "codex", "project", false)]
    [InlineData("coding", "windows", "x64", "container", "sha256:a", "codex", "project", false)]
    [InlineData("coding", "linux", "arm64", "container", "sha256:a", "codex", "project", false)]
    [InlineData("coding", "linux", "x64", "process", "sha256:a", "codex", "project", false)]
    [InlineData("coding", "linux", "x64", "container", "sha256:b", "codex", "project", false)]
    [InlineData("coding", "linux", "x64", "container", "sha256:a", "claude", "project", false)]
    [InlineData("coding", "linux", "x64", "container", "sha256:a", "codex", "elsewhere", false)]
    public void Hard_requirements_are_exact(
        string role, string os, string architecture, string executor, string toolchain,
        string provider, string repository, bool eligible)
    {
        var host = Advert("host", "runner", role, os, architecture, executor,
            toolchain, provider, repository);
        var decision = HostPlacementPolicy.Decide(host, "coding", "project",
            ["os:linux", "arch:x64", "executor:container", "toolchain:sha256:a",
             "provider-auth:codex", "repository:project"], Queued, true, true);
        Assert.Equal(eligible, decision.Eligible);
        if (!eligible) Assert.NotEmpty(decision.Rejected);
    }

    [Fact]
    public void Warm_mirror_is_a_bounded_preference_and_queue_age_releases_cold_host()
    {
        var cold = Advert("cold", "runner", "coding", "linux", "x64", "container",
            "sha256:a", "codex", "project");
        var eligible = HostPlacementPolicy.Decide(cold, "coding", "project", [], Queued, true, true);
        Assert.True(HostPlacementPolicy.CanPreferWarmPeer(eligible, false,
            Queued, Queued.AddSeconds(29), TimeSpan.FromSeconds(30)));
        Assert.False(HostPlacementPolicy.CanPreferWarmPeer(eligible, false,
            Queued, Queued.AddSeconds(30), TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task Shadow_receipt_preserves_existing_claim_and_records_difference()
    {
        using var temp = new TempDirectory();
        var store = Store(temp.Path, "shadow");
        await store.InitializeAsync();
        var project = await ReadyProjectAsync(store);
        await RegisterAsync(store);
        var claim = await store.ClaimAsync(Acknowledged(), "runner", default);
        Assert.Equal("claimed", claim.Status);
        var receipt = Assert.Single(await store.ListPlacementShadowReceiptsAsync(null, 10, default));
        Assert.Equal("claimed", receipt.ActualStatus);
        Assert.Equal("rejected", receipt.ShadowStatus);
        Assert.Contains("host-advertisement-missing", receipt.RejectedReasons);
        Assert.Equal(project.ProjectId, claim.Task!.ProjectId);
        Assert.Equal(claim.Lease!.LeaseId, receipt.LeaseId);
        Assert.Equal(claim.Lease.Fence, receipt.Fence);
        Assert.Equal(claim.Lease.Fence, receipt.AuthorityEpoch);
    }

    [Theory]
    [InlineData("shadow", false)]
    [InlineData("canary", true)]
    public async Task Old_card_gets_a_new_ready_window_and_keeps_its_original_age_through_edits(string mode, bool canary)
    {
        using var temp = new TempDirectory();
        var (store, clock, project, _) = await CohortAsync(temp.Path, mode);
        var task = await store.CreateTaskAsync(project.ProjectId, new("Old card", "Work", "1-backlog"), "test", default);
        clock.Advance(TimeSpan.FromMinutes(3));
        await AdvertiseAsync(store, "cold", "cold-runner", project.ProjectId, expected: 1);
        await AdvertiseAsync(store, "warm", "warm-runner", project.ProjectId, warm: true, expected: 1);
        await ObserveAccountAsync(store, "cold");
        await ObserveAccountAsync(store, "warm");
        var enteredReady = clock.GetUtcNow().UtcDateTime;
        var ready = (await store.UpdateTaskAsync(project.ProjectId, task.TaskId,
            new(null, null, "2-ready", task.Version), "test", default))!;
        await ReportAsync(store, clock, "warm", 1);

        var early = await store.ClaimAsync(Claim("cold"), "cold-runner", default);
        Assert.Equal(canary ? "empty" : "claimed", early.Status);
        var earlyReceipt = Assert.Single(await store.ListPlacementShadowReceiptsAsync(task.TaskId, 10, default));
        Assert.Equal("warm-preference", earlyReceipt.ShadowStatus);
        Assert.Equal("eligible", earlyReceipt.CodingEvaluation?.WarmPeerReason);
        Assert.Equal(enteredReady, earlyReceipt.CodingEvaluation?.EnteredReadyAt);
        Assert.Equal(canary, earlyReceipt.CodingEvaluation?.CanaryEnforced);
        if (!canary) return;
        Assert.Equal("warm-repository-preference", early.PlacementReason);
        Assert.Null(earlyReceipt.Fence);

        clock.Advance(TimeSpan.FromSeconds(29));
        await store.UpdateTaskAsync(project.ProjectId, task.TaskId, new("Edited while ready", null, null, ready.Version),
            "test", default);
        await ReportAsync(store, clock, "warm", 2);
        Assert.Equal("empty", (await store.ClaimAsync(Claim("cold"), "cold-runner", default)).Status);
        clock.Advance(TimeSpan.FromSeconds(1));
        var aged = await store.ClaimAsync(Claim("cold"), "cold-runner", default);
        Assert.Equal("claimed", aged.Status);
        Assert.Equal("warm-window-inactive", aged.PlacementReason);
        var receipt = (await store.ListPlacementShadowReceiptsAsync(task.TaskId, 10, default))[0];
        Assert.Equal(enteredReady, receipt.CodingEvaluation?.EnteredReadyAt);
        Assert.Equal(aged.Lease!.Fence, receipt.Fence);
    }

    [Theory]
    [InlineData("zero-slots", "host-slots-unavailable")]
    [InlineData("stale-poll", "coding-poll-stale")]
    [InlineData("stale-advertisement", "host-advertisement-stale")]
    [InlineData("account-blocked", SelectionRules.AccountQuota)]
    [InlineData("cold-pin", "pinned-runner-mismatch")]
    public async Task Unavailable_warm_peer_does_not_delay_a_cold_claim(string condition, string peerReason)
    {
        using var temp = new TempDirectory();
        var (store, clock, project, routing) = await CohortAsync(temp.Path);
        if (condition == "stale-advertisement")
        {
            clock.Advance(HostPlacementPolicy.AdvertisementLifetime);
            await AdvertiseAsync(store, "cold", "cold-runner", project.ProjectId, expected: 1);
            await ObserveAccountAsync(store, "cold");
        }
        await ReportAsync(store, clock, "warm", 1, condition == "zero-slots" ? 0 : 1);
        if (condition == "stale-poll") clock.Advance(HostPlacementPolicy.CodingPollLifetime);
        if (condition == "account-blocked") routing.BlockWarm = true;
        if (condition == "cold-pin")
            await store.UpdateProjectPlacementAsync(project.ProjectId, new([], "cold-runner", 1, 1), "test", default);

        var task = await store.CreateTaskAsync(project.ProjectId, new("Card", "Work", "2-ready"), "test", default);
        var cold = await store.ClaimAsync(Claim("cold"), "cold-runner", default);
        Assert.Equal("claimed", cold.Status);
        Assert.Equal("warm-peer-unavailable", cold.PlacementReason);
        var receipt = Assert.Single(await store.ListPlacementShadowReceiptsAsync(task.TaskId, 10, default));
        Assert.Equal(peerReason, receipt.CodingEvaluation?.WarmPeerReason);
    }

    [Fact]
    public async Task Full_reservation_blocks_the_warm_peer_even_when_it_reports_a_free_slot()
    {
        using var temp = new TempDirectory();
        var (store, clock, project, _) = await CohortAsync(temp.Path);
        var other = await store.CreateProjectAsync(new(project.WorkspaceId, "Other", "OTHER"), "test", default);
        await store.CreateTaskAsync(other.ProjectId, new("Occupy warm", "Work", "2-ready"), "test", default);
        var occupied = await store.ClaimAsync(Claim("warm"), "warm-runner", default);
        Assert.Equal("claimed", occupied.Status);
        await ReportAsync(store, clock, "warm", 1);

        var task = await store.CreateTaskAsync(project.ProjectId, new("Card", "Work", "2-ready"), "test", default);
        var cold = await store.ClaimAsync(Claim("cold"), "cold-runner", default);
        Assert.Equal("claimed", cold.Status);
        var receipt = Assert.Single(await store.ListPlacementShadowReceiptsAsync(task.TaskId, 10, default));
        Assert.Equal(HostAdmissionReasons.SlotBudgetFull, receipt.CodingEvaluation?.WarmPeerReason);
    }

    [Fact]
    public async Task Host_permit_enforces_canary_then_replays_the_same_fence_without_reapplying_placement()
    {
        using var temp = new TempDirectory();
        var (store, clock, project, _) = await CohortAsync(temp.Path);
        var task = await store.CreateTaskAsync(project.ProjectId, new("Card", "Work", "2-ready"), "test", default);
        await ReportAsync(store, clock, "warm", 1);
        var coldReport = await ReportAsync(store, clock, "cold", 1);
        var permit = Assert.Single(coldReport.AvailableWork);
        var request = new WorkPermitAcceptRequest(HostOrchestratorContract.Current, "cold", "instance", "cold-runner",
            1, coldReport.PolicyVersion, "cold-once", RuntimeCapacityAppliedVersion: 1);
        var refused = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.AcceptWorkPermitAsync(permit.PermitId, request, "cold-runner", default));
        Assert.Equal("warm-repository-preference", refused.Code);
        clock.Advance(TimeSpan.FromSeconds(30));
        await ReportAsync(store, clock, "cold", 2);
        request = request with { ReportSequence = 2 };
        var accepted = await store.AcceptWorkPermitAsync(permit.PermitId, request, "cold-runner", default);
        var replay = await store.AcceptWorkPermitAsync(permit.PermitId, request, "cold-runner", default);
        Assert.Equal("accepted", accepted.Status);
        Assert.Equal("replayed", replay.Status);
        Assert.Equal(accepted.Lease, replay.Lease);
        Assert.Equal(1, accepted.Lease.Fence);
        var receipts = await store.ListPlacementShadowReceiptsAsync(task.TaskId, 10, default);
        Assert.Equal(new[] { "claimed", "empty" }, receipts.Select(receipt => receipt.ActualStatus));
        Assert.Equal(new[] { "eligible", "warm-preference" }, receipts.Select(receipt => receipt.ShadowStatus));

        await store.CreateTaskAsync(project.ProjectId, new("Next card", "Work", "2-ready"), "test", default);
        var blocked = await store.ClaimAsync(Claim("warm"), "warm-runner", default);
        Assert.Equal("project-concurrency-full", blocked.PlacementReason);
    }

    [Fact]
    public async Task Healthy_warm_host_can_accept_the_fence_during_the_preference_window()
    {
        using var temp = new TempDirectory();
        var (store, clock, project, _) = await CohortAsync(temp.Path);
        var task = await store.CreateTaskAsync(project.ProjectId, new("Card", "Work", "2-ready"), "test", default);
        var report = await ReportAsync(store, clock, "warm", 1);
        Assert.Equal("empty", (await store.ClaimAsync(Claim("cold"), "cold-runner", default)).Status);
        var permit = Assert.Single(report.AvailableWork);
        var request = new WorkPermitAcceptRequest(HostOrchestratorContract.Current, "warm", "instance", "warm-runner",
            1, report.PolicyVersion, "warm-once", RuntimeCapacityAppliedVersion: 1);
        var accepted = await store.AcceptWorkPermitAsync(permit.PermitId, request, "warm-runner", default);
        var receipt = (await store.ListPlacementShadowReceiptsAsync(task.TaskId, 10, default))[0];
        Assert.Equal("warm-repository", receipt.CodingEvaluation?.Reason);
        Assert.Equal((accepted.Lease.LeaseId, accepted.Lease.Fence), (receipt.LeaseId, receipt.Fence!.Value));
    }

    [Fact]
    public async Task Unknown_hard_requirement_is_rejected_without_writing_the_project_policy()
    {
        using var temp = new TempDirectory();
        var (store, _, project, _) = await CohortAsync(temp.Path);
        var rejected = await Assert.ThrowsAsync<ArgumentException>(() => store.UpdateProjectPlacementAsync(
            project.ProjectId, new(["unrecognized:required"], null, 1, 1), "test", default));
        Assert.Contains("Unsupported placement requirement", rejected.Message);
        Assert.Equal(1, (await store.GetProjectPlacementAsync(project.ProjectId, default))!.Version);
    }

    [Fact]
    public async Task Hundred_concurrent_claims_create_one_authority_holder()
    {
        using var temp = new TempDirectory();
        var store = Store(temp.Path, "shadow");
        await store.InitializeAsync();
        await ReadyProjectAsync(store);
        await RegisterAsync(store);
        var claims = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ =>
            store.ClaimAsync(Acknowledged(), "runner", default)));
        Assert.Single(claims, claim => claim.Status == "claimed");
        Assert.Single(await store.ListPlacementShadowReceiptsAsync(null, 100, default),
            receipt => receipt.ActualStatus == "claimed");
    }

    private static async Task<(TaskServerStore Store, ManualTimeProvider Clock, ProjectDto Project, CohortRouting Routing)>
        CohortAsync(string path, string mode = "canary")
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(Queued));
        var seed = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = path }), clock);
        await seed.InitializeAsync();
        var project = await ReadyProjectAsync(seed, count: 0);
        var routing = new CohortRouting(clock);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions
        {
            DataDirectory = path,
            DynamicPlacementMode = mode,
            DynamicPlacementCanaryHostIds = ["cold", "warm"],
            DynamicPlacementCanaryProjectId = project.ProjectId,
        }), clock, new ApplicationResultFinalizationSummaryGenerator(), null, null, modelRouteAdmission: routing);
        await store.InitializeAsync();
        await store.UpdateProjectPlacementAsync(project.ProjectId, new([], null, 1, 0), "test", default);
        var owner = await StudioFactorTestHelper.RegisterOwnerAsync(store, Queued);
        foreach (var host in new[] { "cold", "warm" })
        {
            var runner = host + "-runner";
            await store.EnrolHostAsync(host, new("linux", [new(HostRoles.Coding, runner)],
                new(1, 1, 0), 0), "fixture-owner", default, await owner.VerifyAsync(store, clock));
            await RegisterAsync(store, host, runner);
            await ObserveAccountAsync(store, host);
            await AdvertiseAsync(store, host, runner, project.ProjectId, warm: host == "warm");
        }
        return (store, clock, project, routing);
    }

    private static Task ObserveAccountAsync(TaskServerStore store, string host)
    {
        var account = ProviderAccountDigest.Create("claude", "fixture-" + host);
        return store.ObserveProviderAccountAsync(host + "-runner",
            new("instance", "claude", account, new(account, "native-cli-store:100")), default);
    }

    private sealed class CohortRouting(TimeProvider clock) : IModelRouteAdmission
    {
        public bool BlockWarm { get; set; }
        public Task<SelectionResult> SelectAsync(ModelRouteAdmissionRequest request, CancellationToken ct)
        {
            var binding = request.Request.AccountBindings?.SingleOrDefault();
            var blocked = binding is null || (BlockWarm && binding.SubscriptionKey ==
                ProviderAccountDigest.Create("claude", "fixture-warm"));
            var route = new SelectionRoute("claude", null, null);
            var now = clock.GetUtcNow().UtcDateTime;
            return Task.FromResult(new SelectionResult
            {
                Outcome = blocked ? SelectionOutcome.Wait : SelectionOutcome.Primary,
                Rule = blocked ? SelectionRules.AccountQuota : SelectionRules.Pin,
                Reason = blocked ? "Fixture account blocked" : "Fixture account admitted",
                Route = route,
                Primary = route,
                AccountQuota = binding is null ? null : new(binding, now, now.AddMinutes(1)),
            });
        }
    }

    private static ClaimRequest Claim(string host)
        => new(host + "-runner", "instance", EffectiveMaxParallelism: 2, RuntimeCapacityAppliedVersion: 1);

    [Fact]
    public async Task Runner_clock_ahead_of_server_keeps_fresh_cohort_capacity_admissible()
    {
        using var temp = new TempDirectory();
        var (store, clock, project, _) = await CohortAsync(temp.Path);
        await store.CreateTaskAsync(project.ProjectId, new("Card", "Work", "2-ready"), "test", default);
        var report = await ReportAsync(store, clock, "warm", 1, skew: TimeSpan.FromMinutes(2));
        var permit = Assert.Single(report.AvailableWork);
        var request = new WorkPermitAcceptRequest(HostOrchestratorContract.Current, "warm", "instance", "warm-runner",
            1, report.PolicyVersion, "warm-skew", RuntimeCapacityAppliedVersion: 1);
        var accepted = await store.AcceptWorkPermitAsync(permit.PermitId, request, "warm-runner", default);
        Assert.Equal("accepted", accepted.Status);
    }

    private static Task<HostReportResponse> ReportAsync(TaskServerStore store, ManualTimeProvider clock,
        string host, long sequence, int slots = 1, TimeSpan skew = default)
        => store.AcceptHostReportAsync(host + "-runner",
            new(HostOrchestratorContract.Current, host, "instance", sequence, clock.GetUtcNow().UtcDateTime + skew,
                new(2, slots, 0, 0, slots), [], [], [], [], CodingPlacement: new([], 1, false)), host + "-runner", default);

    [Fact]
    public async Task Registered_repository_requires_runner_probe_before_host_advertisement()
    {
        using var temp = new TempDirectory();
        var store = Store(temp.Path, "shadow");
        await store.InitializeAsync();
        var project = await ReadyProjectAsync(store);
        await RegisterAsync(store);
        const string origin = "https://github.com/example/repository.git";
        await store.RegisterProjectRepositoryAsync(
            new RegisterProjectRepositoryRequest(project.ProjectId, project.WorkspaceId,
                project.Name, project.TaskKeyPrefix, origin, "develop"), "operator", default);
        var refused = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            AdvertiseAsync(store, "host", "runner", project.ProjectId));
        Assert.Equal("repository-proof-required", refused.Code);
        await store.RecordProjectRepositoryProbeAsync(project.ProjectId, "runner",
            new ProjectRepositoryProbeRequest(origin, origin, true, true, false), default);
        var admitted = await store.UpsertHostPlacementAsync("host",
            new UpsertHostPlacementRequest("runner", "instance", ["coding"], "linux",
                "x64", ["container"], [], [], [project.ProjectId], [], 0),
            "runner", default);
        Assert.Equal(1, admitted.Version);
        var persisted = (await store.GetHostPlacementAsync("host", default))!;
        Assert.Equal(admitted.Version, persisted.Version);
        Assert.Equal(admitted.RepositoryIds, persisted.RepositoryIds);
    }

    private static HostPlacementAdvertisement Advert(string host, string runner, string role,
        string os, string arch, string executor, string toolchain, string provider, string repo)
        => new(host, runner, "instance", [role], os, arch, [executor], [toolchain],
            [provider], [repo], [], 1, Queued);

    private static TaskServerStore Store(string path, string mode)
        => new(Options.Create(new TaskServerOptions
            { DataDirectory = path, DynamicPlacementMode = mode }),
            new ManualTimeProvider(new DateTimeOffset(Queued)));

    private static async Task<ProjectDto> ReadyProjectAsync(TaskServerStore store, int count = 1)
    {
        var workspace = await store.CreateWorkspaceAsync(
            new CreateWorkspaceRequest("Workspace"), "test", default);
        var project = await store.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Project", "PROJ"), "test", default);
        for (var i = 0; i < count; i++)
            await store.CreateTaskAsync(project.ProjectId,
                new CreateTaskRequest($"Task {i}", "work", "2-ready"), "test", default);
        return project;
    }

    private static Task RegisterAsync(TaskServerStore store, string host = "host", string runner = "runner")
        => store.RegisterRunnerAsync(runner,
            new RegisterRunnerRequest(runner, host, "instance", "1.0",
                TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor],
                HostOrchestratorContract.MinimumSupported, HostOrchestratorContract.MaximumSupported,
                BootstrapMaxParallelism: 2), runner, default);

    private static Task AdvertiseAsync(TaskServerStore store, string host, string runner,
        string projectId, bool warm = false, long expected = 0)
        => store.UpsertHostPlacementAsync(host, new UpsertHostPlacementRequest(
            runner, "instance", ["coding"], "linux", "x64", ["container"],
            ["sha256:a"], ["codex"], [projectId], warm ? [projectId] : [], expected),
            runner, default);

    private static ClaimRequest Acknowledged()
        => new("runner", "instance", EffectiveMaxParallelism: 2,
            RuntimeCapacityAppliedVersion: 1);
}
