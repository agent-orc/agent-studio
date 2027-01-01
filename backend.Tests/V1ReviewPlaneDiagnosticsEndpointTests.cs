using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// What the diagnostics tests of the v1 review-plane mount have in common: the
/// project, the instance and the requests a review executor sends. Each test
/// has a runner id of its own, so tests on one host never meet in the
/// executor registry.
/// </summary>
public abstract class V1ReviewPlaneDiagnosticsTestBase
{
    protected const string ProjectName = "agent-runner-01";
    protected const string Instance = "review-host:7373";

    protected string RunnerId { get; } = "review-runner-diagnostics-" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>The watch path of <see cref="ProjectName"/>.</summary>
    protected abstract string WatchPath { get; }

    protected string FailurePath(string runnerId)
        => $"/api/v1/runners/{runnerId}/capability-failures";

    protected string OutboxPath(string runnerId)
        => $"/api/v1/runners/{runnerId}/outbox-status";

    protected Contract.CapabilityFailureRequest Failure(
        string capabilityKey,
        string classification,
        string idempotencyKey,
        DateTime occurredAt)
        => new(
            RunnerId,
            Instance,
            capabilityKey,
            classification,
            "The review workspace could not be materialized.",
            occurredAt,
            idempotencyKey,
            "review",
            "rat_diagnostics",
            7);

    protected Contract.RunnerOutboxStatusRequest Outbox(
        long lastSequence,
        long acknowledged,
        int backlog,
        long? oldestUnacknowledged)
        => new(
            Instance,
            lastSequence,
            acknowledged,
            backlog,
            oldestUnacknowledged,
            "pending",
            "run-diagnostics",
            null,
            DateTime.UtcNow);

    protected async Task RegisterReviewExecutorAsync(HttpClient http)
    {
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            new Contract.RegisterRunnerRequest(
                RunnerId,
                "review-host",
                Instance,
                "1.0.0",
                Contract.TaskServerProtocol.Current,
                [
                    Contract.ReviewCapabilities.ReviewExecutor,
                    Contract.ReviewCapabilities.BaselineComparison,
                    Contract.ReviewCapabilities.DependencyPreparation,
                    Contract.ReviewCapabilities.GitMaterialization,
                    Contract.ReviewCapabilities.SemanticReview,
                ]));
        registration.EnsureSuccessStatusCode();
    }

    protected async Task RegisterReviewExecutor(HttpClient http)
    {
        var registration = await http.PutAsJsonAsync($"/api/v1/runners/{RunnerId}", Registration(Instance));
        registration.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Advertises a review host snapshot with headroom: an unthrottled 12-core
    /// plane, load 4 on 12 cores and 42 of 62 GB available, observed on the
    /// advisor's clock so it counts as fresh.
    /// </summary>
    protected Task AdvertiseReviewHostHeadroom(HttpClient http, TimeProvider clock)
        => AdvertiseReviewHost(http, clock, RunnerId, load1: 4);

    /// <summary>
    /// Advertises one host snapshot for <paramref name="runnerId"/> on the
    /// advisor's clock: 12 cores, 42 of 62 GB available and, unless
    /// <paramref name="reviewPlane"/> is false, an unthrottled 12-core review
    /// plane. <paramref name="kernelId"/> places it on a shared kernel.
    /// </summary>
    protected async Task AdvertiseReviewHost(HttpClient http, TimeProvider clock, string runnerId,
        double load1, string? kernelId = null, bool reviewPlane = true)
    {
        var observedAt = clock.GetUtcNow().UtcDateTime;
        var advertisement = await http.PostAsJsonAsync(
            $"/api/v1/runners/{runnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(
                runnerId,
                Instance,
                Contract.CapabilityProtocol.CurrentSchemaVersion,
                observedAt,
                180,
                1,
                [new Contract.AdvertisedCapabilityDto(Contract.CapabilityProtocol.DotNet, "toolchain")],
                Telemetry: new Contract.HostTelemetrySnapshotDto(
                    observedAt,
                    CpuPercent: null,
                    Load1: load1,
                    Load5: null,
                    Load15: null,
                    MemoryUsedBytes: 20L << 30,
                    MemoryTotalBytes: 62L << 30,
                    SwapInBytesPerSecond: null,
                    SwapOutBytesPerSecond: null,
                    CpuStealPercent: null,
                    IoWaitPercent: null,
                    CpuCores: 12,
                    ActiveSlots: 1,
                    ReviewPlane: reviewPlane
                        ? new Contract.ReviewPlaneBudgetDto(
                            observedAt, "1200000 100000", 12, 1200, 12, 2.4, 480, 3, 900, 0, false)
                        : null,
                    Placement: kernelId is null ? null
                        : new Contract.HostPlacementDto(Contract.HostPlacementKinds.Container, KernelId: kernelId))));
        advertisement.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// A settled run and a pending review for <paramref name="taskKey"/>. The
    /// card carries the test's runner id, so the attempts and their idempotency
    /// keys never meet those of another test on a shared host.
    /// </summary>
    protected void CreatePendingReviewAttempt(AttemptAuthorityService authority, string taskKey, string sha)
    {
        taskKey = $"{taskKey}-{RunnerId}";
        var run = authority.AcquireRun(
            taskKey, ProjectName, null, "coding-runner", "coding-host", 60, "acquire-" + taskKey).RunAttempt!;
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle-" + taskKey),
            Outcome = "done",
            ResultSha = sha,
        });
        authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, ProjectName, sha, run.AttemptId, "requirements-hash", "policy-hash", [], "review-create-" + taskKey));
    }

    protected Contract.RegisterRunnerRequest Registration(
        string instanceId,
        IReadOnlyList<Contract.RunnerActiveAttempt>? activeAttempts = null)
        => new(
            RunnerId,
            "review-host",
            instanceId,
            "1.0.0",
            Contract.TaskServerProtocol.Current,
            [
                Contract.ReviewCapabilities.ReviewExecutor,
                Contract.ReviewCapabilities.BaselineComparison,
                Contract.ReviewCapabilities.DependencyPreparation,
                Contract.ReviewCapabilities.GitMaterialization,
                Contract.ReviewCapabilities.SemanticReview,
            ],
            ActiveAttempts: activeAttempts);

    protected string SeedTask(string taskKey)
    {
        var taskFolder = Path.Combine(WatchPath, TaskStates.AutoReview, taskKey);
        Directory.CreateDirectory(taskFolder);
        File.WriteAllText(
            Path.Combine(taskFolder, "task.json"),
            JsonSerializer.Serialize(new
            {
                id = taskKey,
                key = taskKey,
                title = "Restart visibility",
                state = TaskStates.AutoReview,
                order = 1,
                agent = "codex",
                kind = TaskKinds.Task,
            }));
        File.WriteAllText(Path.Combine(taskFolder, "prompt.md"), "Preserve review work.");
        File.WriteAllText(Path.Combine(taskFolder, "status.md"), "Result: pending.");
        return taskFolder;
    }

    protected async Task<Contract.ReviewClaimResponse> ClaimAsync(HttpClient http)
    {
        var response = await http.PostAsJsonAsync(
            $"/api/v1/runners/{RunnerId}/review-claims",
            new Contract.ReviewClaimRequest(RunnerId, Instance, 120, 1));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
    }

    /// <summary>
    /// Stamps an authenticated Runner principal, when there is one, on every request. The local
    /// profile never authenticates one, so this is the only way to exercise the
    /// v1 mount's per-route identity guard from an in-process client.
    /// </summary>
    protected sealed class RunnerPrincipalStartupFilter(Func<string?> runnerId) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (runnerId() is { } id)
                {
                    context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] = new RunnerPrincipal(
                        id,
                        id,
                        "test-credential",
                        new HashSet<string>(StringComparer.Ordinal));
                }
                await nextMiddleware(context);
            });
            next(app);
        };
    }
}

