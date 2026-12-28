using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

public sealed class OneShotJobStoreTests
{
    [Fact]
    public async Task Claim_route_returns_no_content_for_idle_queue_and_json_for_work()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(temp.Path, clock);
        await RegisterAsync(store, clock);
        var request = new OneShotJobClaimRequest("runner-a", "instance-a");

        var idle = new DefaultHttpContext();
        using var services = new ServiceCollection().AddLogging().AddRouting().BuildServiceProvider();
        idle.RequestServices = services;
        idle.Response.Body = new MemoryStream();
        await (await TaskServerEndpoints.InvokeOneShotClaimAsync(
            () => store.ClaimOneShotJobAsync(request, default))).ExecuteAsync(idle);
        Assert.Equal(StatusCodes.Status204NoContent, idle.Response.StatusCode);
        Assert.Equal(0, idle.Response.Body.Length);

        await store.CreateOneShotJobAsync(Request(), default);
        var claimed = new DefaultHttpContext();
        claimed.RequestServices = services;
        claimed.Response.Body = new MemoryStream();
        await (await TaskServerEndpoints.InvokeOneShotClaimAsync(
            () => store.ClaimOneShotJobAsync(request, default))).ExecuteAsync(claimed);
        Assert.Equal(StatusCodes.Status200OK, claimed.Response.StatusCode);
        Assert.Contains("jobId", System.Text.Encoding.UTF8.GetString(
            ((MemoryStream)claimed.Response.Body).ToArray()));
    }

    private static readonly DateTimeOffset Start = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private static OneShotJobRequest Request(string model = "gpt-6-sol")
        => new("codex", model, "Summarize this result.", "medium", 30, 100);

    [Fact]
    public async Task Waits_until_a_matching_fresh_accepted_host_exists()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(temp.Path, clock);
        var waiting = await store.CreateOneShotJobAsync(Request(), default);
        Assert.Equal("waiting", waiting.Status);
        Assert.Equal("waiting for a host with model-acceptance:codex:gpt-6-sol", waiting.Error);

        var advertised = await RegisterAsync(store, clock);
        Assert.Contains(advertised.ConfiguredModelRoutes ?? [], route =>
            route.CliType == "codex" && route.Model == "gpt-6-sol");
        var queued = await store.CreateOneShotJobAsync(Request(), default);
        Assert.Equal("pending", queued.Status);
        Assert.Null(await store.ClaimOneShotJobAsync(new("runner-a", null!), default));
        Assert.Null(await store.ClaimOneShotJobAsync(new("runner-a", ""), default));
        Assert.Null(await store.ClaimOneShotJobAsync(new("runner-a", "wrong-instance"), default));
        Assert.Equal("waiting", (await store.CreateOneShotJobAsync(Request("gpt-6-luna"), default)).Status);
        var claimed = await store.ClaimOneShotJobAsync(new("runner-a", "instance-a"), default);
        Assert.NotNull(claimed);
        Assert.Equal("gpt-6-sol", claimed.Request.Model);
        Assert.False(await store.CompleteOneShotJobAsync(
            new("runner-a", "instance-a", claimed.JobId, "wrong-token", true, "done", null, null), default));
        Assert.True(await store.CompleteOneShotJobAsync(
            new("runner-a", "instance-a", claimed.JobId, claimed.ClaimToken, true, "done", null,
                new(1, 2, 0, 0, "gpt-6-sol")), default));
        var finished = await store.GetOneShotJobAsync(queued.JobId, default);
        Assert.Equal("completed", finished?.Status);
        Assert.Equal("done", finished?.Text);
        Assert.Equal(2, finished?.Usage?.OutputTokens);
    }

    [Fact]
    public async Task Invalid_sign_in_leaves_work_for_another_runner_until_sign_in_recovers()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(temp.Path, clock);
        await RegisterAsync(store, clock, Auth("codex", "unavailable"));
        await store.RegisterRunnerAsync("runner-b", new RegisterRunnerRequest("runner", "host-b",
            "instance-b", "1.0.0", TaskServerProtocol.Current,
            [ReviewCapabilities.CodingExecutor]), "test", default);
        await AdvertiseAsync(store, clock, "instance-b", "runner-b", Auth("codex"));
        var first = await store.CreateOneShotJobAsync(Request(), default);
        var claim = new OneShotJobClaimRequest("runner-a", "instance-a");

        Assert.Null(await store.ClaimOneShotJobAsync(claim, default));
        Assert.Equal("pending", (await store.GetOneShotJobAsync(first.JobId, default))?.Status);
        Assert.Equal(first.JobId, (await store.ClaimOneShotJobAsync(new("runner-b", "instance-b"), default))?.JobId);

        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", CapabilityProtocol.CurrentSchemaVersion,
            clock.GetUtcNow().UtcDateTime, 300, 2, [Auth("codex")]), "test", default);
        var second = await store.CreateOneShotJobAsync(Request(), default);
        Assert.Equal(second.JobId, (await store.ClaimOneShotJobAsync(claim, default))?.JobId);
    }

    [Fact]
    public async Task Runner_without_auth_capabilities_can_claim()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(temp.Path, clock);
        await RegisterAsync(store, clock);
        var job = await store.CreateOneShotJobAsync(Request(), default);

        Assert.Equal(job.JobId, (await store.ClaimOneShotJobAsync(new("runner-a", "instance-a"), default))?.JobId);
    }

    [Fact]
    public async Task Invalid_Claude_sign_in_allows_Codex_only_with_its_own_ready_sign_in()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(temp.Path, clock);
        await RegisterAsync(store, clock, Auth("claude", "unavailable"));
        var claim = new OneShotJobClaimRequest("runner-a", "instance-a");
        var claude = Request("claude-sonnet-4-6") with { Cli = "claude" };
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", CapabilityProtocol.CurrentSchemaVersion,
            clock.GetUtcNow().UtcDateTime, 300, 2,
            [new AdvertisedCapabilityDto(CapabilityProtocol.ModelAcceptance("claude", claude.Model),
                "model-acceptance", "ready", CredentialGeneration: "login-1",
                CredentialObservedAt: clock.GetUtcNow().UtcDateTime, ProbeSequence: 2)]), "test", default);
        var blocked = await store.CreateOneShotJobAsync(claude, default);
        Assert.Equal("pending", blocked.Status);
        clock.Advance(TimeSpan.FromSeconds(1));
        var job = await store.CreateOneShotJobAsync(Request(), default);

        Assert.Null(await store.ClaimOneShotJobAsync(claim, default));
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", CapabilityProtocol.CurrentSchemaVersion,
            clock.GetUtcNow().UtcDateTime, 300, 3, [Auth("claude", "unavailable"), Auth("codex")]), "test", default);
        Assert.Equal(job.JobId, (await store.ClaimOneShotJobAsync(claim, default))?.JobId);
        Assert.Equal("pending", (await store.GetOneShotJobAsync(blocked.JobId, default))?.Status);
    }

    [Fact]
    public async Task Expired_sign_in_blocks_claim_until_the_job_times_out()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(temp.Path, clock);
        await RegisterAsync(store, clock);
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "runner-a", "instance-a", CapabilityProtocol.CurrentSchemaVersion,
            clock.GetUtcNow().UtcDateTime, 30, 2, [Auth("codex")]), "test", default);
        var job = await store.CreateOneShotJobAsync(Request(), default);

        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Null(await store.ClaimOneShotJobAsync(new("runner-a", "instance-a"), default));
        Assert.Equal("pending", (await store.GetOneShotJobAsync(job.JobId, default))?.Status);
        clock.Advance(TimeSpan.FromSeconds(30));
        var expired = await store.GetOneShotJobAsync(job.JobId, default);
        Assert.Equal("failed", expired?.Status);
        Assert.Equal("one-shot job timed out", expired?.Error);
    }

    private static AdvertisedCapabilityDto Auth(string provider, string status = "ready")
        => new(CapabilityProtocol.ProviderAuthentication(provider), "provider-auth", status);

    [Fact]
    public async Task Haiku55_queue_checks_the_cli_floor_at_submission_and_claim()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(temp.Path, clock);
        await RegisterAsync(store, clock);
        var request = Request(ClaudeCliRelease.Haiku55) with { Cli = "claude", ThinkingLevel = "low" };
        var claim = new OneShotJobClaimRequest("runner-a", "instance-a");

        Task Advertise(string version, long generation, bool includesAcceptance)
        {
            List<AdvertisedCapabilityDto> capabilities =
                [new(CapabilityProtocol.CliExecution("claude"), "cli-execution", Version: version)];
            if (includesAcceptance)
                capabilities.Add(new(CapabilityProtocol.ModelAcceptance("claude", request.Model),
                    "model-acceptance", "ready", CredentialGeneration: "login-1",
                    CredentialObservedAt: clock.GetUtcNow().UtcDateTime, ProbeSequence: generation));
            return store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest("runner-a", "instance-a",
                CapabilityProtocol.CurrentSchemaVersion, clock.GetUtcNow().UtcDateTime, 300, generation,
                capabilities), "test", default);
        }

        await Advertise("2.1.292", 2, includesAcceptance: true);
        Assert.Equal("waiting", (await store.CreateOneShotJobAsync(request, default)).Status);
        await Advertise("2.1.293", 3, includesAcceptance: true);
        var queued = await store.CreateOneShotJobAsync(request, default);
        Assert.Equal("pending", queued.Status);

        await Advertise("2.1.292", 4, includesAcceptance: false);
        Assert.Equal("waiting", (await store.CreateOneShotJobAsync(request, default)).Status);
        Assert.Null(await store.ClaimOneShotJobAsync(claim, default));
        Assert.Equal("pending", (await store.GetOneShotJobAsync(queued.JobId, default))?.Status);

        await Advertise("2.1.293", 5, includesAcceptance: true);
        Assert.Equal(queued.JobId, (await store.ClaimOneShotJobAsync(claim, default))?.JobId);
    }

    [Fact]
    public async Task Old_instance_cannot_claim_or_complete_after_runner_restarts()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(temp.Path, clock);
        await RegisterAsync(store, clock);
        var first = await store.CreateOneShotJobAsync(Request(), default);
        var oldClaim = (await store.ClaimOneShotJobAsync(new("runner-a", "instance-a"), default))!;
        var second = await store.CreateOneShotJobAsync(Request(), default);

        await store.RegisterRunnerAsync("runner-a", new RegisterRunnerRequest("runner", "host-a",
            "instance-b", "1.0.0", TaskServerProtocol.Current,
            [ReviewCapabilities.CodingExecutor]), "test", default);
        Assert.Null(await store.ClaimOneShotJobAsync(new("runner-a", "instance-a"), default));
        Assert.False(await store.CompleteOneShotJobAsync(new("runner-a", "instance-a",
            oldClaim.JobId, oldClaim.ClaimToken, true, "stale", null, null), default));
        Assert.False(await store.CompleteOneShotJobAsync(new("runner-a", "instance-b",
            oldClaim.JobId, oldClaim.ClaimToken, true, "stolen", null, null), default));
        Assert.Equal("claimed", (await store.GetOneShotJobAsync(first.JobId, default))?.Status);

        Assert.Null(await store.ClaimOneShotJobAsync(new("runner-a", "instance-b"), default));
        await AdvertiseAsync(store, clock, "instance-b");
        Assert.Null(await store.ClaimOneShotJobAsync(new("runner-a", "instance-a"), default));
        var freshClaim = await store.ClaimOneShotJobAsync(new("runner-a", "instance-b"), default);
        Assert.NotNull(freshClaim);
        Assert.Equal(second.JobId, freshClaim.JobId);
        Assert.True(await store.CompleteOneShotJobAsync(new("runner-a", "instance-b",
            freshClaim.JobId, freshClaim.ClaimToken, true, "fresh", null, null), default));
    }

    [Fact]
    public async Task Rejects_oversize_output_and_expires_unfinished_jobs()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(temp.Path, clock);
        await RegisterAsync(store, clock);
        var queued = await store.CreateOneShotJobAsync(Request(), default);
        var claimed = (await store.ClaimOneShotJobAsync(new("runner-a", "instance-a"), default))!;
        Assert.True(await store.CompleteOneShotJobAsync(new("runner-a", "instance-a", claimed.JobId,
            claimed.ClaimToken, true, new string('x', 101), null, null), default));
        var failed = await store.GetOneShotJobAsync(queued.JobId, default);
        Assert.Equal("failed", failed?.Status);
        Assert.Contains("byte cap", failed?.Error);
        Assert.Equal(ProviderCallCauses.OutputLimitReached, failed?.Cause);
        Assert.Null(failed?.Text);

        var second = await store.CreateOneShotJobAsync(Request(), default);
        clock.Advance(TimeSpan.FromSeconds(61));
        var expired = await store.GetOneShotJobAsync(second.JobId, default);
        Assert.Equal(("failed", ProviderCallCauses.Unknown), (expired?.Status, expired?.Cause));
        Assert.Null(await store.ClaimOneShotJobAsync(new("runner-a", "instance-a"), default));
        clock.Advance(TimeSpan.FromSeconds(241));
        Assert.Equal("waiting", (await store.CreateOneShotJobAsync(Request(), default)).Status);
    }

    [Theory]
    [InlineData(ProviderCallCauses.SignInRejected, ProviderCallCauses.SignInRejected)]
    [InlineData("added-later", ProviderCallCauses.Unknown)]
    [InlineData(null, null)]
    public async Task A_failed_job_returns_the_cause_its_runner_reported(string? reported, string? expected)
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(temp.Path, clock);
        await RegisterAsync(store, clock);
        var queued = await store.CreateOneShotJobAsync(Request(), default);
        var claim = (await store.ClaimOneShotJobAsync(new("runner-a", "instance-a"), default))!;

        Assert.True(await store.CompleteOneShotJobAsync(new("runner-a", "instance-a", claim.JobId,
            claim.ClaimToken, false, null, "failed", null, reported), default));

        Assert.Equal(expected, (await store.GetOneShotJobAsync(queued.JobId, default))?.Cause);
    }

    [Fact]
    public async Task Claim_resets_job_expiry_so_queue_time_does_not_cut_short_the_run()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(temp.Path, clock);
        await RegisterAsync(store, clock);
        var queued = await store.CreateOneShotJobAsync(Request(), default);

        clock.Advance(TimeSpan.FromSeconds(59));
        var claim = (await store.ClaimOneShotJobAsync(new("runner-a", "instance-a"), default))!;
        clock.Advance(TimeSpan.FromSeconds(25));

        Assert.True(await store.CompleteOneShotJobAsync(new("runner-a", "instance-a",
            claim.JobId, claim.ClaimToken, true, "finished", null, null), default));
        Assert.Equal("completed", (await store.GetOneShotJobAsync(queued.JobId, default))?.Status);
    }

    [Fact]
    public async Task Expired_claim_cannot_complete_after_its_fence_expires()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(temp.Path, clock);
        await RegisterAsync(store, clock);
        var queued = await store.CreateOneShotJobAsync(Request(), default);
        var claim = (await store.ClaimOneShotJobAsync(new("runner-a", "instance-a"), default))!;

        clock.Advance(TimeSpan.FromSeconds(51));

        Assert.False(await store.CompleteOneShotJobAsync(new("runner-a", "instance-a",
            claim.JobId, claim.ClaimToken, true, "late", null, null), default));
        Assert.Equal("claimed", (await store.GetOneShotJobAsync(queued.JobId, default))?.Status);
    }

    [Fact]
    public async Task Heavy_capacity_wait_renews_fence_and_restores_full_run_budget()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(temp.Path, clock);
        await RegisterAsync(store, clock);
        var queued = await store.CreateOneShotJobAsync(Request() with
        {
            Ledger = new("aspect-code-quality", null, null, null, null, SelectionConsumers.ReviewAspect),
        }, default);
        var claim = (await store.ClaimOneShotJobAsync(new("runner-a", "instance-a"), default))!;
        Assert.True(claim.Request.Heavy);
        Assert.Null(claim.Request.Ledger);
        var wait = new OneShotJobCapacityUpdate("runner-a", "instance-a", claim.JobId, claim.ClaimToken,
            "codex-sign-in-busy");
        Assert.False(await store.UpdateOneShotJobCapacityAsync(wait with { ClaimToken = "wrong" }, default));
        Assert.False(await store.UpdateOneShotJobCapacityAsync(wait with { Reason = "claude-parallel-cap" }, default));
        for (var index = 0; index < 3; index++)
        {
            clock.Advance(TimeSpan.FromSeconds(40));
            Assert.True(await store.UpdateOneShotJobCapacityAsync(wait, default));
            var current = await store.GetOneShotJobAsync(queued.JobId, default);
            Assert.Equal("claimed", current?.Status);
            Assert.Equal("codex-sign-in-busy", current?.Error);
            Assert.Null(await store.ClaimOneShotJobAsync(new("runner-a", "instance-a"), default));
        }
        clock.Advance(TimeSpan.FromSeconds(40));
        Assert.True(await store.UpdateOneShotJobCapacityAsync(wait with { Reason = null }, default));
        Assert.Null((await store.GetOneShotJobAsync(queued.JobId, default))?.Error);
        var authority = await store.AuthorizeOneShotLedgerAsync(new("runner-a", "instance-a", claim.JobId,
            claim.ClaimToken, clock.GetUtcNow().ToUnixTimeMilliseconds(), "completed", true, null, []), "local", default);
        Assert.NotNull(authority);
        Assert.Equal(clock.GetUtcNow().AddSeconds(50).ToUnixTimeMilliseconds(), authority.DeadlineMs);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(await store.CompleteOneShotJobAsync(new("runner-a", "instance-a",
            claim.JobId, claim.ClaimToken, true, "finished", null, null), default));
        Assert.Equal("completed", (await store.GetOneShotJobAsync(queued.JobId, default))?.Status);
        Assert.False(await store.UpdateOneShotJobCapacityAsync(wait, default));
    }

    [Fact]
    public async Task Refuses_unbounded_request_before_a_job_is_created()
    {
        using var temp = new TempDirectory();
        var store = await StoreAsync(temp.Path, new ManualTimeProvider(Start));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateOneShotJobAsync(
            Request() with { Prompt = new string('x', 220_001) }, default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateOneShotJobAsync(
            Request() with { TimeoutSeconds = 301 }, default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateOneShotJobAsync(
            Request() with { Images = [new OneShotJobImage("AA==", "application/octet-stream")] }, default));
    }

    private static async Task<TaskServerStore> StoreAsync(string path, ManualTimeProvider clock)
    {
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = path }), clock);
        await store.InitializeAsync();
        return store;
    }

    private static async Task<RunnerCapabilitySnapshotDto> RegisterAsync(
        TaskServerStore store, ManualTimeProvider clock, params AdvertisedCapabilityDto[] auth)
    {
        await store.RegisterRunnerAsync("runner-a", new RegisterRunnerRequest("runner", "host-a",
            "instance-a", "1.0.0", TaskServerProtocol.Current,
            [ReviewCapabilities.CodingExecutor]), "test", default);
        return await AdvertiseAsync(store, clock, "instance-a", "runner-a", auth);
    }

    private static async Task<RunnerCapabilitySnapshotDto> AdvertiseAsync(
        TaskServerStore store, ManualTimeProvider clock, string instanceId, string runnerId = "runner-a",
        params AdvertisedCapabilityDto[] auth)
    {
        return await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            runnerId, instanceId, CapabilityProtocol.CurrentSchemaVersion,
            clock.GetUtcNow().UtcDateTime, 300, 1,
            [new AdvertisedCapabilityDto(CapabilityProtocol.ModelAcceptance("codex", "gpt-6-sol"),
                "model-acceptance", "ready", CredentialGeneration: "login-1",
                CredentialObservedAt: clock.GetUtcNow().UtcDateTime, ProbeSequence: 1), .. auth]), "test", default);
    }
}
