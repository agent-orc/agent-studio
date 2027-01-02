using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.CodeQuality;
using AgentStudio.CodeQualityMetrics;
using AgentStudio.Git;
using AgentStudio.Integration;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5863: <c>GET /api/tasks/{id}/tests</c> over a real repository, settled
/// review reports, a post-merge run and a coverage measurement. Two cards
/// change the same test file; no request starts Git.
/// </summary>
public sealed class CardTestsEndpointTests(CardTestsEndpointTests.Board board) : IClassFixture<CardTestsEndpointTests.Board>
{
    [Fact]
    public async Task Tests_are_read_from_all_four_kinds_at_the_commit_of_the_card()
    {
        var view = await board.Read("AGT-1");

        Assert.Equal(CardTestDeliveryStates.Ready, view.Delivery);
        Assert.Equal(board.Head, view.HeadSha);
        Assert.Equal(
        [
            ("backend.Tests/CartTests.cs", CardTestKinds.Server, CardTestFileStates.Ready),
            ("backend.Tests/GoneTests.cs", CardTestKinds.Server, CardTestFileStates.Deleted),
            ("frontend/e2e/cart.spec.ts", CardTestKinds.Browser, CardTestFileStates.Ready),
            ("frontend/src/cart.spec.ts", CardTestKinds.Interface, CardTestFileStates.Ready),
            ("scripts/test_cart.py", CardTestKinds.Scripts, CardTestFileStates.Ready),
        ], view.Files.Select(file => (file.Path, file.Kind, file.State)));
        // The renamed test and the theory with three cases are new; the test of the other card is not.
        Assert.Equal([new("Keeps_its_items", 3, false), new("Is_renamed_by_this_card", 4, true), new("Counts_every_case", 9, true),
            new("Comes_from_the_other_card", 10, false)], view.Files[0].Tests);
        Assert.Empty(view.Files[1].Tests);
        Assert.Equal([new("opens the cart", 1, true)], view.Files[2].Tests);
        Assert.Equal([new("shows a cart", 1, false), new("shows an empty cart", 2, true)], view.Files[3].Tests);
        Assert.Equal([new("test_cart", 1, true)], view.Files[4].Tests);
        board.AssertNoSpawns();
    }

    [Fact]
    public async Task Only_the_tests_of_the_open_card_are_new_in_a_shared_file()
    {
        var view = await board.Read("AGT-2");

        var file = Assert.Single(view.Files);
        Assert.Equal("Comes_from_the_other_card", Assert.Single(file.Tests, test => test.IsNew).Name);
        Assert.Equal(1, view.Totals.NewTests);
    }

    [Fact]
    public async Task The_sums_at_the_top_equal_the_rows_below()
    {
        var view = await board.Read("AGT-1");

        Assert.Equal(new CardTestTotals(5, 4, 8, 5, 17, 20), view.Totals);
        Assert.Equal(view.Totals, new CardTestTotals(
            view.Files.Sum(file => file.Tests.Count(test => test.IsNew)), view.Files.Count(file => file.Tests.Any(test => test.IsNew)),
            view.Files.Sum(file => file.Tests.Count), view.Files.Count,
            view.Coverage.Files.Sum(file => file.CoveredLines), view.Coverage.Files.Sum(file => file.Lines)));
    }

    [Fact]
    public async Task Three_rounds_give_result_checks_machine_duration_and_failed_tests()
    {
        var rounds = (await board.Read("AGT-1")).Rounds;

        Assert.Equal([(1, CardCheckResults.TestFailed, 1, 1, "host-1", 600d), (2, CardCheckResults.RedElsewhere, 1, 1, "host-2", 660d),
            (3, CardCheckResults.Passed, 2, 0, "host-1", 720d)],
            rounds.Select(round => (round.Number, round.Result!, round.Passed!.Value, round.Failed!.Value, round.Machine!, round.DurationSeconds!.Value)));
        Assert.Equal([new("Cart.Breaks", "dotnet test", CardRepeatResults.Failed), new("Cart.Flaky", "dotnet test", CardRepeatResults.Passed)],
            rounds[0].FailedChecks);
        Assert.Equal("Other.Broken", Assert.Single(rounds[1].FailedChecks).Name);
        Assert.Empty(rounds[2].FailedChecks);
    }

