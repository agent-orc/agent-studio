using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class TaskServerStoreTests
{
    [Fact]
    public async Task Claim_forwards_pending_and_expired_host_evidence_from_the_same_registration()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var routing = new ClaimRoutingAuthority(true);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock,
            new ApplicationResultFinalizationSummaryGenerator(), null, null, modelRouteAdmission: routing);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId, new("codex", 0), "test", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId, new(CodexRoutingPolicy.StandardModel, 1), "test", default);
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, clock.GetUtcNow().UtcDateTime);
        var request = new ClaimRequest("runner-a", "instance-a");
        var first = await store.ClaimAsync(request, "test", default);
        Assert.Null(first.Lease);
        Assert.Equal(ModelAcceptanceAdmission.Pending,
            routing.Requests.Last().Admission("codex", CodexRoutingPolicy.StandardModel));
        clock.Advance(TimeSpan.FromMinutes(9));
        await store.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = await store.ClaimAsync(request, "test", default);
        Assert.Null(second.Lease);
        Assert.Equal(ModelAcceptanceAdmission.Refused,
            routing.Requests.Last().Admission("codex", CodexRoutingPolicy.StandardModel));
    }

    [Fact]
    public async Task Claims_forward_only_current_role_bindings_and_surface_a_typed_wait_before_the_fence()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var routing = new AccountRoutingAuthority(clock);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock,
            new ApplicationResultFinalizationSummaryGenerator(), null, null, modelRouteAdmission: routing);
        await store.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(store);
        await store.SetTaskCliTypeAsync(project.ProjectId, task.TaskId, new("claude", 0), "test", default);
        await store.SetTaskModelAsync(project.ProjectId, task.TaskId, new("claude-sonnet-5", 1), "test", default);
        const string runner = "runner-a";
        const string instance = "instance-a";
        await store.RegisterRunnerAsync(runner, Runner(instance), "test", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, clock.GetUtcNow().UtcDateTime);

        var digest = ProviderAccountDigest.Create("claude", "fixture-account");
        var observation = new HostQuotaClaimRequest(instance, "claude", digest, new(digest, "native-cli-store:100"));
        await store.ObserveProviderAccountAsync(runner, observation, default);
        var revision = Assert.Single(await store.ListProviderAccountBindingsAsync(default)).Revision;
        clock.Advance(TimeSpan.FromMinutes(2));
        await store.ObserveProviderAccountAsync(runner, observation, default);
        Assert.Equal(revision, Assert.Single(await store.ListProviderAccountBindingsAsync(default)).Revision);
        clock.Advance(TimeSpan.FromMinutes(3));
        await store.RegisterRunnerAsync(runner, Runner(instance), "test", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(store, clock.GetUtcNow().UtcDateTime, generation: 2);

        var request = new ClaimRequest(runner, instance);
        var wait = await store.ClaimAsync(request, runner, default);
        Assert.Equal("empty", wait.Status);
        Assert.Null(wait.Lease);
        Assert.Equal(SelectionRules.AccountQuota, wait.PlacementReason);
        Assert.Equal(SelectionOutcome.Wait, wait.ModelSelection?.Outcome);
        Assert.Empty(routing.LastRequest!.AccountBindings!);

        await store.ObserveProviderAccountAsync(runner, observation, default);
        var claimed = await store.ClaimAsync(request, runner, default);
        Assert.Equal("claimed", claimed.Status);
        Assert.Equal(1, claimed.Lease?.Fence);
        var binding = Assert.Single(routing.LastRequest!.AccountBindings!);
        Assert.Equal(digest, binding.SubscriptionKey);
        Assert.Equal(revision, binding.Revision);
        Assert.Equal(binding, claimed.ModelSelection?.AccountQuota?.Binding);
    }

    private sealed class AccountRoutingAuthority(TimeProvider clock) : IModelRouteAdmission
    {
        public SelectionRequest? LastRequest { get; private set; }

        public Task<SelectionResult> SelectAsync(ModelRouteAdmissionRequest request, CancellationToken ct)
        {
            LastRequest = request.Request;
            var pins = request.Request.Pins;
            var route = new SelectionRoute(pins.CliType!, pins.Model, pins.ThinkingLevel);
            var binding = request.Request.AccountBindings?.SingleOrDefault();
            var now = clock.GetUtcNow().UtcDateTime;
            return Task.FromResult(new SelectionResult
            {
                Outcome = binding is null ? SelectionOutcome.Wait : SelectionOutcome.Primary,
                Rule = binding is null ? SelectionRules.AccountQuota : SelectionRules.Pin,
                Reason = "Fixture routing result.",
                Primary = route, Route = route,
                AccountQuota = binding is null ? null : new(binding, now, now.AddMinutes(10)),
            });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Model_routing_selects_the_claim_route_or_waits_without_a_lease(bool bothExhausted)
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var seed = Store(temp.Path, clock);
        await seed.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(seed);
        await seed.SetTaskCliTypeAsync(project.ProjectId, task.TaskId, new("claude", 0), "test", default);
        await seed.SetTaskModelAsync(project.ProjectId, task.TaskId, new("claude-sonnet-5", 1), "test", default);
        await seed.SetTaskThinkingLevelAsync(project.ProjectId, task.TaskId, new("high", 2), "test", default);
        await seed.RegisterRunnerAsync("runner-a", Runner("instance-a"), "test", default);
        await ModelAcceptanceTestSupport.AcceptRoutedModelsAsync(seed, clock.GetUtcNow().UtcDateTime);
        var routing = new ClaimRoutingAuthority(bothExhausted);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock,
            new ApplicationResultFinalizationSummaryGenerator(), null, null, modelRouteAdmission: routing);
        await store.InitializeAsync();
        var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "runner-a", default);
        Assert.NotEmpty(routing.Requests);
        if (bothExhausted)
        {
            Assert.Equal("empty", claim.Status);
            Assert.Null(claim.Lease);
            Assert.Contains("all providers", claim.Message);
        }
        else
        {
            Assert.Equal("claimed", claim.Status);
            Assert.Equal("codex", claim.ModelSelection?.Route.CliType);
            Assert.Equal("gpt-6-sol", claim.ModelSelection?.Route.Model);
            Assert.Equal("medium", claim.ModelSelection?.Route.ThinkingLevel);
        }
    }

    private sealed class ClaimRoutingAuthority(bool bothExhausted) : IModelRouteAdmission
    {
        public List<ModelRouteAdmissionRequest> Requests { get; } = [];
        public Task<SelectionResult> SelectAsync(ModelRouteAdmissionRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            var primary = new SelectionRoute(request.Request.Pins.CliType!, request.Request.Pins.Model, request.Request.Pins.ThinkingLevel);
            return Task.FromResult(new SelectionResult { Outcome = bothExhausted ? SelectionOutcome.Wait : SelectionOutcome.Fallback,
                Primary = primary, Route = bothExhausted ? primary : new("codex", "gpt-6-sol", "medium"),
                Rule = SelectionRules.QuotaCap, Reason = bothExhausted ? "all providers exhausted" : "fixture quota exhausted" });
        }
    }
}
