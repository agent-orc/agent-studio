using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.FocusGraph;
using AgentStudio.Host;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class FocusGraphEndpointTests : IDisposable
{
    private const string Route = "/api/projects/Graph%20Project/focus-graph";
    private const string Plan = "document:restore";
    private const string Goal = "goal:GRP-G1";
    private const string Card = "card:GRP-1";
    private const string Decision = "decision:restore:restore-check";
    private const string Entry = "docs/workbenches/restore/index.html";
    private static readonly DateTime Day = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "focus-graph-" + Guid.NewGuid().ToString("N"));
    private string Jobs => Path.Combine(_root, ".orchestrator", "jobs");

    public FocusGraphEndpointTests()
    {
        Write("docs/goals/GRP-G1.json", new
        {
            schemaVersion = 1, key = "GRP-G1", type = "outcome", state = "active", title = "Restore takes an hour",
            owner = "reliability-engineer",
        });
        Write("docs/goals/GRP-G2.json", new
        {
            schemaVersion = 1, key = "GRP-G2", type = "guardrail", state = "defined", title = "Recoverability holds",
            owner = "operations-warden", rank = 1, check = new { what = "Restore time", frequency = "monthly" },
            threshold = new { status = "proposed", value = "Under an hour" },
        });
        var drafts = Enumerable.Range(0, 16).Select(index => new
        {
            title = $"Restore card {index:D2}", decisionId = "restore-check", section = "Restore drills",
        });
        Write("docs/workbenches/restore/workbench.json", new
        {
            schemaVersion = 1, id = "restore", title = "Practice recovery", summary = "Restore checks",
            entrypoint = "index.html", status = "active", kind = "plan", updatedAt = "2026-12-01T00:00:00Z",
            tags = new[] { "observation" }, goals = new[] { "GRP-G1" }, owner = "operations-warden",
            implementationTasks = drafts,
        });
        File.WriteAllText(Path.Combine(_root, Entry), "<h1>Practice recovery</h1>");
        Write(".orchestrator/jobs/6-completed/first/task.json", new
        {
            id = "first", key = "GRP-1", title = "Run the first drill", state = TaskStates.Completed, createdAt = Day,
            dossier = new { path = Entry, implementationIndex = 0 },
        });
        Write(".orchestrator/jobs/2-ready/standalone/task.json", new
        {
            id = "standalone", key = "GRP-2", title = "Standalone card", state = TaskStates.Ready,
        });
    }

    [Fact]
    public async Task Reaches_cards_by_depth_and_rolls_up_measured_time_once_per_card()
    {
        await using var factory = Factory();
        using var client = await OwnerClient(factory);
        var timeline = factory.Services.GetRequiredService<TimelineLog>();
        var folder = Path.Combine(Jobs, TaskStates.Completed, "first");
        timeline.Append(folder, new TimelineEvent { Ts = Day, Kind = TimelineEventKinds.LaneChanged,
            Details = new() { ["to"] = TaskStates.Progress, [LaneChangeCauses.DetailKey] = LaneChangeCauses.Claimed } });
        timeline.Append(folder, new TimelineEvent { Ts = Day.AddMinutes(22), Kind = TimelineEventKinds.LaneChanged,
            Details = new() { ["to"] = TaskStates.Completed } });

        var direct = await Get(client, $"focus={Goal}&depth=1");
        Assert.Equal(0, Assert.Single(direct.Nodes, node => node.Id == Goal).Ring);
        Assert.Equal(1, Assert.Single(direct.Nodes, node => node.Id == Plan).Ring);
        Assert.Contains(direct.Edges, edge => edge is { From: Plan, To: Goal, Label: "serves" });
        Assert.DoesNotContain(direct.Nodes, node => node.Type == "card");

        var deeper = await Get(client, $"focus={Goal}&depth=2&metric=duration&expand=2");
        var card = Assert.Single(deeper.Nodes, node => node.Id == Card);
        Assert.Equal(2, card.Ring);
        Assert.Equal(1320m, card.Value);
        Assert.Equal("Restore drills", card.Section);
        foreach (var id in new[] { Plan, Decision })
        {
            var rollup = Assert.Single(deeper.Nodes, node => node.Id == id);
            Assert.Equal(1320m, rollup.Value);
            Assert.True(rollup.Partial);
        }
        Assert.Equal(15, deeper.Nodes.Count(node => node.State == "planned" && node.Value == null));
        Assert.Contains(deeper.Edges, edge => edge is { From: Decision, To: Card, Label: "shapes" });

        var three = await Get(client, $"focus={Goal}&depth=3");
        Assert.Contains(three.Nodes, node => node.Ring == 3 && node.Id == "goal:GRP-G2");
    }

    [Fact]
    public async Task Applies_filters_preserves_focus_and_bounds_expansion()
    {
        await using var factory = Factory();
        using var client = await OwnerClient(factory);
        var filtered = await Get(client, $"focus={Goal}&depth=3&types=card&kind=plan&area=observation&state=card:planned&owner=operations-warden&from=2026-12-01&until=2026-12-01");
        Assert.Equal(Goal, filtered.Focus);
        Assert.All(filtered.Nodes.Skip(1), node => Assert.Equal("planned", node.State));
        Assert.Equal(15, filtered.Nodes.Count - 1);

        var limited = await Get(client, $"focus={Plan}&depth=1&budget=6");
        Assert.True(limited.BudgetExceeded);
        Assert.Equal(6, limited.Nodes.Count);
        Assert.True(Assert.Single(limited.Nodes, node => node.Type == "group").HiddenCards > 0);
        var expanded = await Get(client, $"focus={Plan}&depth=1&budget=120&expand=1&page=0");
        Assert.False(expanded.BudgetExceeded);
        Assert.Equal(16, expanded.Nodes.Count(node => node.Type == "card"));

        var empty = await Get(client, "focus=card:GRP-2");
        Assert.False(empty.HasRelations);
        Assert.Single(empty.Nodes);
        using var invalid = await client.GetAsync($"{Route}?depth=4&budget=121");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var missing = await client.GetAsync($"{Route}?focus=card:unknown");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Theory]
    [InlineData("tokens", 150)]
    [InlineData("cost", 0.125)]
    public async Task Rolls_up_only_ledger_values_and_marks_missing_coverage(string metric, double expected)
    {
        await using var factory = Factory(useLedger: true);
        using var client = await OwnerClient(factory);
        var graph = await Get(client, $"focus={Plan}&depth=1&metric={metric}&expand=1");
        foreach (var id in new[] { Plan, Decision, Card })
        {
            var node = Assert.Single(graph.Nodes, node => node.Id == id);
            Assert.Equal((decimal)expected, node.Value);
            Assert.True(node.Partial);
        }
        Assert.All(graph.Nodes.Where(node => node.State == "planned"), node => Assert.Null(node.Value));
        Assert.Equal(new DateTimeOffset(Day.AddDays(1)).ToUnixTimeMilliseconds(), graph.Metric.UntilMs);
    }

    private static async Task<GraphNeighbourhood> Get(HttpClient client, string query)
    {
        using var response = await client.GetAsync($"{Route}?{query}");
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<GraphNeighbourhood>())!;
    }

    private void Write(string relative, object value)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(value));
    }

    private WebApplicationFactory<Program> Factory(bool useLedger = false)
    {
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            if (useLedger)
                builder.ConfigureServices(services =>
                {
                    services.AddSingleton(provider => new FocusGraphMetrics(
                        provider.GetRequiredService<IConfiguration>(), provider.GetRequiredService<IHttpClientFactory>(),
                        provider.GetRequiredService<TimelineLog>(), new FakeTimeProvider(new DateTimeOffset(Day.AddDays(1))),
                        provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<FocusGraphMetrics>>()));
                    services.AddHttpClient(TaskServerPlaneProxy.ModelCallLedgerClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => new Ledger());
                });
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = SecurityProfiles.Local,
                ["AllowedHosts"] = "*",
                ["InstallationPersonas:ModelCallLedgerUrl"] = useLedger ? "http://ledger.invalid" : null,
                ["WatchPaths:0:Name"] = "Graph Project",
                ["WatchPaths:0:RootPath"] = _root,
                ["WatchPaths:0:Path"] = Jobs,
            }));
        });
        _ = factory.Server;
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(Jobs, "Graph Project", DefaultWorkspace.Id);
        return factory;
    }

    private static async Task<HttpClient> OwnerClient(WebApplicationFactory<Program> factory)
    {
        var password = string.Join(' ', "graph", "owner", "battery", "staple!");
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        (await client.PostAsJsonAsync("/api/auth/bootstrap", new { username = "local.owner", password, displayName = "Local Owner" }))
            .EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/auth/login", new { username = "local.owner", password })).EnsureSuccessStatusCode();
        return client;
    }

    private sealed class Ledger : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.EndsWith("/model-calls/query", request.RequestUri!.AbsolutePath);
            var totals = new ModelCallTotals(2, 150, 0, 0, 100, 0, 50, 1, 0, 1, 0.125m);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new ModelCallWindow(totals, [new("GRP-1", totals)], null, [], null)),
            });
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
