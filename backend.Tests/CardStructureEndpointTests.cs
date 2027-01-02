using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.CodeQuality;
using AgentStudio.CodeQualityMetrics;
using AgentStudio.Git;
using AgentStudio.Registry;
using AgentStudio.Review;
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
using Xunit.Abstractions;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5862: <c>GET /api/tasks/{id}/code-structure</c> over a real repository
/// and stored reports. No request starts Git.
/// </summary>
public sealed class CardStructureEndpointTests(CardStructureEndpointTests.Board board, ITestOutputHelper output)
    : IClassFixture<CardStructureEndpointTests.Board>
{
    private const string Cart = "server/backend/Cart";
    private const string Shop = "server/backend/Shop";

    [Fact]
    public async Task The_change_of_a_card_gives_parts_links_files_and_new_things()
    {
        var view = await board.Read("AGT-1");

        Assert.Equal((CardTestDeliveryStates.Ready, board.Head, 1), (view.Delivery, view.HeadSha, view.OtherFiles));
        Assert.Equal(
        [
            new CardPart("interface/frontend/cart", "Cart", CardPartAreas.Interface, 1, 4, 0, null, null),
            new CardPart(Cart, "Cart", CardPartAreas.Server, 3, 9, 2, 7, 10),
            new CardPart(Shop, "Shop", CardPartAreas.Server, 1, 1, 1, null, null),
        ], view.Parts);
        Assert.Equal([new CardPartLink(Cart, Shop, 2), new CardPartLink(Shop, Cart, 1)], view.Links);
        Assert.True(view.Files.Single(file => file.Path == "backend/Features/Cart/Gone.cs").Deleted);
        Assert.Equal(new CardPartFile("backend/Features/Cart/Cart.cs", Cart, false, true, 7, 10, 4, 2, 0), view.Files[0]);
        // The new file was not measured.
        Assert.Equal(new CardPartFile("backend/Features/Cart/CartRoutes.cs", Cart, false, true, null, null, null, null, null),
            view.Files.Single(file => file.Path.EndsWith("CartRoutes.cs", StringComparison.Ordinal)));
        Assert.Equal(
        [
            new CardNewThing("address", "GET /api/cart", "backend/Features/Cart/CartRoutes.cs", 3),
            new CardNewThing("selector", "app-cart", "frontend/src/app/features/cart/cart.ts", 2),
            new CardNewThing("setting", "Cart:Limit", "backend/Features/Cart/CartRoutes.cs", 5),
            new CardNewThing("type", "CartRoutes", "backend/Features/Cart/CartRoutes.cs", 1),
            new CardNewThing("type", "CartComponent", "frontend/src/app/features/cart/cart.ts", 4),
        ], view.Created);
        Assert.Equal(0, view.UnreadFiles);
        board.AssertNoSpawns();
    }

    [Fact]
    public async Task The_measured_commit_is_named_with_its_age()
    {
        var older = await board.Read("AGT-1");
        Assert.Equal(new CardMeasuredAt(board.Seed, Board.Start, true), older.Measurement);
        Assert.Equal((board.Seed, true), (older.Coverage!.Commit, older.Coverage.OlderThanChange));
        Assert.False((await board.Read("AGT-4")).Measurement!.OlderThanChange);
    }

    [Fact]
    public async Task A_card_without_code_or_without_a_commit_has_no_parts()
    {
        var docs = await board.Read("AGT-2");
        Assert.Equal((CardTestDeliveryStates.Ready, 1), (docs.Delivery, docs.OtherFiles));
        Assert.Empty(docs.Parts);
        Assert.Empty(docs.Created);
        Assert.Equal(CardTestDeliveryStates.None, (await board.Read("AGT-3")).Delivery);
        using var unknown = await board.Client.GetAsync("/api/tasks/AGT-404/code-structure");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Commits_without_one_base_are_read_one_by_one()
    {
        var view = await board.Read("AGT-6");
        Assert.Equal([(Cart, 3), (Shop, 1)], view.Parts.Select(part => (part.Id, part.Files)));
        Assert.Contains(new CardNewThing("address", "GET /api/cart", "backend/Features/Cart/CartRoutes.cs", 3), view.Created);
        Assert.Equal(0, view.UnreadFiles);
        board.AssertNoSpawns();
    }

    [Fact]
    public async Task Commits_that_left_the_repository_are_unavailable()
    {
        var view = await board.Read("AGT-7");
        Assert.Equal(CardTestDeliveryStates.Unavailable, view.Delivery);
        Assert.Empty(view.Parts);
    }

    [Fact]
    public async Task A_second_read_of_85_files_comes_from_the_cache_until_a_new_report_arrives()
    {
        var view = await board.Read("AGT-5");
        Assert.Equal(85, view.Files.Count);
        // The Git facts are stored now; a new report only makes the view be built again.
        board.SaveCoverage(1);
        var built = await board.Timed("AGT-5");
        var cached = await board.Timed("AGT-5");
        output.WriteLine($"85 files, 4,000 measured files: built {built.Milliseconds:F0} ms, cached {cached.Milliseconds:F0} ms");

        Assert.Equal((1, 0), (built.Misses, built.Hits));
        Assert.Equal((0, 1), (cached.Misses, cached.Hits));
        Assert.Equal(Board.Start.AddHours(1), built.View.Coverage!.At);
    }

    /// <summary>One project on <c>develop</c> whose seed commit is measured.</summary>
    public sealed class Board : IAsyncLifetime, IGitReadRequestObserver
    {
        internal static readonly DateTimeOffset Start = new(2026, 12, 28, 4, 0, 0, TimeSpan.Zero);
        private readonly TempWorkspace _root = new("card-structure");
        private readonly System.Collections.Concurrent.ConcurrentQueue<GitReadRequestRecord> _records = new();
        private WebApplicationFactory<Program> _factory = null!;
        private CodeQualityStore _quality = null!;
        private string _project = "";
        private string _code = "";
        private string _watch = "";

        public HttpClient Client { get; private set; } = null!;
        public string Seed { get; private set; } = "";
        public string Head { get; private set; } = "";

        public void OnCompleted(GitReadRequestRecord record) => _records.Enqueue(record);

        public void AssertNoSpawns()
        {
            Assert.NotEmpty(_records);
            Assert.All(_records, record => Assert.Equal(0, record.Spawns));
        }

        internal async Task<CardStructureResponse> Read(string key)
        {
            var waited = Stopwatch.StartNew();
            while (true)
            {
                using var response = await Client.GetAsync($"/api/tasks/{key}/code-structure?watchPath={Uri.EscapeDataString(_watch)}");
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
                if (response.StatusCode == HttpStatusCode.OK) return (await response.Content.ReadFromJsonAsync<CardStructureResponse>())!;
                Assert.Equal(GitFactsResults.WarmingState, (await response.Content.ReadFromJsonAsync<JsonObject>())!["state"]!.GetValue<string>());
                if (waited.Elapsed > TimeSpan.FromMinutes(1)) throw new TimeoutException(key + " stayed warming");
                await Task.Delay(25);
            }
        }

        internal async Task<(CardStructureResponse View, double Milliseconds, long Hits, long Misses)> Timed(string key)
        {
            var reader = _factory.Services.GetRequiredService<CardStructureReader>();
            var before = Assert.Single(reader.BoundedCaches());
            var watch = Stopwatch.StartNew();
            var view = await Read(key);
            var elapsed = watch.Elapsed.TotalMilliseconds;
            var after = Assert.Single(reader.BoundedCaches());
            return (view, elapsed, after.Hits!.Value - before.Hits!.Value, after.Misses!.Value - before.Misses!.Value);
        }

        public async Task InitializeAsync()
        {
            var workspace = _root.Directory("workspace");
            _watch = Path.Combine(workspace, "projects", "demo");
            _code = _root.Directory("code");
            Git("init", "-q", "-b", "develop");
            Git("config", "user.email", "tests@example.invalid");
            Git("config", "user.name", "Card Structure Fixture");
            Write("backend/Features/Cart/Cart.cs", "class Cart { }\n");
            Write("backend/Features/Cart/Gone.cs", "class Gone { }\n");
            Write("backend/Features/Shop/Shop.cs", "class Shop { }\n");
            Seed = Commit("seed");
            Git("checkout", "-q", "-b", "card");
            Write("backend/Features/Cart/Cart.cs", "class Cart { int Count; }\n");
            File.Delete(Path.Combine(_code, "backend/Features/Cart/Gone.cs"));
            Write("backend/Features/Cart/CartRoutes.cs", "public static class CartRoutes\n{\n    static void Map() => app.MapGet(\"/api/cart\",\n"
                + "        (IConfiguration configuration) =>\n        configuration[\"Cart:Limit\"]);\n\n    // app.MapGet(\"/api/no\");\n}\n");
            Write("backend/Features/Shop/Shop.cs", "class Shop { int Size; }\n");
            Write("backend.Tests/CartTests.cs", "public class CartTests { }\n");
            var first = Commit("card, round 1");
            Write("frontend/src/app/features/cart/cart.ts", "@Component({\n  selector: 'app-cart',\n})\nexport class CartComponent {}\n");
            Head = Commit("card, round 2");
            Git("checkout", "-q", "-b", "docs", "develop");
            Write("docs/cart.md", "# Cart\n");
            var docs = Commit("docs");
            Git("checkout", "-q", "-b", "large", "develop");
            for (var file = 0; file < 85; file++)
                Write($"backend/Features/Large{file % 12}/File{file}.cs", string.Concat(Enumerable.Range(0, 200).Select(line => $"public class T{file}x{line} {{ }}\n")));
            var large = Commit("large");
            Git("checkout", "-q", "develop");

            Card("AGT-1", TaskStates.HumanReview, first, Head);
            Card("AGT-2", TaskStates.HumanReview, docs);
            Card("AGT-3", TaskStates.Ready);
            Card("AGT-4", TaskStates.HumanReview, Seed);
            Card("AGT-5", TaskStates.HumanReview, large);
            Card("AGT-6", TaskStates.HumanReview, first, docs);
            Card("AGT-7", TaskStates.HumanReview, new string('e', 40));
            await File.WriteAllTextAsync(Path.Combine(workspace, "project-settings.json"), """{"demo":{"integrationBranch":"develop"}}""");

            _quality = new CodeQualityStore(_root.Combine("code-quality"), new FakeTimeProvider(Start));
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
                    services.Replace(ServiceDescriptor.Singleton(_quality));
                    services.AddHostedService(provider => provider.GetRequiredService<GitStateIndexService>());
                    services.AddSingleton<IGitReadRequestObserver>(this);
                });
            });
            Client = _factory.CreateClient();
            Client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
            _project = _factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(_watch)!.DisplayName;
            List<FileMetrics> files =
            [
                CardStructureReadTests.Metrics("backend/Features/Cart/Cart.cs", "backend/Features/Shop/Shop.cs"),
                CardStructureReadTests.Metrics("backend/Features/Cart/Gone.cs", "backend/Features/Shop/Shop.cs"),
                CardStructureReadTests.Metrics("backend/Features/Shop/Shop.cs", "backend/Features/Cart/Cart.cs"),
            ];
            // As many files as the product has, so a read has a real report to parse.
            files.AddRange(Enumerable.Range(0, 4_000).Select(file => CardStructureReadTests.Metrics($"backend/Features/Large{file % 40}/Other{file}.cs",
                Enumerable.Range(1, 12).Select(step => $"backend/Features/Large{(file + step) % 40}/Other{(file + step) % 4_000}.cs").ToArray())));
            Assert.Equal(CodeQualityStore.SaveResult.Stored, _quality.Save(_project, CardStructureReadTests.Measurement(Seed, files)));
            SaveCoverage(0);
        }

        internal void SaveCoverage(int hour) => _quality.SaveCoverage(_project, new CoverageUpload(Seed, Start.AddHours(hour), null, null, [],
            [new("backend/Features/Cart/Cart.cs", "Backend", "Cart", 0, false, new(new(7, 10), new(1, 2), new(1, 1), null))]));

        public async Task DisposeAsync()
        {
            Client.Dispose();
            await _factory.DisposeAsync();
            _root.Dispose();
        }

        private void Card(string key, string lane, params string[] commits)
        {
            var folder = Directory.CreateDirectory(Path.Combine(_watch, lane, key)).FullName;
            var list = commits.Select(sha => new { sha, shortSha = sha[..8], message = "feat: work", filesChanged = 1,
                files = new[] { "backend/Features/Cart/Cart.cs" }, at = Start, attribution = "automatic", confidence = 1 }).ToArray();
            File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
            {
                id = key, key, title = key, state = lane, order = 1, agent = "claude", cliType = "claude",
                ownerClientId = "local-default", mode = "coding", commits = list, commit = list.LastOrDefault(), createdAt = Start,
            }));
            File.WriteAllText(Path.Combine(folder, "prompt.md"), $"# {key}\n");
        }

        private void Write(string path, string content)
        {
            var file = Path.Combine(_code, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }

        private string Commit(string message)
        {
            Git("add", "-A");
            Git("commit", "-q", "-m", message);
            return Git("rev-parse", "HEAD").Trim();
        }

        private string Git(params string[] args)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = _code, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            start.Environment["GIT_AUTHOR_DATE"] = start.Environment["GIT_COMMITTER_DATE"] = Start.ToString("O");
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            using var process = Process.Start(start)!;
            var text = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {process.StandardError.ReadToEnd()}");
            return text;
        }
    }
}
