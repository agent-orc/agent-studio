using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.Gates;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestRuns;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

public sealed class FullCheckHistoryTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = AgentStudio.TestSupport.TestTempRoot.Create("full-checks");
    private readonly FakeTimeProvider _clock = new();
    private const string Api = "/api/projects/demo/test-runs";
    private const string Backend = "dotnet test Product.Tests.csproj --no-build";
    private const string Frontend = "bash scripts/npm-frontend.sh run test:ci";
    private const string Sha = "0011223344556677889900112233445566778899";
    private string Database => Path.Combine(_root, "history.sqlite");

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host(FullCheckStore store)
        => new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root, ["Security:Profile"] = "local", ["AllowedHosts"] = "*" }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton(store));
                services.Replace(ServiceDescriptor.Singleton(new PostMergeRunStore(Path.Combine(_root, "post-merge"))));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            });
        });

    private static HttpClient Client(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    private string Project(IServiceProvider services)
        => services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Directory.CreateDirectory(Path.Combine(_root, "demo")).FullName, "demo", DefaultWorkspace.Id, _clock).Id;

    private FullCheckReport Report(string suite, string body, bool frontend = false)
    {
        var prefix = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(_root, prefix + (frontend ? ".json" : ".trx")), body);
        return FullCheckReport.Collect(suite, _root, prefix, frontend);
    }

    [Fact]
    public void Every_history_route_requires_the_test_run_read_permission()
    {
        const string root = "/api/projects/{}/test-runs";
        var expected = RoutePermissionCatalog.Resolve("GET", root)!.Permission;
        foreach (var route in new[] { "checks", "checks/{}", "tests", "tests/{}/history" })
            Assert.Equal(expected, RoutePermissionCatalog.Resolve("GET", root + "/" + route)?.Permission);
    }

    [Fact]
    public async Task Accepted_receipt_publishes_both_formats_and_replay_is_idempotent()
    {
        var store = new FullCheckStore(Database, _clock);
        using var factory = Host(store);
        using var client = Client(factory);
        var project = Project(factory.Services);
        var token = string.Join('.', "otc", "hosting-prod", new string('a', 32));
        var trx = Report("Product.Tests", $"""
            <TestRun xmlns="urn:example"><Results>
              <UnitTestResult testName="case" testId="1" outcome="Failed" duration="00:00:00.012">
                <Output><ErrorInfo><Message>{token} {new string('x', 2100)}</Message></ErrorInfo></Output>
              </UnitTestResult>
              <UnitTestResult testName="second" testId="1" outcome="Passed" duration="00:00:00.001"/>
            </Results><TestDefinitions><UnitTest id="1"><TestMethod className="Demo.Unit"/></UnitTest></TestDefinitions></TestRun>
            """);
        var json = Report("frontend", """
            {"testResults":[{"name":"/host/src/a.spec.ts","assertionResults":[
              {"fullName":"form saves","status":"failed","duration":2.5,"failureMessages":["boom"]},
              {"fullName":"form loads","status":"pending","duration":null}]}]}
            """, true);
        var now = _clock.GetUtcNow();
        var run = new PostMergeRunRecord("window1", "demo", "window", Sha, null, now, now, 1,
            [Backend, Frontend], [], "running", now, null);
        const string url = "/api/runner/post-merge/projects/demo/runs";
        var owner = Guid.NewGuid().ToString("N");
        async Task Send(PostMergeRunRecord receipt, int fence, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(receipt) };
            request.Headers.Add("X-Post-Merge-Owner", owner);
            request.Headers.Add("X-Post-Merge-Fence", fence.ToString());
            using var response = await client.SendAsync(request);
            Assert.Equal(expected, response.StatusCode);
        }
        await Send(run, 0);
        var terminal = run with
        {
            Status = "red", FinishedAtUtc = now.AddSeconds(3),
            Verdicts = [new(Backend, 1, false) { DurationMs = 1000 }, new(Frontend, 1, false) { DurationMs = 1250 }],
            Reports = new Dictionary<string, FullCheckReport> { [Backend] = trx, [Frontend] = json },
        };
        var receipts = factory.Services.GetRequiredService<PostMergeRunStore>();
        await Send(terminal with { Reports = new Dictionary<string, FullCheckReport> { ["unknown"] = trx } },
            1, HttpStatusCode.BadRequest);
        Assert.Empty(receipts.Read(project).Runs);
        Assert.Empty(store.List(project, 1, 50).Items);
        Assert.False(File.Exists(Database));
        Directory.CreateDirectory(Database);
        await Send(terminal, 1, HttpStatusCode.ServiceUnavailable);
        Assert.Equal("red", Assert.Single(receipts.Read(project).Runs).Status);
        Directory.Delete(Database);
        await Send(terminal, 1);
        await Send(terminal, 1);
        var list = await client.GetFromJsonAsync<TestPageResponse<FullCheckListResponse>>(Api + "/checks");
        Assert.Equal(2, Assert.Single(list!.Items).RedCount);
        var detail = await client.GetFromJsonAsync<CheckDetailResponse>(Api + "/checks/window1");
        Assert.Equal(Sha, detail!.Check.Commit);
        Assert.True(detail.Check.Finished);
        Assert.Equal(1250, detail.Check.Stages.Last().DurationMs);
        Assert.Equal(2, detail.Suites.Total);
        Assert.All(detail.Suites.Items, item => Assert.Equal(2, item.Total));
        Assert.Equal(2, detail.RedTests.Total);
        var page = await client.GetFromJsonAsync<CheckDetailResponse>(Api +
            "/checks/window1?page=2&pageSize=1&suitePage=2&stagePage=2");
        Assert.Single(page!.RedTests.Items);
        Assert.Single(page.Suites.Items);
        Assert.Equal(1250, Assert.Single(page.Check.Stages).DurationMs);
        Assert.Equal(2, page.StageCount);
        var backend = Assert.Single(detail.RedTests.Items, item => item.ClassName == "Demo.Unit");
        Assert.Equal(12, backend.DurationMs);
        Assert.Equal(2000, backend.Message!.Length);
        Assert.DoesNotContain(token, backend.Message);
        Assert.Contains("REDACTED", backend.Message);
        Assert.Contains(detail.RedTests.Items, item => item is { ClassName: "src/a.spec.ts", DurationMs: 2.5, Message: "boom" });
        var tests = await client.GetFromJsonAsync<TestPageResponse<TestStatisticsResponse>>(Api + "/tests?failedOnly=true&pageSize=1&page=2");
        Assert.Equal(2, tests!.Total);
        Assert.Equal(1, Assert.Single(tests.Items).RedCount);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Api + "/checks?pageSize=201")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Api + "/checks/unknown")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Api + "/tests/9999/history")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Api + "/tests/0/history")).StatusCode);
        Assert.Null(store.History("other", backend.TestId, 1, 50));
        Assert.DoesNotContain(token, System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Database)));
        Assert.Null(factory.Services.GetRequiredService<PostMergeRunStore>().Read(project).Runs.Single().Reports);
    }

    [Fact]
    public void Missing_truncated_and_aborted_commands_do_not_decide_the_gate()
    {
        var store = new FullCheckStore(Database, _clock);
        using var factory = Host(store);
        var project = Project(factory.Services);
        var ledger = new GateRunLedger(Path.Combine(_root, "ledger"), _clock,
            history: factory.Services.GetRequiredService<FullCheckRecorder>(), checks: store);
        var at = _clock.GetUtcNow();
        var request = new BuildTestGateRequest(_root, Sha, "batch-gate")
        { GateId = "batch-gate", Project = "demo", RequiredTestLevel = TestExecutionLevels.Full };
        var gate = new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 40, "", "", false, false)
        {
            Processes = [new() { Command = Backend, StartedAtUtc = at, CompletedAtUtc = at.AddMilliseconds(40),
                CaseReport = Report("Product.Tests", "<TestRun><Results>") },
                new() { Command = Frontend, StartedAtUtc = at, CompletedAtUtc = at.AddMilliseconds(40) }],
        };
        var rejected = GateRunLedger.FromResult(request, gate, at, at.AddSeconds(1), at, null, null);
        Assert.Throws<InvalidDataException>(() => ledger.Record(rejected with { RunId = "bad/id" }, request, gate));
        Assert.Empty(store.List(project, 1, 50).Items);
        foreach (var aborted in new[] { false, true })
        {
            var result = aborted ? gate with { Verdict = BuildTestGateVerdict.Fail,
                Processes = [gate.Processes[0] with { Cancelled = true }, gate.Processes[1]] } : gate;
            var row = GateRunLedger.FromResult(request, result, at, at.AddSeconds(1), at, null, null);
            ledger.Record(row, request, result);
            var view = store.Detail(project, row.RunId, 1, 50, 1);
            Assert.Equal(!aborted, view!.Check.Finished);
            Assert.Equal(2, view.Suites.Total);
            Assert.All(view.Suites.Items, suite => Assert.Equal("no result", suite.Status));
            Assert.Equal(0, view.RedTests.Total);
            Assert.Equal(result.Verdict.ToString(), row.Outcome);
        }
        var card = request with { GateId = "post-build-test-gate", Executor = "review" };
        ledger.Record(GateRunLedger.FromResult(card, gate, at, at, at, null, null), card, gate);
        Assert.Equal(2, store.List(project, 1, 50).Total);
        var next = at.AddMinutes(1);
        store.Append(project, new("retry", Sha, "pre-deploy", at, next, true, []),
            [FullCheckReport.Pack("frontend", [new("src/new.ts", "runs", "passed", 3, null)])]);
        var test = Assert.Single(store.Statistics(project, false, 1, 50).Items);
        Assert.Equal(["passed", "no result", "no result"],
            store.History(project, test.TestId, 1, 50)!.Items.Select(observation => observation.Outcome));
    }

    [Fact]
    public void Promotion_reports_use_the_same_reader_and_keep_the_existing_verdict()
    {
        var store = new FullCheckStore(Database, _clock);
        using var factory = Host(store);
        var project = Project(factory.Services);
        var recorder = factory.Services.GetRequiredService<FullCheckRecorder>();
        var at = _clock.GetUtcNow().AddSeconds(-3);
        var verdict = new ReleaseSuiteVerdict("demo", Sha, "digest", "green", at.AddSeconds(3));
        using var buffer = new MemoryStream();
        using (var stream = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.Fastest))
        using (var writer = new StreamWriter(stream))
            writer.Write("""<TestRun><UnitTestResult testName="probe" outcome="Passed" duration="00:00:00.002"/></TestRun>""");
        recorder.Promotion(project, verdict, new("release", at, true,
            [new("native", 20, "Product.Tests", buffer.ToArray()), new("client", 30, "frontend", [1, 2])]));
        var saved = store.Detail(project, "release", 1, 50, 1)!;
        Assert.Equal("pre-deploy", saved.Check.Trigger);
        Assert.True(saved.Check.Finished);
        Assert.Contains(saved.Suites.Items, row => row.Status == "no result" && row.Suite == "frontend");
        Assert.Equal(2, Assert.Single(store.Statistics(project, false, 1, 20).Items).TotalMs);
        Assert.Equal("green", verdict.Status);
    }

    [Fact]
    public void History_tracks_absences_and_retention_on_the_gate_sweep()
    {
        var store = new FullCheckStore(Database, _clock);
        var at = _clock.GetUtcNow().AddMinutes(-9);
        for (var index = 0; index < 10; index++)
        {
            var end = at.AddMinutes(index);
            var report = FullCheckReport.Pack("tests", index == 3 ? [] :
                [new FullCheckCase("Demo", "case", index == 4 ? "failed" : "passed", index, "reason")]);
            store.Append("demo", new(index.ToString(), Sha, "nightly", at, end, true, []), [report]);
        }
        var reopened = new FullCheckStore(Database, _clock);
        var test = Assert.Single(reopened.Statistics("demo", false, 1, 20).Items);
        Assert.Equal(42, test.TotalMs);
        Assert.Equal(42d / 9, test.TypicalMs);
        Assert.Equal(1, test.RedCount);
        var history = reopened.History("demo", test.TestId, 1, 10)!;
        Assert.Equal(Enumerable.Range(0, 10).Reverse().Select(index => index.ToString()), history.Items.Select(row => row.RunId));
        Assert.Equal("not run", history.Items[6].Outcome);
        Assert.Equal("failed", history.Items[5].Outcome);
        Assert.Equal(4, history.Items[5].DurationMs);
        _clock.Advance(TimeSpan.FromDays(91));
        var ledger = new GateRunLedger(Path.Combine(_root, "retention"), _clock, checks: reopened);
        void Sweep(string id) => ledger.Append(new GateRunLedgerRow(id, "batch-gate", "demo", [], null, null,
            _clock.GetUtcNow(), null, null, null, _clock.GetUtcNow(), "Ok", 0, 0, [], null, 0, null, null, null));
        Sweep("first");
        Assert.Equal(10, reopened.List("demo", 1, 50).Total);
        Assert.Equal(1, reopened.Detail("demo", "4", 1, 20, 1)!.RedTests.Total);
        var retained = Assert.Single(reopened.Statistics("demo", true, 1, 20).Items);
        Assert.Equal(1, retained.RedCount);
        Assert.Equal(0, retained.TotalMs);
        Assert.Null(retained.TypicalMs);
        Assert.Equal("expired", reopened.History("demo", test.TestId, 1, 10)!.Items[0].Outcome);
        _clock.Advance(TimeSpan.FromDays(275));
        Sweep("second");
        Assert.Equal(0, reopened.List("demo", 1, 50).Total);
        Assert.Equal(0, reopened.Statistics("demo", false, 1, 50).Total);
    }

    [Fact]
    public async Task Statistics_return_the_window_on_empty_pages_and_serialize_a_missing_mean_as_null()
    {
        var store = new FullCheckStore(Database, _clock);
        using var factory = Host(store);
        using var client = Client(factory);
        var project = Project(factory.Services);
        var now = _clock.GetUtcNow();
        var empty = await client.GetFromJsonAsync<TestStatisticsPageResponse>(Api + "/tests");
        Assert.Empty(empty!.Items);
        Assert.Equal(0, empty.Total);
        Assert.Equal(1, empty.Page);
        Assert.Equal(50, empty.PageSize);
        Assert.Equal(now.AddDays(-90), empty.TimingFromUtc);
        Assert.Equal(now, empty.TimingToUtc);
        Assert.False(File.Exists(Database));

        store.Append(project, new("pass", Sha, "nightly", now.AddSeconds(-1), now, true, []),
            [FullCheckReport.Pack("tests", [new("Demo", "case", "passed", 7, null)])]);
        var page = await client.GetFromJsonAsync<JsonElement>(Api + "/tests");
        var row = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(7, row.GetProperty("totalMs").GetDouble());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("typicalMs").ValueKind);
    }

    [Fact]
    public async Task Statistics_measure_only_the_complete_window_and_require_five_durations()
    {
        var store = new FullCheckStore(Database, _clock);
        using var factory = Host(store);
        using var client = Client(factory);
        var project = Project(factory.Services);
        void Record(string run, string outcome, double? ms)
        {
            var end = _clock.GetUtcNow();
            store.Append(project, new(run, Sha, "nightly", end.AddSeconds(-1), end, true, []),
                [FullCheckReport.Pack("tests", [new("Demo", "case", outcome, ms, null)])]);
        }

        Record("old-pass", "passed", 100);
        Record("old-failure", "failed", 500);
        _clock.Advance(TimeSpan.FromDays(1));
        var from = _clock.GetUtcNow();
        Record("boundary", "passed", 1);
        _clock.Advance(TimeSpan.FromDays(90));
        Record("recent-failure", "failed", 2);
        Record("third", "passed", 3);
        Record("fourth", "passed", 4);
        Record("untimed", "skipped", null);
        var beforeSweep = Assert.Single(store.Statistics(project, false, 1, 20).Items);
        Assert.Equal(10, beforeSweep.TotalMs);
        Assert.Null(beforeSweep.TypicalMs);

        store.Prune();
        Assert.Equal("expired", store.History(project, beforeSweep.TestId, 1, 20)!.Items.Last().Outcome);
        Assert.Equal(1, store.Detail(project, "old-failure", 1, 20, 1)!.RedTests.Total);
        Assert.Equal(beforeSweep, Assert.Single(store.Statistics(project, true, 1, 20).Items));
        Record("fifth", "passed", 5);
        var page = await client.GetFromJsonAsync<JsonElement>(Api + "/tests?failedOnly=true");
        var row = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(15, row.GetProperty("totalMs").GetDouble());
        Assert.Equal(3, row.GetProperty("typicalMs").GetDouble());
        Assert.Equal(2, row.GetProperty("redCount").GetInt32());
        Assert.Equal(from, page.GetProperty("timingFromUtc").GetDateTimeOffset());
        Assert.Equal(_clock.GetUtcNow(), page.GetProperty("timingToUtc").GetDateTimeOffset());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Sixty_checks_of_forty_thousand_tests_use_indexed_http_reads()
    {
        var store = new FullCheckStore(Database, _clock);
        using var factory = Host(store);
        using var client = Client(factory);
        var id = Project(factory.Services);
        var at = _clock.GetUtcNow();
        var report = FullCheckReport.Pack("backend", Enumerable.Range(0, 40000).Select(index =>
            new FullCheckCase($"Studio.Tests.Example{index / 20:0000}", $"Case{index:00000}",
                index % 2048 == 0 ? "failed" : "passed", index % 617 + .125, index % 2048 == 0 ? "failure" : null)));
        for (var index = 0; index < 60; index++)
            store.Append(id, new($"run-{index}", Sha, "post-merge", at, at.AddMinutes(index), true,
                [new("build", 20), new("test", 60000)]), [report]);
        var tests = await client.GetFromJsonAsync<TestPageResponse<TestStatisticsResponse>>(Api + "/tests?pageSize=1");
        Assert.Equal(40000, tests!.Total);
        var test = Assert.Single(tests.Items);
        var watch = Stopwatch.StartNew();
        var checks = await client.GetByteArrayAsync(Api + "/checks?pageSize=60");
        var listMs = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        var history = await client.GetByteArrayAsync($"{Api}/tests/{test.TestId}/history?pageSize=60");
        var historyMs = watch.Elapsed.TotalMilliseconds;
        Assert.Equal(60, System.Text.Json.JsonDocument.Parse(checks).RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal(60, System.Text.Json.JsonDocument.Parse(history).RootElement.GetProperty("items").GetArrayLength());
        var bytes = Directory.GetFiles(_root, "history.sqlite*").Sum(file => new FileInfo(file).Length);
        var result = $"60 x 40,000. HTTP checks {listMs:F2} ms, history {historyMs:F2} ms, {bytes:N0} bytes.";
        output.WriteLine(result);
        if (Environment.GetEnvironmentVariable("JOB_RESULTS_DIR") is { } folder)
            File.WriteAllText(Path.Combine(folder, "full-check-measurement.txt"), result);
        Assert.True(listMs < 300 && historyMs < 300, result);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
