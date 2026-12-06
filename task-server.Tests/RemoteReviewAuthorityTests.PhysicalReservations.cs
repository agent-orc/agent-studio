using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class RemoteReviewAuthorityTests
{
    [Fact]
    public async Task Concurrent_coding_review_and_gate_claims_share_the_parent_budget()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(CheckoutFixtureAt);
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var review = await SeedReviewSubjectAsync(store);
        var workspace = Assert.Single(await store.ListWorkspacesAsync(default));
        var project = Assert.Single(await store.ListProjectsAsync(workspace.WorkspaceId, default));
        var coding = await store.CreateTaskAsync(project.ProjectId, new("Coding", "Work", "2-ready"), "test", default);
        await GateVerificationAuthorityTests.CreateMergeAsync(store, clock, 1);
        await RegisterReviewerAsync(store, "reviewer", "instance", "review-container");
        await GateVerificationAuthorityTests.RegisterGateAsync(store, clock, "gate", "instance", "gate-container");
        var previousCoding = await RegisterPhysicalTestCoderAsync(store);

        var profile = new PhysicalReservationProfile(20, 4, ["coding-container", "review-container", "gate-container"]);
        var capacity = await store.UpdateRuntimeCapacitySettingsAsync("physical",
            new(8, 80, "balanced", 0, profile), "operator", default);
        Assert.True(capacity.AllocationVersion > previousCoding!.AllocationVersion);
        var siblingCapacity = (await store.GetRuntimeCapacitySettingsAsync("review-container", default))!;
        Assert.Equal(capacity.AllocationVersion, siblingCapacity.AllocationVersion);
        Assert.Equal("review-container", siblingCapacity.HostId);
        Assert.Equal("physical", siblingCapacity.PhysicalHostId);
        var stale = await ClaimPhysicalTestCodingAsync(store, previousCoding.AllocationVersion);
        Assert.Equal("allocation-version-mismatch", stale.PlacementReason);
        var childUpdate = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.UpdateRuntimeCapacitySettingsAsync("coding-container", new(8, 80, "balanced", previousCoding.Version),
                "operator", default));
        Assert.Equal("physical-host-sibling", childUpdate.Code);

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<T> Claim<T>(Func<Task<T>> action) => Task.Run(async () =>
        {
            await start.Task;
            return await action();
        });
        var codeClaim = Claim(() => ClaimPhysicalTestCodingAsync(store, capacity.AllocationVersion));
        var reviewClaim = Claim(() => store.ClaimReviewAsync(new ReviewClaimRequest("reviewer", "instance",
            RuntimeCapacityAppliedVersion: capacity.AllocationVersion), "reviewer", default));
        var gateClaim = Claim(() => store.ClaimGateAsync(new GateClaimRequest("gate", "instance",
            RuntimeCapacityAppliedVersion: capacity.AllocationVersion), "gate", default));
        start.SetResult();
        await Task.WhenAll(codeClaim, reviewClaim, gateClaim);

        var codeResult = await codeClaim;
        var reviewResult = await reviewClaim;
        var gateResult = await gateClaim;
        var winners = new[] { codeResult.Status, reviewResult.Status, gateResult.Status };
        Assert.Equal(2, winners.Count(status => status == "claimed"));
        if (codeResult.Status == "claimed")
        {
            Assert.Equal(coding.TaskId, codeResult.Task!.TaskId);
            Assert.Equal(new PhysicalHostGrant("physical", capacity.AllocationVersion, 4), codeResult.PhysicalGrant);
        }
        else Assert.Equal("host-grant-full", codeResult.PlacementReason);
        if (reviewResult.Status == "claimed")
        {
            Assert.Equal(review.SubjectId, reviewResult.Subject!.SubjectId);
            Assert.Equal(new PhysicalHostGrant("physical", capacity.AllocationVersion, 4), reviewResult.PhysicalGrant);
        }
        else Assert.Equal("host-grant-full", reviewResult.AdmissionReason);
        if (gateResult.Status == "claimed")
        {
            Assert.Equal(12, gateResult.Lease!.GrantHalfCores);
            Assert.Equal(capacity.AllocationVersion, gateResult.Lease.AllocationVersion);
        }
        else Assert.Equal("host-grant-full", gateResult.AdmissionReason);
        Assert.InRange((codeResult.PhysicalGrant?.HalfCores ?? 0) + (reviewResult.PhysicalGrant?.HalfCores ?? 0)
            + (gateResult.Lease?.GrantHalfCores ?? 0) + profile.BridgeGateHalfCores, 12, profile.CpuHalfCores);
    }

    [Fact]
    public async Task Lowering_ceiling_preserves_review_weight_until_fenced_reclaim_and_settlement()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(CheckoutFixtureAt);
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store);
        await RegisterReviewerAsync(store, "reviewer", "instance", "review-container");
        await RegisterPhysicalTestCoderAsync(store);
        var profile = new PhysicalReservationProfile(20, 0, ["coding-container", "review-container"],
            ReviewHalfCores: 12);
        var original = await store.UpdateRuntimeCapacitySettingsAsync("physical",
            new(8, 80, "balanced", 0, profile), "operator", default);
        var review = await store.ClaimReviewAsync(new ReviewClaimRequest("reviewer", "instance",
            RuntimeCapacityAppliedVersion: original.AllocationVersion), "reviewer", default);
        Assert.Equal("claimed", review.Status);
        Assert.Equal(12, review.PhysicalGrant!.HalfCores);

        var lower = await store.UpdateRuntimeCapacitySettingsAsync("physical",
            new(8, 80, "balanced", original.Version, profile with { CpuHalfCores = 10, ReviewHalfCores = 4 }),
            "operator", default);
        var workspace = Assert.Single(await store.ListWorkspacesAsync(default));
        var project = Assert.Single(await store.ListProjectsAsync(workspace.WorkspaceId, default));
        await store.CreateTaskAsync(project.ProjectId, new("Coding", "Work", "2-ready"), "test", default);
        Assert.Equal("host-grant-full", (await ClaimPhysicalTestCodingAsync(store, lower.AllocationVersion)).PlacementReason);
        var lease = review.Lease!;
        var renewed = await store.RenewReviewLeaseAsync(lease.AttemptId,
            new("reviewer", "instance", lease.LeaseId, lease.Fence, "renew-physical-review"), "reviewer", default);
        Assert.Equal(lease.Fence, renewed.Fence);

        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal("host-grant-full", (await ClaimPhysicalTestCodingAsync(store, lower.AllocationVersion)).PlacementReason);
        var reclaimed = await store.ReClaimReviewAsync(lease.AttemptId,
            new("reviewer", "instance", lease.LeaseId, lease.Fence, "reclaim-physical-review"),
            "reviewer", default);
        Assert.Equal(review.PhysicalGrant, reclaimed.PhysicalGrant);
        Assert.True(reclaimed.Lease!.Fence > lease.Fence);
        Assert.Equal("host-grant-full", (await ClaimPhysicalTestCodingAsync(store, lower.AllocationVersion)).PlacementReason);
        await store.ReportReviewAsync(lease.AttemptId, PassingReport(reclaimed with { Subject = review.Subject }),
            "reviewer", default);
        Assert.Equal("claimed", (await ClaimPhysicalTestCodingAsync(store, lower.AllocationVersion)).Status);
    }

    [Fact]
    public async Task Physical_launch_requires_verified_version_and_retains_memory_through_restart_and_cleanup()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(CheckoutFixtureAt);
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store);
        var workspace = Assert.Single(await store.ListWorkspacesAsync(default));
        var project = Assert.Single(await store.ListProjectsAsync(workspace.WorkspaceId, default));
        await store.CreateTaskAsync(project.ProjectId, new("Coding", "Work", "2-ready"), "test", default);
        await RegisterReviewerAsync(store, "reviewer", "instance", "review-container");
        await RegisterPhysicalTestCoderAsync(store);

        const long gib = 1L << 30;
        var profile = new PhysicalReservationProfile(32, 4, ["coding-container", "review-container"],
            Resources: new(6 * gib, 1024, gib, 128, 2 * gib, 128));
        var original = await store.UpdateRuntimeCapacitySettingsAsync("physical",
            new(8, 80, "balanced", 0, profile), "operator", default);
        var request = new ReviewClaimRequest("reviewer", "instance", RuntimeCapacityAppliedVersion: original.AllocationVersion);
        Assert.Equal("physical-launch-not-applied", (await store.ClaimReviewAsync(request, "reviewer", default)).AdmissionReason);

        var review = await store.ClaimReviewAsync(request with { PhysicalLaunchReady = true }, "reviewer", default);
        Assert.Equal(subject.SubjectId, review.Subject!.SubjectId);
        Assert.Equal(new PhysicalLaunchLimits(4 * gib, 512), review.PhysicalGrant!.Limits);
        var lower = await store.UpdateRuntimeCapacitySettingsAsync("physical",
            new(8, 80, "balanced", original.Version,
                profile with { Resources = profile.Resources! with { MemoryBytesPerHalfCore = gib / 2 } }), "operator", default);

        clock.Advance(TimeSpan.FromMinutes(3));
        store = Store(temp.Path, clock);
        await store.InitializeAsync();
        Assert.Equal("host-grant-full", (await ClaimPhysicalTestCodingAsync(store, lower.AllocationVersion, true)).PlacementReason);
        var lease = review.Lease!;
        var reclaimed = await store.ReClaimReviewAsync(lease.AttemptId,
            new("reviewer", "instance", lease.LeaseId, lease.Fence, "reclaim-launch-grant"), "reviewer", default);
        Assert.Equal(review.PhysicalGrant, reclaimed.PhysicalGrant);
        await store.ReportReviewAsync(lease.AttemptId, PassingReport(reclaimed with { Subject = subject }),
            "reviewer", default);
        Assert.Equal("host-grant-full", (await ClaimPhysicalTestCodingAsync(store, lower.AllocationVersion, true)).PlacementReason);
        await store.CleanupReviewAsync(lease.AttemptId,
            new("reviewer", "instance", reclaimed.Lease!.LeaseId, reclaimed.Lease.Fence, "clean-launch-grant", true),
            "reviewer", default);
        var coding = await ClaimPhysicalTestCodingAsync(store, lower.AllocationVersion, true);
        Assert.Equal(new PhysicalLaunchLimits(2 * gib, 512), coding.PhysicalGrant!.Limits);
    }

    private static async Task<RuntimeCapacitySettingsDto?> RegisterPhysicalTestCoderAsync(TaskServerStore store)
        => (await store.RegisterRunnerAsync("coder", new("coder", "coding-container", "instance", "1.0",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor], BootstrapMaxParallelism: 8),
            "coder", default)).RuntimeCapacity;

    private static Task<ClaimResponse> ClaimPhysicalTestCodingAsync(TaskServerStore store, long version, bool launchReady = false)
        => store.ClaimAsync(new ClaimRequest("coder", "instance", EffectiveMaxParallelism: 8,
            RuntimeCapacityAppliedVersion: version, PhysicalLaunchReady: launchReady), "coder", default);
}