    [Fact]
    public async Task The_develop_row_is_the_first_check_whose_commit_contains_the_card()
    {
        var develop = (await board.Read("AGT-1")).Develop;

        Assert.Equal((CardDevelopStates.Checked, "develop", CardCheckResults.Passed, board.Merged),
            (develop.State, develop.Branch, develop.Result, develop.TipSha));
        Assert.Null(develop.RepairCard);
        Assert.Equal(900d, develop.DurationSeconds);
    }

    [Fact]
    public async Task A_change_that_a_repair_card_carried_names_that_card_and_its_check()
    {
        var develop = (await board.Read("AGT-5")).Develop;

        Assert.Equal((CardDevelopStates.Checked, "AGT-6", board.Merged), (develop.State, develop.RepairCard, develop.TipSha));
    }

    [Fact]
    public async Task Coverage_lists_measured_changed_files_and_says_when_it_is_older()
    {
        var coverage = (await board.Read("AGT-1")).Coverage;

        Assert.Equal([new CardFileCoverage("backend/Cart.cs", 7, 10, 1, 2), new CardFileCoverage("backend/Small.cs", 10, 10, 0, 0)], coverage.Files);
        Assert.Equal((true, board.Before, true), (coverage.Measured, coverage.Commit, coverage.OlderThanChange));
        Assert.False((await board.Read("AGT-2")).Coverage.OlderThanChange);
    }

    [Fact]
    public async Task A_card_without_a_delivery_or_a_test_file_has_empty_parts()
    {
        var empty = await board.Read("AGT-3");
        Assert.Equal((CardTestDeliveryStates.None, CardDevelopStates.NotIntegrated), (empty.Delivery, empty.Develop.State));
        Assert.Empty(empty.Files);
        Assert.Empty(empty.Rounds);
        Assert.Empty(empty.Coverage.Files);

        var docs = await board.Read("AGT-4");
        Assert.Equal((CardTestDeliveryStates.Ready, CardDevelopStates.NotIntegrated), (docs.Delivery, docs.Develop.State));
        Assert.Empty(docs.Files);
        Assert.Equal(new CardTestTotals(0, 0, 0, 0, 0, 0), docs.Totals);
    }