/// <summary>
/// The monolith's v1 review-plane mount must answer the runner's diagnostic
/// routes instead of 404-ing them: an unmounted
/// <c>POST /api/v1/runners/{id}/capability-failures</c> is what turned a single
/// infrastructure failure into a crash loop and left the Review Unit paused
/// (AGT-2374). These tests pin the two diagnostic routes, the executor pause a
/// drained capability causes, and the registration/advertisement that lifts it
/// again.
///
/// <para>The tests share one host (AGT-3861): each registers its own runner id,
/// reads only that runner's snapshot and gets a parallelism advisor of its
/// own, and <see cref="Host.Reset"/> empties the project and the review queue
/// and drops the runner principal and baseline a test chose. The tests that
/// restart the monolith are in <see cref="V1ReviewPlaneDiagnosticsOwnHostTests"/>.</para>
/// </summary>
[TestCaseOrderer(SharedHostTestOrder.TypeName, SharedHostTestOrder.AssemblyName)]
public sealed class V1ReviewPlaneDiagnosticsEndpointTests
    : V1ReviewPlaneDiagnosticsTestBase, IClassFixture<V1ReviewPlaneDiagnosticsEndpointTests.Host>
{
    private readonly Host _host;

    public V1ReviewPlaneDiagnosticsEndpointTests(Host host)
    {
        _host = host;
        host.Reset();
    }

    protected override string WatchPath => _host.WatchPath;

    /// <summary>The local-profile host over <see cref="V1ReviewPlaneDiagnosticsTestBase.ProjectName"/>.</summary>
    public sealed class Host() : SharedTestHost("atp-v1-diagnostics-")
    {
        private const string BaselineParallelism = "AutoReviewQueueAdaptiveParallelism:BaselineParallelism";
        private string? _runnerPrincipalId;
        private AdaptiveReviewParallelismAdvisor? _advisor;

        public string WatchPath => Path.Combine(Root, "projects", ProjectName);

        protected override void ConfigureHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = Root,
                ["WatchPaths:0:Name"] = ProjectName,
                ["WatchPaths:0:Path"] = WatchPath,
                ["WatchPaths:0:RootPath"] = WatchPath,
                ["WatchPaths:0:RepositoryPath"] = WatchPath,
                ["ReviewDecisionOrchestrator:Enabled"] = "false",
            }));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new RunnerPrincipalStartupFilter(() => _runnerPrincipalId));
                // Resolved per request, so each test reads the advisor Ready made.
                // The one the host starts as a hosted service at boot keeps
                // refreshing itself and is never read by a test.
                services.RemoveAll<AdaptiveReviewParallelismAdvisor>();
                services.AddTransient(provider => _advisor ??= NewAdvisor(provider, null));
            });
        }

        public override Task InitializeAsync()
        {
            CreateLanes();
            return base.InitializeAsync();
        }

        /// <summary>
        /// Empties every lane, supersedes every open review attempt so the
        /// review queue is empty again, puts back the configured baseline,
        /// drops the test's advisor and stamps no runner principal.
        /// </summary>
        public void Reset()
        {
            _runnerPrincipalId = null;
            Services.GetRequiredService<IConfiguration>()[BaselineParallelism] = null;
            foreach (var entry in new DirectoryInfo(WatchPath).EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo directory) directory.Delete(recursive: true);
                else entry.Delete();
            }
            CreateLanes();
            Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
            Services.GetRequiredService<AttemptAuthorityService>()
                .SupersedeOpenReviewAttempts(_ => "an earlier test on the shared host");
            Services.GetRequiredService<AutoReviewQueueStagnationWatchdog>().Refresh();
            _advisor = null;
        }

        /// <summary>
        /// The host as a test sees it, after a rescan of what the test wrote
        /// so far, with a parallelism advisor of the test's own, started as the
        /// host would start it on <paramref name="baselineParallelism"/> and
        /// <paramref name="advisorClock"/>.
        /// </summary>
        public WebApplicationFactory<Program> Ready(string? runnerPrincipalId, string? baselineParallelism,
            TimeProvider? advisorClock)
        {
            _runnerPrincipalId = runnerPrincipalId;
            Services.GetRequiredService<IConfiguration>()[BaselineParallelism] = baselineParallelism;
            _advisor = NewAdvisor(Services, advisorClock);
            Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
            return Factory;
        }

        private static AdaptiveReviewParallelismAdvisor NewAdvisor(IServiceProvider services, TimeProvider? clock)
            => new(services.GetRequiredService<AutoReviewQueueStagnationWatchdog>(),
                services.GetRequiredService<IConfiguration>(),
                services.GetRequiredService<ILogger<AdaptiveReviewParallelismAdvisor>>(),
                services.GetRequiredService<V1ReviewExecutorRegistry>(),
                clock);

        private void CreateLanes()
        {
            foreach (var state in TaskStates.All)
                Directory.CreateDirectory(Path.Combine(WatchPath, state));
        }
    }

    private WebApplicationFactory<Program> Ready(string? runnerPrincipalId = null, string? baselineParallelism = null,
        TimeProvider? advisorClock = null)
        => _host.Ready(runnerPrincipalId, baselineParallelism, advisorClock);

    private Contract.RunnerCapabilitySnapshotDto OwnSnapshot(WebApplicationFactory<Program> factory)
        => Assert.Single(factory.Services.GetRequiredService<V1ReviewExecutorRegistry>().ListCapabilitySnapshots(),
            snapshot => snapshot.RunnerId == RunnerId);

    [Fact]
    public async Task Reprobe_route_delivers_once_on_each_ok_claim_and_preserves_non_ok_claims()
    {
        var factory = Ready();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var registry = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        var key = Contract.CapabilityProtocol.ProviderAuthentication("codex");
        registry.Register(RunnerId, new Contract.RegisterRunnerRequest(RunnerId, "review-host", Instance,
            "test", Contract.TaskServerProtocol.Current,
            [Contract.ReviewCapabilities.ReviewExecutor, Contract.ReviewCapabilities.BaselineComparison,
                Contract.ReviewCapabilities.DependencyPreparation, Contract.ReviewCapabilities.GitMaterialization,
                Contract.ReviewCapabilities.SemanticReview, key]));
        var route = $"/api/v1/management/remote-hosts/{RunnerId}/capabilities/reprobe";
        Assert.Equal(HttpStatusCode.BadRequest,
            (await http.PostAsJsonAsync(route, new Contract.CapabilityReprobeRequest("provider-auth:missing"))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted,
            (await http.PostAsJsonAsync(route, new Contract.CapabilityReprobeRequest(key))).StatusCode);

        Ready(RunnerId);
        var invalid = await http.PostAsJsonAsync($"/api/v1/runners/{RunnerId}/review-claims",
            new Contract.ReviewClaimRequest(RunnerId, "wrong-instance", 120, 1));
        Assert.NotEqual(HttpStatusCode.OK, invalid.StatusCode);
        Assert.Equal([key], (await ClaimAsync(http)).ReprobeCapabilities);
        Assert.Null((await ClaimAsync(http)).ReprobeCapabilities);

        var codingId = RunnerId + "-coding";
        registry.Register(codingId, new Contract.RegisterRunnerRequest(codingId, "coding-host", "coding:1",
            "test", Contract.TaskServerProtocol.Current,
            [Contract.ReviewCapabilities.CodingExecutor, key]));
        Ready();
        Assert.Equal(HttpStatusCode.Accepted,
            (await http.PostAsJsonAsync($"/api/v1/management/remote-hosts/{codingId}/capabilities/reprobe",
                new Contract.CapabilityReprobeRequest(key))).StatusCode);
        var codingRequest = new RunnerClaimRequest(codingId, codingId, "coding-host", 1, "codex",
            CapabilityInstanceId: "coding:1");
        Ready(codingId);
        var first = await http.PostAsJsonAsync("/api/runner/claim", codingRequest);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstClaim = (await first.Content.ReadFromJsonAsync<JsonElement>());
        Assert.Equal([key], firstClaim.GetProperty("reprobeCapabilities").EnumerateArray()
            .Select(item => item.GetString()));
        var second = await http.PostAsJsonAsync("/api/runner/claim", codingRequest);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondClaim = (await second.Content.ReadFromJsonAsync<JsonElement>());
        Assert.True(!secondClaim.TryGetProperty("reprobeCapabilities", out var requests)
            || requests.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Capability_failure_is_recorded_idempotently_and_drains_the_executor_on_the_second_report()
    {
        var factory = Ready();
        using var http = factory.CreateClient();
        await RegisterReviewExecutorAsync(http);

        var now = DateTime.UtcNow;
        var firstReport = Failure("toolchain:dotnet", "ToolchainUnavailable", "cap-failure-1", now.AddSeconds(-5));

        var first = await http.PostAsJsonAsync(FailurePath(RunnerId), firstReport);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var accepted = await first.Content.ReadFromJsonAsync<Contract.CapabilityFailureResponse>();
        Assert.Equal("accepted", accepted!.Status);
        Assert.Equal("toolchain:dotnet", accepted.CapabilityKey);
        Assert.Equal(Contract.CapabilityHealthStates.Suspect, accepted.HealthState);
        Assert.Null(accepted.CooldownUntil);
        Assert.False(accepted.WholeHostDraining);

        // A replayed idempotency key returns its first verdict and must not
        // advance the state machine - the runner retries reports freely.
        var replay = await http.PostAsJsonAsync(FailurePath(RunnerId), firstReport);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(accepted, await replay.Content.ReadFromJsonAsync<Contract.CapabilityFailureResponse>());

        var second = await http.PostAsJsonAsync(
            FailurePath(RunnerId),
            Failure("toolchain:dotnet", "ToolchainUnavailable", "cap-failure-2", now));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var drained = await second.Content.ReadFromJsonAsync<Contract.CapabilityFailureResponse>();
        Assert.Equal(Contract.CapabilityHealthStates.Draining, drained!.HealthState);
        Assert.NotNull(drained.CooldownUntil);
        Assert.True(drained.CooldownUntil > DateTime.UtcNow);

        // The drained capability pauses this executor's claims instead of feeding
        // it attempts it just reported itself unable to materialize.
        var paused = await ClaimAsync(http);
        Assert.Equal("empty", paused.Status);
        Assert.Contains("paused", paused.Message!, StringComparison.Ordinal);
        Assert.Contains("toolchain:dotnet", paused.Message!, StringComparison.Ordinal);

        // ... and the routine 60s capability advertisement must NOT cut that drain
        // short: it refreshes the snapshot, it is not a health verdict. Lifting
        // the pause here would mean the drain never drains - a broken executor
        // would be claim-eligible again one minute later, forever.
        var advertisement = await http.PostAsJsonAsync(
            $"/api/v1/runners/{RunnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(
                RunnerId,
                Instance,
                Contract.CapabilityProtocol.CurrentSchemaVersion,
                DateTime.UtcNow,
                180,
                1,
                [new Contract.AdvertisedCapabilityDto(Contract.CapabilityProtocol.DotNet, "toolchain")]));
        advertisement.EnsureSuccessStatusCode();

        var stillPaused = await ClaimAsync(http);
        Assert.Equal("empty", stillPaused.Status);
        Assert.Contains("paused", stillPaused.Message!, StringComparison.Ordinal);

        // The pause lifts by itself once the cooldown runs out.
        factory.Services
            .GetRequiredService<V1ReviewExecutorRegistry>()
            .AgeCapabilityFailuresForTests(RunnerId, TimeSpan.FromMinutes(10));

        var resumed = await ClaimAsync(http);
        Assert.Equal("empty", resumed.Status);
        Assert.DoesNotContain("paused", resumed.Message ?? string.Empty, StringComparison.Ordinal);
    }


    [Fact]
    public async Task A_re_registered_review_executor_starts_unpaused_even_inside_an_active_cooldown()
    {
        // The other way out of a drain: a full re-registration. That is a daemon
        // restart re-declaring this identity's health, so a replacement instance
        // is never born paused by its predecessor's failures.
        var factory = Ready();
        using var http = factory.CreateClient();
        await RegisterReviewExecutorAsync(http);

        var now = DateTime.UtcNow;
        foreach (var key in new[] { "cap-drain-1", "cap-drain-2" })
        {
            var reported = await http.PostAsJsonAsync(
                FailurePath(RunnerId),
                Failure("toolchain:dotnet", "ToolchainUnavailable", key, now));
            reported.EnsureSuccessStatusCode();
        }

        var paused = await ClaimAsync(http);
        Assert.Contains("paused", paused.Message!, StringComparison.Ordinal);

        await RegisterReviewExecutorAsync(http);

        var resumed = await ClaimAsync(http);
        Assert.Equal("empty", resumed.Status);
        Assert.DoesNotContain("paused", resumed.Message ?? string.Empty, StringComparison.Ordinal);
    }


    [Fact]
    public void Review_restart_snapshot_is_bound_to_the_changed_instance_registration()
    {
        var registry = new V1ReviewExecutorRegistry();
        var first = registry.RegisterWithRestartObservation(
            RunnerId,
            Registration("review-host:first"));
        Assert.Null(first.ReviewRestartedAt);

        var restarted = registry.RegisterWithRestartObservation(
            RunnerId,
            Registration("review-host:replacement"));
        var restartedAt = Assert.IsType<DateTime>(restarted.ReviewRestartedAt);
        Assert.True(registry.RecordReviewRestartOutcome(
            RunnerId,
            "review-host:replacement",
            restartedAt,
            [
                new Contract.RunnerAttemptAdoption(
                    Contract.RunnerAttemptKinds.Review,
                    "rat_adopted",
                    "AGT-RESTART-VISIBILITY",
                    "adopted"),
                new Contract.RunnerAttemptAdoption(
                    Contract.RunnerAttemptKinds.Review,
                    "rat_recovery_pending",
                    "AGT-RESTART-VISIBILITY",
                    "stale-authority",
                    Message: "The persisted fence no longer owns the attempt."),
                new Contract.RunnerAttemptAdoption(
                    Contract.RunnerAttemptKinds.Review,
                    "rat_lost",
                    "AGT-RESTART-VISIBILITY",
                    "worker-not-reported",
                    Message: "The persisted worker was absent from replacement inventory."),
            ]));

        var snapshot = Assert.Single(registry.ListCapabilitySnapshots());
        Assert.Equal(restartedAt, snapshot.RestartedAt);
        Assert.Equal(1, snapshot.ReviewsLost);

        var routineRegistration = registry.RegisterWithRestartObservation(
            RunnerId,
            Registration("review-host:replacement"));
        Assert.Null(routineRegistration.ReviewRestartedAt);
        var unchanged = Assert.Single(registry.ListCapabilitySnapshots());
        Assert.Equal(restartedAt, unchanged.RestartedAt);
        Assert.Equal(1, unchanged.ReviewsLost);
    }


    [Fact]
    public async Task Changed_review_instance_keeps_rejected_adoption_recovery_pending()
    {
        const string taskKey = "AGT-RESTART-VISIBILITY";
        const string replacementInstance = "review-host:replacement";
        var taskFolder = SeedTask(taskKey);
        var factory = Ready();
        using var http = factory.CreateClient();

        await RegisterReviewExecutorAsync(http);
        var activeAttempts = new[]
        {
            new Contract.RunnerActiveAttempt(
                Contract.RunnerAttemptKinds.Review,
                "rat_missing_after_restart",
                taskKey,
                "lease-before-restart",
                41,
                7,
                Instance),
        };
        var restart = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            Registration(replacementInstance, activeAttempts));
        restart.EnsureSuccessStatusCode();
        var response = await restart.Content.ReadFromJsonAsync<Contract.RunnerDto>();
        var lost = Assert.Single(response!.AttemptAdoptions!);
        Assert.Equal("not-found", lost.Status);
        Assert.Equal(taskKey, lost.TaskKey);

        var logPath = Path.Combine(taskFolder, "logs", "cli-output.log");
        var firstLog = await File.ReadAllTextAsync(logPath);
        Assert.Contains("[supervisor] [review-daemon-restart]", firstLog);
        Assert.Contains(RunnerId, firstLog);
        Assert.Contains(taskKey, firstLog);
        Assert.DoesNotContain("[supervisor] [review-lost-on-restart]", firstLog);
        Assert.Contains("rat_missing_after_restart", firstLog);
        Assert.Contains("rat_missing_after_restart:not-found", firstLog);
        Assert.Contains("recoveryPending=1", firstLog);

        var snapshot = OwnSnapshot(factory);
        Assert.NotNull(snapshot.RestartedAt);
        Assert.Equal(0, snapshot.ReviewsLost);

        // A routine registration from the already-current replacement may
        // re-report its slots, but it is not another daemon restart event.
        var repeated = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            Registration(replacementInstance, activeAttempts));
        repeated.EnsureSuccessStatusCode();
        var repeatedLog = await File.ReadAllTextAsync(logPath);
        Assert.Equal(
            1,
            repeatedLog.Split("[review-daemon-restart]", StringSplitOptions.None).Length - 1);
        Assert.Equal(
            0,
            repeatedLog.Split("[review-lost-on-restart]", StringSplitOptions.None).Length - 1);
        var unchanged = OwnSnapshot(factory);
        Assert.Equal(snapshot.RestartedAt, unchanged.RestartedAt);
        Assert.Equal(0, unchanged.ReviewsLost);
    }


    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Concurrent_registration_and_advertisement_never_hold_the_registry_gate()
    {
        var registry = new V1ReviewExecutorRegistry();
        var registration = new Contract.RegisterRunnerRequest(
            RunnerId,
            "review-host",
            Instance,
            "1.0.0",
            Contract.TaskServerProtocol.Current,
            [Contract.ReviewCapabilities.ReviewExecutor]);
        registry.Register(RunnerId, registration);

        var operations = Enumerable.Range(0, 100).Select(_ => Task.Run(() =>
        {
            registry.Register(RunnerId, registration);
            return registry.AdvertiseCapabilities(
                RunnerId,
                new Contract.CapabilityAdvertisementRequest(
                    RunnerId,
                    Instance,
                    Contract.CapabilityProtocol.CurrentSchemaVersion,
                    DateTime.UtcNow,
                    180,
                    1,
                    [new Contract.AdvertisedCapabilityDto(
                        Contract.CapabilityProtocol.DotNet,
                        "toolchain")]));
        }));

        var snapshots = await Task.WhenAll(operations).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(100, snapshots.Length);
        Assert.All(snapshots, snapshot => Assert.Equal(RunnerId, snapshot.RunnerId));
    }


    [Fact]
    public async Task Capability_failure_of_a_whole_host_capability_drains_on_the_first_report()
    {
        var factory = Ready();
        using var http = factory.CreateClient();
        await RegisterReviewExecutorAsync(http);

        var response = await http.PostAsJsonAsync(
            FailurePath(RunnerId),
            Failure(Contract.CapabilityProtocol.Disk, "DiskFull", "host-disk-1", DateTime.UtcNow));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var drained = await response.Content.ReadFromJsonAsync<Contract.CapabilityFailureResponse>();
        Assert.Equal(Contract.CapabilityHealthStates.Draining, drained!.HealthState);
        Assert.True(drained.WholeHostDraining);
        Assert.NotNull(drained.CooldownUntil);
    }


    [Fact]
    public async Task Capability_failure_rejects_a_route_and_body_runner_mismatch()
    {
        var factory = Ready();
        using var http = factory.CreateClient();
        await RegisterReviewExecutorAsync(http);

        var response = await http.PostAsJsonAsync(
            FailurePath("a-different-runner"),
            Failure("toolchain:dotnet", "ToolchainUnavailable", "cap-mismatch", DateTime.UtcNow));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<Contract.ApiError>();
        Assert.Equal("runner-id-mismatch", error!.Code);
    }


    [Fact]
    public async Task Capability_failure_of_a_stale_instance_is_a_conflict()
    {
        var factory = Ready();
        using var http = factory.CreateClient();
        await RegisterReviewExecutorAsync(http);

        var response = await http.PostAsJsonAsync(
            FailurePath(RunnerId),
            Failure("toolchain:dotnet", "ToolchainUnavailable", "cap-stale", DateTime.UtcNow)
                with { InstanceId = "review-host:1111" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<Contract.ApiError>();
        Assert.Equal("capability-failure-conflict", error!.Code);
    }


    [Fact]
    public async Task Outbox_status_is_accepted_recorded_and_guards_its_sequence()
    {
        var factory = Ready();
        using var http = factory.CreateClient();

        var accepted = await http.PutAsJsonAsync(
            OutboxPath(RunnerId),
            Outbox(lastSequence: 12, acknowledged: 10, backlog: 2, oldestUnacknowledged: 11));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var status = await accepted.Content.ReadFromJsonAsync<Contract.RunnerOutboxStatusDto>();
        Assert.Equal(RunnerId, status!.RunnerId);
        Assert.Equal(Instance, status.InstanceId);
        Assert.Equal(12L, status.LastSequence);
        Assert.Equal(10L, status.LastAcknowledgedSequence);
        Assert.Equal(2, status.BacklogCount);
        Assert.Equal("run-diagnostics", status.RunId);

        var recorded = factory.Services
            .GetRequiredService<V1ReviewExecutorRegistry>()
            .GetOutboxStatus(RunnerId, "run-diagnostics");
        Assert.Equal(status, recorded);

        var stale = await http.PutAsJsonAsync(
            OutboxPath(RunnerId),
            Outbox(lastSequence: 5, acknowledged: 5, backlog: 0, oldestUnacknowledged: null));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(
            "stale-outbox-status",
            (await stale.Content.ReadFromJsonAsync<Contract.ApiError>())!.Code);

        var invalid = await http.PutAsJsonAsync(
            OutboxPath(RunnerId),
            Outbox(lastSequence: 14, acknowledged: 20, backlog: 0, oldestUnacknowledged: null));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(
            "invalid-request",
            (await invalid.Content.ReadFromJsonAsync<Contract.ApiError>())!.Code);
    }


    [Fact]
    public async Task Diagnostic_routes_reject_a_foreign_runner_principal()
    {
        var factory = Ready(runnerPrincipalId: "another-runner");
        using var http = factory.CreateClient();

        var failure = await http.PostAsJsonAsync(
            FailurePath(RunnerId),
            Failure("toolchain:dotnet", "ToolchainUnavailable", "cap-foreign", DateTime.UtcNow));
        Assert.Equal(HttpStatusCode.Unauthorized, failure.StatusCode);

        var outbox = await http.PutAsJsonAsync(
            OutboxPath(RunnerId),
            Outbox(lastSequence: 1, acknowledged: 1, backlog: 0, oldestUnacknowledged: null));
        Assert.Equal(HttpStatusCode.Unauthorized, outbox.StatusCode);
    }


    [Fact]
    public async Task Diagnostic_routes_accept_the_runner_s_own_principal()
    {
        var factory = Ready(runnerPrincipalId: RunnerId);
        using var http = factory.CreateClient();

        var failure = await http.PostAsJsonAsync(
            FailurePath(RunnerId),
            Failure("toolchain:dotnet", "ToolchainUnavailable", "cap-own", DateTime.UtcNow));
        Assert.Equal(HttpStatusCode.OK, failure.StatusCode);

        var outbox = await http.PutAsJsonAsync(
            OutboxPath(RunnerId),
            Outbox(lastSequence: 1, acknowledged: 1, backlog: 0, oldestUnacknowledged: null));
        Assert.Equal(HttpStatusCode.OK, outbox.StatusCode);
    }

    [Fact]
    public async Task Capability_advertisement_by_post_and_by_put_reaches_the_same_handler()
    {
        var factory = Ready();
        using var http = factory.CreateClient();
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        await RegisterReviewExecutorAsync(http);
        var advertisement = new Contract.CapabilityAdvertisementRequest(
            RunnerId,
            Instance,
            Contract.CapabilityProtocol.CurrentSchemaVersion,
            now,
            180,
            1,
            [new Contract.AdvertisedCapabilityDto(Contract.CapabilityProtocol.DotNet, "toolchain")]);

        var posted = await http.PostAsJsonAsync($"/api/v1/runners/{RunnerId}/capabilities", advertisement);
        var put = await http.PutAsJsonAsync($"/api/v1/runners/{RunnerId}/capabilities",
            advertisement with { Generation = 2 });

        foreach (var response in new[] { posted, put })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var snapshot = await response.Content.ReadFromJsonAsync<Contract.RunnerCapabilitySnapshotDto>();
            Assert.Equal(RunnerId, snapshot!.RunnerId);
            // Only the capabilities handler stamps the claim load threshold onto the registry answer.
            Assert.NotNull(snapshot.ClaimLoadThreshold);
        }
        var mismatch = await http.PutAsJsonAsync($"/api/v1/runners/{RunnerId}/capabilities",
            advertisement with { RunnerId = "a-different-runner" });
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        Assert.Equal("runner-id-mismatch", (await mismatch.Content.ReadFromJsonAsync<Contract.ApiError>())!.Code);
    }

    [Fact]
    public async Task Runner_support_and_lease_routes_reject_a_foreign_runner_principal()
    {
        var factory = Ready(runnerPrincipalId: "another-runner");
        using var http = factory.CreateClient();
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var advertisement = new Contract.CapabilityAdvertisementRequest(
            RunnerId,
            Instance,
            Contract.CapabilityProtocol.CurrentSchemaVersion,
            now,
            180,
            1,
            [new Contract.AdvertisedCapabilityDto(Contract.CapabilityProtocol.DotNet, "toolchain")]);

        var responses = new Dictionary<string, HttpResponseMessage>
        {
            ["register"] = await http.PutAsJsonAsync($"/api/v1/runners/{RunnerId}", Registration(Instance)),
            ["checkout-read-probe"] = await http.PutAsJsonAsync(
                $"/api/v1/runners/{RunnerId}/checkout-read-probe", new Contract.CheckoutReadProbeRequest(Instance)),
            ["quota claim"] = await http.PostAsJsonAsync(
                $"/api/v1/runners/{RunnerId}/quota/claim",
                new Contract.HostQuotaClaimRequest(Instance, "claude", "subscription")),
            ["quota report"] = await http.PutAsJsonAsync(
                $"/api/v1/runners/{RunnerId}/quota/report",
                new Contract.HostQuotaReportRequest(
                    Instance, "claude", "subscription", "probe-1", now, null, null, [], null)),
            ["capabilities POST"] = await http.PostAsJsonAsync(
                $"/api/v1/runners/{RunnerId}/capabilities", advertisement),
            ["capabilities PUT"] = await http.PutAsJsonAsync(
                $"/api/v1/runners/{RunnerId}/capabilities", advertisement),
            ["lease renew"] = await http.PostAsJsonAsync(
                "/api/v1/reviews/attempts/rat_foreign/lease/renew",
                new Contract.ReviewLeaseRenewRequest(RunnerId, Instance, "rls_foreign", 1, "renew-foreign")),
            ["reclaim"] = await http.PostAsJsonAsync(
                "/api/v1/reviews/attempts/rat_foreign/reclaim",
                new Contract.ReviewReClaimRequest(RunnerId, Instance, "rls_foreign", 1, "reclaim-foreign")),
            ["cleanup"] = await http.PostAsJsonAsync(
                "/api/v1/reviews/attempts/rat_foreign/cleanup",
                new Contract.ReviewCleanupRequest(RunnerId, Instance, "rls_foreign", 1, "cleanup-foreign", true)),
        };

        Assert.All(responses, pair => Assert.True(
            pair.Value.StatusCode == HttpStatusCode.Unauthorized,
            $"{pair.Key} answered {(int)pair.Value.StatusCode} instead of 401."));
        Assert.DoesNotContain(factory.Services.GetRequiredService<V1ReviewExecutorRegistry>().ListCapabilitySnapshots(),
            snapshot => snapshot.RunnerId == RunnerId);
    }

    [Fact]
    public async Task Second_restart_reports_a_missing_worker_from_the_original_lease_generation()
    {
        const string taskKey = "AGT-RESTART-PERSISTED";
        const string replacementInstance = "review-host:replacement-persisted";
        const string successorInstance = "review-host:successor-persisted";
        var taskFolder = SeedTask(taskKey);
        var factory = Ready();
        using var http = factory.CreateClient();

        await RegisterReviewExecutorAsync(http);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var run = authority.AcquireRun(
            taskKey,
            "PROJ-RESTART",
            null,
            "coding-runner",
            "coding-host",
            120,
            "restart-visibility-source").RunAttempt!;
        Assert.True(authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId,
                run.LastFence,
                run.AuthorityEpoch,
                "restart-visibility-source-complete"),
            Outcome = "done",
            ResultSha = "589c462f589c462f589c462f589c462f589c462f",
        }).Accepted);
        var review = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey,
            "PROJ-RESTART",
            "589c462f589c462f589c462f589c462f589c462f",
            run.AttemptId,
            "requirements",
            "policy",
            [],
            "restart-visibility-review")).ReviewAttempt!;
        var claimed = authority.ClaimReview(
            review.AttemptId,
            RunnerId,
            "review-host",
            600,
            "restart-visibility-claim",
            Instance).ReviewAttempt!;

        var activeAttempt = new Contract.RunnerActiveAttempt(
            Contract.RunnerAttemptKinds.Review,
            claimed.AttemptId,
            claimed.TaskKey,
            claimed.Lease!.LeaseId,
            claimed.LastFence,
            claimed.AuthorityEpoch,
            claimed.Lease.ClientId!);
        var firstRestart = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            Registration(replacementInstance, [activeAttempt]));
        firstRestart.EnsureSuccessStatusCode();
        var firstResponse = await firstRestart.Content.ReadFromJsonAsync<Contract.RunnerDto>();
        Assert.Equal("adopted", Assert.Single(firstResponse!.AttemptAdoptions!).Status);
        Assert.Equal(
            0,
            OwnSnapshot(factory).ReviewsLost);

        // Re-adoption deliberately keeps the original lease generation. If the
        // next daemon no longer reports that worker, discovery must search all
        // live authority for this executor and host rather than only the
        // immediately previous registry instance.
        var secondRestart = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            Registration(successorInstance, []));
        secondRestart.EnsureSuccessStatusCode();
        var response = await secondRestart.Content.ReadFromJsonAsync<Contract.RunnerDto>();
        Assert.Empty(response!.AttemptAdoptions!);

        var log = await File.ReadAllTextAsync(Path.Combine(taskFolder, "logs", "cli-output.log"));
        Assert.Contains("[supervisor] [review-daemon-restart]", log);
        Assert.Contains("[supervisor] [review-lost-on-restart]", log);
        Assert.Contains(claimed.AttemptId, log);
        Assert.Contains(taskKey, log);
        Assert.Contains("status=worker-not-reported", log);
        Assert.Contains("replacement ActiveAttempts", log);

        var snapshot = OwnSnapshot(factory);
        Assert.NotNull(snapshot.RestartedAt);
        Assert.Equal(1, snapshot.ReviewsLost);
    }

    /// <summary>
    /// AGT-2820: <c>GET /api/runner/auto-review-parallelism-recommendation</c>
    /// answered <c>recommendedParallelism: 2</c> while four reviews deadlocked
    /// agent-runner-01, and nothing consumed the answer - the host kept claiming
    /// up to its static RUNNER_MAX_PARALLELISM. The recommendation now rides the
    /// minutely capability advertisement as the review role's ceiling.
    /// </summary>
    [Fact]
    public async Task Capability_advertisement_hands_a_review_executor_the_parallelism_recommendation()
    {
        var factory = Ready(baselineParallelism: "3");
        using var http = factory.CreateClient();
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            Registration(Instance) with { BootstrapMaxParallelism = 6 });
        registration.EnsureSuccessStatusCode();

        var advertisement = await http.PostAsJsonAsync(
            $"/api/v1/runners/{RunnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(
                RunnerId,
                Instance,
                Contract.CapabilityProtocol.CurrentSchemaVersion,
                DateTime.UtcNow,
                180,
                1,
                [new Contract.AdvertisedCapabilityDto(Contract.CapabilityProtocol.DotNet, "toolchain")]));
        advertisement.EnsureSuccessStatusCode();

        var snapshot = await advertisement.Content
            .ReadFromJsonAsync<Contract.RunnerCapabilitySnapshotDto>();
        var recommendation = Own(factory.Services
            .GetRequiredService<AdaptiveReviewParallelismAdvisor>()
            .Current)
            .RecommendedParallelism;

        Assert.Equal(3, recommendation);
        Assert.Equal(recommendation, snapshot!.RoleMaxParallelism);
    }

    /// <summary>
    /// AGT-2848: on a remote-review fleet, cards queue in attempt-authority as
    /// canonical, unclaimed ReviewAttempts (state Pending) - the legacy local
    /// post-processing queue the advisor used to read stays at zero the whole
    /// time. Five pending attempts at or above the default raise threshold must
    /// move the recommendation the same way five legacy-queued cards already did,
    /// once a fresh review host snapshot shows headroom (AGT-3073).
    /// </summary>
    [Fact]
    public async Task Pending_canonical_review_attempts_drive_a_raise()
    {
        var clock = new FakeTimeProvider();
        var factory = Ready(advisorClock: clock);
        using var http = factory.CreateClient();
        await RegisterReviewExecutor(http);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        for (var i = 0; i < 5; i++)
            CreatePendingReviewAttempt(authority, $"AGT-{i}", $"sha-{i}");

        var watchdog = factory.Services.GetRequiredService<AutoReviewQueueStagnationWatchdog>();
        var queue = watchdog.Refresh();
        Assert.Equal(0, queue.LegacyQueueDepth);
        Assert.Equal(5, queue.PendingReviewAttempts);
        Assert.Equal(5, queue.QueueDepth);

        // The advertisement refreshes the advisor, so its decision is the raise.
        clock.Advance(TimeSpan.FromMinutes(6));
        await AdvertiseReviewHostHeadroom(http, clock);
        var decision = Own(factory.Services.GetRequiredService<AdaptiveReviewParallelismAdvisor>().Current);

        Assert.Equal(ReviewParallelismAction.Raise, decision.Action);
        Assert.Equal(3, decision.RecommendedParallelism);
        Assert.Contains("host headroom", decision.Reason);
    }

    /// <summary>
    /// AGT-3073: without a fresh review host snapshot the advisor cannot prove
    /// headroom, so a backlog holds and the recommendation endpoint says why.
    /// </summary>
    [Fact]
    public async Task Pending_canonical_review_attempts_wait_for_a_fresh_host_budget()
    {
        var factory = Ready();
        using var http = factory.CreateClient();
        await RegisterReviewExecutor(http);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        for (var i = 0; i < 5; i++)
            CreatePendingReviewAttempt(authority, $"AGT-{i}", $"sha-{i}");
        factory.Services.GetRequiredService<AutoReviewQueueStagnationWatchdog>().Refresh();

        using var response = JsonDocument.Parse(await http.GetStringAsync(
            "/api/runner/auto-review-parallelism-recommendation"));

        Assert.Equal(5, response.RootElement.GetProperty("raiseQueueDepthThreshold").GetInt32());
        var own = response.RootElement.GetProperty("hosts").EnumerateArray()
            .Single(host => host.GetProperty("runnerId").GetString() == RunnerId);
        Assert.Equal(2, own.GetProperty("recommendedParallelism").GetInt32());
        Assert.Equal("raise refused: no fresh review plane budget", own.GetProperty("reason").GetString());
    }

    /// <summary>
    /// AGT-2848: <c>_current</c> used to be seeded from the configured baseline
    /// once, at construction. Raising
    /// <c>AutoReviewQueueAdaptiveParallelism:BaselineParallelism</c> in
    /// configuration afterward only reached the running recommendation once an
    /// unrelated raise or lower crossed it in passing - in practice, only after
    /// a backend restart. A non-empty queue is evidence the new floor is needed
    /// now, so a raised baseline must be adopted on the very next refresh.
    /// </summary>
    [Fact]
    public async Task A_raised_baseline_is_adopted_at_runtime_without_a_restart()
    {
        var clock = new FakeTimeProvider();
        var factory = Ready(baselineParallelism: "2", advisorClock: clock);
        using var http = factory.CreateClient();
        await RegisterReviewExecutor(http);
        await AdvertiseReviewHostHeadroom(http, clock);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        CreatePendingReviewAttempt(authority, "AGT-1", "sha-1");

        var watchdog = factory.Services.GetRequiredService<AutoReviewQueueStagnationWatchdog>();
        var advisor = factory.Services.GetRequiredService<AdaptiveReviewParallelismAdvisor>();
        watchdog.Refresh();
        var beforeConfigChange = Own(advisor.Refresh());
        Assert.Equal(ReviewParallelismAction.Hold, beforeConfigChange.Action);
        Assert.Equal(2, beforeConfigChange.RecommendedParallelism);

        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        configuration["AutoReviewQueueAdaptiveParallelism:BaselineParallelism"] = "3";

        watchdog.Refresh();
        var afterConfigChange = Own(advisor.Refresh());

        Assert.Equal(ReviewParallelismAction.Raise, afterConfigChange.Action);
        Assert.Equal(3, afterConfigChange.RecommendedParallelism);
        Assert.Contains("baseline", afterConfigChange.Reason);
    }

    /// <summary>
    /// AGT-2848: the advisor cannot know every limit of a host. The
    /// per-host <c>RUNNER_MAX_PARALLELISM</c> bootstrap declared at
    /// registration is that host's own ceiling, and the capability
    /// advertisement must never answer more than it - even once a real
    /// backlog pushes the shared recommendation above it.
    /// </summary>
    [Fact]
    public async Task Capability_advertisement_never_exceeds_the_executors_own_bootstrap()
    {
        var clock = new FakeTimeProvider();
        var factory = Ready(advisorClock: clock);
        using var http = factory.CreateClient();
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            Registration(Instance) with { BootstrapMaxParallelism = 2 });
        registration.EnsureSuccessStatusCode();

        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        for (var i = 0; i < 5; i++)
            CreatePendingReviewAttempt(authority, $"AGT-{i}", $"sha-{i}");
        factory.Services.GetRequiredService<AutoReviewQueueStagnationWatchdog>().Refresh();
        clock.Advance(TimeSpan.FromMinutes(6));
        await AdvertiseReviewHostHeadroom(http, clock);
        var decision = Own(factory.Services.GetRequiredService<AdaptiveReviewParallelismAdvisor>().Refresh());
        Assert.Equal(3, decision.RecommendedParallelism);

        var advertisement = await http.PostAsJsonAsync(
            $"/api/v1/runners/{RunnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(
                RunnerId,
                Instance,
                Contract.CapabilityProtocol.CurrentSchemaVersion,
                DateTime.UtcNow,
                180,
                1,
                [new Contract.AdvertisedCapabilityDto(Contract.CapabilityProtocol.DotNet, "toolchain")]));
        advertisement.EnsureSuccessStatusCode();

        var snapshot = await advertisement.Content
            .ReadFromJsonAsync<Contract.RunnerCapabilitySnapshotDto>();

        Assert.Equal(2, snapshot!.RoleMaxParallelism);
    }

    /// <summary>
    /// AGT-4653: the advisor read one host snapshot (the smallest plane, an
    /// overloaded runner-01 on 2026-11-29) and applied its hold to every review
    /// host. Each executor is now evaluated from its own snapshot, so a saturated
    /// host A holds while host B with headroom raises on the same backlog.
    /// </summary>
    [Fact]
    public async Task A_saturated_review_host_does_not_hold_another_host()
    {
        var clock = new FakeTimeProvider();
        var factory = Ready(advisorClock: clock);
        using var http = factory.CreateClient();
        var saturated = RunnerId + "-a";
        await RegisterReviewExecutor(http);
        var registration = await http.PutAsJsonAsync($"/api/v1/runners/{saturated}",
            Registration(Instance) with { Name = saturated });
        registration.EnsureSuccessStatusCode();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        for (var i = 0; i < 5; i++)
            CreatePendingReviewAttempt(authority, $"AGT-{i}", $"sha-{i}");
        factory.Services.GetRequiredService<AutoReviewQueueStagnationWatchdog>().Refresh();

        // Each advertisement refreshes the advisor; the last one is current.
        clock.Advance(TimeSpan.FromMinutes(6));
        await AdvertiseReviewHost(http, clock, saturated, load1: 30);
        await AdvertiseReviewHostHeadroom(http, clock);
        var snapshot = factory.Services.GetRequiredService<AdaptiveReviewParallelismAdvisor>().Current;

        var held = snapshot.Hosts.Single(host => host.RunnerId == saturated);
        Assert.Equal(ReviewParallelismAction.Hold, held.Action);
        Assert.Equal(2, held.RecommendedParallelism);
        Assert.Contains("host saturated", held.Reason);
        var raised = Own(snapshot);
        Assert.Equal(ReviewParallelismAction.Raise, raised.Action);
        Assert.Equal(3, raised.RecommendedParallelism);
    }

    /// <summary>
    /// AGT-4653: review containers that share a VM with a gate executor keep a
    /// core reserve for merge checks. Two review executors at baseline 2 on a
    /// 12-core kernel with the gate beside them already use the 8 cores left
    /// after the 4-core reserve, so neither raises.
    /// </summary>
    [Fact]
    public async Task Review_hosts_beside_a_gate_keep_its_reserve_before_raising()
    {
        var clock = new FakeTimeProvider();
        var factory = Ready(advisorClock: clock);
        using var http = factory.CreateClient();
        var peer = RunnerId + "-peer";
        var gate = RunnerId + "-gate";
        var kernel = "kernel-" + RunnerId;
        await RegisterReviewExecutor(http);
        (await http.PutAsJsonAsync($"/api/v1/runners/{peer}", Registration(Instance) with { Name = peer }))
            .EnsureSuccessStatusCode();
        (await http.PutAsJsonAsync($"/api/v1/runners/{gate}",
            new Contract.RegisterRunnerRequest(gate, "gate-host", Instance, "1.0.0",
                Contract.TaskServerProtocol.Current, [Contract.GateCapabilities.Executor])))
            .EnsureSuccessStatusCode();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        for (var i = 0; i < 5; i++)
            CreatePendingReviewAttempt(authority, $"AGT-{i}", $"sha-{i}");
        factory.Services.GetRequiredService<AutoReviewQueueStagnationWatchdog>().Refresh();

        // Advertised inside the raise cooldown, evaluated after it while the
        // snapshots are still fresh (three minutes).
        clock.Advance(TimeSpan.FromMinutes(4));
        await AdvertiseReviewHost(http, clock, gate, load1: 2, kernel, reviewPlane: false);
        await AdvertiseReviewHost(http, clock, peer, load1: 2, kernel);
        await AdvertiseReviewHost(http, clock, RunnerId, load1: 2, kernel);
        var snapshot = factory.Services.GetRequiredService<AdaptiveReviewParallelismAdvisor>()
            .Refresh(clock.GetUtcNow().UtcDateTime.AddMinutes(2));

        var colocated = snapshot.Hosts.Where(host => host.MachineKey == "kernel:" + kernel).ToArray();
        Assert.Equal(new[] { RunnerId, peer }, colocated.Select(host => host.RunnerId).Order(StringComparer.Ordinal));
        Assert.All(colocated, host =>
        {
            Assert.True(host.GateColocated);
            Assert.Equal(ReviewParallelismAction.Hold, host.Action);
            Assert.Equal(2, host.RecommendedParallelism);
            Assert.Contains("4 reserved for gate merge checks", host.Reason);
        });
    }

    private ReviewHostParallelismRecommendation Own(AdaptiveReviewParallelismSnapshot snapshot)
        => snapshot.Hosts.Single(host => host.RunnerId == RunnerId);
}

