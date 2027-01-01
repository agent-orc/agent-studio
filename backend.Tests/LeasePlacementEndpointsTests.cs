extern alias Runner;

using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;
using RAcquire = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseAcquireRequest;
using RClient = Runner::AgentRunner.TaskServerClient;
using RClaim = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimRequest;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;
using RLease = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseResponse;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-2939: the backend lease boundary enforces host-class placement and the
/// per-project concurrency limit on both admission paths: the daemon claim loop
/// (<c>/api/runner/claim</c>) and the direct task-key lease
/// (<c>/api/runner/lease/acquire</c>). Both paths read one occupancy policy.
/// It limits class-placed projects, which many hosts share; a pinned project
/// keeps its existing admission, bounded by its one host's slot ceiling.
/// </summary>
public sealed partial class LeasePlacementEndpointsTests : IDisposable
{
    private const string ProjectName = "lease-placement";
    private const string RunnerId = "lease-placement-runner";

    private readonly string _workspace;
    private readonly string _watchPath;

    public LeasePlacementEndpointsTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "atp-lease-placement-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
        // These tests assert admission and persisted state, not power-loss durability.
        AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
        SeedOrchestratorSessions();
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task Execution_runner_accepts_only_known_host_classes()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(ProjectName, "service", CancellationToken.None);

