using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
        History: new CommitHistorySummary(0, 0, 0), Trend: [], Features: [], Links: []);

    private static FileMetrics File(string path, string part = "Backend", string feature = "Widgets") => new(
        Path: path, Part: part, Feature: feature, IsTestFile: false, Lines: 10, Branches: 2,
        LongestMethodLines: 5, MostBranchesInMethod: 1, DeepestNesting: 1, DuplicateLines: 0,
        Uses: [], UsedBy: [], TestFilesNamingIt: [], Changes: 1, Repairs: 0, Status: FileStatus.Unchanged);

    private static CoverageUpload Run(string commit, DateTimeOffset time) => new(commit, time, Sha2, "Deploy 10", [],
    [
        new("backend/Features/Cart/A.cs", "Backend", "Cart", 1, true, new(new(0, 10), new(2, 3), new(0, 1), new(0, 10))),
        new("backend/Features/Cart/B.cs", "Backend", "Cart", 0, false, new(new(9, 10), new(1, 2), new(2, 2), new(1, 1))),
        new("backend/Small.cs", "Backend", "Small", 1, false, new(new(0, 2), new(0, 0), new(0, 0), new(0, 0))),
        new("backend/Missing.cs", "Backend", "Missing", 0, false, null),
    ]);

    [Fact]
    public void Coverage_accepts_legacy_runs_and_bounds_the_recorded_schedule()
    {
        var partial = Run(Sha1, _clock.GetUtcNow()) with { IncompleteSuites = ["cart-unit"] };
        Assert.Null(CodeQualityService.ValidateCoverage(partial));
        Assert.Null(CodeQualityService.ValidateCoverage(partial with { ScheduledSuites = ["cart-unit", "checkout"] }));
        Assert.Equal("Invalid suite list.", CodeQualityService.ValidateCoverage(partial with { ScheduledSuites = ["checkout"] }));

        var complete = partial with { IncompleteSuites = [] };
        var ids = Enumerable.Range(1, 1000).Select(i => $"suite-{i}").ToArray();
        ids[0] = new string('a', 256);
        Assert.Null(CodeQualityService.ValidateCoverage(complete with { ScheduledSuites = ids }));
        Assert.Equal("Invalid suite list.", CodeQualityService.ValidateCoverage(complete with { ScheduledSuites = [.. ids, "extra"] }));
        Assert.Equal("Invalid suite list.", CodeQualityService.ValidateCoverage(complete with { ScheduledSuites = [new string('a', 257)] }));
        Assert.Equal("Invalid suite list.", CodeQualityService.ValidateCoverage(complete with { ScheduledSuites = [" "] }));
    }

    [Fact]
    public async Task Coverage_is_independent_of_the_measurement_window_and_preserves_a_partial_run()
    {
        var runner = new RunnerPrincipal("runner-1", "runner-1", "credential", new HashSet<string>()) { Projects = ["demo"] };
        await using var factory = Host(runner);
        var project = Project(factory.Services);
        using var client = Client(factory);
        var route = $"/api/runner/code-quality/projects/{project}/coverage";
        var read = $"/api/projects/{project}/code-quality/coverage";
        Assert.False((await client.GetFromJsonAsync<ProjectCoverageResponse>(read))!.Measured);
        var baseline = await client.GetFromJsonAsync<CoverageBaseResponse>($"{route}?tipCommit={Sha1}");
        Assert.Null(baseline!.BaseCommit);
        var upload = Run(Sha1, _clock.GetUtcNow()) with
        {
            ScheduledSuites = ["cart-unit", "runner-coverage"],
            IncompleteSuites = ["runner-coverage"],
        };
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync(route, upload)).StatusCode);
        var replay = upload with { ScheduledSuites = ["runner-coverage"] };
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync(route, replay)).StatusCode);
        var measurement = Measurement(Sha1) with { BaseCommit = Sha2 };
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PostAsJsonAsync($"/api/runner/code-quality/projects/{project}/measurements", measurement)).StatusCode);
        var json = await client.GetStringAsync(read);
        var fixture = Path.Combine(AgentStudio.TestSupport.RepositoryRoot.Find(), "testdata", "project-coverage.json");
        using var expected = JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(fixture));
        using var actual = JsonDocument.Parse(json);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement), json);
        var response = actual.RootElement.Deserialize<ProjectCoverageResponse>(JsonSerializerOptions.Web)!;
        Assert.Equal("incomplete", response.State);
        Assert.Equal(["runner-coverage"], response.IncompleteSuites);
        Assert.Single(response.ChangedFiles);
        Assert.True(response.ChangedFiles[0].IsNew);
        Assert.Equal(2, response.OpenBranchesByFeature.First().OpenBranches);
        var part = Assert.Single(response.Parts).Summary;
        Assert.Equal(new CoverageCount(9, 22), part.Totals.Lines);
        Assert.Equal(new CoverageCount(1, 11), part.Totals.ChangedLines);
        Assert.Equal(1, part.UnmeasuredFiles);
        Assert.Equal(1, part.UntestedFiles);
        Assert.Equal(1, part.Below50Files);
        Assert.Equal(1, part.AtLeast90Files);
        Assert.Equal(5, part.PointsToTrouble.Count);
        Assert.Equal(50, part.PointsToTrouble.Single(m => m.Metric == "open-branches").Score);
        Assert.Equal(100, part.PointsToTrouble.Single(m => m.Metric == "open-lines").Score);
        Assert.Null(response.Files.Single(f => f.Path.EndsWith("Missing.cs", StringComparison.Ordinal)).Counts);

        var newer = Run(Sha1, upload.MeasuredAtUtc.AddMinutes(2));
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync(route, newer)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync(route, upload)).StatusCode);
        Assert.Equal("complete", (await client.GetFromJsonAsync<ProjectCoverageResponse>(read))!.State);
        _clock.Advance(TimeSpan.FromHours(13));
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PostAsJsonAsync($"/api/runner/code-quality/projects/{project}/measurements", Measurement(Sha2))).StatusCode);
        var fallback = (await client.GetFromJsonAsync<ProjectCoverageResponse>(read))!;
        Assert.Equal(Sha2, fallback.MeasurementCommit);
        Assert.Equal(Sha1, fallback.CoverageCommit);
        Assert.Equal(newer.MeasuredAtUtc, fallback.MeasuredAtUtc);
        Assert.Empty(fallback.ScheduledSuites);
        Assert.Equal(_clock.GetUtcNow(), fallback.RecordedAtUtc);
        Assert.Empty(fallback.ChangedFiles);
        Assert.Null(fallback.Summary!.Totals.ChangedLines);
        Assert.All(fallback.Files, f => Assert.Null(f.Counts?.ChangedLines));
    }

    [Fact]
    public void Coverage_with_a_utf8_bom_survives_restart_replay_and_pruning()
    {
        var store = new CodeQualityStore(_root, _clock);
        var run = Run(Sha1, _clock.GetUtcNow());
        store.SaveCoverage("demo", run);
        var path = Assert.Single(Directory.GetFiles(Path.Combine(_root, "demo", "coverage")));
        System.IO.File.WriteAllText(path, System.IO.File.ReadAllText(path), System.Text.Encoding.UTF8);
        System.IO.File.SetLastWriteTimeUtc(path, run.MeasuredAtUtc.UtcDateTime.AddDays(-366));
        store.SaveCoverage("demo", Run(Sha1, run.MeasuredAtUtc.AddHours(-1)));

        var restarted = new CodeQualityStore(_root, _clock);
        Assert.Equal(run.MeasuredAtUtc, restarted.Coverage("demo", Sha1)?.MeasuredAtUtc);
        restarted.SaveCoverage("demo", run with { IncompleteSuites = ["cart-unit"] });
        Assert.Empty(restarted.Coverage("demo", null)!.IncompleteSuites);
        restarted.Prune();
        Assert.Equal(run.MeasuredAtUtc, restarted.Coverage("demo", null)?.MeasuredAtUtc);
    }

    [Fact]
    public void Damaged_coverage_keeps_the_last_readable_run_until_replay()
    {
        var store = new CodeQualityStore(_root, _clock);
        var first = Run(Sha1, _clock.GetUtcNow());
        var second = Run(Sha1, first.MeasuredAtUtc.AddHours(1));
        store.SaveCoverage("demo", first);
        store.SaveCoverage("demo", second);
        var newest = Directory.GetFiles(Path.Combine(_root, "demo", "coverage")).Order(StringComparer.Ordinal).Last();
        System.IO.File.WriteAllText(newest, """{"commit":""");

        var restarted = new CodeQualityStore(_root, _clock);
        Assert.Equal(first.MeasuredAtUtc, restarted.Coverage("demo", Sha1)!.MeasuredAtUtc);
        restarted.SaveCoverage("demo", second);
        Assert.Equal(second.MeasuredAtUtc, restarted.Coverage("demo", Sha1)!.MeasuredAtUtc);
        System.IO.File.WriteAllText(newest, "");
        Assert.Equal(first.MeasuredAtUtc, restarted.Coverage("demo", null)!.MeasuredAtUtc);
        Assert.Null(restarted.Coverage("demo", Sha1)!.ScheduledSuites);
        _clock.Advance(TimeSpan.FromDays(366));
        restarted.Prune();
        Assert.Equal(first.MeasuredAtUtc, restarted.Coverage("demo", null)!.MeasuredAtUtc);
    }

    [Fact]
    public void Read_prefers_the_same_commit_after_restart_and_suppresses_a_different_base()
    {
        var store = new CodeQualityStore(_root, _clock);
        var run = Run(Sha1, _clock.GetUtcNow());
        store.SaveCoverage("demo", run);
        var other = Run(Sha2, run.MeasuredAtUtc.AddDays(1)) with { BaseCommit = Sha1 };
        store.SaveCoverage("demo", other);
        var restored = new CodeQualityStore(_root, _clock);
        var exact = restored.Coverage("demo", Sha1);
        Assert.Equal(Sha1, exact!.Commit);
        Assert.Equal(Sha2, restored.Coverage("demo", null)!.Commit);
        Assert.Null(restored.Coverage("different", Sha1));
        var projected = ProjectCoverage.Read(new("demo", _clock.GetUtcNow(), Measurement(Sha1)), exact);
        Assert.Empty(projected.ChangedFiles);
        Assert.Null(projected.Summary!.Totals.ChangedLines);
        Assert.DoesNotContain(projected.Files, f => f.IsNew);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other")]
    public async Task Coverage_requires_an_enrolled_host_bound_to_the_project(string? binding)
    {
        var runner = binding is null ? null : new RunnerPrincipal("host", "host", "credential", new HashSet<string>())
            { Projects = [binding] };
        await using var factory = Host(runner);
        var project = Project(factory.Services);
        using var client = Client(factory);
        var route = $"/api/runner/code-quality/projects/{project}/coverage";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{route}?tipCommit={Sha1}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(route, Run(Sha1, _clock.GetUtcNow()))).StatusCode);
    }

    [Fact]
    public async Task Invalid_counts_and_paths_are_refused_before_storage()
    {
        var runner = new RunnerPrincipal("host", "host", "credential", new HashSet<string>()) { Projects = ["demo"] };
        await using var factory = Host(runner);
        var project = Project(factory.Services);
        using var client = Client(factory);
        var route = $"/api/runner/code-quality/projects/{project}/coverage";
        var upload = Run(Sha1, _clock.GetUtcNow());
        var file = upload.Files[0];
        foreach (var invalid in new[] {
            upload with { Commit = "bad" },
            upload with { ScheduledSuites = [" "] },
            upload with { ScheduledSuites = ["cart-unit"], IncompleteSuites = ["other"] },
            upload with { Files = [file with { Path = "../bad.cs" }] },
            upload with { Files = [file, file] },
            upload with { Files = [file with { Counts = file.Counts! with { Lines = new(12, 10) } }] },
            upload with { BaseCommit = null, BaseLabel = null },
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(route, invalid)).StatusCode);
        Assert.False((await client.GetFromJsonAsync<ProjectCoverageResponse>($"/api/projects/{project}/code-quality/coverage"))!.Measured);
    }

    [Fact]
    public async Task Summary_reads_keep_the_file_count_and_file_pages_still_read_the_full_record()
    {
        await using var host = Host();
        var project = Project(host.Services);
        using var client = Client(host);
        var files = Enumerable.Range(1, 6300).Select(i => File($"app/A/{i}.cs", "app", "A")).ToArray();
        var measurement = Measurement(Sha1, files) with { Features = [new("app", "A")] };
        var store = host.Services.GetRequiredService<CodeQualityStore>();
        Assert.Equal(CodeQualityStore.SaveResult.Stored, store.Save(project, measurement));
        var root = $"/api/projects/{project}/code-quality";
        var latest = await client.GetFromJsonAsync<CodeQualityLatestResponse>($"{root}/latest");
        Assert.Equal(files.Length, latest!.FileCount);
        var page = await client.GetFromJsonAsync<CodeQualityFilesResponse>($"{root}/files?page=32&pageSize=200");
        Assert.Equal(files.Length, page!.Total);
        Assert.Equal(files[^1].Path, page.Path[^1]);
        var read = store.Read(project, Sha1);
        Assert.Equal(files.Length, read!.FileCount);
        Assert.Equal(files.Length, read.Measurement.Files.Count);
    }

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
        Assert.Null(latest.BaseCommit);
        Assert.Null(latest.BaseLabel);
        Assert.Equal(0, latest.FindingCount);
        Assert.All(latest.FindingCounts!, c => Assert.Equal(0, c.Current + c.New + c.Fixed));
    }

    [Fact]
    public async Task Latest_counts_active_findings_by_rule_and_returns_ring_cuts()
    {
        await using var host = Host();
        var project = Project(host.Services);
        using var client = Client(host);
        var measurement = Measurement(Sha1, findings: [
            new(RuleFindings.TooComplex, "app/A.cs", "app", true, false),
            new(RuleFindings.TooComplex, "app/B.cs", "app", false, false),
            new(RuleFindings.TooComplex, "app/C.cs", "app", false, true),
            new(RuleFindings.FileTooLong, "app/D.cs", "app", false, true)]) with
        {
            BaseCommit = Sha2,
            Rings = [new("app", ["A", "B"], [new("A", "B", 2, 1)])],
            BaseRings = [new("app", ["A"], [])]
        };
        host.Services.GetRequiredService<CodeQualityStore>().Save(project, measurement);
        var latest = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/code-quality/latest");
        Assert.Equal(2, latest.GetProperty("findingCount").GetInt32());
        var counts = latest.GetProperty("findingCounts").EnumerateArray().ToDictionary(c => c.GetProperty("rule").GetString()!);
        var complex = counts[RuleFindings.TooComplex];
        Assert.Equal(2, complex.GetProperty("current").GetInt32());
        Assert.Equal(1, complex.GetProperty("new").GetInt32());
        Assert.Equal(1, complex.GetProperty("fixed").GetInt32());
        Assert.Equal(0, counts[RuleFindings.FileTooLong].GetProperty("current").GetInt32());
        Assert.Equal(1, counts[RuleFindings.FileTooLong].GetProperty("fixed").GetInt32());
        Assert.Equal(0, counts[RuleFindings.NoDirectTest].GetProperty("new").GetInt32());
        Assert.Equal(2, latest.GetProperty("rings")[0].GetProperty("linksToCut")[0].GetProperty("fileCount").GetInt32());
        Assert.Equal("A", latest.GetProperty("baseRings")[0].GetProperty("features")[0].GetString());
    }

    [Fact]
    public async Task Dependencies_round_trip_both_snapshots_through_the_runner_endpoint()
    {
        var runner = new RunnerPrincipal("runner-1", "runner-1", "credential", new HashSet<string>()) { Projects = ["demo"] };
        await using var host = Host(runner);
        var project = Project(host.Services, "demo");
        using var client = Client(host);
        var measurement = Measurement(Sha1) with
        {
            BaseCommit = Sha2,
            Features = [new("app", "A"), new("app", "B"), new("app", "C")],
            Links = [new("app", "A", "app", "B", 3)],
            BaseFeatures = [new("app", "A"), new("app", "B")],
            BaseLinks = [new("app", "B", "app", "A", 2)]
        };
        var post = await client.PostAsJsonAsync($"/api/runner/code-quality/projects/{project}/measurements", measurement);
        Assert.Equal(HttpStatusCode.NoContent, post.StatusCode);
        var graph = await client.GetFromJsonAsync<CodeQualityDependenciesResponse>($"/api/projects/{project}/code-quality/dependencies");
        Assert.Equal(measurement.Features, graph!.Features);
        Assert.Equal(measurement.Links, graph.Links);
        Assert.Equal(measurement.BaseFeatures, graph.BaseFeatures);
        Assert.Equal(measurement.BaseLinks, graph.BaseLinks);
    }

    [Fact]
    public async Task Dependencies_from_version_one_keep_the_current_graph_without_inventing_a_base()
    {
        await using var host = Host();
        var project = Project(host.Services);
        using var client = Client(host);
        var first = File("app/A/first.cs", "app", "A") with { Uses = ["app/B/second.cs"] };
        var second = File("app/B/second.cs", "app", "B");
        var dir = Directory.CreateDirectory(Path.Combine(_root, "code-quality", project)).FullName;
        var record = JsonSerializer.SerializeToNode(new CodeQualityRecord(project, _clock.GetUtcNow(),
            Measurement(Sha1, [first, second]) with { SchemaVersion = 1, BaseCommit = Sha2 }))!;
        record.AsObject().Remove("FileCount");
        foreach (var key in new[] { "Features", "Links", "BaseFeatures", "BaseLinks" })
            record["Measurement"]!.AsObject().Remove(key);
        await System.IO.File.WriteAllTextAsync(Path.Combine(dir, Sha1 + ".json"), record.ToJsonString());
        await System.IO.File.WriteAllTextAsync(Path.Combine(dir, "latest.json"), JsonSerializer.Serialize(new CodeQualityLatestPointer(Sha1)));
        var graph = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/code-quality/dependencies");
        Assert.Equal(2, graph.GetProperty("features").GetArrayLength());
        Assert.Equal("A", graph.GetProperty("links")[0].GetProperty("fromFeature").GetString());
        Assert.Equal(JsonValueKind.Null, graph.GetProperty("baseLinks").ValueKind);
        var latest = await client.GetFromJsonAsync<CodeQualityLatestResponse>($"/api/projects/{project}/code-quality/latest");
        Assert.Equal(2, latest!.FileCount);
        Assert.Equal(CodeQualityStore.SaveResult.Replay,
            host.Services.GetRequiredService<CodeQualityStore>().Save(project, Measurement(Sha1)));
        Assert.Equal(1, host.Services.GetRequiredService<CodeQualityStore>().Latest(project)!.Measurement.SchemaVersion);
    }

    [Fact]
    public async Task Simultaneous_measurements_of_one_commit_publish_one_complete_record()
    {
        var store = new CodeQualityStore(_root, _clock);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<(string Path, CodeQualityStore.SaveResult Result)> Save(string path)
        {
            var measurement = Measurement(Sha1, [File(path)]);
            await start.Task;
            return (path, store.Save("demo", measurement));
        }

        var attempts = Task.WhenAll(Save("first.cs"), Save("second.cs"));
        start.SetResult();
        var results = await attempts;

        var winner = Assert.Single(results, attempt => attempt.Result == CodeQualityStore.SaveResult.Stored);
        Assert.Single(results, attempt => attempt.Result == CodeQualityStore.SaveResult.Replay);
        var latest = new CodeQualityStore(_root, _clock).Latest("demo")!;
        Assert.Equal(winner.Path, Assert.Single(latest.Measurement.Files).Path);
    }

    [Fact]
    public async Task Rejects_an_invalid_trend_before_storage_and_accepts_a_retry_with_legacy_points()
    {
        var runner = new RunnerPrincipal("runner-1", "runner-1", "credential", new HashSet<string>()) { Projects = ["demo"] };
        await using var factory = Host(runner);
        var project = Project(factory.Services);
        using var client = Client(factory);
        var path = $"/api/runner/code-quality/projects/{project}/measurements";
        var older = new TrendPoint(new(2026, 5, 27), 10, 4, 1, 2, 0, 0);
        var current = older with { BucketStart = new(2026, 6, 1), Commit = Sha1 };
        var measurement = Measurement(Sha1);
        foreach (var invalid in new MeasurementResult[]
        {
            measurement with { Trend = [older, current with { Commit = "abc" }] },
            measurement with { Trend = [older, current with { Commit = new string('z', 40) }] },
            measurement with { Trend = [null!] },
            measurement with { Trend = null! },
        })
        {
            using var response = await client.PostAsJsonAsync(path, invalid);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Null(factory.Services.GetRequiredService<CodeQualityStore>().Latest(project));

        var payload = JsonSerializer.SerializeToNode(measurement with { Trend = [older, current] }, JsonSerializerOptions.Web)!;
        payload["trend"]![0]!.AsObject().Remove("commit");
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync(path, payload)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(path, payload)).StatusCode);
        var latest = await client.GetFromJsonAsync<CodeQualityLatestResponse>($"/api/projects/{project}/code-quality/latest");
        Assert.Equal(new[] { older, current }, latest!.Trend);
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
    public async Task Page_reads_match_the_serialized_project_fixture()
    {
        var runner = new RunnerPrincipal("runner-1", "runner-1", "credential", new HashSet<string>()) { Projects = ["demo"] };
        await using var factory = Host(runner);
        var project = Project(factory.Services);
        using var client = Client(factory);
        var measurement = Measurement(Sha1,
            [File("src/Widget.cs") with { Lines = 530, Branches = 12, Uses = ["src/Data.cs"], UsedBy = ["src/App.cs"], TestFilesNamingIt = ["tests/Widget.cs"] }],
            [new("file-too-long", "src/Widget.cs", "Backend", true, false)]) with
        {
            BaseCommit = Sha2, BaseLabel = "Deploy 100",
            Parts = [new("Backend", new PartSnapshot(1, 530, 0, 530, 530, 3, 10, 0, 0, 1, 0,
                12, 0, 0, 0, 0, 1, 1, 21, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), null)],
            Rings = [new("Backend", ["Data", "Widgets"], [new("Data", "Widgets", 1, 1)])],
            PointsToTrouble = [new("changes", 83)],
            Trend = [new(new(2026, 6, 1), 530, 21, 1, 12, 0, 1, Sha1)],
        };
        var post = await client.PostAsJsonAsync($"/api/runner/code-quality/projects/{project}/measurements", measurement);
        post.EnsureSuccessStatusCode();
        var fixture = Path.Combine(AgentStudio.TestSupport.RepositoryRoot.Find(), "testdata", "code-quality.json");
        var responses = new Dictionary<string, JsonElement>();
        foreach (var endpoint in new[] { "latest", "files", "dependencies", "findings" })
            responses[endpoint] = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/code-quality/{endpoint}");
        using var expected = JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(fixture));
        var actual = JsonSerializer.SerializeToElement(responses);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual), actual.GetRawText());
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
        Assert.All(page.Uses, Assert.Empty);
        Assert.Equal(new[] { 0, 0 }, page.UsedByCount);
        Assert.Equal(new[] { 0, 0 }, page.DirectTestCount);
        Assert.Equal("backend/Widgets/File0.cs", page.Path[0]);

        var one = await client.GetFromJsonAsync<CodeQualityFilesResponse>(
            $"/api/projects/{project}/code-quality/files?path=backend/Widgets/File3.cs");
        Assert.Equal(["backend/Widgets/File3.cs"], one!.Path);
        var none = await client.GetFromJsonAsync<CodeQualityFilesResponse>(
            $"/api/projects/{project}/code-quality/files?path=backend/Widgets/Unknown.cs");
        Assert.Equal((0, Sha1), (none!.Total, none.Commit));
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
        Assert.Equal(Sha1, onlyNew!.Commit);
        Assert.Equal(1, onlyNew.Total);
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

    [Fact]
    public void Unreadable_pending_measurement_keeps_the_previous_pointer_and_allows_retry()
    {
        var store = new CodeQualityStore(_root, _clock);
        store.Save("demo", Measurement(Sha1));
        _clock.Advance(TimeSpan.FromHours(13));
        Assert.Null(store.Reserve("demo", Sha2, _clock.GetUtcNow()).Reason);
        System.IO.File.WriteAllText(Path.Combine(_root, "demo", Sha2 + ".json"), """{"project":""");

        var restarted = new CodeQualityStore(_root, _clock);
        restarted.Prune();
        Assert.Equal(Sha1, restarted.Latest("demo")!.Measurement.Commit);
        Assert.True(System.IO.File.Exists(Path.Combine(_root, "demo", "pending")));
        _clock.Advance(TimeSpan.FromHours(13));
        Assert.Null(restarted.Reserve("demo", Sha2, _clock.GetUtcNow()).Reason);
        Assert.Equal(CodeQualityStore.SaveResult.Stored, restarted.Save("demo", Measurement(Sha2)));
        Assert.False(System.IO.File.Exists(Path.Combine(_root, "demo", "pending")));
        Assert.Equal(Sha2, new CodeQualityStore(_root, _clock).Latest("demo")!.Measurement.Commit);
    }

    [Fact]
    public void Retry_publishes_an_interrupted_save_without_replacing_the_record()
    {
        var store = new CodeQualityStore(_root, _clock);
        var pointer = Path.Combine(_root, "demo", "latest.json");
        Directory.CreateDirectory(pointer);
        Assert.ThrowsAny<IOException>(() => store.Save("demo", Measurement(Sha1, [File("first.cs")])));
        Directory.Delete(pointer);
        var restarted = new CodeQualityStore(_root, _clock);
        Assert.Equal(CodeQualityStore.SaveResult.Replay, restarted.Save("demo", Measurement(Sha1)));
        Assert.Equal("first.cs", Assert.Single(restarted.Latest("demo")!.Measurement.Files).Path);
    }

    [Fact]
    public void Retention_keeps_the_pointer_and_current_measurement()
    {
        var store = new CodeQualityStore(_root, _clock);
        store.Save("demo", Measurement(Sha1));
        foreach (var path in Directory.GetFiles(Path.Combine(_root, "demo"), "*.json"))
            System.IO.File.SetLastWriteTimeUtc(path, _clock.GetUtcNow().UtcDateTime.AddDays(-366));
        store.Prune();
        Assert.Equal(Sha1, store.Latest("demo")?.Measurement.Commit);
    }

    [Fact]
    public async Task Only_one_tip_can_claim_a_window_and_old_commits_stay_measured()
    {
        var runner = new RunnerPrincipal("runner-1", "runner-1", "credential", new HashSet<string>()) { Projects = ["demo"] };
        await using var host = Host(runner);
        var project = Project(host.Services);
        using var client = Client(host);
        var url = $"/api/runner/code-quality/projects/{project}";
        Task<CodeQualityDueResponse?> Next(string sha) =>
            client.GetFromJsonAsync<CodeQualityDueResponse>($"{url}/next?tipCommit={sha}");
        var replies = await Task.WhenAll(Next(Sha1), Next(Sha2));
        Assert.Single(replies, reply => reply!.Due);
        var (winner, other) = replies[0]!.Due ? (Sha1, Sha2) : (Sha2, Sha1);
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsJsonAsync($"{url}/measurements", Measurement(other))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PostAsJsonAsync($"{url}/measurements", Measurement(winner))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsJsonAsync($"{url}/measurements", Measurement(other))).StatusCode);
        _clock.Advance(TimeSpan.FromHours(12));
        Assert.True((await Next(other))!.Due);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PostAsJsonAsync($"{url}/measurements", Measurement(other))).StatusCode);
        _clock.Advance(TimeSpan.FromHours(13));
        Assert.False((await Next(winner.ToUpperInvariant()))!.Due);
        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsJsonAsync($"{url}/measurements", Measurement(winner))).StatusCode);
        Assert.Equal(other, host.Services.GetRequiredService<CodeQualityStore>().Latest(project)!.Measurement.Commit);
    }

    [Fact]
    public void Abandoned_claim_expires_and_cannot_override_the_next_claim()
    {
        var store = new CodeQualityStore(_root, _clock);
        Assert.Null(store.Reserve("demo", Sha1, _clock.GetUtcNow()).Reason);
        var restarted = new CodeQualityStore(_root, _clock);
        Assert.NotNull(restarted.Reserve("demo", Sha1, _clock.GetUtcNow()).Reason);
        _clock.Advance(TimeSpan.FromHours(12));
        Assert.Null(restarted.Reserve("demo", Sha2, _clock.GetUtcNow()).Reason);
        Assert.Equal(CodeQualityStore.SaveResult.Conflict, restarted.Save("demo", Measurement(Sha1)));
        Assert.Equal(CodeQualityStore.SaveResult.Stored, restarted.Save("demo", Measurement(Sha2)));
    }

    [Fact]
    public void Rejects_unsafe_nested_paths()
    {
        var file = File("src/A.cs");
        const string escape = "../escape.cs";
        foreach (var invalid in new[] { file with { Uses = [escape] }, file with { UsedBy = [escape] },
            file with { TestFilesNamingIt = [escape] } })
            Assert.NotNull(CodeQualityService.Validate(Measurement(Sha1, [invalid])));
        foreach (var pair in new[] { new ChangedTogetherPair(escape, file.Path, "A", 4),
            new ChangedTogetherPair(file.Path, escape, "A", 4) })
            Assert.NotNull(CodeQualityService.Validate(Measurement(Sha1) with { ChangedTogetherPairs = [pair] }));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Schema_matches_the_command_line_json_contract()
    {
        var root = AgentStudio.TestSupport.RepositoryRoot.Find();
        using var schema = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(
            Path.Combine(root, "docs", "app", "schemas", "code-quality-measurement.schema.json")));
        var definitions = schema.RootElement.GetProperty("$defs");
        foreach (var type in new[] { typeof(MeasurementResult), typeof(RunInfo), typeof(FileMetrics),
            typeof(PartSnapshot), typeof(PartMetrics), typeof(RuleFinding), typeof(FeatureRing),
            typeof(FeatureNode), typeof(FeatureLink), typeof(LinkToCut), typeof(ChangedTogetherPair), typeof(PointsToTroubleScore),
            typeof(CommitHistorySummary), typeof(TrendPoint) })
        {
            var naming = System.Text.Json.JsonNamingPolicy.CamelCase;
            var shape = type == typeof(MeasurementResult) ? schema.RootElement : definitions.GetProperty(naming.ConvertName(type.Name));
            Assert.Equal(type.GetProperties().Select(p => naming.ConvertName(p.Name)).Order(),
                shape.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order());
        }
        var baseShapes = definitions.GetProperty("partMetrics").GetProperty("properties")
            .GetProperty("base").GetProperty("anyOf").EnumerateArray();
        Assert.Contains(baseShapes, item => item.TryGetProperty("type", out var kind) && kind.GetString() == "null");
        var docs = System.IO.File.ReadAllText(Path.Combine(root, "docs", "start", "README.md"));
        Assert.Contains("../system/domains/code-quality.md", docs);
        Assert.Contains("../app/schemas/code-quality-measurement.schema.json", docs);
    }
}
