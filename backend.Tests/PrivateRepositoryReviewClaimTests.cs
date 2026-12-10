extern alias Runner;

using System.Net;
using System.Net.Http.Json;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;
using RunnerOptions = Runner::AgentRunner.RunnerOptions;
using RunnerProbe = Runner::AgentRunner.RunnerCapabilityProbe;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3077: WEB-26/27/28 spent their whole infrastructure retry budget on a
/// clone that could never succeed, because the review host had no read access
/// to the private website repository. A private project now seals that fact
/// into the review plan, and the claim filter refuses the attempt up front on
/// every executor that holds no read credential for exactly that repository.
/// </summary>
public sealed class PrivateRepositoryReviewClaimTests : IDisposable
{
    private const string ProjectName = "agent-runner-01";
    private const string OtherProject = "agent-runner-02";
    private const string RunnerId = "review-runner-private";
    private const string Instance = "review-host:8485";
    private const string Website = "https://github.com/RobertMischke/agent-studio-for-software-website.git";
    private const string WebsiteKey =
        "review:repository-read:github.com/robertmischke/agent-studio-for-software-website";

    private readonly string _workspace = Path.Combine(
        Path.GetTempPath(), "atp-private-review-" + Guid.NewGuid().ToString("N"));
    private readonly string _watchPath;

    public PrivateRepositoryReviewClaimTests()
    {
        // Claims are persisted and reread, but this fixture never simulates a power loss.
        AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("public", false)]
    [InlineData("private", true)]
    public void Plan_builder_seals_the_project_repository_visibility(string? visibility, bool privateRepository)
    {
        var config = new ConfigurationBuilder().Build();
        var aspects = new AspectRunnerService(
            new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance),
            NullLogger<AspectRunnerService>.Instance);

        var plan = new RemoteReviewPlanBuilder(aspects, config).Build(
            task: null, repositoryPath: null,
            new ProjectSettings { RepositoryVisibility = visibility }, "refs/heads/main");

