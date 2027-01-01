using System.Net;
using System.Net.Http.Json;
using AgentStudio.CodeQuality;
using AgentStudio.CodeQualityMetrics;
using AgentStudio.Clients;
using AgentStudio.Registry;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5781 items 11 and 12: ingestion (host binding, size/path validation, replay
/// protection) and the read endpoints (latest, files, dependencies, findings).</summary>
public sealed class CodeQualityEndpointsTests : IDisposable
{
    private readonly string _root = AgentStudio.TestSupport.TestTempRoot.Create("code-quality");
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
    private const string Sha1 = "111111111111111111111111111111111111111a";
    private const string Sha2 = "222222222222222222222222222222222222222b";

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host(RunnerPrincipal? runner = null)
        => new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root, ["Security:Profile"] = "local", ["AllowedHosts"] = "*" }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton(new CodeQualityStore(
                    Path.Combine(_root, "code-quality"), _clock)));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
                if (runner is not null)
                    services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter>(
                        new RunnerPrincipalInjection(runner, "/api/runner/code-quality"));
            });
        });

    private static HttpClient Client(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    private string Project(IServiceProvider services, string name = "demo")
        => services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Directory.CreateDirectory(Path.Combine(_root, name)).FullName, name, DefaultWorkspace.Id, _clock).DisplayName;

    private static MeasurementResult Measurement(string commit, IReadOnlyList<FileMetrics>? files = null,
        IReadOnlyList<RuleFinding>? findings = null) => new(
        SchemaVersion: SchemaVersions.Measurement, Commit: commit, BaseCommit: null, BaseLabel: null,
        State: RepositoryState.Measured,
        Run: new RunInfo("code-quality-metrics --repo . --commit " + commit, "X64", 4, 1234, 999_999),
        Parts: [],
        Files: files ?? [],
        Findings: findings ?? [],
        Rings: [], BaseRings: [], ChangedTogetherPairs: [], PointsToTrouble: [],
        History: new CommitHistorySummary(0, 0, 0), Trend: []);

    private static FileMetrics File(string path, string part = "Backend", string feature = "Widgets") => new(
        Path: path, Part: part, Feature: feature, IsTestFile: false, Lines: 10, Branches: 2,
        LongestMethodLines: 5, MostBranchesInMethod: 1, DeepestNesting: 1, DuplicateLines: 0,
        Uses: [], UsedBy: [], TestFilesNamingIt: [], Changes: 1, Repairs: 0, Status: FileStatus.Unchanged);

    [Fact]
    public async Task Ingest_then_latest_reports_the_measurement()
    {
        var runner = new RunnerPrincipal("runner-1", "runner-1", "credential", new HashSet<string>()) { Projects = ["demo"] };
        await using var factory = Host(runner);
        var project = Project(factory.Services);
        using var client = Client(factory);

        var measurement = Measurement(Sha1, [File("backend/Widgets/Widget.cs")]);
        var post = await client.PostAsJsonAsync($"/api/runner/code-quality/projects/{project}/measurements", measurement);
        Assert.Equal(HttpStatusCode.NoContent, post.StatusCode);

        var latest = await client.GetFromJsonAsync<CodeQualityLatestResponse>(
            $"/api/projects/{project}/code-quality/latest");
        Assert.NotNull(latest);
        Assert.True(latest!.Measured);
        Assert.Equal(Sha1, latest.Commit);
        Assert.Equal(1, latest.FileCount);
    }

    [Fact]
    public async Task Replaying_the_same_commit_keeps_the_first_record()
    {
        var runner = new RunnerPrincipal("runner-1", "runner-1", "credential", new HashSet<string>()) { Projects = ["demo"] };
        await using var factory = Host(runner);
        var project = Project(factory.Services);
        using var client = Client(factory);

        var first = Measurement(Sha1, [File("backend/Widgets/Widget.cs")]);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PostAsJsonAsync($"/api/runner/code-quality/projects/{project}/measurements", first)).StatusCode);

        // A replay of the same commit, even with a different payload, keeps the first record.
        var replay = Measurement(Sha1, [File("backend/Widgets/Widget.cs"), File("backend/Widgets/Other.cs")]);
        var second = await client.PostAsJsonAsync($"/api/runner/code-quality/projects/{project}/measurements", replay);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        var latest = await client.GetFromJsonAsync<CodeQualityLatestResponse>(
            $"/api/projects/{project}/code-quality/latest");
        Assert.Equal(1, latest!.FileCount);
    }

    [Fact]
    public async Task A_host_of_another_project_is_refused()
    {
        var runner = new RunnerPrincipal("runner-1", "runner-1", "credential", new HashSet<string>()) { Projects = ["someone-else"] };
        await using var factory = Host(runner);
        var project = Project(factory.Services);
        using var client = Client(factory);

        var response = await client.PostAsJsonAsync($"/api/runner/code-quality/projects/{project}/measurements",
            Measurement(Sha1));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task An_unmeasured_project_explains_why()
    {
        await using var factory = Host();
        var project = Project(factory.Services);
        using var client = Client(factory);

        var latest = await client.GetFromJsonAsync<CodeQualityLatestResponse>(
            $"/api/projects/{project}/code-quality/latest");
        Assert.False(latest!.Measured);
        Assert.NotNull(latest.Reason);
    }

    [Fact]
    public async Task A_measurement_with_an_escaping_path_is_rejected()
    {
        var runner = new RunnerPrincipal("runner-1", "runner-1", "credential", new HashSet<string>()) { Projects = ["demo"] };
        await using var factory = Host(runner);
        var project = Project(factory.Services);
        using var client = Client(factory);

        var measurement = Measurement(Sha1, [File("../../etc/passwd")]);
        var response = await client.PostAsJsonAsync($"/api/runner/code-quality/projects/{project}/measurements", measurement);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Files_endpoint_pages_and_transposes_columns()
    {
        var runner = new RunnerPrincipal("runner-1", "runner-1", "credential", new HashSet<string>()) { Projects = ["demo"] };
        await using var factory = Host(runner);
        var project = Project(factory.Services);
        using var client = Client(factory);

        var files = Enumerable.Range(0, 5).Select(i => File($"backend/Widgets/File{i}.cs")).ToList();
        await client.PostAsJsonAsync($"/api/runner/code-quality/projects/{project}/measurements", Measurement(Sha1, files));

        var page = await client.GetFromJsonAsync<CodeQualityFilesResponse>(
            $"/api/projects/{project}/code-quality/files?page=1&pageSize=2");
        Assert.NotNull(page);
        Assert.Equal(5, page!.Total);
        Assert.Equal(2, page.Path.Count);
        Assert.Equal(page.Path.Count, page.Part.Count);
        Assert.Equal("backend/Widgets/File0.cs", page.Path[0]);
    }

    [Fact]
    public async Task Findings_endpoint_filters_by_state()
    {
        var runner = new RunnerPrincipal("runner-1", "runner-1", "credential", new HashSet<string>()) { Projects = ["demo"] };
        await using var factory = Host(runner);
        var project = Project(factory.Services);
        using var client = Client(factory);

        var findings = new List<RuleFinding>
        {
            new("too-complex", "backend/Widgets/A.cs", "Backend", IsNew: true, IsFixed: false),
            new("file-too-long", "backend/Widgets/B.cs", "Backend", IsNew: false, IsFixed: true),
        };
        await client.PostAsJsonAsync($"/api/runner/code-quality/projects/{project}/measurements",
            Measurement(Sha1, findings: findings));

        var onlyNew = await client.GetFromJsonAsync<CodeQualityFindingsResponse>(
            $"/api/projects/{project}/code-quality/findings?state=new");
        Assert.Equal(1, onlyNew!.Total);
        Assert.Equal("too-complex", onlyNew.Items[0].Rule);

        var invalid = await client.GetAsync($"/api/projects/{project}/code-quality/findings?state=bogus");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task A_project_without_a_deploy_has_no_base()
    {
        var runner = new RunnerPrincipal("runner-1", "runner-1", "credential", new HashSet<string>()) { Projects = ["demo"] };
        await using var factory = Host(runner);
        var project = Project(factory.Services);
        using var client = Client(factory);

        var due = await client.GetFromJsonAsync<CodeQualityDueResponse>(
            $"/api/runner/code-quality/projects/{project}/next?tipCommit={Sha2}");
        Assert.NotNull(due);
        Assert.True(due!.Due);
        Assert.Null(due.BaseCommit);
        Assert.Null(due.BaseLabel);
    }
}
