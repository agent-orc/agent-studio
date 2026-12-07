extern alias RunnerAssembly;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using AgentStudio.CliHosting;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Security;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Runner = RunnerAssembly::AgentRunner;
using Xunit;

namespace TaskServer.Tests;

[CollectionDefinition(nameof(HostPlacementTests), DisableParallelization = true)]
public sealed class HostPlacementTestCollection { }

[Collection(nameof(HostPlacementTests))]
public sealed class HostPlacementTests
{
    private static readonly DateTime Queued = new(2026, 10, 27, 8, 0, 0, DateTimeKind.Utc);
    private const string PlacementPath = "/api/v1/hosts/host/placement-advertisement";

    [Fact]
    public async Task Coding_daemon_publishes_verified_cache_and_recovers_lost_acknowledgement_and_restart()
    {
        using var temp = new TempDirectory();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = deadline.Token;
        var seed = Path.Combine(temp.Path, "seed");
        Directory.CreateDirectory(seed);
        await GitAsync(seed, ct, "init", "-b", "develop");
        await GitAsync(seed, ct, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
            "commit", "--allow-empty", "-m", "Fixture commit");
        await GitAsync(temp.Path, ct, "clone", "--bare", seed, "origin.git");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var git = Process.Start(new ProcessStartInfo("git",
            ["daemon", "--reuseaddr", "--export-all", "--enable=receive-pack",
                "--listen=127.0.0.1", $"--port={port}", $"--base-path={temp.Path}", temp.Path])
        {
            UseShellExecute = false,
        })!;
        var contextRoot = TaskCleanContextStore.RootOverrideEnvironmentVariable;
        var previousContextRoot = Environment.GetEnvironmentVariable(contextRoot);
        Environment.SetEnvironmentVariable(contextRoot, Path.Combine(temp.Path, "clean-context"));
        try
        {
            await WaitForGitAsync(port, git, ct);
            var origin = $"git://127.0.0.1:{port}/origin.git";
            await using var authority = new PlacementAuthority(Path.Combine(temp.Path, "authority"));
            var store = authority.Services.GetRequiredService<TaskServerStore>();
            var project = await ReadyProjectAsync(store, count: 0);
            await store.RegisterProjectRepositoryAsync(new RegisterProjectRepositoryRequest(project.ProjectId,
                project.WorkspaceId, project.Name, project.TaskKeyPrefix, origin, "develop"), "operator", ct);
            var options = DaemonOptions(temp.Path, "coding");
            var cache = Path.Combine(Runner.GitWorkspace.CachePathForProject(options.WorkDir, project.ProjectId), "repo");
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            await GitAsync(temp.Path, ct, "clone", origin, cache);
            var clock = authority.Services.GetRequiredService<TimeProvider>();
            var owner = await store.BootstrapStudioAuthAsync(
                new StudioBootstrapRequest("owner", "fixture owner password " + Guid.NewGuid().ToString("N")), false, ct);
            var secret = await store.BeginStudioTotpAsync(owner.SessionToken, ct);
            var recoveryCodes = await store.ConfirmStudioTotpAsync(owner.SessionToken,
                SecondFactorCodes.CurrentTotp(secret, clock.GetUtcNow().UtcDateTime), ct);
            await store.VerifyStudioStepUpAsync(owner.SessionToken, recoveryCodes[0], ct);
            var codingToken = await RunnerTokenAsync(store, options, ct, owner.SessionToken);
            var reviewOptions = DaemonOptions(temp.Path, "review");
            var reviewToken = await RunnerTokenAsync(store, reviewOptions, ct);
            await RegisterReviewAsync("review-first");
            await store.UpdateHostProjectPolicyAsync("host", new(false, [project.ProjectId], 0), "test", ct);
            Assert.Null(await store.GetHostPlacementAsync("host", ct));

            var first = new PlacementDelivery(dropFirstAcknowledgement: true);
            await RunDaemonAsync("coding-first", first);
            var request = first.Requests.First();
            Assert.Equal(2, first.Requests.Count);
            Assert.Equal(request.ExpectedVersion, first.Requests.Last().ExpectedVersion);
            var warm = (await store.GetHostPlacementAsync("host", ct))!;
            Assert.Equal(("coding", "coding-first", 1L), (warm.RunnerId, warm.InstanceId, warm.Version));
            Assert.Equal(["coding"], warm.Roles);
            Assert.Contains(project.ProjectId, warm.RepositoryIds);
            Assert.Contains(project.ProjectId, warm.WarmRepositoryIds);

            await RegisterReviewAsync("review-second");
            Assert.Equal(warm.Version, (await store.GetHostPlacementAsync("host", ct))!.Version);
            using var writer = authority.CreateClient();
            writer.DefaultRequestHeaders.Authorization = new("Bearer", codingToken);
            writer.DefaultRequestHeaders.Add(TaskServerProtocol.HeaderName, TaskServerProtocol.Current.ToString());
            var probePath = $"/api/v1/runners/coding/project-probes/{project.ProjectId}";
            using var failed = await writer.PostAsJsonAsync(probePath,
                new ProjectRepositoryProbeRequest(origin, origin, false, false, false, InstanceId: "coding-first"), ct);
            failed.EnsureSuccessStatusCode();
            Assert.Empty((await store.GetHostPlacementAsync("host", ct))!.WarmRepositoryIds);

            Directory.Delete(cache, recursive: true);
            var second = new PlacementDelivery(dropFirstAcknowledgement: false);
            await RunDaemonAsync("coding-second", second);
            var cold = (await store.GetHostPlacementAsync("host", ct))!;
            Assert.Equal(("coding", "coding-second", 2L), (cold.RunnerId, cold.InstanceId, cold.Version));
            Assert.Contains(project.ProjectId, cold.RepositoryIds);
            Assert.Empty(cold.WarmRepositoryIds);
            Assert.False(Directory.Exists(cache));

            using var stale = await writer.PutAsJsonAsync(PlacementPath, request with { ExpectedVersion = cold.Version }, ct);
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal("runner-instance-stale", (await stale.Content.ReadFromJsonAsync<ApiError>(ct))?.Code);
            using var staleProbe = await writer.PostAsJsonAsync(probePath,
                new ProjectRepositoryProbeRequest(origin, origin, true, true, false, InstanceId: "coding-first"), ct);
            Assert.Equal(HttpStatusCode.Conflict, staleProbe.StatusCode);
            Assert.Equal(cold.Version, (await store.GetHostPlacementAsync("host", ct))!.Version);

            async Task RunDaemonAsync(string instance, PlacementDelivery transport)
            {
                using var http = authority.CreateDefaultClient(transport);
                http.DefaultRequestHeaders.Add(TaskServerProtocol.HeaderName, TaskServerProtocol.Current.ToString());
                using var client = new Runner.TaskServerClient(http, options.RunnerId, authToken: codingToken,
                    options: options, runnerInstanceId: instance);
                await client.EnsureCompatibleAsync(ct);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var logs = new ConcurrentQueue<string>();
                var daemon = new Runner.RemoteRunnerDaemon(options, client, logs.Enqueue).RunAsync(stop.Token);
                try
                {
                    var completed = await Task.WhenAny(daemon, transport.Acknowledged.Task).WaitAsync(ct);
                    await completed;
                    Assert.True(transport.Acknowledged.Task.IsCompletedSuccessfully,
                        "Daemon stopped before publication. " + string.Join(Environment.NewLine, logs));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    Assert.Fail("Daemon publication timed out. " + string.Join(Environment.NewLine, logs));
                }
                finally
                {
                    await stop.CancelAsync();
                    try { await daemon.WaitAsync(ct); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
            }

            async Task RegisterReviewAsync(string instance)
            {
                using var http = authority.CreateClient();
                http.DefaultRequestHeaders.Add(TaskServerProtocol.HeaderName, TaskServerProtocol.Current.ToString());
                using var client = new Runner.TaskServerClient(http, reviewOptions.RunnerId, authToken: reviewToken,
                    options: reviewOptions, runnerInstanceId: instance);
                await client.EnsureCompatibleAsync(ct);
                await client.RegisterAsync(reviewOptions.RunnerName, "review-executor", ct);
                await client.AdvertiseCapabilitiesAsync(
                    [new(CapabilityProtocol.ReviewExecutor, "executor")], null, 1, ct);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(contextRoot, previousContextRoot);
            if (!git.HasExited) git.Kill(entireProcessTree: true);
            await git.WaitForExitAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Replaying_or_republishing_a_stale_probe_cannot_extend_warmth()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(Queued));
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await store.InitializeAsync();
        var project = await ReadyProjectAsync(store, count: 0);
        await RegisterAsync(store);
        const string origin = "https://github.com/example/repository.git";
        await store.RegisterProjectRepositoryAsync(new RegisterProjectRepositoryRequest(project.ProjectId,
            project.WorkspaceId, project.Name, project.TaskKeyPrefix, origin, "develop"), "operator", default);
        await store.RecordProjectRepositoryProbeAsync(project.ProjectId, "runner",
            new ProjectRepositoryProbeRequest(origin, origin, true, true, false, InstanceId: "instance"), default);
        clock.Advance(TimeSpan.FromMinutes(4));
        var request = new UpsertHostPlacementRequest("runner", "instance", ["coding"], "linux", "x64",
            ["process"], [], [], [project.ProjectId], [project.ProjectId], 0, RunnerObserved: true);
        var warm = await store.UpsertHostPlacementAsync("host", request, "runner", default);
        Assert.Single(warm.WarmRepositoryIds);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty((await store.GetHostPlacementAsync("host", default))!.WarmRepositoryIds);
        var replay = await store.UpsertHostPlacementAsync("host", request, "runner", default);
        Assert.Equal((warm.Version, warm.UpdatedAt), (replay.Version, replay.UpdatedAt));
        Assert.Empty(replay.WarmRepositoryIds);
        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.UpsertHostPlacementAsync("host", request with { ExpectedVersion = warm.Version }, "runner", default));
        Assert.Equal("repository-proof-required", stale.Code);
    }

    private static Runner.RunnerOptions DaemonOptions(string root, string role)
        => new()
        {
            ServerUrl = "http://localhost",
            RunnerId = role,
            RunnerName = role,
            Hostname = "host",
            BackendName = "fixture",
            BaseBranch = "develop",
            WorkDir = Path.Combine(root, role, "work"),
            StateDir = Path.Combine(root, role, "state"),
            Role = role,
            HostAdapter = true,
            PostMergeEnabled = false,
            HostMaxParallelism = 1,
            PollSeconds = 2,
            CodexCliBin = Path.Combine(root, "missing-codex"),
            ClaudeCliBin = Path.Combine(root, "missing-claude"),
        };

    private static async Task<string> RunnerTokenAsync(
        TaskServerStore store, Runner.RunnerOptions options, CancellationToken ct, string? ownerSession = null)
    {
        var host = options.Role == RunnerCredentialRoles.Coding ? options.Hostname : null;
        var enrolment = await store.CreateEnrolmentAsync(new CreateEnrolmentRequest("fixture-" + options.RunnerId,
            TaskServerPrincipalKinds.Runner, options.RunnerId, Role: options.Role, HostId: host), "test", ct, ownerSession);
        var exchanged = await store.ExchangeEnrolmentAsync(
            new ExchangeEnrolmentRequest(enrolment.EnrolmentCode, enrolment.InstallationId), ct);
        return exchanged.Issued.Credential!;
    }

    private static async Task GitAsync(string cwd, CancellationToken ct, params string[] args)
    {
        var result = await Runner.ProcessRunner.RunAsync("git", args, cwd, ct: ct);
        Assert.True(result.Success, result.StdErr);
    }

    private static async Task WaitForGitAsync(int port, Process daemon, CancellationToken ct)
    {
        while (true)
        {
            Assert.False(daemon.HasExited, "Fixture Git daemon exited.");
            using var client = new TcpClient();
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, port, ct);
                return;
            }
            catch (SocketException) { await Task.Delay(50, ct); }
        }
    }

