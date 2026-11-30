extern alias RunnerAssembly;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using AgentStudio.CliHosting;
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
            var codingToken = await RunnerTokenAsync(store, options.RunnerId, ct);
            var reviewOptions = DaemonOptions(temp.Path, "review");
            var reviewToken = await RunnerTokenAsync(store, reviewOptions.RunnerId, ct);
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

    private static async Task<string> RunnerTokenAsync(TaskServerStore store, string runner, CancellationToken ct)
        => (await store.CreatePrincipalAsync(new CreatePrincipalRequest("fixture-" + runner,
            TaskServerPrincipalKinds.Runner, RunnerId: runner), "test", ct)).Credential!;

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
             "provider-auth:codex", "repository:project"], Queued, Queued,
            TimeSpan.FromSeconds(30), false, true, true);
        Assert.Equal(eligible, decision.Eligible);
        if (!eligible) Assert.NotEmpty(decision.Rejected);
    }

    [Fact]
    public void Warm_mirror_is_a_bounded_preference_and_queue_age_releases_cold_host()
    {
        var cold = Advert("cold", "runner", "coding", "linux", "x64", "container",
            "sha256:a", "codex", "project");
        var early = HostPlacementPolicy.Decide(cold, "coding", "project", [],
            Queued, Queued.AddSeconds(29), TimeSpan.FromSeconds(30), true, true, true);
        var aged = HostPlacementPolicy.Decide(cold, "coding", "project", [],
            Queued, Queued.AddSeconds(30), TimeSpan.FromSeconds(30), true, true, true);
        Assert.True(early.Eligible);
        Assert.True(early.WarmPreferenceActive);
        Assert.True(aged.Eligible);
        Assert.False(aged.WarmPreferenceActive);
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

    [Fact]
    public async Task Canary_requires_current_allocation_ack_and_preserves_running_lease()
    {
        using var temp = new TempDirectory();
        var store = Store(temp.Path, "canary");
        await store.InitializeAsync();
        var project = await ReadyProjectAsync(store, 2);
        await RegisterAsync(store);
        await store.UpsertHostPlacementAsync("host", new UpsertHostPlacementRequest(
            "runner", "instance", ["coding"], "linux", "x64", ["container"],
            ["sha256:a"], ["codex"], [project.ProjectId], [], 0), "runner", default);
        var first = await store.ClaimAsync(Acknowledged(), "runner", default);
        Assert.Equal("claimed", first.Status);
        var capacity = (await store.GetRuntimeCapacitySettingsAsync("host", default))!;
        await store.UpdateRuntimeCapacitySettingsAsync("host",
            new UpdateRuntimeCapacitySettingsRequest(3, 80, "balanced", capacity.Version),
            "operator", default);
        var stale = await store.ClaimAsync(Acknowledged(), "runner", default);
        Assert.Equal("empty", stale.Status);
        Assert.Contains("allocation-version-mismatch", stale.PlacementReason);
        var renewed = await store.RenewLeaseAsync(first.Run!.RunId,
            new LeaseRenewRequest("runner", "instance", first.Lease!.LeaseId,
                first.Lease.Fence), "runner", default);
        Assert.Equal("active", renewed.Lease!.Status);
    }

    [Fact]
    public async Task Hundred_concurrent_claims_create_one_authority_holder()
    {
        using var temp = new TempDirectory();
        var store = Store(temp.Path, "canary");
        await store.InitializeAsync();
        var project = await ReadyProjectAsync(store);
        await RegisterAsync(store);
        await AdvertiseAsync(store, "host", "runner", project.ProjectId);
        var claims = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ =>
            store.ClaimAsync(Acknowledged(), "runner", default)));
        Assert.Single(claims, claim => claim.Status == "claimed");
        Assert.Single((await store.ListPlacementShadowReceiptsAsync(null, 100, default))
            .Where(receipt => receipt.ActualStatus == "claimed"));
    }

    [Fact]
    public async Task Eligible_cold_host_claims_after_warm_window()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(Queued));
        var store = new TaskServerStore(Options.Create(new TaskServerOptions
        {
            DataDirectory = temp.Path,
            DynamicPlacementMode = "canary",
            DynamicPlacementCanaryHostIds = ["cold"],
            DynamicPlacementWarmPreferenceSeconds = 30,
        }), clock);
        await store.InitializeAsync();
        var project = await ReadyProjectAsync(store);
        await RegisterAsync(store, "cold", "cold-runner");
        await RegisterAsync(store, "warm", "warm-runner");
        await AdvertiseAsync(store, "cold", "cold-runner", project.ProjectId);
        await AdvertiseAsync(store, "warm", "warm-runner", project.ProjectId, warm: true);
        await store.ClaimAsync(new ClaimRequest("warm-runner", "instance", AvailableSlots: 0,
            EffectiveMaxParallelism: 2, RuntimeCapacityAppliedVersion: 1), "warm-runner", default);

        var early = await store.ClaimAsync(new ClaimRequest("cold-runner", "instance",
            EffectiveMaxParallelism: 2, RuntimeCapacityAppliedVersion: 1), "cold-runner", default);
        Assert.Equal("warm-repository-preference", early.PlacementReason);
        clock.Advance(TimeSpan.FromSeconds(30));
        var aged = await store.ClaimAsync(new ClaimRequest("cold-runner", "instance",
            EffectiveMaxParallelism: 2, RuntimeCapacityAppliedVersion: 1), "cold-runner", default);
        Assert.Equal("claimed", aged.Status);
        Assert.Equal("cold", aged.Task is null ? null :
            (await store.ListPlacementShadowReceiptsAsync(aged.Task.TaskId, 10, default))
                .First(receipt => receipt.ActualStatus == "claimed").HostId);
    }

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
            { DataDirectory = path, DynamicPlacementMode = mode,
                DynamicPlacementCanaryHostIds = ["host"] }),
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
                BootstrapMaxParallelism: 2), runner, default);

    private static Task AdvertiseAsync(TaskServerStore store, string host, string runner,
        string projectId, bool warm = false)
        => store.UpsertHostPlacementAsync(host, new UpsertHostPlacementRequest(
            runner, "instance", ["coding"], "linux", "x64", ["container"],
            ["sha256:a"], ["codex"], [projectId], warm ? [projectId] : [], 0),
            runner, default);

    private static ClaimRequest Acknowledged()
        => new("runner", "instance", EffectiveMaxParallelism: 2,
            RuntimeCapacityAppliedVersion: 1);
}
