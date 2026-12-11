using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Docs;
using AgentStudio.FocusGraph;
using AgentStudio.Host;
using AgentStudio.TeamMembers;
using AgentStudio.Security;
using AgentStudio.Shared;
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
            id = $"DRILL-{index:D2}", title = $"Restore card {index:D2}", decisionId = "restore-check", section = "Restore drills",
        });
        Write("docs/workbenches/restore/workbench.json", new
        {
            schemaVersion = 1, id = "restore", key = "GRP-W1", title = "Practice recovery", summary = "Restore checks",
            entrypoint = "index.html", status = "active", kind = "plan", updatedAt = "2026-12-01T00:00:00Z",
            tags = new[] { "observation" }, goals = new[] { "GRP-G1" }, owner = "operations-warden",
            implementationTasks = drafts,
            openDecisions = new[]
            {
                new { id = "restore-check", title = "Choose a restore check", status = "open" },
                new { id = "restore-assumption", title = "Use an isolated host", status = "assumed" },
            },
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
    public async Task Mention_search_finds_titles_and_keys_and_keeps_promoted_planned_cards_single()
    {
        await using var factory = Factory();
        using var client = await OwnerClient(factory);

        var byKey = await Get(client, "mentions=true&q=grp-w1");
        Assert.Null(byKey.Focus);
        Assert.Empty(byKey.Edges);
        Assert.Equal(Plan, Assert.Single(byKey.Nodes).Id);

        var byTitle = await Get(client, "mentions=true&q=restore%20takes");
        Assert.Equal(Goal, Assert.Single(byTitle.Nodes).Id);
        var promoted = Assert.Single((await Get(client, "mentions=true&q=drill-00")).Nodes);
        Assert.Equal(Card, promoted.Id);
        Assert.Equal("DRILL-00", promoted.PlannedKey);
        Assert.Empty((await Get(client, "mentions=true&q=standalone")).Nodes);

        var detail = await Get(client, $"focus={Plan}&depth=1&lineage=true&budget=2");
        var plan = Assert.Single(detail.Nodes, node => node.Id == Plan);
        Assert.Equal(16, plan.PlannedCards);
        Assert.Equal(16, plan.TotalCards);
        Assert.Equal(1, plan.CompletedCards);
        Assert.Equal(1, plan.OpenDecisions);
        Assert.Equal(1, plan.AssumedDecisions);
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

    [Fact]
    public async Task Page_neighbourhood_returns_ranked_lineage_and_recorded_relations()
    {
        Write("docs/goals/GRP-G1.json", new
        {
            schemaVersion = 1, key = "GRP-G1", type = "outcome", state = "active", title = "Restore takes an hour",
            owner = "reliability-engineer", heldAs = "GRP-G2",
        });
        Write("docs/workbenches/nordstern/workbench.json", new
        {
            schemaVersion = 1, id = "nordstern", key = "GRP-W2", title = "North Star", summary = "Project direction",
            entrypoint = "index.html", status = "documented", kind = "guide", updatedAt = "2026-12-01T00:00:00Z",
        });
        File.WriteAllText(Path.Combine(_root, "docs/workbenches/nordstern/index.html"), "<h1>North Star</h1>");
        Write("docs/workbenches/restore/workbench.json", new
        {
            schemaVersion = 1, id = "restore", key = "GRP-W1", title = "Practice recovery", summary = "Restore checks",
            entrypoint = "index.html", status = "active", kind = "plan", updatedAt = "2026-12-01T00:00:00Z",
            goals = new[] { "GRP-G1", "GRP-G2", "GRP-G99" }, owner = "operations-warden",
            contributors = new[] { "reliability-engineer" },
            openDecisions = new[] { new { id = "restore-check", title = "Verify restored files", status = "assumed",
                assumedOption = "checksum", goalCriteria = new[] { "GRP-G2" } } },
            implementationTasks = new[] { new { title = "First drill", decisionId = "restore-check", id = "first" },
                new { title = "Second drill", decisionId = "restore-check", id = "second" } },
        });
        Write(".orchestrator/jobs/6-completed/first/task.json", new
        {
            id = "first", key = "GRP-1", title = "Run the first drill", state = TaskStates.Completed, createdAt = Day,
            createdBy = TimelineActors.TeamMember("operations-warden", "test-occurrence"),
            dossier = new { path = Entry, implementationIndex = 0 },
            references = new { dependsOn = new[] { "GRP-2" } },
        });
        await using var factory = Factory();
        using var client = await OwnerClient(factory);
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        factory.Services.GetRequiredService<TeamMemberReportStore>().SaveCompleted(project.WorkspaceId,
            new TeamMemberReportRecordV1("report-1", "operations-warden", "operations-warden", "run-1", "weekly",
                "published", "", Day, [], [], [], 0, 0)
            { InstanceId = "operations-warden", GoalReports = [new(project.Id, "GRP-G2", "healthy", "steady")] });

        var card = await Get(client, $"focus={Card}&depth=1&lineage=true&relations=depends%20on");
        Assert.Equal(new[] { "document:nordstern", "goal:GRP-G2", Plan, Decision, Card }, card.Lineage!.Select(step => step.Node.Id));
        Assert.Equal(Goal, Assert.Single(card.Lineage!.Single(step => step.Node.Id == Plan).Alternatives).Id);
        Assert.Equal(new GraphEdge(Card, "card:GRP-2", "depends on"), Assert.Single(card.Edges));
        Assert.DoesNotContain(card.Nodes, node => node.Id == Plan);

        var plan = await Get(client, $"focus={Plan}&depth=1&lineage=true");
        Assert.Contains(new GraphEdge("report:report-1", Plan, "measures its goals"), plan.Edges);
        Assert.Equal(2, plan.Nodes[0].TotalCards);
        Assert.Equal(1, plan.Nodes[0].CompletedCards);
        Assert.All(plan.Nodes.Where(node => node.Type == "card"), node => Assert.Equal("Verify restored files", node.PlanGroup));
        var promoted = await Get(client, "focus=planned:restore:0&depth=1&lineage=true");
        Assert.Equal(Card, promoted.Focus);
        var planned = await Get(client, "focus=planned:restore:1&depth=1&lineage=true");
        Assert.Equal(Decision, planned.Lineage![^2].Node.Id);

        var goal = await Get(client, "focus=goal:GRP-G2&depth=1&lineage=true");
        Assert.Contains(new GraphEdge(Decision, "goal:GRP-G2", "uses as criterion"), goal.Edges);
        Assert.Contains(new GraphEdge("report:report-1", "goal:GRP-G2", "measures"), goal.Edges);
        var teamMember = await Get(client, "focus=team-member:operations-warden&depth=1&lineage=true");
        var bookmarked = await Get(client, $"focus={TimelineActors.TeamMemberPrefix}operations-warden&depth=1&lineage=true");
        Assert.Equal(teamMember.Focus, bookmarked.Focus);
        Assert.Contains(teamMember.Edges, edge => edge is { To: Decision, Label: "awaits confirmation" });
        Assert.Contains(teamMember.Edges, edge => edge is { To: Card, Label: "opened" });
        Assert.Contains(teamMember.Edges, edge => edge is { To: "report:report-1", Label: "published last" });
        var unlinked = await Get(client, "focus=card:GRP-2&depth=1&lineage=true");
        Assert.Equal("card:GRP-2", Assert.Single(unlinked.Lineage!).Node.Id);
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
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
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
            builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(Day.AddDays(1)))));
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
                ["InstallationTeamMembers:ModelCallLedgerUrl"] = useLedger ? "http://ledger.invalid" : null,
                ["WatchPaths:0:Name"] = "Graph Project",
                ["WatchPaths:0:RootPath"] = _root,
                ["WatchPaths:0:Path"] = Jobs,
            }));
        });
        _ = factory.Server;
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(Jobs, "Graph Project", DefaultWorkspace.Id);
        var source = factory.Services.GetRequiredService<ProjectDocsService>().ReadGraphDocuments("Graph Project");
        Assert.NotNull(source);
        Assert.Contains(source.Value.Documents, doc => doc.Id == "restore");
        Assert.All(source.Value.Documents, doc => Assert.True(doc.Valid, doc.Error));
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