        Assert.Equal(privateRepository, plan.PrivateRepository);
    }

    [Fact]
    public void Private_repository_is_refused_before_claim_and_named_with_its_read_key()
    {
        var authority = NewAuthority();
        CreatePendingReviewAttempt(authority, "WEB-28", new string('2', 40), Plan(privateRepository: true));
        var registered = Registration(credentialsFile: null);

        Assert.Equal(
            AttemptWriteStatus.NotFound,
            authority.ClaimNextReview(RunnerId, "review-host", Instance, 60, registered).Status);
        var unclaimable = Assert.Single(authority.ListUnclaimableReviews(registered));
        Assert.Equal("WEB-28", unclaimable.TaskKey);
        Assert.Equal([WebsiteKey], unclaimable.MissingCapabilities);
    }

    [Fact]
    public void Private_repository_is_claimable_by_an_executor_with_a_scoped_read_credential()
    {
        var authority = NewAuthority();
        CreatePendingReviewAttempt(authority, "WEB-28", new string('2', 40), Plan(privateRepository: true));
        var registered = Registration(WriteCredentials());

        Assert.Contains(WebsiteKey, registered);
        Assert.Empty(authority.ListUnclaimableReviews(registered));
        var claimed = authority.ClaimNextReview(RunnerId, "review-host", Instance, 60, registered);

        Assert.Equal(AttemptWriteStatus.Accepted, claimed.Status);
        Assert.Equal("WEB-28", claimed.ReviewAttempt!.TaskKey);
    }

    [Fact]
    public void Public_repository_stays_claimable_without_any_read_credential()
    {
        var authority = NewAuthority();
        CreatePendingReviewAttempt(authority, "AGT-1", new string('1', 40), Plan(privateRepository: false));
        var registered = Registration(credentialsFile: null);

        Assert.Empty(authority.ListUnclaimableReviews(registered));
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            authority.ClaimNextReview(RunnerId, "review-host", Instance, 60, registered).Status);
    }

    [Fact]
    public async Task Claim_answers_the_typed_reason_and_names_the_missing_credential()
    {
        SeedTask("WEB-28");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            new Contract.RegisterRunnerRequest(
                RunnerId, "review-host", Instance, "1.0.0", Contract.TaskServerProtocol.Current,
                [.. Registration(credentialsFile: null)]));
        registration.EnsureSuccessStatusCode();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        CreatePendingReviewAttempt(authority, "WEB-28", new string('2', 40), Plan(privateRepository: true));

        var response = await http.PostAsJsonAsync(
            $"/api/v1/runners/{RunnerId}/review-claims",
            new Contract.ReviewClaimRequest(RunnerId, Instance, 120, 1));
        response.EnsureSuccessStatusCode();
        var claim = (await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;

        Assert.Equal("empty", claim.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.UnclaimablePlanRequirements, claim.Reason);
        Assert.Equal([WebsiteKey], claim.MissingCapabilities);
        Assert.Contains("GitHub App coverage", claim.Message!, StringComparison.Ordinal);
        // Refused, not consumed: the attempt stays pending for a credentialed host.
        Assert.Single(authority.ListPendingReviewAttempts());
    }

    [Fact]
    public async Task Repository_visibility_is_an_operator_project_setting()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

        var set = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/repository-visibility", new { visibility = "Private" });
        var invalid = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/repository-visibility", new { visibility = "internal" });

        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(
            Contract.ReviewRepositoryAccessPolicy.PrivateVisibility,
            factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>()
                .Get(ProjectName).RepositoryVisibility);
    }

    [Fact]
    public void Plan_less_private_attempt_is_skipped_without_a_lease_and_the_queue_moves_on()
    {
        // A lease-expiry successor or a settled-run recovery attempt carries no
        // plan; its visibility comes from the project at claim time. It used to
        // pass the queue filter, get leased and deferred, and hold the head of
        // the queue for every project on each poll.
        var now = new DateTime(2026, 10, 13, 9, 0, 0, DateTimeKind.Utc);
        var authority = NewAuthority(() => now);
        var website = CreatePendingReviewAttempt(authority, "WEB-28", new string('2', 40), plan: null);
        now = now.AddMinutes(1);
        CreatePendingReviewAttempt(authority, "AGT-1", new string('1', 40), Plan(privateRepository: false));
        var facts = new Dictionary<string, ReviewClaimRepositoryFact>(StringComparer.OrdinalIgnoreCase)
        {
            ["WEB-28"] = new(ProjectPrivate: true, RepositoryUrl: null),
            ["AGT-1"] = new(ProjectPrivate: false, RepositoryUrl: null),
        };
        var anonymous = Registration(credentialsFile: null);

        var claimed = authority.ClaimNextReview(
            RunnerId, "review-host", Instance, 60, anonymous, repositoryFacts: facts);
        var second = authority.ClaimNextReview(
            RunnerId, "review-host", Instance, 60, anonymous, repositoryFacts: facts);

        Assert.Equal(AttemptWriteStatus.Accepted, claimed.Status);
        Assert.Equal("AGT-1", claimed.ReviewAttempt!.TaskKey);
        Assert.Equal(AttemptWriteStatus.NotFound, second.Status);
        var skipped = authority.GetReview(website)!;
        Assert.Equal(AttemptLifecycleState.Pending, skipped.State);
        Assert.Null(skipped.Lease);
        Assert.Equal(0, skipped.LastFence);
        var unclaimable = Assert.Single(authority.ListUnclaimableReviews(anonymous, facts));
        Assert.Equal(website, unclaimable.AttemptId);
        Assert.Equal([WebsiteKey], unclaimable.MissingCapabilities);
    }

    [Fact]
    public void Plan_less_private_attempt_is_claimed_by_an_executor_with_the_read_key()
    {
        var now = new DateTime(2026, 10, 13, 9, 0, 0, DateTimeKind.Utc);
        var authority = NewAuthority(() => now);
        var website = CreatePendingReviewAttempt(authority, "WEB-28", new string('2', 40), plan: null);
        var facts = new Dictionary<string, ReviewClaimRepositoryFact>(StringComparer.OrdinalIgnoreCase)
        {
            ["WEB-28"] = new(ProjectPrivate: true, RepositoryUrl: null),
        };

        var claimed = authority.ClaimNextReview(
            RunnerId, "review-host", Instance, 60, Registration(WriteCredentials()), repositoryFacts: facts);

        Assert.Equal(AttemptWriteStatus.Accepted, claimed.Status);
        Assert.Equal(website, claimed.ReviewAttempt!.AttemptId);
    }

    [Theory]
    // sealed plan visibility, stored URL, project private, project URL, expected missing
    [InlineData(null, true, true, false, true)]
    [InlineData(null, false, true, true, true)]
    [InlineData(null, true, false, false, false)]
    [InlineData(null, false, true, false, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(true, true, false, false, true)]
    [InlineData(true, false, false, false, false)]
    public void Claim_time_access_follows_the_subject_the_executor_will_receive(
        bool? sealedPrivate, bool storedUrl, bool projectPrivate, bool projectUrl, bool missing)
    {
        var plan = sealedPrivate is { } value ? Plan(value) : null;
        var fact = new ReviewClaimRepositoryFact(projectPrivate, projectUrl ? Website : null);

        var result = ReviewClaimRepositoryAccessPolicy.MissingCapabilities(
            plan, storedUrl ? Website : null, fact, new HashSet<string>(StringComparer.Ordinal));

        Assert.Equal(missing ? [WebsiteKey] : Array.Empty<string>(), result);
        Assert.Empty(ReviewClaimRepositoryAccessPolicy.MissingCapabilities(
            plan, storedUrl ? Website : null, fact, new HashSet<string>(StringComparer.Ordinal) { WebsiteKey }));
    }

    [Fact]
    public async Task Plan_less_private_attempt_does_not_hold_the_claim_queue()
    {
        SeedTask("WEB-28");
        SeedTask("AGT-1");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        await RegisterAsync(http, Registration(credentialsFile: null));
        factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>()
            .SetRepositoryVisibility(ProjectName, Contract.ReviewRepositoryAccessPolicy.PrivateVisibility);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var website = CreatePendingReviewAttempt(authority, "WEB-28", new string('2', 40), plan: null);
        CreatePendingReviewAttempt(authority, "AGT-1", new string('1', 40), Plan(privateRepository: false));

        var first = await ClaimAsync(http);
        var second = await ClaimAsync(http);

        // The older private attempt is skipped, not leased: the public review
        // behind it is handed out on the same poll.
        Assert.Equal("claimed", first.Status);
        Assert.Equal("AGT-1", first.Attempt!.TaskId);
        Assert.Equal("empty", second.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.UnclaimablePlanRequirements, second.Reason);
        Assert.Equal([WebsiteKey], second.MissingCapabilities);
        var skipped = authority.GetReview(website)!;
        Assert.Equal(AttemptLifecycleState.Pending, skipped.State);
        Assert.Equal(0, skipped.LastFence);
    }

    [Fact]
    public async Task Workspace_quota_defers_the_review_claim_without_consuming_the_attempt()
    {
        SeedTask("AGT-1");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        await RegisterAsync(http, Registration(credentialsFile: null));
        var services = factory.Services;
        var workspace = services.GetRequiredService<AgentStudio.Registry.WorkspaceRegistry>().EnsureDefaultWorkspace();
        var projects = services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>();
        var project = projects.FindByIdOrDisplayName(ProjectName)
            ?? projects.EnsureProjectForStorage(_watchPath, ProjectName, workspace.Id);
        var quota = services.GetRequiredService<AgentStudio.Quota.WorkspaceQuotaService>();
        quota.SetLimits(project.WorkspaceId, null, new AgentStudio.Quota.QuotaLimits(0, null, null));
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        CreatePendingReviewAttempt(authority, "AGT-1", new string('1', 40), Plan(privateRepository: false));

        var deferred = await ClaimAsync(http);
        quota.SetLimits(project.WorkspaceId, null, null);
        var claimed = await ClaimAsync(http);

        Assert.Equal("empty", deferred.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.QuotaDeferred, deferred.Reason);
        Assert.Contains("weekly token limit", deferred.Message!, StringComparison.Ordinal);
        Assert.Equal("claimed", claimed.Status);
        Assert.Equal("AGT-1", claimed.Attempt!.TaskId);
    }

    [Fact]
    public async Task A_review_credential_claims_and_reads_only_reviews_of_its_bound_projects()
    {
        var otherWatch = Path.Combine(_workspace, "projects", OtherProject);
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(otherWatch, state));
        SeedTask("AGT-1");
        SeedTask("OTH-1", otherWatch);
        // SM-9: this review credential is bound to the other project only.
        var reviewer = new AgentStudio.Security.RunnerPrincipal(RunnerId, RunnerId, "cred-review",
            new HashSet<string>([AgentStudio.Security.RunnerScopes.Claim], StringComparer.Ordinal))
        {
            Projects = [OtherProject],
        };
        using var factory = BuildFactory(otherWatch, reviewer);
        using var http = factory.CreateClient();
        await RegisterAsync(http, Registration(credentialsFile: null));
        var services = factory.Services;
        var workspace = services.GetRequiredService<AgentStudio.Registry.WorkspaceRegistry>().EnsureDefaultWorkspace();
        var projects = services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>();
        if (projects.FindByIdOrDisplayName(ProjectName) is null)
            projects.EnsureProjectForStorage(_watchPath, ProjectName, workspace.Id);
        if (projects.FindByIdOrDisplayName(OtherProject) is null)
            projects.EnsureProjectForStorage(otherWatch, OtherProject, workspace.Id);
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        var foreign = CreatePendingReviewAttempt(authority, "AGT-1", new string('1', 40), Plan(privateRepository: false));
        CreatePendingReviewAttempt(authority, "OTH-1", new string('2', 40), Plan(privateRepository: false),
            project: OtherProject);

        var first = await ClaimAsync(http);
        var second = await ClaimAsync(http);
        var read = await http.GetAsync($"/api/v1/reviews/attempts/{foreign}");

        Assert.Equal("claimed", first.Status);
        Assert.Equal("OTH-1", first.Attempt!.TaskId);
        Assert.Equal("empty", second.Status);
        Assert.Equal(AttemptLifecycleState.Pending, authority.GetReview(foreign)!.State);
        Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
        Assert.Contains("runner-not-claimant", await read.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/api/v1/reviews/attempts/{first.Attempt.AttemptId}")).StatusCode);
    }

    [Fact]
    public async Task Workspace_quota_skips_a_blocked_project_and_claims_a_younger_review_of_another_project()
    {
        var otherWatch = Path.Combine(_workspace, "projects", OtherProject);
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(otherWatch, state));
        SeedTask("AGT-1");
        SeedTask("OTH-1", otherWatch);
        using var factory = BuildFactory(otherWatch);
        using var http = factory.CreateClient();
        await RegisterAsync(http, Registration(credentialsFile: null));
        var services = factory.Services;
        var workspace = services.GetRequiredService<AgentStudio.Registry.WorkspaceRegistry>().EnsureDefaultWorkspace();
        var projects = services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>();
        var blocked = projects.FindByIdOrDisplayName(ProjectName)
            ?? projects.EnsureProjectForStorage(_watchPath, ProjectName, workspace.Id);
        if (projects.FindByIdOrDisplayName(OtherProject) is null)
            projects.EnsureProjectForStorage(otherWatch, OtherProject, workspace.Id);
        services.GetRequiredService<AgentStudio.Quota.WorkspaceQuotaService>()
            .SetLimits(blocked.WorkspaceId, blocked.Id, new AgentStudio.Quota.QuotaLimits(0, null, null));
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        var older = CreatePendingReviewAttempt(authority, "AGT-1", new string('1', 40), Plan(privateRepository: false));
        CreatePendingReviewAttempt(authority, "OTH-1", new string('2', 40), Plan(privateRepository: false),
            project: OtherProject);

        var first = await ClaimAsync(http);
        var second = await ClaimAsync(http);

        // The older attempt of the blocked project is skipped, not leased and
        // deferred: the other project's review is handed out on the same poll.
        Assert.Equal("claimed", first.Status);
        Assert.Equal("OTH-1", first.Attempt!.TaskId);
        Assert.Equal("empty", second.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.QuotaDeferred, second.Reason);
        Assert.Contains("weekly token limit", second.Message!, StringComparison.Ordinal);
        var skipped = authority.GetReview(older)!;
        Assert.Equal(AttemptLifecycleState.Pending, skipped.State);
        Assert.Equal(0, skipped.LastFence);
    }

    [Fact]
    public async Task Repository_visibility_change_replans_queued_review_attempts()
    {
        SeedTask("WEB-23");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var queued = CreatePendingReviewAttempt(
            authority, "WEB-23", new string('3', 40), Plan(privateRepository: false));

        var flipped = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/repository-visibility", new { visibility = "private" });
        var replanned = authority.GetReview(queued)!.Subject.Plan!;
        var reverted = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/repository-visibility", new { visibility = "public" });

        Assert.Equal(HttpStatusCode.OK, flipped.StatusCode);
        Assert.True(replanned.PrivateRepository);
        Assert.Equal(HttpStatusCode.OK, reverted.StatusCode);
        Assert.False(authority.GetReview(queued)!.Subject.Plan!.PrivateRepository);
    }

    [Fact]
    public void Registered_read_key_is_admitted_only_with_a_fresh_ready_proof()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 13, 9, 0, 0, TimeSpan.Zero));
        var registry = new V1ReviewExecutorRegistry(clock);
        registry.Register(RunnerId, new Contract.RegisterRunnerRequest(
            RunnerId, "review-host", Instance, "1", Contract.TaskServerProtocol.Current,
            [Contract.ReviewCapabilities.ReviewExecutor, WebsiteKey]));
        void Advertise(string status, int generation) => registry.AdvertiseCapabilities(
            RunnerId,
            new Contract.CapabilityAdvertisementRequest(
                RunnerId, Instance, 2, clock.GetUtcNow().UtcDateTime, 180, generation,
                [
                    new Contract.AdvertisedCapabilityDto(Contract.CapabilityProtocol.ReviewExecutor, "executor"),
                    new Contract.AdvertisedCapabilityDto(WebsiteKey, "source", status),
                ]));

        var unadvertised = registry.AdmittedReviewCapabilities(RunnerId, Instance);
        Advertise("ready", 1);
        var proven = registry.AdmittedReviewCapabilities(RunnerId, Instance);
        clock.Advance(TimeSpan.FromMinutes(10));
        var stale = registry.AdmittedReviewCapabilities(RunnerId, Instance);
        Advertise("unavailable", 2);
        var revoked = registry.AdmittedReviewCapabilities(RunnerId, Instance);

        Assert.DoesNotContain(WebsiteKey, unadvertised);
        Assert.Contains(WebsiteKey, proven);
        Assert.DoesNotContain(WebsiteKey, stale);
        Assert.DoesNotContain(WebsiteKey, revoked);
        Assert.Contains(Contract.ReviewCapabilities.ReviewExecutor, revoked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Coding_host_with_the_read_key_does_not_yield_a_private_review_to_a_keyless_host(
        bool privateRepository)
    {
        // AGT-3077 x AGT-3069: website cards are coded and reviewed on
        // agent-runner-01, the only host with the read key, while kori-review
        // idles without it. Yielding the private review to kori-review, whose
        // claim filter skips it, would leave it unreviewed. A public review
        // still yields, which proves the placement path is live here.
        SeedTask("WEB-28");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        await RegisterAsync(http, Registration(WriteCredentials()), host: "coding-host");
        await RegisterAsync(
            http, Registration(credentialsFile: null), runnerId: "kori-review", host: "kori-host",
            instance: "kori-host:8485");
        var clock = factory.Services.GetRequiredService<TimeProvider>();
        factory.Services.GetRequiredService<V1ReviewExecutorRegistry>().AdvertiseCapabilities(
            RunnerId,
            new Contract.CapabilityAdvertisementRequest(
                RunnerId, Instance, Contract.CapabilityProtocol.CurrentSchemaVersion,
                clock.GetUtcNow().UtcDateTime, 180, 1,
                [new Contract.AdvertisedCapabilityDto(WebsiteKey, "source", "ready")]));
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var website = CreatePendingReviewAttempt(
            authority, "WEB-28", new string('2', 40), Plan(privateRepository));

        var claim = await ClaimAsync(http);

        if (privateRepository)
        {
            Assert.Equal("claimed", claim.Status);
            Assert.Equal(website, claim.Attempt!.AttemptId);
            Assert.Equal("coding-host", claim.Attempt.HostId);
        }
        else
        {
            Assert.Equal("empty", claim.Status);
            Assert.Equal(Contract.ReviewClaimEmptyReasons.DifferentHostPreferred, claim.Reason);
        }
    }

    // AGT-3408: project setting, what GitHub reports through the App (null: no
    // adopted installation lists the repository), and the plan's visibility.
    [Theory]
    [InlineData(null, true, true)]
    [InlineData("public", true, true)]
    [InlineData("private", false, true)]
    [InlineData(null, false, false)]
    [InlineData(null, null, false)]
    [InlineData("private", null, true)]
    public async Task The_plan_follows_what_GitHub_reports_and_never_plans_its_private_repository_public(
        string? setting, bool? githubPrivate, bool privateRepository)
    {
        SeedTask("WEB-30");
        var github = new ListingGitHub(githubPrivate);
        using var factory = BuildFactory(github);
        var broker = UseRepository(factory, setting);
        await broker.RefreshRepositoryVisibilityAsync(default, force: true);
        Assert.Equal(githubPrivate, broker.ReportedPrivate(Website));
        var task = V1ReviewPlaneEndpoints.FindTask(factory.Services.GetRequiredService<TaskScannerService>(), "WEB-30")!;
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>();

        var plan = factory.Services.GetRequiredService<RemoteReviewPlanBuilder>().Build(
            task, repositoryPath: null, settings.Get(ProjectName), "refs/heads/main");

        Assert.Equal(privateRepository, plan.PrivateRepository);
        var facts = V1ReviewPlaneEndpoints.ClaimRepositoryFacts(["WEB-30"],
            factory.Services.GetRequiredService<TaskScannerService>(),
            factory.Services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>(), settings,
            factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectRepositoryVisibility>());
        Assert.Equal(privateRepository, facts["WEB-30"].ProjectPrivate);
    }

    [Fact]
    public async Task An_infrastructure_retry_takes_the_visibility_corrected_after_the_failure()
    {
        // AGT-3408: the failed attempt was planned public; the operator then
        // marked the project private. Its retry must not inherit the old plan.
        SeedTask("WEB-31");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        const string sha = "3131313131313131313131313131313131313131";
        CreatePendingReviewAttempt(authority, "WEB-31", sha, Plan(privateRepository: false));
        var leased = authority.ClaimNextReview(
            RunnerId, "review-host", Instance, 60, Registration(credentialsFile: null)).ReviewAttempt!;
        var failed = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(leased.AttemptId, leased.LastFence, leased.AuthorityEpoch, "settle-web-31"),
            sha, ReviewTerminalOutcome.InfrastructureFailure, "SnapshotUnavailable"));
        Assert.True(failed.Accepted, failed.Message);
        (await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/repository-visibility", new { visibility = "private" })).EnsureSuccessStatusCode();
        Assert.False(authority.GetReview(leased.AttemptId)!.Subject.Plan!.PrivateRepository);

        var successor = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>().CreateFreshSuccessor(
            authority.GetReview(leased.AttemptId)!,
            V1ReviewPlaneEndpoints.FindTask(factory.Services.GetRequiredService<TaskScannerService>(), "WEB-31")!,
            "review-infra-retry:" + leased.AttemptId);

        Assert.True(successor.Accepted, successor.Message);
        Assert.True(successor.ReviewAttempt!.Subject.Plan!.PrivateRepository);
        // The default plan's Codex visual review also needs the checkout-read
        // proof this registration lacks (AGT-4652).
        Assert.Equal([Contract.ReviewCapabilities.CodexCheckoutRead, WebsiteKey],
            authority.ListUnclaimableReviews(Registration(credentialsFile: null)).Single().MissingCapabilities);
    }

    /// <summary>Registers the website as the project's repository and sets its visibility.</summary>
    private static Contract.GitHubApp.GitHubAppBroker UseRepository(WebApplicationFactory<Program> factory, string? visibility)
    {
        var projects = factory.Services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>();
        projects.AddUrl(projects.FindByIdOrDisplayName(ProjectName)!.Id, "Repository", Website);
        factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>()
            .SetRepositoryVisibility(ProjectName, visibility);
        return factory.Services.GetRequiredService<Contract.GitHubApp.GitHubAppBroker>();
    }

    private static async Task RegisterAsync(
        HttpClient http,
        IReadOnlyCollection<string> capabilities,
        string runnerId = RunnerId,
        string host = "review-host",
        string instance = Instance)
    {
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{runnerId}",
            new Contract.RegisterRunnerRequest(
                runnerId, host, instance, "1.0.0", Contract.TaskServerProtocol.Current,
                [.. capabilities]));
        registration.EnsureSuccessStatusCode();
    }

    private static async Task<Contract.ReviewClaimResponse> ClaimAsync(HttpClient http)
    {
        var response = await http.PostAsJsonAsync(
            $"/api/v1/runners/{RunnerId}/review-claims",
            new Contract.ReviewClaimRequest(RunnerId, Instance, 120, 1));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
    }

    private static Contract.ReviewPlanDto Plan(bool privateRepository)
        => new(
            [new Contract.ReviewCommandDto("verify-1", "build-tests", "git", ["status"], TimeoutSeconds: 120)],
            ["build-tests"],
            LibraryVersion: Contract.ReviewLibraryStepPolicy.Version,
            PrivateRepository: privateRepository);

    private HashSet<string> Registration(string? credentialsFile)
        => RunnerProbe.ReviewRegistrationCapabilities(new RunnerOptions
            {
                ServerUrl = "http://127.0.0.1:5031",
                RunnerId = RunnerId,
                RunnerName = RunnerId,
                Hostname = "review-host",
                BackendName = "test",
                Role = "review",
                WorkDir = Path.GetTempPath(),
                ReviewGitCredentialsFile = credentialsFile,
                BaseBranch = "main",
                ClaudeCliBin = "sh",
            }, onPath: _ => true, composeRenderVersion: () => null)
            .ToHashSet(StringComparer.Ordinal);

    private string WriteCredentials()
    {
        Directory.CreateDirectory(_workspace);
        var path = Path.Combine(_workspace, "review-git-credentials");
        // Built at runtime: no credential-shaped literal in source.
        var token = "fixture-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(path, $"https://x-access-token:{token}@github.com/RobertMischke/agent-studio-for-software-website.git\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }

    private AttemptAuthorityService NewAuthority(Func<DateTime>? utcNow = null)
    {
        Directory.CreateDirectory(_workspace);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace,
        }).Build();
        return new AttemptAuthorityService(config, NullLogger<AttemptAuthorityService>.Instance, utcNow);
    }

    private static string CreatePendingReviewAttempt(
        AttemptAuthorityService authority, string taskKey, string sha, Contract.ReviewPlanDto? plan,
        string? repositoryUrl = Website, string project = ProjectName)
    {
        var run = authority.AcquireRun(
            taskKey, project, null, "coding-runner", "coding-host", 60, "acquire-" + taskKey).RunAttempt!;
        var envelope = new Contract.ImmutableResultEnvelope(
            run.RepositoryId, run.AttemptId, new string('0', 40), sha,
            "refs/agent-studio/results/" + run.AttemptId, null, new string('1', 64));
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle-" + taskKey),
            Outcome = "done",
            ResultSha = sha,
            ResultEnvelope = envelope,
            ResultEnvelopeDigest = Contract.ResultEnvelopeDigest.Compute(envelope),
        });
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, project, sha, run.AttemptId, "requirements-hash", "policy-hash", [],
            "review-create-" + taskKey, RepositoryUrl: repositoryUrl, Plan: plan));
        Assert.True(created.Accepted, created.Message);
        return created.ReviewAttempt!.AttemptId;
    }

    private void SeedTask(string taskKey, string? watchPath = null)
    {
        var taskFolder = Path.Combine(watchPath ?? _watchPath, TaskStates.AutoReview, taskKey);
        Directory.CreateDirectory(taskFolder);
        File.WriteAllText(
            Path.Combine(taskFolder, "task.json"),
            System.Text.Json.JsonSerializer.Serialize(new
            {
                id = taskKey,
                key = taskKey,
                title = "Private website review",
                state = TaskStates.AutoReview,
                order = 1,
                agent = "codex",
                kind = TaskKinds.Task,
            }));
        File.WriteAllText(Path.Combine(taskFolder, "prompt.md"), "Review the delivery.");
        File.WriteAllText(Path.Combine(taskFolder, "status.md"), "Result: pending.");
    }

    private WebApplicationFactory<Program> BuildFactory(ListingGitHub github) =>
        BuildFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            // The host's own token refresh would write a process-wide Git credential store.
            var credentialWorker = services.FirstOrDefault(descriptor =>
                descriptor.ImplementationType == typeof(AgentStudio.GitHubApp.GitHubAppHostCredentialService));
            if (credentialWorker is not null) services.Remove(credentialWorker);
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero));
            services.AddSingleton(new Contract.GitHubApp.GitHubAppBroker(
                new Contract.GitHubApp.GitHubAppClient(new HttpClient(github), clock),
                new ConnectedVault(),
                new FixedCatalog(Website),
                clock));
        }));

    private WebApplicationFactory<Program> BuildFactory(string? otherWatchPath = null,
        AgentStudio.Security.RunnerPrincipal? runner = null) =>
        new TestHostFactory()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
                if (runner is not null)
                    builder.ConfigureServices(services => services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter>(
                        new RunnerPrincipalInjection(runner, "/api/v1/runners", "/api/v1/reviews")));
                var settings = new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _workspace,
                    ["WatchPaths:0:Name"] = ProjectName,
                    ["WatchPaths:0:Path"] = _watchPath,
                    ["WatchPaths:0:RootPath"] = _watchPath,
                    ["WatchPaths:0:RepositoryPath"] = _watchPath,
                    ["ReviewDecisionOrchestrator:Enabled"] = "false",
                };
                if (otherWatchPath is not null)
                {
                    settings["WatchPaths:1:Name"] = OtherProject;
                    settings["WatchPaths:1:Path"] = otherWatchPath;
                    settings["WatchPaths:1:RootPath"] = otherWatchPath;
                    settings["WatchPaths:1:RepositoryPath"] = otherWatchPath;
                }
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            });

    /// <summary>A connected App with one adopted installation.</summary>
    private sealed class ConnectedVault : Contract.GitHubApp.IGitHubAppVault
    {
        private static readonly string Key = CreateKey();

        private static string CreateKey()
        {
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            return rsa.ExportRSAPrivateKeyPem();
        }

        public Task<Contract.GitHubApp.GitHubAppConnection?> LoadConnectionAsync(CancellationToken ct)
            => Task.FromResult<Contract.GitHubApp.GitHubAppConnection?>(new(
                1, "slug", "name", "client", "owner", "https://github.com/apps/slug", DateTime.UnixEpoch, "owner",
                ["contents"], [new Contract.GitHubApp.GitHubAppInstallation(11, "RobertMischke", "User", DateTime.UnixEpoch, "owner")]));
        public Task SaveConnectionAsync(Contract.GitHubApp.GitHubAppConnection connection, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteConnectionAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<Contract.GitHubApp.GitHubAppSecrets?> ReadSecretsAsync(CancellationToken ct)
            => Task.FromResult<Contract.GitHubApp.GitHubAppSecrets?>(new(Key, "client-secret"));
        public Task WriteSecretsAsync(Contract.GitHubApp.GitHubAppSecrets secrets, string actor, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteSecretsAsync(string actor, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FixedCatalog(string url) : Contract.GitHubApp.IRegisteredRepositoryCatalog
    {
        public Task<IReadOnlyList<Contract.GitHubApp.RegisteredRepository>> ListAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<Contract.GitHubApp.RegisteredRepository>>([new(ProjectName, url)]);
    }

    /// <summary>GitHub's installation listing: the website with the given private flag, or nothing.</summary>
    private sealed class ListingGitHub(bool? websitePrivate) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            object body = path switch
            {
                _ when path.EndsWith("/access_tokens", StringComparison.Ordinal) => new
                {
                    token = "listing-" + Guid.NewGuid().ToString("N"),
                    expires_at = "2026-11-02T10:00:00Z",
                    permissions = new Dictionary<string, string> { ["metadata"] = "read" },
                },
                "/installation/repositories" => new
                {
                    repositories = websitePrivate is { } flag
                        ? new[] { new { name = "agent-studio-for-software-website", @private = flag, owner = new { login = "RobertMischke" } } }
                        : [],
                },
                _ when path.EndsWith("/installation", StringComparison.Ordinal) => new { id = 11 },
                "/installation/token" => new { },
                _ => throw new InvalidOperationException("Unscripted GitHub call: " + path),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }
}