    [Fact]
    public async Task An_unknown_card_is_not_found()
    {
        using var response = await board.Client.GetAsync("/api/tasks/AGT-404/tests");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>One project with a repository on <c>develop</c> and six cards.</summary>
    public sealed class Board : IAsyncLifetime, IGitReadRequestObserver
    {
        private static readonly DateTimeOffset Start = new(2026, 12, 28, 4, 0, 0, TimeSpan.Zero);
        private readonly TempWorkspace _root = new("card-tests");
        private readonly ConcurrentQueue<GitReadRequestRecord> _records = new();
        private DateTimeOffset _now = Start;
        private WebApplicationFactory<Program> _factory = null!;
        private string _code = "";
        private string _watch = "";

        public HttpClient Client { get; private set; } = null!;
        public IServiceProvider Services => _factory.Services;
        public string Head { get; private set; } = "";
        public string Before { get; private set; } = "";
        public string Merged { get; private set; } = "";

        public void OnCompleted(GitReadRequestRecord record) => _records.Enqueue(record);

        public void AssertNoSpawns()
        {
            Assert.NotEmpty(_records);
            Assert.All(_records, record => Assert.True(record.Spawns == 0, $"{record.RouteTemplate} [{string.Join(",", record.Commands)}]"));
        }

        /// <summary>The view once the producer stored every missing fact.</summary>
        internal async Task<CardTestsView> Read(string key)
        {
            var waited = Stopwatch.StartNew();
            while (true)
            {
                using var response = await Client.GetAsync($"/api/tasks/{key}/tests?watchPath={Uri.EscapeDataString(_watch)}");
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
                if (response.StatusCode == HttpStatusCode.OK) return (await response.Content.ReadFromJsonAsync<CardTestsView>())!;
                Assert.Equal(GitFactsResults.WarmingState, (await response.Content.ReadFromJsonAsync<JsonObject>())!["state"]!.GetValue<string>());
                if (waited.Elapsed > TimeSpan.FromMinutes(2)) throw new TimeoutException(key + " stayed warming");
                await Task.Delay(25);
            }
        }

        public async Task InitializeAsync()
        {
            var workspace = _root.Directory("workspace");
            _watch = Path.Combine(workspace, "projects", "demo");
            _code = _root.Directory("code");
            Git("init", "-q", "-b", "develop");
            Git("config", "user.email", "tests@example.invalid");
            Git("config", "user.name", "Card Tests Fixture");
            Write("backend.Tests/CartTests.cs", "class CartTests {\n  [Fact]\n  public void Keeps_its_items() { } [Fact]\n  public void Has_an_old_name() { }\n}\n");
            Write("backend.Tests/GoneTests.cs", "class GoneTests {\n  [Fact] public void Goes_away() { }\n}\n");
            Write("frontend/src/cart.spec.ts", "it('shows a cart', () => {});\n");
            Write("backend/Cart.cs", "class Cart { }\n");
            Write("backend/Small.cs", "class Small { }\n");
            Commit("seed");

            Write("backend.Tests/CartTests.cs", "class CartTests {\n  [Fact]\n  public void Keeps_its_items() { } [Fact]\n  public void Has_an_old_name() { }\n  [Fact] public void Comes_from_the_other_card() { }\n}\n");
            Before = Commit("other card");

            Write("backend.Tests/CartTests.cs", "class CartTests {\n  [Fact]\n  public void Keeps_its_items() { } [Fact]\n  public void Is_renamed_by_this_card() { }\n"
                + "  [Theory]\n  [InlineData(1)]\n  [InlineData(2)]\n  [InlineData(3)]\n  public void Counts_every_case(int count) { }\n  [Fact] public void Comes_from_the_other_card() { }\n}\n");
            File.Delete(Path.Combine(_code, "backend.Tests/GoneTests.cs"));
            Write("backend.Tests/CartFixture.cs", "class CartFixture { }\n");
            Write("frontend/e2e/cart.spec.ts", "test('opens the cart', async () => {});\n");
            Write("backend/Cart.cs", "class Cart { int Count; }\n");
            var first = Commit("this card, round 1");
            Write("frontend/src/cart.spec.ts", "it('shows a cart', () => {});\nit('shows an empty cart', () => {});\n");
            Write("scripts/test_cart.py", "def test_cart(): pass\n");
            Write("backend/Small.cs", "class Small { int Count; }\n");
            Head = Commit("this card, round 2");
            Merged = Commit("a later card");
            Git("checkout", "-q", "-b", "docs");
            Write("docs/cart.md", "# Cart\n");
            var docs = Commit("docs card");
            Git("checkout", "-q", "develop");

            var folder = Card("AGT-1", TaskStates.HumanReview, first, Head);
            History(folder);
            Card("AGT-2", TaskStates.HumanReview, Before);
            Card("AGT-3", TaskStates.Ready);
            Card("AGT-4", TaskStates.HumanReview, docs);
            var original = Card("AGT-5", TaskStates.HumanReview, docs);
            Card("AGT-6", TaskStates.Completed, Head);
            Settle(folder, "rev_1", ReviewOutcomeKinds.ProductFailure, 1,
                Command("host-1", "verify-1", 10, 1) with { InitialFailures = ["Cart.Breaks", "Cart.Flaky"], NewFailures = ["Cart.Breaks"] },
                Command("host-1", "verify-1", 5, 1) with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat", InitialFailures = ["Cart.Breaks"] },
                Command("host-1", "verify-2", 5, 0));
            Settle(folder, "rev_2", ReviewOutcomeKinds.IntegrationBranchDefect, 2,
                Command("host-2", "verify-1", 11, 1) with { PreExistingFailures = ["Other.Broken"], BaselineExitCode = 1,
                    Diagnosis = new(IntegrationBranchRedFinding.Classification, 1, []) },
                Command("host-2", "verify-2", 5, 0));
            Settle(folder, "rev_3", ReviewOutcomeKinds.Pass, 3, Command("host-1", "verify-1", 12, 0), Command("host-1", "verify-2", 5, 0));
            await File.WriteAllTextAsync(Path.Combine(workspace, "project-settings.json"),
                """{"demo":{"integrationBranch":"develop"}}""");

            var postMerge = new PostMergeRunStore(_root.Combine("post-merge"));
            var quality = new CodeQualityStore(_root.Combine("code-quality"), new FakeTimeProvider(Start));
            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = workspace,
                    ["WatchPaths:0:Name"] = "demo",
                    ["WatchPaths:0:Path"] = _watch,
                    ["WatchPaths:0:RootPath"] = _code,
                    ["WatchPaths:0:RepositoryPath"] = _code,
                    ["GitStateIndex:MaxRetries"] = "0",
                    ["Startup:RepairSweeps"] = "false",
                    ["Runner:RunLiveness:Enabled"] = "false",
                }));
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.Replace(ServiceDescriptor.Singleton(postMerge));
                    services.Replace(ServiceDescriptor.Singleton(quality));
                    services.AddHostedService(provider => provider.GetRequiredService<GitStateIndexService>());
                    services.AddSingleton<IGitReadRequestObserver>(this);
                });
            });
            Client = _factory.CreateClient();
            Client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

            var scanner = _factory.Services.GetRequiredService<TaskScannerService>();
            Repair(scanner.FindJob("AGT-5", _watch)!, original);
            var project = _factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(_watch)!;
            PostMerge(postMerge, project.Id, "run-before", Before, 1);
            PostMerge(postMerge, project.Id, "run-after", Merged, 2);
            quality.SaveCoverage(project.DisplayName, new CoverageUpload(Before, Start, null, null, [],
            [
                new("backend/Cart.cs", "Backend", "Cart", 0, false, new(new(7, 10), new(1, 2), new(1, 1), null)),
                new("backend/Small.cs", "Backend", "Small", 0, false, new(new(10, 10), new(0, 0), new(1, 1), null)),
                new("backend/Untouched.cs", "Backend", "Other", 0, false, new(new(0, 50), new(0, 0), new(0, 1), null)),
            ]));
        }

        public async Task DisposeAsync()
        {
            Client.Dispose();
            await _factory.DisposeAsync();
            _root.Dispose();
        }

        private void PostMerge(PostMergeRunStore store, string project, string id, string tip, int hours)
        {
            var started = _now.AddHours(hours);
            var run = new PostMergeRunRecord(id, project, "window", tip, null, null, null, 1, ["dotnet test"], [], "running", started, null);
            Assert.NotNull(store.Record(project, run));
            Assert.NotNull(store.Record(project, run with
                { Status = "green", Verdicts = [new("dotnet test", 0, false)], FinishedAtUtc = started.AddMinutes(15) }));
        }

        /// <summary>The ledger of a card with two coding runs, one review call and one stop at the merge.</summary>
        private static void History(string folder)
        {
            var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            DateTime At(int hour) => Start.AddHours(hour).UtcDateTime;
            TaskTokenCall Call(int hour, string participant) => new() { Ts = At(hour).AddMinutes(30), Model = "claude-opus-4-8", CliType = "claude",
                ParticipantId = participant, InputTokens = 1_000, OutputTokens = 100_000 * (hour + 1) };
            TaskTokenCall[] calls = [Call(0, "agent:remote-runner:run_0"), Call(2, "agent:remote-runner:run_2"), Call(1, "support:aspect-code-quality")];
            var file = Path.Combine(folder, "task.json");
            var card = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            card["tokenSummary"] = JsonSerializer.SerializeToNode(new TaskTokenSummary { Calls = calls.Length, Entries = [.. calls],
                InputTokens = calls.Sum(call => call.InputTokens), OutputTokens = calls.Sum(call => call.OutputTokens),
                TotalTokens = calls.Sum(call => call.InputTokens + call.OutputTokens) }, web);
            File.WriteAllText(file, card.ToJsonString());
            Directory.CreateDirectory(Path.Combine(folder, "logs"));
            File.WriteAllLines(TaskPaths.SessionEventsLog(folder), new[] { 0, 2 }.Select(hour => JsonSerializer.Serialize(
                new SessionEvent { Ts = At(hour), Kind = "start", RunAttemptId = "run_" + hour, Cli = "claude", CapturedSessionId = "s-" + hour }, web)));
            TimelineEvent Lane(int hour, string from, string to) => new() { Ts = At(hour), Kind = TimelineEventKinds.LaneChanged, Actor = "system",
                Summary = "Moved", Details = new() { ["from"] = from, ["to"] = to } };
            File.WriteAllLines(TaskPaths.TimelineLog(folder), new[] { Lane(-2, TaskStates.Backlog, TaskStates.Ready),
                Lane(0, TaskStates.Ready, TaskStates.Progress), Lane(3, TaskStates.Progress, TaskStates.HumanReview) }
                .Select(row => JsonSerializer.Serialize(row, web)));
        }

        /// <summary>The state after a repair card published the quarantined delivery of <paramref name="original"/>.</summary>
        private void Repair(TaskInfo original, string folder)
        {
            IntegrationConflictOwnership.WriteQuarantine(original, new QuarantinedIntegrationDelivery(1, "repair-recorded",
                new ReviewSubjectRecord
                {
                    TaskKey = original.TaskKey, RunAttemptId = "run", AttemptChainId = "chain", ResultSha = original.Commits[0].Sha,
                    ImmutableResultRef = "refs/heads/results/original",
                },
                MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Conflict) with { PreviousIntegrationSha = Before },
                "develop", ["shared.txt"], "AGT-6", IntegrationConflictOwnership.SourceFor(original, "develop"), null));
            var path = Assert.Single(Directory.GetFiles(folder, "integration-conflict-ownership-*.json"));
            var record = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            record["publication"] = JsonSerializer.SerializeToNode(new ConflictPublication(Head, "gate", "Exact tree passed."), JsonSerializerOptions.Web);
            File.WriteAllText(path, record.ToJsonString());
        }

        private static ReviewCommandEvidenceDto Command(string host, string step, int minutes, int exit)
            => new(step, "build-tests", "dotnet", ["test"], "", "", "", Start.UtcDateTime, Start.AddMinutes(minutes).UtcDateTime,
                exit, null, "", "", HostId: host);

        private static void Settle(string folder, string attempt, string outcome, int hour, params ReviewCommandEvidenceDto[] commands)
        {
            var report = RunTimeBreakdownTests.Report(outcome, commands);
            RemoteReviewSettlementJournal.Write(folder, new RemoteReviewSettlementEntry
            {
                AttemptId = attempt, TaskKey = "AGT-1", IdempotencyKey = report.IdempotencyKey, Report = report,
                ReportSha256 = RemoteReviewSettlementJournal.Hash(report), ReceivedAtUtc = Start.AddHours(hour).UtcDateTime,
            });
        }

        private string Card(string key, string lane, params string[] commits)
        {
            var folder = Directory.CreateDirectory(Path.Combine(_watch, lane, key)).FullName;
            var list = commits.Select(sha => new { sha, shortSha = sha[..8], message = "feat: work", filesChanged = 1,
                files = new[] { "backend/Cart.cs" }, at = Stamp(), attribution = "automatic", confidence = 1 }).ToArray();
            File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
            {
                id = key, key, title = key, state = lane, order = 1, agent = "claude", cliType = "claude",
                ownerClientId = "local-default", mode = "coding", commits = list, commit = list.LastOrDefault(), createdAt = Stamp(),
            }));
            File.WriteAllText(Path.Combine(folder, "prompt.md"), $"# {key}\n");
            return folder;
        }

        private string Stamp() => _now.ToString("O", CultureInfo.InvariantCulture);

        private void Write(string path, string content)
        {
            var file = Path.Combine(_code, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }

        private string Commit(string message)
        {
            _now = _now.AddMinutes(1);
            Git("add", "-A");
            Git("commit", "-q", "--allow-empty", "-m", message);
            return Git("rev-parse", "HEAD").Trim();
        }

        private string Git(params string[] args)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = _code, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            start.Environment["GIT_AUTHOR_DATE"] = start.Environment["GIT_COMMITTER_DATE"] = Stamp();
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {process.StandardError.ReadToEnd()}");
            return output;
        }
    }
}
