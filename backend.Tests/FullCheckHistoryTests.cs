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
        foreach (var route in new[] { "checks", "checks/{}", "tests", "tests/{}/history", "findings", "checks/{}/cards" })
            Assert.Equal(expected, RoutePermissionCatalog.Resolve("GET", root + "/" + route)?.Permission);
        Assert.Equal(IamPermissions.ProjectCardsWrite, RoutePermissionCatalog.Resolve("POST", root + "/findings/{}")?.Permission);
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
    public void Skipped_duplicate_preserves_the_executed_case_across_shards()
    {
        var store = new FullCheckStore(Database, _clock);
        var at = _clock.GetUtcNow();
        var passed = new FullCheckCase("Form", "Save", "passed", 12, null);
        var skipped = passed with { Outcome = "skipped", DurationMs = null };
        store.Append("demo", new("shards", Sha, "nightly", at, at, true, []),
            [FullCheckReport.Pack("tests", [passed, skipped with { Name = "Load" }]),
             FullCheckReport.Pack("tests", [skipped, passed with { Name = "Load" }])]);

        var reopened = new FullCheckStore(Database, _clock);
        var suite = Assert.Single(reopened.Detail("demo", "shards", 1, 50, 1)!.Suites.Items);
        Assert.Equal(2, suite.Passed);
        Assert.Equal(0, suite.Skipped);
        Assert.Equal(24, suite.MeasuredMs);
        Assert.All(reopened.Statistics("demo", false, 1, 50).Items, test =>
            Assert.Equal("passed", Assert.Single(reopened.History("demo", test.TestId, 1, 50)!.Items).Outcome));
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
    public async Task Statistics_rank_the_returned_timings_and_retained_failures_before_paging()
    {
        var store = new FullCheckStore(Database, _clock);
        using var factory = Host(store);
        using var client = Client(factory);
        var project = Project(factory.Services);
        var now = _clock.GetUtcNow();
        var old = now.AddDays(-91);
        store.Append(project, new("old", Sha, "nightly", old.AddSeconds(-1), old, true, []),
            [FullCheckReport.Pack("tests", [new("Demo", "retained", "failed", 500, "failure")])]);
        for (var i = 0; i < 5; i++)
        {
            var end = now.AddMinutes(-i);
            store.Append(project, new($"recent-{i}", Sha, "nightly", end.AddSeconds(-1), end, true, []),
                [FullCheckReport.Pack("tests", [new("Demo", "steady", "passed", 5, null)])]);
        }
        store.Append(project, new("single", Sha, "nightly", now.AddSeconds(-1), now, true, []),
            [FullCheckReport.Pack("tests", [new("Demo", "single", "passed", 40, null)])]);
        store.Prune();

        async Task<TestStatisticsResponse> First(string sort)
        {
            var page = await client.GetFromJsonAsync<TestStatisticsPageResponse>(
                Api + $"/tests?suite=tests&search=demo&sort={sort}&pageSize=1");
            Assert.Equal(3, page!.Total);
            return Assert.Single(page.Items);
        }

        Assert.Equal("single", (await First("total")).Name);
        Assert.Equal("steady", (await First("typical")).Name);
        Assert.Equal("retained", (await First("red")).Name);
    }

    [Fact]
    public async Task Findings_match_the_serialized_response_rendered_by_the_project_page()
    {
        var store = new FullCheckStore(Database, _clock);
        using var factory = Host(store);
        using var client = Client(factory);
        var project = Project(factory.Services);
        var end = new DateTimeOffset(2026, 12, 29, 11, 0, 0, TimeSpan.Zero);
        store.Append(project, new("broken", Sha, "nightly", end.AddMinutes(-1), end, true, []),
            [FullCheckReport.Pack("tests", [new FullCheckCase("Demo", "case", "failed", 25, "Missing row")])]);

        var json = await client.GetStringAsync(Api + "/findings");
        var fixture = Path.Combine(AgentStudio.TestSupport.RepositoryRoot.Find(), "testdata", "full-check-findings.json");
        using var expected = JsonDocument.Parse(await File.ReadAllTextAsync(fixture));
        using var actual = JsonDocument.Parse(json);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement), json);
    }

    [Fact]
    public void Refused_publication_leaves_the_finding_retriable_and_the_first_saved_card_wins()
    {
        var store = new FullCheckStore(Database, _clock);
        var now = _clock.GetUtcNow();
        store.Append("demo", new("broken", Sha, "nightly", now.AddMinutes(-1), now, true, []),
            [FullCheckReport.Pack("tests", [new FullCheckCase("Demo", "case", "failed", 25, "Missing row")])]);
        var id = Assert.Single(store.Failures("demo")).TestId;

        FindingNotes Create(Func<FailureFacts, string> publish)
            => store.UpdateFinding("demo", id, new("card"), "Alex", publish);

        Assert.Throws<InvalidOperationException>(() => Create(_ => throw new InvalidOperationException("Refused")));
        Assert.Null(Assert.Single(new FullCheckStore(Database, _clock).Failures("demo")).Notes.Card);

        // A second request can finish while the first publisher is returning.
        var saved = Create(_ =>
        {
            Assert.Equal("first", Create(_ => "first").Card);
            return "late";
        });
        Assert.Equal("first", saved.Card);
        Assert.Equal("first", Assert.Single(new FullCheckStore(Database, _clock).Failures("demo")).Notes.Card);
        Assert.Equal(saved, Create(_ => throw new InvalidOperationException("Unexpected repeat publication")));
    }

    [Fact]
    public async Task Card_publication_allows_concurrent_annotations_and_keeps_their_values()
    {
        var store = new FullCheckStore(Database, _clock);
        var now = _clock.GetUtcNow();
        store.Append("demo", new("broken", Sha, "nightly", now.AddMinutes(-1), now, true, []),
            [FullCheckReport.Pack("tests", [new FullCheckCase("Demo", "case", "failed", 25, "Missing row")])]);
        var id = Assert.Single(store.Failures("demo")).TestId;
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var update = Task.Run(() => store.UpdateFinding("demo", id, new("card"), "Alex", _ =>
        {
            publishing.SetResult();
            resume.Wait(TimeSpan.FromSeconds(15));
            return "repair";
        }));
        try
        {
            await publishing.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var edit = Task.Run(() => store.UpdateFinding("demo", id, new("cause", "Index lag"), "Ella",
                _ => throw new InvalidOperationException()));
            await edit.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            resume.Set();
            await update;
        }
        var saved = Assert.Single(store.Failures("demo")).Notes;
        Assert.Equal("Index lag", saved.Cause);
        Assert.Equal("repair", saved.Card);
    }

    [Fact]
    public async Task Findings_require_a_red_observation_and_keep_evidence_and_actions_across_reloads()
    {
        var store = new FullCheckStore(Database, _clock);
        using var factory = Host(store);
        using var client = Client(factory);
        var project = Project(factory.Services);
        var at = _clock.GetUtcNow();
        void Add(string id, string commit, int minute, string outcome)
            => store.Append(project, new(id, commit, "nightly", at, at.AddMinutes(minute), true, []),
                [FullCheckReport.Pack("tests", [new FullCheckCase("Demo", "case", outcome, 25, "missing row")])]);
        Add("first", Sha, 1, "failed");
        Add("second", "another", 2, "passed");
        Assert.Empty(store.Statistics(project, false, 1, 10, "frontend").Items);
        Assert.Empty(store.Statistics(project, false, 1, 10, search: "absent").Items);
        foreach (var sort in new[] { "red", "typical", "total" })
            Assert.Single(store.Statistics(project, false, 1, 10, "tests", "demo", sort).Items);
        var red = Assert.Single(store.Failures(project));
        Assert.False(red.SameCommitPass);
        Assert.Empty(store.Failures("other", red.TestId));
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(Api + "/findings/999", new { action = "take" })).StatusCode);
        foreach (var invalid in new[] { "0", "-1" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Api + "/findings/" + invalid, new { action = "card" })).StatusCode);
        var route = Api + "/findings/" + red.TestId;
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(route, new { action = "cause", cause = " " })).StatusCode);
        var viewer = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        viewer.Items[AccessSecurityMiddleware.RequestAccessItem] = new RequestAccess(
            new IamSubject(IamPrincipalKind.User, "reader", new HashSet<string>()), [],
            IamPermissions.ProjectRead, (bound, requested) => bound == requested, IamRoles.Viewer);
        var refused = TestFindingEndpoints.Update("demo", red.TestId, new("take"), viewer,
            factory.Services.GetRequiredService<TestRunService>(), store,
            factory.Services.GetRequiredService<AgentStudio.Tasks.TaskMutationService>(),
            factory.Services.GetRequiredService<AgentStudio.Tasks.TaskScannerService>());
        Assert.Equal(403, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(refused).StatusCode);
        Assert.Null(Assert.Single(store.Failures(project)).Notes.TakenBy);
        (await client.PostAsJsonAsync(route, new { action = "take" })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync(route, new { action = "cause", cause = "Delayed index" })).EnsureSuccessStatusCode();
        Add("retry", Sha, 3, "passed");
        var reopened = new FullCheckStore(Database, _clock);
        var saved = Assert.Single(reopened.Failures(project));
        Assert.True(saved.SameCommitPass);
        Assert.Equal("Delayed index", saved.Notes.Cause);
        Assert.False(string.IsNullOrEmpty(saved.Notes.TakenBy));
        Assert.Equal(["failed", "passed", "passed"], saved.Recent);
        Assert.Equal((at.AddMinutes(2), at.AddMinutes(3)), reopened.CheckWindow(project, "retry")!.Value);
        var page = await client.GetFromJsonAsync<System.Text.Json.JsonElement>(Api + "/findings");
        Assert.Equal("Flaky", page.GetProperty("items")[0].GetProperty("judgment").GetString());
        Assert.Empty((await client.GetFromJsonAsync<string[]>(Api + "/checks/retry/cards"))!);
    }

    [Fact]
    public async Task Creating_the_owning_card_is_repeatable_and_quarantine_expires_after_seven_days()
    {
        var store = new FullCheckStore(Database, _clock);
        using var factory = Host(store);
        using var client = Client(factory);
        var project = Project(factory.Services);
        var now = _clock.GetUtcNow();
        store.Append(project, new("broken", Sha, "nightly", now.AddMinutes(-1), now, true, []),
            [FullCheckReport.Pack("tests", [new FullCheckCase("Demo", "case", "failed", 25, "missing row")])]);
        var failure = Assert.Single(store.Failures(project));
        var resource = Api + "/findings/" + failure.TestId;
        async Task<string> Create()
        {
            using var response = await client.PostAsJsonAsync(resource, new { action = "card" });
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            return body.GetProperty("card").GetString()!;
        }
        // Simulate process loss after task publication, before the SQLite acknowledgement.
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            db.Open();
            using var interrupt = db.CreateCommand();
            interrupt.CommandText = """
                CREATE TRIGGER interrupt_notes BEFORE INSERT ON findings
                BEGIN SELECT RAISE(ABORT, 'annotation unavailable'); END;
                """;
            interrupt.ExecuteNonQuery();
            try
            {
                using var failed = await client.PostAsJsonAsync(resource, new { action = "card" });
                Assert.False(failed.IsSuccessStatusCode);
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                Assert.Contains("annotation unavailable", ex.Message);
            }
            Assert.Null(Assert.Single(new FullCheckStore(Database, _clock).Failures(project)).Notes.Card);
            interrupt.CommandText = "DROP TRIGGER interrupt_notes";
            interrupt.ExecuteNonQuery();
        }
        var scanner = factory.Services.GetRequiredService<AgentStudio.Tasks.TaskScannerService>();
        var record = factory.Services.GetRequiredService<TestRunService>().ResolveProject(project)!;
        var published = Assert.Single(scanner.ScanAutomationJobsWithArchive(record.StorageLocation),
            item => item.CreationSource?.StartsWith("full-check:", StringComparison.Ordinal) == true);
        var card = await Create();
        Assert.Equal(published.Id, card);
        Assert.Equal(card, await Create());
        Assert.Equal(card, Assert.Single(new FullCheckStore(Database, _clock).Failures(project)).Notes.Card);
        var current = await client.GetFromJsonAsync<System.Text.Json.JsonElement>(Api + "/findings");
        var entry = current.GetProperty("items")[0];
        var key = entry.GetProperty("card").GetString()!;
        Assert.False(string.IsNullOrEmpty(entry.GetProperty("cardTitle").GetString()));
        Assert.Equal("Not decided", entry.GetProperty("judgment").GetString());
        var mute = await client.PostAsJsonAsync("/api/projects/demo/test-quarantines/start",
            new AgentStudio.Gates.StartTestQuarantineRequest(entry.GetProperty("test").GetString()!, key,
                "report-only", "full-check-1-broken", RunId: "broken", SuiteId: "tests"));
        Assert.True(mute.IsSuccessStatusCode, await mute.Content.ReadAsStringAsync());
        var after = await client.GetFromJsonAsync<System.Text.Json.JsonElement>(Api + "/findings");
        Assert.Equal(now.AddDays(7), after.GetProperty("items")[0].GetProperty("mutedUntil").GetDateTimeOffset());
        _clock.Advance(TimeSpan.FromDays(7));
        var expired = await client.GetFromJsonAsync<System.Text.Json.JsonElement>(Api + "/findings");
        Assert.Equal(System.Text.Json.JsonValueKind.Null, expired.GetProperty("items")[0].GetProperty("mutedUntil").ValueKind);
    }

    [Fact]
    public async Task A_sixty_check_overview_reads_findings_and_suite_timings_from_real_history()
    {
        var store = new FullCheckStore(Database, _clock);
        using var factory = Host(store);
        using var client = Client(factory);
        var project = Project(factory.Services);
        var at = _clock.GetUtcNow();
        var report = FullCheckReport.Pack("api", Enumerable.Range(1, 200).Select(i =>
            new FullCheckCase("Example", $"case{i}", i == 1 ? "failed" : "passed", 5, null)));
        for (var i = 0; i < 60; i++)
            store.Append(project, new($"check-{i}", Sha, "nightly", at, at.AddMinutes(i), true,
                [new("test", 800)]), [report]);
        var watch = Stopwatch.StartNew();
        var list = await client.GetFromJsonAsync<TestPageResponse<FullCheckListResponse>>(Api + "/checks?pageSize=200");
        var first = watch.Elapsed.TotalMilliseconds;
        var latest = list!.Items[0];
        Assert.Equal(60, list.Items.Count);
        Assert.Equal(200, latest.Total);
        Assert.Equal(1, latest.RedCount);
        var facts = await client.GetFromJsonAsync<System.Text.Json.JsonElement>(Api + "/findings");
        Assert.Equal(60, facts.GetProperty("items")[0].GetProperty("redCount").GetInt32());
        var detail = await client.GetFromJsonAsync<CheckDetailResponse>(Api + "/checks/" + latest.Check.RunId);
        Assert.Equal(1000d, Assert.Single(detail!.Suites.Items).MeasuredMs);
        var result = $"60 stored checks, 200 cases each. First GET {first:F2} ms. Summary, findings and latest detail {watch.Elapsed.TotalMilliseconds:F2} ms.";
        output.WriteLine(result);
        if (Environment.GetEnvironmentVariable("JOB_RESULTS_DIR") is { } folder)
            File.WriteAllText(Path.Combine(folder, "full-check-http.txt"), result);
        var statistics = await client.GetFromJsonAsync<TestPageResponse<TestStatisticsResponse>>(
            Api + "/tests?pageSize=50&sort=total&suite=&search=");
        Assert.Equal(200, statistics!.Total);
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