        var unknown = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = "class:solaris", remoteExecutionEnabled = true });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        var known = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner = "class:Linux", remoteExecutionEnabled = true });
        known.EnsureSuccessStatusCode();
        var settings = await known.Content.ReadFromJsonAsync<ProjectSettings>();
        Assert.Equal("class:linux", settings!.ExecutionLocation);
    }

    [Fact]
    public async Task Direct_lease_on_a_class_project_requires_a_fresh_class_capability()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, "class:linux");
        SeedStartedTask(factory, "LP-CLASS-1");

        var refused = await AcquireAsync(http, client, "LP-CLASS-1");
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal("ProjectDenied", refused.Body.Outcome);
        Assert.Contains("platform:linux", refused.Body.Message, StringComparison.Ordinal);

        await AdvertiseAsync(http, client, "platform:linux");
        var granted = await AcquireAsync(http, client, "LP-CLASS-1");
        Assert.Equal(HttpStatusCode.OK, granted.Status);
        Assert.True(granted.Body.Granted);
    }

    [Fact]
    public async Task Direct_lease_records_the_authored_brief_version()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);
        SeedStartedTask(factory, "LP-BRIEF-1");

        var granted = await AcquireAsync(http, client, "LP-BRIEF-1");
        Assert.True(granted.Body.Granted);

        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob("LP-BRIEF-1", _watchPath)!;
        var run = factory.Services.GetRequiredService<AttemptAuthorityService>()
            .GetTaskProjection(TaskIdentity.AuthorityKey(card)).CurrentRunAttempt!;
        Assert.Equal(granted.Body.Lease!.AttemptId, run.AttemptId);
        Assert.Equal(
            RunDispositionPolicy.BriefVersion(File.ReadAllText(Path.Combine(card.FolderPath, "prompt.md"))),
            run.BriefVersion);
    }

    [Fact]
    public async Task Direct_lease_is_refused_when_the_class_project_has_no_free_slot()
    {
        SeedTask(TaskStates.Ready, "LP-BUSY-1", order: 1);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: "platform:linux");
        await AssignAsync(http, "class:linux");
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");
        var busy = await ClaimWithSuccessfulPreflightAsync(client, Claim("busy"));
        Assert.Equal(RClaimStatus.Claimed, busy.Status);
        SeedStartedTask(factory, "LP-NEXT-2", order: 2);

        var full = await AcquireAsync(http, client, "LP-NEXT-2");
        Assert.Equal(HttpStatusCode.Conflict, full.Status);
        Assert.Equal("ProjectCapacityFull", full.Body.Outcome);
        Assert.False(full.Body.Granted);

        await SetMaxParallelismAsync(http, 2);
        var authorized = await AcquireAsync(http, client, "LP-NEXT-2");
        Assert.Equal(HttpStatusCode.OK, authorized.Status);
        Assert.True(authorized.Body.Granted);
    }

    [Fact]
    public async Task Direct_lease_on_a_pinned_project_keeps_its_host_slot_admission()
    {
        SeedTask(TaskStates.Ready, "LP-PIN-BUSY-1", order: 1);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");
        var busy = await ClaimWithSuccessfulPreflightAsync(client, Claim("pin-busy"));
        Assert.Equal(RClaimStatus.Claimed, busy.Status);
        SeedStartedTask(factory, "LP-PIN-NEXT-2", order: 2);

        var next = await AcquireAsync(http, client, "LP-PIN-NEXT-2");
        Assert.Equal(HttpStatusCode.OK, next.Status);
        Assert.True(next.Body.Granted);
    }

    [Fact]
    public async Task Claim_keeps_a_class_project_sequential_until_parallelism_is_configured()
    {
        SeedTask(TaskStates.Ready, "LP-SEQ-1", order: 1, allowWebAccess: true);
        SeedTask(TaskStates.Ready, "LP-SEQ-2", order: 2);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: "platform:linux");
        await AssignAsync(http, "class:linux");
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");
        var first = await ClaimWithSuccessfulPreflightAsync(client, Claim("sequential-1"));
        Assert.Equal(RClaimStatus.Claimed, first.Status);
        Assert.True(first.RunSpec?.AllowWebAccess);
        Assert.Equal(AgentStudio.TaskServer.Contracts.RunWebAccess.MayChangeFiles, first.RunSpec?.WebAccess);
        // This claim is one of a runner that does not enforce the level, so the record names none.
        Assert.Null(LatestRun("LP-SEQ-1").WebAccess);

        var held = await client.ClaimAsync(Claim("sequential-2"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, held.Status);
        var rejection = AgentStudio.Runner.RemoteDispatchRejectionStore.Read(
            Path.Combine(_watchPath, TaskStates.Ready, "LP-SEQ-2"));
        Assert.Equal("project-concurrency-full", rejection?.Code);

        await SetMaxParallelismAsync(http, 2);
        var second = await client.ClaimAsync(Claim("sequential-3"), CancellationToken.None);
        Assert.Contains(second.Status, new[] { RClaimStatus.Claimed, RClaimStatus.PreflightRequired });
    }

    [Theory]
    [InlineData(TaskModes.Coding, false, "no web")]
    [InlineData(TaskModes.Research, true, "web, read only")]
    [InlineData(TaskModes.Coding, true, "web, may change files")]
    public async Task Claim_writes_the_web_access_level_into_the_run_record(string mode, bool allowWebAccess, string level)
    {
        SeedTask(TaskStates.Ready, "LP-WEB-1", allowWebAccess: allowWebAccess, mode: mode);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");

        var claimed = await ClaimWithSuccessfulPreflightAsync(client, Claim("web-1") with
        {
            EnforcesWebAccess = true, CodexResultsWrite = new(false, "Sandbox unavailable."),
        });

        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal(level, claimed.RunSpec?.WebAccess);
        Assert.Equal(level, LatestRun("LP-WEB-1").WebAccess);
    }

    [Fact]
    public async Task Research_card_with_web_access_waits_in_Ready_for_a_runner_that_enforces_the_level()
    {
        SeedTask(TaskStates.Ready, "LP-OLD-1", order: 1, allowWebAccess: true, mode: TaskModes.Research);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");
        var ready = Path.Combine(_watchPath, TaskStates.Ready, "LP-OLD-1");

        var refused = await client.ClaimAsync(Claim("old-1"), CancellationToken.None);

        Assert.Equal(RClaimStatus.Empty, refused.Status);
        Assert.True(Directory.Exists(ready));
        var rejection = AgentStudio.Runner.RemoteDispatchRejectionStore.Read(ready);
        Assert.Equal("runner-version-outdated", rejection?.Code);
        var version = factory.Services.GetRequiredService<AgentStudio.Runner.StableReleaseIdentity>().Version;
        Assert.Contains($"Update the runner to version {version}", rejection!.Reason, StringComparison.Ordinal);
        Assert.Equal(rejection.Reason, refused.Message);

        // The held card does not hold the queue: the same runner still gets other cards.
        SeedTask(TaskStates.Ready, "LP-OLD-2", order: 2, mode: TaskModes.Research);
        factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        var other = await ClaimWithSuccessfulPreflightAsync(client, Claim("old-2"));
        Assert.Equal("LP-OLD-2", other.JobId);

        var updated = Claim("new-1") with { EnforcesWebAccess = true };
        var claimed = await client.ClaimAsync(updated, CancellationToken.None);
        Assert.Equal("LP-OLD-1", claimed.JobId);
        Assert.Null(AgentStudio.Runner.RemoteDispatchRejectionStore.Read(
            Path.Combine(_watchPath, TaskStates.Progress, "LP-OLD-1")));

        // A run that already started keeps its lease when the claim is replayed without the flag.
        var replayed = await client.ClaimAsync(updated with { EnforcesWebAccess = false }, CancellationToken.None);
        Assert.Equal(claimed.Lease!.AttemptId, replayed.Lease?.AttemptId);
    }

    private AgentStudio.Runner.RunRecord LatestRun(string key)
    {
        var log = Path.Combine(_watchPath, TaskStates.Progress, key, "logs", "session-events.jsonl");
        var events = File.ReadAllLines(log).Where(line => line.Length > 0)
            .Select(line => System.Text.Json.JsonSerializer.Deserialize<SessionEvent>(line,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!).ToList();
        return AgentStudio.Runner.RunTimelineBuilder.Build(events, [], events[^1].Ts).Runs[^1];
    }

    [Fact]
    public async Task Claim_leaves_a_pinned_project_to_its_host_slots()
    {
        SeedTask(TaskStates.Ready, "LP-PIN-1", order: 1);
        SeedTask(TaskStates.Ready, "LP-PIN-2", order: 2);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");
        var first = await ClaimWithSuccessfulPreflightAsync(client, Claim("pinned-1"));
        Assert.Equal(RClaimStatus.Claimed, first.Status);

        // The pinned host has four slots and the project keeps the deprecated
        // default maxParallelism of 1. As on develop before AGT-2939, the host
        // ceiling, not the project limit, admits the second card.
        var second = await client.ClaimAsync(Claim("pinned-2"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Claimed, second.Status);
        Assert.Equal("LP-PIN-2", second.JobId);
    }

    [Fact]
    public async Task Class_only_runner_keeps_the_host_ceiling_it_declared()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: "platform:linux", hostCeiling: null);
        await AssignAsync(http, "class:linux");
        await SetMaxParallelismAsync(http, 2);

        var poll = await client.ClaimAsync(
            Claim("ceiling") with { BootstrapMaxParallelism = 3 }, CancellationToken.None);

        // A class project is shared by every matching host, so its project
        // limit neither seeds nor narrows one host's ceiling.
        Assert.Equal(3, poll.DesiredMaxParallelism);
    }

    [Fact]
    public async Task Two_linux_runners_share_a_class_project_up_to_its_parallelism()
    {
        // AGT-4664: "Any Linux host" lets two coding hosts serve one project.
        const string second = "lease-placement-runner-b";
        const string plain = "lease-placement-runner-plain";
        SeedTask(TaskStates.Ready, "LP-SHARE-1", order: 1);
        SeedTask(TaskStates.Ready, "LP-SHARE-2", order: 2);
        using var factory = BuildFactory();
        using var httpA = factory.CreateClient();
        using var httpB = factory.CreateClient();
        using var httpPlain = factory.CreateClient();
        using var clientA = new RClient(httpA, RunnerId);
        using var clientB = new RClient(httpB, second);
        using var clientPlain = new RClient(httpPlain, plain);
        await RegisterCodingRunnerAsync(clientA, httpA, platformClass: "platform:linux");
        await RegisterCodingRunnerAsync(clientB, httpB, platformClass: "platform:linux", runnerId: second);
        await RegisterCodingRunnerAsync(clientPlain, httpPlain, platformClass: null, runnerId: plain);
        await AssignAsync(httpA, "class:linux");
        await SetMaxParallelismAsync(httpA, 2);
        await AddRepositoryUrlAsync(httpA, "https://github.com/example/lease-placement.git");

        var first = await ClaimWithSuccessfulPreflightAsync(clientA, Claim("share-a"));
        // The delivery preflight is recorded per client identity; the second
        // runner may already be covered by it and then claims directly.
        var other = await clientB.ClaimAsync(Claim("share-b", second), CancellationToken.None);
        if (other.Status == RClaimStatus.PreflightRequired)
            other = await ClaimWithSuccessfulPreflightAsync(clientB, Claim("share-b-2", second));
        Assert.Equal(RClaimStatus.Claimed, first.Status);
        Assert.Equal(RClaimStatus.Claimed, other.Status);
        Assert.NotEqual(first.JobId, other.JobId);

        var held = await clientA.ClaimAsync(Claim("share-a-2"), CancellationToken.None);
        Assert.Equal(RClaimStatus.Empty, held.Status);

        SeedStartedTask(factory, "LP-SHARE-3", order: 3);
        var denied = await AcquireAsync(httpPlain, clientPlain, "LP-SHARE-3", plain);
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
        Assert.Equal("ProjectDenied", denied.Body.Outcome);
    }

    // DS-0 (decision DS-D10 B of docs/dispatcher-personas/index.html): the
    // claim applies the pick-gate scope rule in PickupOrder, against the
    // project's leased running cards and, under the default in-flight window,
    // every card that started and has not integrated. A conflicting candidate
    // gets a parallel-conflict rejection naming window, card and prefix.

    [Fact]
    public async Task In_flight_claim_skips_a_candidate_that_overlaps_a_card_in_review()
    {
        SeedTask(TaskStates.AutoReview, "OW-REV-1", 1, prompt: "Edit backend/Features/Runner/ProjectRunner.cs.");
        SeedTask(TaskStates.Ready, "OW-OVL-2", 1, prompt: "Edit backend/Features/Runner/ProjectRunner.cs.");
        SeedTask(TaskStates.Ready, "OW-FREE-3", 2, prompt: "Edit frontend/src/app/app.ts.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");

        (await http.PutAsJsonAsync($"/api/projects/{ProjectName}/dispatch/overlap-window", new { window = "in-flight" })).EnsureSuccessStatusCode();
        var claimed = await ClaimWithSuccessfulPreflightAsync(client, Claim("in-flight-1"));

        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal("OW-FREE-3", claimed.JobId);
        var rejection = AgentStudio.Runner.RemoteDispatchRejectionStore.Read(
            Path.Combine(_watchPath, TaskStates.Ready, "OW-OVL-2"));
        Assert.Equal(RunnerPickupWaitCodes.ParallelConflict, rejection?.Code);
        Assert.Equal(
            "scope conflict with 'OW-REV-1' on 'backend/features/runner/projectrunner.cs' (window in-flight, 4-auto-review)",
            rejection?.Reason);
    }

    [Fact]
    public async Task Running_window_claims_in_order_past_a_card_in_review()
    {
        SeedTask(TaskStates.AutoReview, "OW-REV-1", 1, prompt: "Edit backend/Features/Runner/ProjectRunner.cs.");
        SeedTask(TaskStates.Ready, "OW-OVL-2", 1, prompt: "Edit backend/Features/Runner/ProjectRunner.cs.");
        SeedTask(TaskStates.Ready, "OW-FREE-3", 2, prompt: "Edit frontend/src/app/app.ts.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");
        var set = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/dispatch/overlap-window", new { window = "running" });
        set.EnsureSuccessStatusCode();
        Assert.Contains("\"window\":\"running\"", await set.Content.ReadAsStringAsync());

        var claimed = await ClaimWithSuccessfulPreflightAsync(client, Claim("running-1"));

        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal("OW-OVL-2", claimed.JobId);
    }

    [Fact]
    public async Task Claim_skips_a_candidate_that_overlaps_a_leased_running_card()
    {
        SeedTask(TaskStates.Ready, "OW-RUN-1", 1, prompt: "Edit docs/system/domains/runner.md.");
        SeedTask(TaskStates.Ready, "OW-SAME-2", 2, prompt: "Edit docs/system/domains/runner.md.");
        SeedTask(TaskStates.Ready, "OW-TOOLS-3", 3, prompt: "Edit tools/scripts/run.sh.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");
        var set = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/dispatch/overlap-window", new { window = "running" });
        set.EnsureSuccessStatusCode();

        var first = await ClaimWithSuccessfulPreflightAsync(client, Claim("lease-1"));
        Assert.Equal("OW-RUN-1", first.JobId);
        var second = await client.ClaimAsync(Claim("lease-2"), CancellationToken.None);

        Assert.Equal(RClaimStatus.Claimed, second.Status);
        Assert.Equal("OW-TOOLS-3", second.JobId);
        var rejection = AgentStudio.Runner.RemoteDispatchRejectionStore.Read(
            Path.Combine(_watchPath, TaskStates.Ready, "OW-SAME-2"));
        Assert.Equal(RunnerPickupWaitCodes.ParallelConflict, rejection?.Code);
        Assert.Equal(
            "scope conflict with 'OW-RUN-1' on 'docs/system/domains/runner.md' (window running, running)",
            rejection?.Reason);
    }

    [Fact]
    public async Task Overlap_window_route_rejects_an_unknown_window()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(ProjectName, "service", CancellationToken.None);

        var read = await http.GetStringAsync($"/api/projects/{ProjectName}/dispatch/overlap-window");
        Assert.Contains("\"window\":\"off\"", read);
        var bad = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/dispatch/overlap-window", new { window = "everything" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    /// <summary>
    /// AGT-5503: a card without a preview gets a concrete automatic route.
    /// A host with no CLI still names the missing CLI in its refusal.
    /// </summary>
    [Fact]
    public async Task Claim_without_a_saved_model_names_the_missing_cli_before_the_automatic_model()
    {
        SeedTask(TaskStates.Ready, "LP-NO-MODEL");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(ProjectName, "service", CancellationToken.None);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");

        using var response = await http.PostAsJsonAsync("/api/runner/claim", new
        {
            runnerId = RunnerId,
            runnerName = ProjectName,
            hostname = "host",
            pid = 1,
            backendName = "remote-runner",
            availableSlots = 1,
        });

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        Assert.Equal(nameof(RClaimStatus.Empty), (string?)System.Text.Json.Nodes.JsonNode.Parse(body)!["status"],
            ignoreCase: true);
        var card = await TaskAsync(http, "LP-NO-MODEL");
        Assert.Null(card["model"]);
        var refusal = card["executionLocation"]!["lastRejection"]!;
        Assert.Equal("host-model-unavailable", (string?)refusal["code"]);
        Assert.Equal(Contract.CapabilityProtocol.CliExecution(CliTypes.Claude), (string?)refusal["capability"]);
    }

    [Theory]
    [InlineData(null, "cli-execution:claude")]
    [InlineData(" ", "cli-execution:claude")]
    [InlineData(ModelIds.ClaudeSonnet5, "model-acceptance:claude:" + ModelIds.ClaudeSonnet5)]
    public void Refused_route_names_its_model_or_its_cli(string? model, string expected)
        => Assert.Equal(expected, Contract.CapabilityProtocol.RouteCapability("Claude", model));

    private static async Task<AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimResponse> ClaimWithSuccessfulPreflightAsync(
        RClient client, RClaim request)
        => await client.ClaimAsync(await PrepareClaimAsync(client, request), CancellationToken.None);

    private static async Task<RClaim> PrepareClaimAsync(RClient client, RClaim request)
    {
        var offered = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, offered.Status);
        return request with
        {
            ProjectPreflight = new AgentStudio.TaskServer.Contracts.RunnerWire.RunnerProjectPreflightReport(
                offered.ProjectId!, offered.RegistrationFingerprint!, true,
                "clone/fetch URLs match registration; write probe succeeded",
                DateTime.UtcNow, offered.RepositoryUrl!, offered.RepositoryUrl!),
        };
    }

    private static RClaim Claim(string idempotencyKey, string runnerId = RunnerId) =>
        new(runnerId, ProjectName, "host", 1, "remote-runner", IdempotencyKey: idempotencyKey);

    private static async Task<(HttpStatusCode Status, RLease Body)> AcquireAsync(
        HttpClient http, RClient client, string taskKey, string runnerId = RunnerId)
    {
        using var response = await http.PostAsJsonAsync("/api/runner/lease/acquire",
            new RAcquire(taskKey, runnerId, ProjectName, "host", Environment.ProcessId,
                "remote-runner", LeaseInstanceId: client.RunnerInstanceId));
        var body = await response.Content.ReadFromJsonAsync<RLease>();
        return (response.StatusCode, body!);
    }

    private static async Task RegisterCodingRunnerAsync(
        RClient client, HttpClient http, string? platformClass, int? hostCeiling = 4, string runnerId = RunnerId,
        string hostname = "test-host")
    {
        var clientId = await client.RegisterAsync(ProjectName, "service", CancellationToken.None);
        // The host has room for more runs than one project may use, so only
        // the project limit can hold a second claim.
        if (hostCeiling is not null)
        {
            var capacity = await http.PutAsJsonAsync(
                $"/api/clients/{clientId}/runner-capacity", new { maxParallelism = hostCeiling });
            capacity.EnsureSuccessStatusCode();
        }
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{runnerId}",
            new Contract.RegisterRunnerRequest(
                ProjectName, hostname, client.RunnerInstanceId, "1.0.0", Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.CodingExecutor]));
        registration.EnsureSuccessStatusCode();
        await AdvertiseAsync(http, client, platformClass, runnerId);
    }

    private static async Task AdvertiseAsync(
        HttpClient http, RClient client, string? platformClass, string runnerId = RunnerId)
    {
        var capabilities = new List<Contract.AdvertisedCapabilityDto>
        {
            new(Contract.CapabilityProtocol.CodingExecutor, "executor"),
            new(Contract.CapabilityProtocol.GitFetch, "source"),
            new(Contract.CapabilityProtocol.GitPush, "source"),
            new(Contract.CapabilityProtocol.RepositoryAccess, "source"),
            new(Contract.CapabilityProtocol.Disk, "foundation"),
            new(Contract.CapabilityProtocol.TaskServerConnectivity, "foundation"),
            new(Contract.CapabilityProtocol.CliExecution(CliTypes.Claude), "cli-execution", "ready",
                Version: Contract.ClaudeCliRelease.MinimumVersionForModel(ModelIds.ClaudeOpus56)),
            new(Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Claude, ModelIds.ClaudeOpus56), "model-acceptance", "ready"),
            new(Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Claude), "provider-auth", "ready"),
        };
        if (platformClass is not null)
            capabilities.Add(new Contract.AdvertisedCapabilityDto(platformClass, "platform", "ready"));
        var advertised = await http.PutAsJsonAsync(
            $"/api/v1/runners/{runnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(
                runnerId, client.RunnerInstanceId, Contract.CapabilityProtocol.CurrentSchemaVersion,
                DateTime.UtcNow, 180, DateTime.UtcNow.Ticks, capabilities));
        advertised.EnsureSuccessStatusCode();
    }

    private static async Task AssignAsync(HttpClient http, string executionRunner)
    {
        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/execution-runner",
            new { executionRunner, remoteExecutionEnabled = true });
        assignment.EnsureSuccessStatusCode();
    }

    private static async Task SetMaxParallelismAsync(HttpClient http, int maxParallelism)
    {
        var response = await http.PutAsJsonAsync(
            $"/api/projects/{ProjectName}/max-parallelism", new { maxParallelism });
        response.EnsureSuccessStatusCode();
    }

    private static async Task AddRepositoryUrlAsync(HttpClient http, string repositoryUrl)
    {
        var response = await http.PostAsJsonAsync(
            "/api/projects/PROJ-001/urls", new { label = "repo", url = repositoryUrl });
        response.EnsureSuccessStatusCode();
    }

    private void SeedTask(
        string state, string key, int order = 1, string prompt = "Do the placed work.", bool allowWebAccess = false,
        string mode = TaskModes.Coding)
    {
        var dir = Path.Combine(_watchPath, state, key);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "task.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            id = key,
            title = key,
            state,
            order,
            agent = "claude",
            kind = TaskKinds.Task,
            cliType = CliTypes.Claude,
            allowWebAccess,
            mode,
        }));
        File.WriteAllText(Path.Combine(dir, "prompt.md"), prompt);
        File.WriteAllText(Path.Combine(dir, "status.md"), "Result: pending.");
    }

    /// <summary>
    /// AGT-5331: a direct lease start needs a card already in Progress. Seed it
    /// after startup so boot recovery does not requeue a card without a run.
    /// </summary>
    private void SeedStartedTask(WebApplicationFactory<Program> factory, string key, int order = 1)
    {
        SeedTask(TaskStates.Progress, key, order);
        factory.Services.GetRequiredService<AgentStudio.Tasks.TaskIndexCache>().ForceRefresh();
    }

    private void SeedOrchestratorSessions()
    {
        var projectSession = Path.Combine(_watchPath, ".orchestrator", "orchestrator-session.json");
        var globalSession = Path.Combine(_workspace, ".runtime", "global-orchestrator-session.json");
        Directory.CreateDirectory(Path.GetDirectoryName(projectSession)!);
        Directory.CreateDirectory(Path.GetDirectoryName(globalSession)!);
        const string session = "{\"sessionId\":\"lease-placement-session\",\"model\":\"test\"}";
        File.WriteAllText(projectSession, session);
        File.WriteAllText(globalSession, session);
    }

    private WebApplicationFactory<Program> BuildFactory() =>
        new TestHostFactory()
            .WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Test");
                b.WithoutAutomaticCheckout();
                b.ConfigureTestServices(services =>
                {
                    // These requests own claim and completion state. Background
                    // reconciliation must not race their assertions or teardown.
                    TestHostFactory.RemoveBackgroundHostedServices(services);
                    services.AddSingleton(new AgentStudio.Runner.OverlapPredictionLedger(Path.Combine(_workspace, "overlap-predictions")));
                });
                b.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _workspace,
                        [AgentStudio.Cli.DemoQuotaSnapshots.ModeKey] = AgentStudio.Cli.DemoQuotaSnapshots.EmptyFixtureMode,
                        ["WatchPaths:0:Name"] = ProjectName,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _watchPath,
                        ["WatchPaths:0:RepositoryPath"] = _watchPath,
                        ["ReviewDecisionOrchestrator:Enabled"] = "false",
                        // Keep index refresh independent of the coalescing timer.
                        ["TaskIndexCache:RefreshCoalesceMilliseconds"] = "0",
                    });
                });
            });
}