/// <summary>
/// The diagnostics tests that restart the monolith: each starts a second host
/// on the workspace of its first one, so each needs hosts of its own.
/// </summary>
public sealed class V1ReviewPlaneDiagnosticsOwnHostTests : V1ReviewPlaneDiagnosticsTestBase, IDisposable
{
    private readonly string _workspace;
    private readonly string _watchPath;

    public V1ReviewPlaneDiagnosticsOwnHostTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "atp-v1-diagnostics-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    protected override string WatchPath => _watchPath;

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task Restart_snapshot_is_restored_after_monolith_process_restart()
    {
        DateTime restartedAt;
        const string replacementInstance = "review-host:durable-replacement";
        using (var factory = BuildFactory())
        using (var http = factory.CreateClient())
        {
            await RegisterReviewExecutorAsync(http);
            var restart = await http.PutAsJsonAsync(
                $"/api/v1/runners/{RunnerId}",
                Registration(replacementInstance, []));
            restart.EnsureSuccessStatusCode();
            var snapshot = Assert.Single(factory.Services
                .GetRequiredService<V1ReviewExecutorRegistry>()
                .ListCapabilitySnapshots());
            restartedAt = Assert.IsType<DateTime>(snapshot.RestartedAt);
            Assert.Equal(0, snapshot.ReviewsLost);
        }

        // A new service provider has an empty in-memory registry. Routine
        // registration of the same daemon generation restores the bounded
        // restart observation from durable attempt-authority state.
        using var reopenedFactory = BuildFactory();
        using var reopenedHttp = reopenedFactory.CreateClient();
        var routine = await reopenedHttp.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            Registration(replacementInstance, []));
        routine.EnsureSuccessStatusCode();
        var restored = Assert.Single(reopenedFactory.Services
            .GetRequiredService<V1ReviewExecutorRegistry>()
            .ListCapabilitySnapshots());
        Assert.Equal(restartedAt, restored.RestartedAt);
        Assert.Equal(0, restored.ReviewsLost);
    }

    // AGT-3690 (S5-F14): the host detail said "1 reviews lost" until the next
    // restart of the same host overwrote it with "0 reviews lost". The history
    // keeps both restarts, the lost attempt, and the card it reviewed, across
    // a monolith restart.
    [Fact]
    public async Task Restart_history_keeps_a_lost_review_after_a_later_clean_restart()
    {
        const string taskKey = "AGT-RESTART-HISTORY";
        const string lossInstance = "review-host:history-loss";
        const string cleanInstance = "review-host:history-clean";
        SeedTask(taskKey);
        string lostAttemptId;
        using (var factory = BuildFactory())
        using (var http = factory.CreateClient())
        {
            await RegisterReviewExecutorAsync(http);
            var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
            var run = authority.AcquireRun(
                taskKey, "PROJ-RESTART", null, "coding-runner", "coding-host", 120,
                "restart-history-source").RunAttempt!;
            Assert.True(authority.SettleRun(new SettleRunAttemptRequest
            {
                Write = new AttemptWriteReference(
                    run.AttemptId, run.LastFence, run.AuthorityEpoch, "restart-history-source-complete"),
                Outcome = "done",
                ResultSha = "6f1e0c2a6f1e0c2a6f1e0c2a6f1e0c2a6f1e0c2a",
            }).Accepted);
            var review = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
                taskKey, "PROJ-RESTART", "6f1e0c2a6f1e0c2a6f1e0c2a6f1e0c2a6f1e0c2a", run.AttemptId,
                "requirements", "policy", [], "restart-history-review")).ReviewAttempt!;
            var claimed = authority.ClaimReview(
                review.AttemptId, RunnerId, "review-host", 600, "restart-history-claim", Instance).ReviewAttempt!;
            lostAttemptId = claimed.AttemptId;

            // The killed daemon's replacement reports no worker: the review is lost.
            (await http.PutAsJsonAsync($"/api/v1/runners/{RunnerId}", Registration(lossInstance, [])))
                .EnsureSuccessStatusCode();
            // The replacement settles the lost review, as RemoteReviewExecutor does.
            Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleReview(new SettleReviewAttemptRequest(
                new AttemptWriteReference(
                    claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "restart-history-settle"),
                "6f1e0c2a6f1e0c2a6f1e0c2a6f1e0c2a6f1e0c2a",
                ReviewTerminalOutcome.InfrastructureFailure,
                "ExecutorRestarted")).Status);
            // The next restart of the same host loses nothing.
            (await http.PutAsJsonAsync($"/api/v1/runners/{RunnerId}", Registration(cleanInstance, [])))
                .EnsureSuccessStatusCode();

            using var hostsRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/management/remote-hosts");
            hostsRequest.Headers.Add("X-Client-Id", DefaultClientIdentity.Id);
            var hostsResponse = await http.SendAsync(hostsRequest);
            hostsResponse.EnsureSuccessStatusCode();
            var host = Assert.Single(
                (await hostsResponse.Content.ReadFromJsonAsync<Contract.RunnerCapabilitySnapshotDto[]>())!);
            Assert.Equal(0, host.ReviewsLost);
            AssertHistory(host.ReviewRestarts);
        }

        // A fresh process reads the history from durable authority state.
        using var reopened = BuildFactory();
        AssertHistory(reopened.Services.GetRequiredService<AttemptAuthorityService>()
            .ListReviewDaemonRestarts(RunnerId));

        void AssertHistory(IReadOnlyList<Contract.ReviewDaemonRestartDto>? restarts)
        {
            Assert.NotNull(restarts);
            Assert.Equal([cleanInstance, lossInstance], restarts.Select(item => item.InstanceId));
            Assert.Equal(0, restarts[0].ReviewsLost);
            Assert.Empty(restarts[0].LostAttempts);
            Assert.Equal(1, restarts[1].ReviewsLost);
            Assert.Equal("review-host", restarts[1].HostId);
            var lost = Assert.Single(restarts[1].LostAttempts);
            Assert.Equal(lostAttemptId, lost.AttemptId);
            Assert.Equal(taskKey, lost.TaskKey);
            Assert.Equal("worker-not-reported", lost.Status);
        }
    }

    private WebApplicationFactory<Program> BuildFactory() =>
        new TestHostFactory { SharedStateRoot = Path.Combine(_workspace, "state") }
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                // These cases exercise persisted review state across fresh hosts.
                // Background workers do not participate in registration or
                // authority recovery, and can hold up host disposal between boots.
                builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _workspace,
                        ["WatchPaths:0:Name"] = ProjectName,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _watchPath,
                        ["WatchPaths:0:RepositoryPath"] = _watchPath,
                        ["ReviewDecisionOrchestrator:Enabled"] = "false",
                    }));
            });
}
