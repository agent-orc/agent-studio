using System.Net.Http.Json;
using System.Text.Json;

using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4803: on 7 December 2026 kori-review, kori-review-2 and kori-review-3
/// answered <c>different-review-host-preferred</c> from 09:52 to 12:57 UTC and
/// started no review. runner-01 counted as the idle alternative because it had
/// a free review slot, while it ran at load 40.8 on 12 cores with its coding
/// load gate closed. KORI ran at load 4.5 on 28 cores.
/// </summary>
public sealed class ReviewHostLoadPlacementTests : IDisposable
{
    private const string ProjectName = "kori-project";
    private const string TaskKey = "AGT-KORI-REVIEW";
    private const string ResultSha = "4803480348034803480348034803480348034803";
    private const string RepositoryUrl = "https://example.invalid/agent-studio.git";
    private const string CodingHost = "kori";
    private const string KoriReview = "kori-review";
    private const string Runner01 = "runner-01";
    private const string Runner01Review = "runner-01-review";

    private static readonly string[] ReviewExecutorCapabilities =
    [
        Contract.ReviewCapabilities.ReviewExecutor,
        Contract.ReviewCapabilities.BaselineComparison,
        Contract.ReviewCapabilities.DependencyPreparation,
        Contract.ReviewCapabilities.GitMaterialization,
        Contract.ReviewCapabilities.SemanticReview,
        Contract.ReviewCapabilities.LibraryStepV1,
        Contract.ReviewCapabilities.ToolStepDependencies,
        Contract.CapabilityProtocol.CliExecution(CliTypes.Codex),
        Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Codex),
    ];

    private readonly string _workspace = Path.Combine(
        Path.GetTempPath(), "atp-review-host-load-" + Guid.NewGuid().ToString("N"));
    private readonly string _watchPath;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 7, 9, 52, 0, TimeSpan.Zero));
    private long _generation;

    public ReviewHostLoadPlacementTests()
    {
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
        // The task scanner indexes the card when the factory starts.
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = TaskKey,
            ["key"] = TaskKey,
            ["title"] = "Review a KORI-coded card",
            ["state"] = TaskStates.AutoReview,
            ["order"] = 1,
            ["agent"] = "claude",
            ["kind"] = TaskKinds.Task,
            ["enteredLaneAt"] = Now,
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Build and verify.");
        File.WriteAllText(Path.Combine(folder, "status.md"), "Result: pending.");
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // runner-01 on 7 December: 12 cores at load 40.8, coding load gate closed.
    private Contract.HostTelemetrySnapshotDto Overloaded(bool gateClosed = true, double cpu = 100) => new(
        Now, cpu, 40.8, 38.2, 30.1, null, null, null, null, null, null, 12, 9,
        ClaimLoadGate: gateClosed ? new Contract.ClaimLoadGateDto("closed", 3.4, 1.5, 600, Now.AddMinutes(-30), 9) : null);

    // KORI on 7 December: 28 cores at load 4.5.
    private Contract.HostTelemetrySnapshotDto Idle() => new(
        Now, 16, 4.5, 4.1, 3.9, null, null, null, null, null, null, 28, 0,
        ClaimLoadGate: new Contract.ClaimLoadGateDto("open", 0.16, 1.5, 0, null, 0));

    [Fact]
    public async Task Overloaded_alternative_does_not_hold_the_review_from_its_coding_host()
    {
        using var factory = BuildFactory();
        using var http = Client(factory);
        var attempt = SeedReview(factory.Services);
        await RegisterAsync(http, Runner01Review, Runner01, Overloaded());
        await RegisterAsync(http, KoriReview, CodingHost, Idle());

        var claim = await ClaimAsync(http, KoriReview);

        Assert.True(claim.Status == "claimed", claim.Message ?? claim.Reason);
        Assert.Equal(attempt, claim.Attempt!.AttemptId);
        Assert.Equal(CodingHost, claim.Lease!.HostId);
        Assert.Equal(Contract.ReviewHostPlacementReasons.OtherHostsLoaded, claim.Placement!.Reason);
        Assert.Equal("admit", claim.Placement.Decision);
        Assert.Contains("runner-01: load gate closed at 3.4 per core", claim.Placement.Detail);
        Assert.Contains("load 40.8 on 12 cores", claim.Placement.Detail);

        // studio-op why reads the same verdict from the review queue snapshot.
        var placement = Assert.Single(factory.Services.GetRequiredService<AutoReviewQueueStagnationWatchdog>()
            .Refresh(Now).ReviewPlacements);
        Assert.Equal(TaskKey, placement.TaskKey);
        Assert.Equal(Contract.ReviewHostPlacementReasons.OtherHostsLoaded, placement.Placement.Reason);
    }

    [Fact]
    public async Task Alternative_above_its_cpu_target_with_an_open_gate_does_not_hold_the_review()
    {
        using var factory = BuildFactory();
        using var http = Client(factory);
        SeedReview(factory.Services);
        await RegisterAsync(http, Runner01Review, Runner01, Overloaded(gateClosed: false, cpu: 92));
        await RegisterAsync(http, KoriReview, CodingHost, Idle());

        var claim = await ClaimAsync(http, KoriReview);

        Assert.True(claim.Status == "claimed", claim.Message ?? claim.Reason);
        Assert.Contains("runner-01: CPU 92% above its 80% target", claim.Placement!.Detail);
    }

    [Fact]
    public async Task Idle_alternative_still_holds_the_review_and_the_answer_names_it()
    {
        using var factory = BuildFactory();
        using var http = Client(factory);
        SeedReview(factory.Services);
        await RegisterAsync(http, Runner01Review, Runner01, Idle());
        await RegisterAsync(http, KoriReview, CodingHost, Idle());

        var claim = await ClaimAsync(http, KoriReview);

        Assert.Equal("empty", claim.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.DifferentHostPreferred, claim.Reason);
        Assert.Equal("yield-to-other-host", claim.Placement!.Decision);
        Assert.Equal(Now, claim.Placement.YieldingSince);
        Assert.Contains("Idle: runner-01: CPU 16% within its 80% target", claim.Message);

        var other = await ClaimAsync(http, Runner01Review);
        Assert.True(other.Status == "claimed", other.Message ?? other.Reason);
        Assert.Equal(Runner01, other.Lease!.HostId);
        Assert.Null(other.Placement);
    }

    [Fact]
    public async Task Required_different_host_still_waits_for_another_host_even_when_it_is_overloaded()
    {
        using var factory = BuildFactory();
        using var http = Client(factory);
        factory.Services.GetRequiredService<ProjectSettingsService>().SetRequireDifferentReviewHost(ProjectName, true);
        SeedReview(factory.Services);
        await RegisterAsync(http, Runner01Review, Runner01, Overloaded());
        await RegisterAsync(http, KoriReview, CodingHost, Idle());

        var claim = await ClaimAsync(http, KoriReview);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.DifferentHostRequired, claim.Reason);
        Assert.Equal("wait-for-required-host", claim.Placement!.Decision);

        // The preference wait never lifts a required separation.
        _time.Advance(Contract.ReviewHostPlacementPolicy.PreferenceWait + TimeSpan.FromMinutes(1));
        await RegisterAsync(http, Runner01Review, Runner01, Overloaded());
        await RegisterAsync(http, KoriReview, CodingHost, Idle());
        var later = await ClaimAsync(http, KoriReview);
        Assert.Equal("empty", later.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.DifferentHostRequired, later.Reason);
    }

    [Fact]
    public async Task Coding_host_takes_the_review_when_the_idle_alternative_does_not_claim_it_within_the_wait()
    {
        using var factory = BuildFactory();
        using var http = Client(factory);
        var attempt = SeedReview(factory.Services);
        await RegisterAsync(http, Runner01Review, Runner01, Idle());
        await RegisterAsync(http, KoriReview, CodingHost, Idle());
        var first = await ClaimAsync(http, KoriReview);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.DifferentHostPreferred, first.Reason);
        var yieldedAt = Now;

        // Within the wait the review stays reserved for the idle host.
        _time.Advance(Contract.ReviewHostPlacementPolicy.PreferenceWait - TimeSpan.FromSeconds(30));
        await RegisterAsync(http, Runner01Review, Runner01, Idle());
        await RegisterAsync(http, KoriReview, CodingHost, Idle());
        var inside = await ClaimAsync(http, KoriReview);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.DifferentHostPreferred, inside.Reason);
        Assert.Equal(yieldedAt, inside.Placement!.YieldingSince);

        _time.Advance(TimeSpan.FromSeconds(30));
        await RegisterAsync(http, Runner01Review, Runner01, Idle());
        await RegisterAsync(http, KoriReview, CodingHost, Idle());
        var expired = await ClaimAsync(http, KoriReview);

        Assert.True(expired.Status == "claimed", expired.Message ?? expired.Reason);
        Assert.Equal(attempt, expired.Attempt!.AttemptId);
        Assert.Equal(CodingHost, expired.Lease!.HostId);
        Assert.Equal(Contract.ReviewHostPlacementReasons.PreferenceExpired, expired.Placement!.Reason);
        Assert.Equal(yieldedAt, expired.Placement.YieldingSince);
    }

    [Fact]
    public async Task Coding_host_reviews_when_no_other_host_is_registered()
    {
        using var factory = BuildFactory();
        using var http = Client(factory);
        SeedReview(factory.Services);
        await RegisterAsync(http, KoriReview, CodingHost, Idle());

        var claim = await ClaimAsync(http, KoriReview);

        Assert.True(claim.Status == "claimed", claim.Message ?? claim.Reason);
        Assert.Equal(Contract.ReviewHostPlacementReasons.NoOtherHost, claim.Placement!.Reason);
    }

    // AGT-5630: on 28 December 2026 runner-01 was draining, its own claims were
    // refused, and KORI still held its reviews for it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Draining_alternative_does_not_hold_the_review_from_its_coding_host(bool switchStarted)
    {
        using var factory = BuildFactory();
        using var http = Client(factory);
        var attempt = SeedReview(factory.Services);
        await RegisterAsync(http, Runner01Review, Runner01, Idle());
        await RegisterAsync(http, KoriReview, CodingHost, Idle());
        RegisterIdentity(factory.Services, Runner01Review);
        await PostClientAsync(http, Runner01Review, "drain");
        if (switchStarted) await PostClientAsync(http, Runner01Review, "deploy-switch");
        Assert.Equal(Contract.ReviewClaimEmptyReasons.ExecutorDraining, (await ClaimAsync(http, Runner01Review)).Reason);

        var claim = await ClaimAsync(http, KoriReview);

        Assert.True(claim.Status == "claimed", claim.Message ?? claim.Reason);
        Assert.Equal(attempt, claim.Attempt!.AttemptId);
        Assert.Equal(CodingHost, claim.Lease!.HostId);
        Assert.Equal(Contract.ReviewHostPlacementReasons.NoOtherHost, claim.Placement!.Reason);
    }

    [Fact]
    public async Task Resumed_alternative_is_preferred_again()
    {
        using var factory = BuildFactory();
        using var http = Client(factory);
        SeedReview(factory.Services);
        await RegisterAsync(http, Runner01Review, Runner01, Idle());
        await RegisterAsync(http, KoriReview, CodingHost, Idle());
        RegisterIdentity(factory.Services, Runner01Review);
        await PostClientAsync(http, Runner01Review, "drain");
        await PostClientAsync(http, Runner01Review, "deploy-switch");
        await PostClientAsync(http, Runner01Review, "resume");

        var claim = await ClaimAsync(http, KoriReview);

        Assert.Equal("empty", claim.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.DifferentHostPreferred, claim.Reason);
        var other = await ClaimAsync(http, Runner01Review);
        Assert.True(other.Status == "claimed", other.Message ?? other.Reason);
        Assert.Equal(Runner01, other.Lease!.HostId);
    }

    [Theory]
    [InlineData(false, false, true, false, ReviewHostPlacementDecisionName.Yield)]
    [InlineData(false, false, true, true, ReviewHostPlacementDecisionName.Admit)]
    [InlineData(false, false, false, false, ReviewHostPlacementDecisionName.Admit)]
    [InlineData(false, true, true, true, ReviewHostPlacementDecisionName.Wait)]
    [InlineData(true, false, true, true, ReviewHostPlacementDecisionName.Admit)]
    public void Preference_wait_ends_a_yield_but_never_a_required_separation(
        bool differentHosts, bool required, bool otherIdle, bool expired, ReviewHostPlacementDecisionName expected)
    {
        var decision = Contract.ReviewHostPlacementPolicy.Decide(
            CodingHost, differentHosts ? Runner01 : CodingHost, required, otherIdle, expired);

        Assert.Equal(expected switch
        {
            ReviewHostPlacementDecisionName.Yield => Contract.ReviewHostPlacementDecision.YieldToOtherHost,
            ReviewHostPlacementDecisionName.Wait => Contract.ReviewHostPlacementDecision.WaitForRequiredHost,
            _ => Contract.ReviewHostPlacementDecision.Admit,
        }, decision);
    }

    public enum ReviewHostPlacementDecisionName { Admit, Yield, Wait }

    [Fact]
    public void Preference_expires_after_the_wait_and_not_before()
    {
        var since = Now;
        Assert.False(Contract.ReviewHostPlacementPolicy.PreferenceExpired(null, since.AddHours(3)));
        Assert.False(Contract.ReviewHostPlacementPolicy.PreferenceExpired(
            since, since + Contract.ReviewHostPlacementPolicy.PreferenceWait - TimeSpan.FromSeconds(1)));
        Assert.True(Contract.ReviewHostPlacementPolicy.PreferenceExpired(
            since, since + Contract.ReviewHostPlacementPolicy.PreferenceWait));
    }

    [Fact]
    public void Load_policy_reads_the_gate_and_the_cpu_target_and_ignores_stale_or_missing_readings()
    {
        ReviewHostLoadVerdict Evaluate(Contract.HostTelemetrySnapshotDto? telemetry, int? target = null, string? ramp = null)
            => ReviewHostLoadPolicy.Evaluate([new ReviewHostLoadReading("runner", telemetry, target, ramp)], Now);

        Assert.True(Evaluate(Overloaded()).Loaded);
        Assert.True(Evaluate(Overloaded(gateClosed: false, cpu: 81)).Loaded);
        Assert.False(Evaluate(Overloaded(gateClosed: false, cpu: 80)).Loaded);
        // The operator's own target applies, clamped like coding admission.
        Assert.False(Evaluate(Overloaded(gateClosed: false, cpu: 90), target: 95).Loaded);
        Assert.True(Evaluate(Overloaded(gateClosed: false, cpu: 60), target: 10).Loaded);
        // An aggressive ramp ignores the CPU target for coding, so here too; a closed gate still counts.
        Assert.False(Evaluate(Overloaded(gateClosed: false, cpu: 99), ramp: RunnerRampStrategies.Aggressive).Loaded);
        Assert.True(Evaluate(Overloaded(), ramp: RunnerRampStrategies.Aggressive).Loaded);
        Assert.False(Evaluate(Idle()).Loaded);
        Assert.False(Evaluate(null).Loaded);
        Assert.False(Evaluate(Overloaded() with { ObservedAt = Now - ReviewHostLoadPolicy.TelemetryFreshFor - TimeSpan.FromSeconds(1) }).Loaded);

        // A coding identity's closed gate rules out the review identity on the same host.
        var host = ReviewHostLoadPolicy.Evaluate(
        [
            new ReviewHostLoadReading("runner-01-review", Idle(), null, null),
            new ReviewHostLoadReading("runner-01-coding", Overloaded(), null, null),
        ], Now);
        Assert.True(host.Loaded);
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return http;
    }

    private static async Task<Contract.ReviewClaimResponse> ClaimAsync(HttpClient http, string runner)
    {
        using var response = await http.PostAsJsonAsync($"/api/v1/runners/{runner}/review-claims",
            new Contract.ReviewClaimRequest(runner, runner + ":1"));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
    }

    // The drain is set on the runner's client identity, as on a real host.
    private static void RegisterIdentity(IServiceProvider services, string runner)
        => Assert.Equal(runner, services.GetRequiredService<AgentStudio.Clients.ClientIdentityStore>()
            .Register(new RegisterClientRequest { DisplayName = runner, Kind = "service" }).Id);

    private static async Task PostClientAsync(HttpClient http, string runner, string action)
    {
        using var response = await http.PostAsync($"/api/clients/{runner}/{action}", null);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task RegisterAsync(HttpClient http, string runner, string host,
        Contract.HostTelemetrySnapshotDto telemetry)
    {
        var instance = runner + ":1";
        (await http.PutAsJsonAsync($"/api/v1/runners/{runner}",
            new Contract.RegisterRunnerRequest(runner, host, instance, "1.0.0",
                Contract.TaskServerProtocol.Current, ReviewExecutorCapabilities))).EnsureSuccessStatusCode();
        (await http.PutAsJsonAsync($"/api/v1/runners/{runner}/capabilities", new Contract.CapabilityAdvertisementRequest(
            runner, instance, Contract.CapabilityProtocol.CurrentSchemaVersion,
            Now, 300, ++_generation,
            [new(Contract.ReviewCapabilities.CodexCheckoutRead, "review", "ready")],
            Telemetry: telemetry))).EnsureSuccessStatusCode();
    }

    private string SeedReview(IServiceProvider services)
    {
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(RepositoryUrl)!;
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        var run = authority.AcquireRun(TaskKey, repositoryId, null, "kori-coding", CodingHost, 120,
            "seed-kori-run").RunAttempt!;
        Assert.True(authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "seed-kori-completion"),
            Outcome = "done",
            ResultSha = ResultSha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(
                repositoryId, run.AttemptId, "4136f00d4136f00d4136f00d4136f00d4136f00d", ResultSha,
                "refs/heads/agent-studio/results/kori-review", null, new string('a', 64),
                RepositoryUrl: RepositoryUrl),
        }).Accepted);
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey, repositoryId, ResultSha, run.AttemptId, "requirements", "policy", [],
            "seed-kori-review", RepositoryUrl: RepositoryUrl));
        Assert.True(created.Accepted);
        return created.ReviewAttempt!.AttemptId;
    }

    private WebApplicationFactory<Program> BuildFactory() =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _workspace,
                        ["Security:Profile"] = "local",
                        ["AllowedHosts"] = "*",
                        ["WatchPaths:0:Name"] = ProjectName,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _watchPath,
                        ["WatchPaths:0:RepositoryPath"] = _watchPath,
                        ["ReviewDecisionOrchestrator:Enabled"] = "false",
                        ["Runner:ReviewInfrastructureRetry:Enabled"] = "false",
                    }));
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.AddSingleton<TimeProvider>(_time);
                    services.RemoveAll<AttemptAuthorityService>();
                    services.AddSingleton(provider => new AttemptAuthorityService(
                        provider.GetRequiredService<IConfiguration>(),
                        provider.GetRequiredService<ILogger<AttemptAuthorityService>>(),
                        () => _time.GetUtcNow().UtcDateTime,
                        provider.GetRequiredService<IAtomicJsonFileWriter>()));
                });
            });
}
