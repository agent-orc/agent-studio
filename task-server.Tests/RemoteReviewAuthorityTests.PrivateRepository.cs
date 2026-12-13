using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace TaskServer.Tests;

/// <summary>
/// AGT-3077: the standalone Task Server applies the same private-repository
/// claim filter as the backend. A review host without a read credential for
/// the subject's repository is refused before the claim with the missing
/// <c>review:repository-read</c> key named; a host that holds it claims.
/// </summary>
public sealed partial class RemoteReviewAuthorityTests
{
    private const string PrivateReadKey = "review:repository-read:example.invalid/product";

    [Fact]
    public async Task Private_repository_is_refused_before_claim_without_a_scoped_read_credential()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store, plan: PrivatePlan());
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");

        var empty = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);

        Assert.Equal("empty", empty.Status);
        Assert.Equal(ReviewClaimEmptyReasons.UnclaimablePlanRequirements, empty.Reason);
        Assert.Equal([PrivateReadKey], empty.MissingCapabilities);
        Assert.Contains("private repository 'example.invalid/product'", empty.Message, StringComparison.Ordinal);
        Assert.Contains("Check GitHub App coverage and the enrolled review host's project binding",
            empty.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Private_repository_is_claimed_by_the_host_holding_its_read_credential()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 13, 9, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store, plan: PrivatePlan());
        await RegisterPrivateReviewerAsync(store, clock, readProofStatus: "ready");

        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-private", "instance-private"), "review-private", default);

        Assert.Equal("claimed", claim.Status);
        Assert.Equal(subject.SubjectId, claim.Subject!.SubjectId);
        Assert.True(claim.Subject.Plan.PrivateRepository);
    }

    [Theory]
    [InlineData("unavailable", 0)]
    [InlineData("ready", 600)]
    [InlineData(null, 0)]
    public async Task Registered_read_key_without_a_fresh_ready_proof_is_refused_before_claim(
        string? readProofStatus, int advanceSeconds)
    {
        // AGT-3077: a line in the credentials file is not a working token. An
        // expired or revoked token advertises an unavailable proof, and a proof
        // that stopped being refreshed goes stale; neither may claim.
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 13, 9, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store, plan: PrivatePlan());
        await RegisterPrivateReviewerAsync(store, clock, readProofStatus);
        clock.Advance(TimeSpan.FromSeconds(advanceSeconds));

        var empty = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-private", "instance-private"), "review-private", default);

        Assert.Equal("empty", empty.Status);
        Assert.Equal(ReviewClaimEmptyReasons.UnclaimablePlanRequirements, empty.Reason);
        Assert.Equal([PrivateReadKey], empty.MissingCapabilities);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Coding_host_with_the_read_key_does_not_yield_a_private_review_to_a_host_without_it(
        bool otherHostRegistersAnUnprovenKey)
    {
        // AGT-3077 x AGT-3069: website cards are coded and reviewed on the only
        // host holding the read key. An idle review host without a proven key
        // skips the private review, so yielding to it would strand the review.
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 13, 9, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var subject = await SeedReviewSubjectAsync(store, plan: PrivatePlan(), codingHost: "host-private");
        await RegisterPrivateReviewerAsync(store, clock, readProofStatus: "ready");
        if (otherHostRegistersAnUnprovenKey)
            await RegisterPrivateReviewerAsync(
                store, clock, readProofStatus: "unavailable", id: "review-b", instance: "instance-b", host: "host-b");
        else
            await RegisterReviewerAsync(store, "review-b", "instance-b", "host-b");

        var claim = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-private", "instance-private"), "review-private", default);

        Assert.Equal("claimed", claim.Status);
        Assert.Equal(subject.SubjectId, claim.Subject!.SubjectId);
        Assert.Equal("host-private", claim.Attempt!.HostId);
    }

    [Fact]
    public async Task A_retry_takes_the_visibility_corrected_after_the_failure()
    {
        // AGT-3408: every attempt shares its subject's sealed plan, so a retry
        // kept the "public" of the failed attempt after the operator fixed it.
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store, plan: PrivatePlan() with { PrivateRepository = false });
        await RegisterProductRepositoryAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var first = await store.ClaimReviewAsync(new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        Assert.Equal("claimed", first.Status);
        Assert.True(await store.SetProjectRepositoryVisibilityAsync(new(RepositoryUrl, "private"), "owner", default));

        var report = await store.ReportReviewAsync(first.Attempt!.AttemptId,
            PassingReport(first) with { Outcome = "ReviewInfra", FailureClassification = "SnapshotUnavailable" },
            "review-a", default);

        Assert.True(report.RetryScheduled);
        await RegisterReviewerAsync(store, "review-b", "instance-b", "host-b");
        var keyless = await store.ClaimReviewAsync(new ReviewClaimRequest("review-b", "instance-b"), "review-b", default);
        Assert.Equal("empty", keyless.Status);
        Assert.Equal([PrivateReadKey], keyless.MissingCapabilities);
    }

    [Fact]
    public async Task A_retry_of_a_repository_GitHub_reports_private_is_never_planned_public()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store, plan: PrivatePlan() with { PrivateRepository = false });
        await RegisterProductRepositoryAsync(store);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        var first = await store.ClaimReviewAsync(new ReviewClaimRequest("review-a", "instance-a"), "review-a", default);
        Assert.Equal("claimed", first.Status);
        store.ReportedRepositoryPrivate = url => url == RepositoryUrl;

        await store.ReportReviewAsync(first.Attempt!.AttemptId,
            PassingReport(first) with { Outcome = "ReviewInfra", FailureClassification = "SnapshotUnavailable" },
            "review-a", default);

        await RegisterReviewerAsync(store, "review-b", "instance-b", "host-b");
        var keyless = await store.ClaimReviewAsync(new ReviewClaimRequest("review-b", "instance-b"), "review-b", default);
        Assert.Equal([PrivateReadKey], keyless.MissingCapabilities);
    }

    [Fact]
    public async Task A_new_subject_of_a_repository_GitHub_reports_private_is_planned_private()
    {
        using var temp = _fixture.CreateDirectory();
        var store = Store(temp.Path);
        await store.InitializeAsync();
        store.ReportedRepositoryPrivate = url => url == RepositoryUrl;

        var subject = await SeedReviewSubjectAsync(store, plan: PrivatePlan() with { PrivateRepository = false });

        Assert.True(subject.Plan.PrivateRepository);
    }

    [Fact]
    public async Task A_retry_without_any_current_visibility_keeps_the_sealed_one()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 13, 9, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        await SeedReviewSubjectAsync(store, plan: PrivatePlan());
        await RegisterPrivateReviewerAsync(store, clock, readProofStatus: "ready");
        var first = await store.ClaimReviewAsync(
            new ReviewClaimRequest("review-private", "instance-private"), "review-private", default);
        Assert.Equal("claimed", first.Status);

        await store.ReportReviewAsync(first.Attempt!.AttemptId,
            PassingReport(first) with { Outcome = "ReviewInfra", FailureClassification = "SnapshotUnavailable" },
            "review-private", default);

        await RegisterReviewerAsync(store, "review-b", "instance-b", "host-b");
        var keyless = await store.ClaimReviewAsync(new ReviewClaimRequest("review-b", "instance-b"), "review-b", default);
        Assert.Equal([PrivateReadKey], keyless.MissingCapabilities);
    }

    /// <summary>Registers the seeded project's repository, without a visibility.</summary>
    private static async Task RegisterProductRepositoryAsync(TaskServerStore store)
    {
        var project = Assert.Single(await store.ListProjectsAsync(null, default));
        await store.RegisterProjectRepositoryAsync(new RegisterProjectRepositoryRequest(
            project.ProjectId, project.WorkspaceId, project.Name, project.TaskKeyPrefix, RepositoryUrl, "main"),
            "owner", default);
    }

    private static async Task RegisterPrivateReviewerAsync(
        TaskServerStore store,
        ManualTimeProvider clock,
        string? readProofStatus,
        string id = "review-private",
        string instance = "instance-private",
        string host = "host-private")
    {
        string[] keys =
        [
            ReviewCapabilities.ReviewExecutor,
            ReviewCapabilities.GitMaterialization,
            ReviewCapabilities.SemanticReview,
            ReviewCapabilities.BaselineComparison,
            ReviewCapabilities.DependencyPreparation,
            ReviewCapabilities.LibraryStepV1,
            PrivateReadKey,
        ];
        await store.RegisterRunnerAsync(
            id,
            new RegisterRunnerRequest(id, host, instance, "1.0.0", TaskServerProtocol.Current, keys),
            id,
            default);
        if (readProofStatus is null) return;
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            id, instance, CapabilityProtocol.CurrentSchemaVersion,
            clock.GetUtcNow().UtcDateTime, 300, 1,
            [new AdvertisedCapabilityDto(PrivateReadKey, "source", readProofStatus)]), id, default);
    }

    private static ReviewPlanDto PrivatePlan()
        => new(
            [new ReviewCommandDto("verify-subject", "completion", "git", ["rev-parse", "HEAD"])],
            ["completion"],
            LibraryVersion: ReviewLibraryStepPolicy.Version,
            PrivateRepository: true);
}