    private sealed class PlacementDelivery(bool dropFirstAcknowledgement) : DelegatingHandler
    {
        public List<UpsertHostPlacementRequest> Requests { get; } = [];
        public TaskCompletionSource Acknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Put || request.RequestUri!.AbsolutePath != PlacementPath)
                return await base.SendAsync(request, ct);
            Requests.Add((await request.Content!.ReadFromJsonAsync<UpsertHostPlacementRequest>(ct))!);
            var response = await base.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return response;
            if (dropFirstAcknowledgement && Requests.Count == 1)
            {
                response.Dispose();
                throw new HttpRequestException("Fixture dropped a committed acknowledgement.");
            }
            Acknowledged.TrySetResult();
            return response;
        }
    }

    private sealed class PlacementAuthority(string dataDirectory) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskServer:DataDirectory"] = dataDirectory,
                    ["TaskServer:RetentionSchedulerEnabled"] = "false",
                    ["AUTH"] = "bearer",
                    ["STUDIO_AUTH_TOKEN"] = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                    ["ENGINE_AUTH_TOKEN"] = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                }));
        }
    }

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

    [Theory]
    [InlineData("shadow", "host")]
    [InlineData("on", "host")]
    [InlineData("canary", "outside-canary")]
    [InlineData("canary", "host")]
    public async Task An_incomplete_cohort_records_shadow_placement_without_enforcement(string mode, string hostId)
    {
        using var temp = new TempDirectory();
        var seed = Store(temp.Path, "shadow");
        await seed.InitializeAsync();
        var project = await ReadyProjectAsync(seed);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions
        {
            DataDirectory = temp.Path,
            DynamicPlacementMode = mode,
            DynamicPlacementCanaryProjectId = project.ProjectId,
            DynamicPlacementCanaryHostIds = ["host"],
        }), new ManualTimeProvider(new DateTimeOffset(Queued)));
        await store.InitializeAsync();
        await RegisterAsync(store, hostId);
        var claim = await store.ClaimAsync(Acknowledged(), "runner", default);
        Assert.Equal("claimed", claim.Status);
        var receipt = Assert.Single(await store.ListPlacementShadowReceiptsAsync(null, 10, default, project.ProjectId));
        Assert.Empty(await store.ListPlacementShadowReceiptsAsync(null, 10, default, "other-project"));
        var byName = Assert.Single(await store.ListPlacementShadowReceiptsAsync(null, 10, default, "registry-id", project.Name));
        Assert.Equal(receipt.Id, byName.Id);
        Assert.Equal(project.ProjectId, receipt.ProjectId);
        Assert.Equal(hostId, receipt.HostId);
        Assert.Equal("claimed", receipt.ActualStatus);
        Assert.Equal("rejected", receipt.ShadowStatus);
        Assert.Contains("host-advertisement-missing", receipt.RejectedReasons);
        Assert.Null(receipt.CodingEvaluation);
        Assert.Equal(project.ProjectId, claim.Task!.ProjectId);
        Assert.Equal(claim.Lease!.LeaseId, receipt.LeaseId);
        Assert.Equal(claim.Lease.Fence, receipt.Fence);
        Assert.Equal(claim.Lease.Fence, receipt.AuthorityEpoch);
    }

    [Fact]
    public async Task A_newer_receipt_from_another_host_does_not_displace_the_selected_canary_refusal()
    {
        using var temp = new TempDirectory();
        var seed = Store(temp.Path, "shadow");
        await seed.InitializeAsync();
        var project = await ReadyProjectAsync(seed);
        await using var factory = new PlacementApiFactory(temp.Path, project.ProjectId);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(TaskServerProtocol.HeaderName, TaskServerProtocol.Current.ToString());
        client.DefaultRequestHeaders.Add("X-Client-Id", "placement-test");
        var store = factory.Services.GetRequiredService<TaskServerStore>();
        await RegisterAsync(store);
        await RegisterAsync(store, "other-host", "other-runner");
        var refused = await store.ClaimAsync(Acknowledged(), "runner", default);
        Assert.Equal("empty", refused.Status);
        var claimed = await store.ClaimAsync(Acknowledged() with { RunnerId = "other-runner" }, "other-runner", default);
        Assert.Equal("claimed", claimed.Status);

        const string route = "/api/v1/hosts/placement-shadow?limit=1";
        var unscoped = await client.GetFromJsonAsync<PlacementReceipts>($"{route}&projectId={project.ProjectId}");
        var newest = Assert.Single(unscoped!.Receipts);
        Assert.Equal("other-host", newest.HostId);
        var selectedRoute = $"{route}&projectId=registry-id&projectName={project.Name}&runnerIds=runner&runnerIds=absent";
        var scoped = await client.GetFromJsonAsync<PlacementReceipts>(
            $"{selectedRoute}&observedSince={Queued.AddSeconds(-90):O}&observedThrough={Queued:O}");
        var selected = Assert.Single(scoped!.Receipts);
        Assert.Equal("host", selected.HostId);
        Assert.Equal("empty", selected.ActualStatus);
        Assert.Equal(project.ProjectId, selected.ProjectId);
        Assert.True(selected.CodingEvaluation?.CanaryEnforced);
        var expired = await client.GetFromJsonAsync<PlacementReceipts>($"{selectedRoute}&observedSince={Queued.AddSeconds(1):O}");
        Assert.Empty(expired!.Receipts);
        Assert.Equal(project.ProjectId, expired.ProjectId);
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

    private sealed record PlacementReceipts(PlacementShadowReceipt[] Receipts, string? ProjectId);

    private sealed class PlacementApiFactory(string dataDirectory, string projectId) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskServer:DataDirectory"] = dataDirectory,
                    ["TaskServer:ListenUrl"] = string.Empty,
                    ["TaskServer:RetentionSchedulerEnabled"] = "false",
                    ["TaskServer:DynamicPlacementMode"] = "canary",
                    ["TaskServer:DynamicPlacementCanaryProjectId"] = projectId,
                    ["TaskServer:DynamicPlacementCanaryHostIds:0"] = "host",
                    ["TaskServer:DynamicPlacementCanaryHostIds:1"] = "peer-host",
                }));
            builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(new ManualTimeProvider(new DateTimeOffset(Queued))));
        }
    }
}
