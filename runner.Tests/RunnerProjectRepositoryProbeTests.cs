using System.Net;
using System.Net.Http.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

public sealed class RunnerProjectRepositoryProbeTests
{
    [Fact]
    public async Task Missing_repository_url_skips_project_and_reports_following_project()
    {
        var server = new ProbeServer([("missing", null), ("ready", "https://example.invalid/ready.git")]);
        var (probe, client, logs, git, _) = CreateProbe(server);
        using (client)
            await probe.RunOnceAsync(CancellationToken.None);

        Assert.Equal(["ready"], server.ReportedProjects);
        Assert.Equal(["https://example.invalid/ready.git"], git.Origins);
        Assert.Empty(logs);
    }

    [Fact]
    public async Task Project_exception_logs_id_and_type_and_continues()
    {
        var server = new ProbeServer([("broken", "https://example.invalid/broken.git"),
            ("ready", "https://example.invalid/ready.git")]) { FailingProject = "broken" };
        var (probe, client, logs, git, _) = CreateProbe(server);
        using (client)
            await probe.RunOnceAsync(CancellationToken.None);

        Assert.Equal(["ready"], server.ReportedProjects);
        Assert.Equal(["https://example.invalid/ready.git"], git.Origins);
        Assert.Contains(logs, line => line.Contains("projectId=broken", StringComparison.Ordinal)
            && line.Contains("type=HttpRequestException", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("example.invalid", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Placement_keeps_fresh_cache_evidence_when_an_earlier_probe_expires_during_the_sweep()
    {
        var work = Directory.CreateTempSubdirectory("placement-probe-");
        try
        {
            const string first = "first";
            const string second = "second";
            var origin = Path.Combine(work.FullName, "origin");
            Directory.CreateDirectory(origin);
            await GitAsync(origin, "init", "-b", "develop");
            await GitAsync(origin, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                "commit", "--allow-empty", "-m", "Fixture commit");
            var commit = (await GitAsync(origin, "rev-parse", "HEAD")).Trim();
            foreach (var projectId in new[] { first, second })
            {
                var cache = GitWorkspace.CachePathForProject(work.FullName, projectId);
                Directory.CreateDirectory(cache);
                await GitAsync(cache, "clone", origin, "repo");
            }

            var clock = new FakeTimeProvider();
            var server = new ProbeServer([(first, origin), (second, origin)]) { Clock = clock };
            var (probe, client, _, _, options) = CreateProbe(server, work.FullName, commit);
            using (client)
            {
                var ct = CancellationToken.None;
                await client.EnsureCompatibleAsync(ct);
                await client.AdvertiseCapabilitiesAsync(
                    [new(CapabilityProtocol.AttemptContainment, "containment", Identity: "process")], null, 1, ct);
                await probe.RunOnceAsync(new RunnerHostPlacementPublisher(options, client), ct, clock);
            }

            Assert.Equal([first, second], server.ReportedProjects);
            Assert.NotNull(server.Placement);
            Assert.Equal([first, second], server.Placement.RepositoryIds);
            Assert.Equal([second], server.Placement.WarmRepositoryIds);
        }
        finally { work.Delete(recursive: true); }
    }

    private static async Task<string> GitAsync(string cwd, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, cwd, ct: CancellationToken.None);
        Assert.True(result.Success, result.StdErr);
        return result.StdOut;
    }

    [Theory]
    [InlineData("coding", true)]
    [InlineData("review", false)]
    public async Task Proves_only_the_origin_access_needed_by_the_role(string role, bool requiresPush)
    {
        var server = new ProbeServer([("ready", "https://example.invalid/ready.git")]);
        var (probe, client, _, git, _) = CreateProbe(server, role: role);
        using (client)
            await probe.RunOnceAsync(CancellationToken.None);
        Assert.Equal(requiresPush, Assert.Single(git.Bindings).RequiresPush);
        var report = Assert.Single(server.Reports);
        Assert.Equal(requiresPush, report.PushSucceeded);
        Assert.Equal(requiresPush ? report.ObservedFetchUrl : null, report.ObservedPushUrl);
    }

    private static (RunnerProjectRepositoryProbe Probe, TaskServerClient Client,
        List<string> Logs, RecordingGit Git, RunnerOptions Options) CreateProbe(
            ProbeServer server, string? workDir = null, string? commit = null, string role = "coding")
    {
        var options = new RunnerOptions
        {
            ServerUrl = "http://task-server",
            RunnerId = "runner-test",
            Role = role,
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            WorkDir = workDir ?? Path.GetTempPath(),
            BaseBranch = "main",
            StateDir = Path.Combine(Path.GetTempPath(), "repository-probe-test-" + Guid.NewGuid().ToString("N")),
        };
        var http = new HttpClient(server) { BaseAddress = new Uri(options.ServerUrl) };
        var client = new TaskServerClient(http, options.RunnerId, options: options, runnerInstanceId: "instance");
        var logs = new List<string>();
        var git = new RecordingGit(commit);
        return (new RunnerProjectRepositoryProbe(options, client, git, logs.Add), client, logs, git, options);
    }

    private sealed class RecordingGit(string? commit) : IRepositoryGitProof
    {
        public List<RepositoryAccessBinding> Bindings { get; } = [];
        public IEnumerable<string> Origins => Bindings.Select(binding => binding.Origin);

        public Task<RepositoryAccessProof> ProveAsync(
            RepositoryAccessBinding binding, string? generation, CancellationToken ct)
        {
            Bindings.Add(binding);
            return Task.FromResult(new RepositoryAccessProof(binding.Purpose, binding.Origin,
                true, binding.RequiresPush, binding.RequiresPush, "ready") { CommitSha = commit });
        }
    }

    private sealed class ProbeServer((string Id, string? Origin)[] projects) : HttpMessageHandler
    {
        private static readonly DateTime ObservedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public List<ProjectRepositoryProbeRequest> Reports { get; } = [];
        public string? FailingProject { get; init; }
        public FakeTimeProvider? Clock { get; init; }
        public UpsertHostPlacementRequest? Placement { get; private set; }
        public List<string> ReportedProjects { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/protocol/compatibility")
                return Reply(new ProtocolCompatibilityResponse(true, new ProtocolRangeDto(
                    TaskServerProtocol.Current, TaskServerProtocol.MinimumSupported, TaskServerProtocol.MaximumSupported,
                    "test", "test", ["runner"], ["coding-plane", HostPlacementProtocol.Capability])));
            if (path == "/api/v1/runners/runner-test/capabilities")
                return Reply<object?>(null);
            if (path == "/api/v1/hosts/test-host/placement-advertisement" && request.Method == HttpMethod.Put)
                return await RecordPlacementAsync(request, ct);
            if (path == "/api/v1/projects")
                return Reply(projects.Select(project => new ProjectDto(project.Id, "workspace", project.Id,
                    project.Id, 1, ObservedAt, ObservedAt)).ToArray());

            foreach (var project in projects)
            {
                if (path == $"/api/v1/projects/{project.Id}/repository")
                {
                    if (project.Id == FailingProject)
                        return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                    return Reply(new ProjectRepositoryStatusDto(
                        new ProjectRepositoryDto(project.Id, project.Id, project.Origin!, "develop",
                            null, "default", ObservedAt, "test"), []));
                }
                if (path == $"/api/v1/runners/runner-test/project-probes/{project.Id}")
                {
                    if (ReportedProjects.Count > 0)
                        Clock?.Advance(HostPlacementProtocol.RepositoryProofLifetime);
                    Reports.Add((await request.Content!.ReadFromJsonAsync<ProjectRepositoryProbeRequest>(ct))!);
                    ReportedProjects.Add(project.Id);
                    return Reply(new ProjectRepositoryProbeDto(project.Id, "runner-test", true,
                        ProjectRepositoryProbeVerdicts.Admitted, null, Clock?.GetUtcNow().UtcDateTime ?? ObservedAt,
                        InstanceId: "instance"));
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private async Task<HttpResponseMessage> RecordPlacementAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Placement = await request.Content!.ReadFromJsonAsync<UpsertHostPlacementRequest>(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create<object?>(null) };
        }

        private static HttpResponseMessage Reply<T>(T value)
            => new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(value),
            };
    }
}
