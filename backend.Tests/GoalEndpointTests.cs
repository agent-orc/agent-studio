using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.DecisionRecords;
using AgentStudio.Operator;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The goal routes through the real host (AGT-4768): services resolve, a goal
/// is created, listed, read and moved over HTTP, refusals map to their status
/// codes, and the governance route keeps its Owner requirement.
/// </summary>
public sealed class GoalEndpointTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "goal-endpoints-" + Guid.NewGuid().ToString("N"));

    public GoalEndpointTests() => Directory.CreateDirectory(Path.Combine(_root, "docs"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task A_goal_is_created_listed_read_and_moved_over_http()
    {
        using var factory = Factory();
        using var client = await OwnerClient(factory);

        using var created = await client.PostAsJsonAsync("/api/projects/Project/goals", new
        {
            type = "guardrail", title = "The software is secure", owner = "security-officer",
            contributors = new[] { "quality-lead" }, checkWhat = "Open High findings", checkFrequency = "daily",
            threshold = "No open High finding older than 7 days", consequence = "Feature work pauses.", rank = 1, hardLimit = true,
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var goal = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal");
        var key = goal.GetProperty("key").GetString()!;
        Assert.Equal("proposed", goal.GetProperty("threshold").GetProperty("status").GetString());

        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var first = store.Create("goal-first", "Project", "First decision", [],
            new StudioDecisionPlaces { GoalKeys = [key] },
            StudioDecisionWriter.Step("choice", DateTime.UnixEpoch, "yes", null, "operator"));
        store.Create("unlinked", "Project", "Unlinked decision", [], new(),
            StudioDecisionWriter.Step("choice", DateTime.UnixEpoch, "yes", null, "operator"));
        store.Create("foreign", "Other", "Foreign decision", [], new StudioDecisionPlaces { GoalKeys = [key] },
            StudioDecisionWriter.Step("choice", DateTime.UnixEpoch, "yes", null, "operator"));
        using var rejected = await client.PostAsJsonAsync("/api/operator/log",
            new OperatorLogRequest("Project", "decided", "Invalid goal", [], [], ["invalid"]));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using var recorded = await client.PostAsJsonAsync("/api/operator/log",
            new OperatorLogRequest("Project", "decided", "Second decision", [], [], [key]));
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
        var second = (await recorded.Content.ReadFromJsonAsync<OperatorLogEntry>())!.DecisionId;
        Assert.Equal([key], store.Read(second!)!.Places.GoalKeys);
        var decisions = await client.GetFromJsonAsync<AgentStudio.Goals.GoalDecisionResponse[]>(
            $"/api/projects/Project/goals/{key}/decisions");
        Assert.Equal([second, first], decisions!.Select(row => row.Id));
        Assert.Equal("recorded", decisions![0].Choice);
        Assert.Equal("operator", decisions[0].DecidedByKind);

        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        var cardId = mutations.CreateJob(new CreateTaskRequest
        {
            Id = "goal-decision", Title = "Choose the goal action",
            WatchPath = Path.Combine(_root, ".orchestrator", "jobs"),
            Kind = TaskKinds.Decision,
            Decision = new DecisionContent
            {
                Question = "Choose the goal action",
                Options = [new DecisionOption { Id = "a", Label = "Proceed" },
                    new DecisionOption { Id = "b", Label = "Wait" }],
                Decider = DecisionDeciders.Operator,
            },
        })!;
        Assert.NotNull(cardId);
        var cards = factory.Services.GetRequiredService<DecisionCardService>();
        var invalid = await cards.DecideAsync(cardId, Path.Combine(_root, ".orchestrator", "jobs"),
            new DecideCardRequest { OptionId = "a", Rationale = "Proceed", GoalKeys = ["invalid"] }, "operator");
        Assert.Equal(DecisionCardStatus.InvalidRequest, invalid.Status);
        var outcome = await cards.DecideAsync(cardId, Path.Combine(_root, ".orchestrator", "jobs"),
            new DecideCardRequest { OptionId = "a", Rationale = "Proceed", GoalKeys = [key] }, "human:owner", actorRole: "owner");
        Assert.Equal(DecisionCardStatus.Success, outcome.Status);
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(cardId, Path.Combine(_root, ".orchestrator", "jobs"))!;
        var cardRecord = store.Read(card.Decision!.DecisionId!)!;
        Assert.Equal([key], cardRecord.Places.GoalKeys);
        Assert.Equal("owner", cardRecord.Deciders.Last().Kind);

        using var listed = await client.GetAsync("/api/projects/Project/goals");
        Assert.True(listed.IsSuccessStatusCode, await listed.Content.ReadAsStringAsync());
        var list = await listed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(key, Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("key").GetString());
        Assert.Equal("docs/goals", list.GetProperty("folder").GetString());

        using var refused = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/move", new { to = "breached", reason = "Too early." });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("invalid-transition", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        using var noReason = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/move", new { to = "healthy" });
        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        using var moved = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/move", new
            { to = "healthy", reason = "First check is green.", expectedRevision = goal.GetProperty("revision").GetString() });
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);

        var read = await client.GetFromJsonAsync<JsonElement>($"/api/projects/Project/goals/{key}");
        Assert.Equal("healthy", read.GetProperty("state").GetString());
        Assert.Equal("First check is green.", read.GetProperty("lastStateChange").GetProperty("reason").GetString());
        foreach (var missing in new[] { "/api/projects/Project/goals/AGT-G404", "/api/projects/unknown-project/goals" })
        {
            using var notFound = await client.GetAsync(missing);
            Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
            Assert.Equal("not-found", (await notFound.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        }
    }

    [Fact]
    public async Task Goal_move_distinguishes_unknown_destination_from_disallowed_known_state()
    {
        using var factory = Factory();
        using var client = await OwnerClient(factory);

        using var created = await client.PostAsJsonAsync("/api/projects/Project/goals", new
        {
            type = "outcome", title = "Goals are visible in the Studio", owner = "product-manager",
            contributors = new[] { "design-lead" }, measure = "Goals page shows every goal",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var goal = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal");
        var key = goal.GetProperty("key").GetString()!;
        Assert.Equal("proposed", goal.GetProperty("state").GetString());

        using var unknown = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/move",
            new { to = "healthy", reason = "Check destination state." });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("validation", (await unknown.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());

        using var disallowed = await client.PostAsJsonAsync($"/api/projects/Project/goals/{key}/move",
            new { to = "closed", reason = "Check destination state." });
        Assert.Equal(HttpStatusCode.Conflict, disallowed.StatusCode);
        Assert.Equal("invalid-transition", (await disallowed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
    }

    [Fact]
    public void Goal_setting_and_draft_review_are_owner_only_and_operational_writes_keep_operator_permissions()
    {
        using var factory = Factory();
        var routes = factory.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Where(route => route.RoutePattern.RawText?.Contains("/goals", StringComparison.Ordinal) == true)
            .ToList();

        Assert.Equal(IamPermissions.ProjectRead, Assert.Single(routes, route =>
            route.RoutePattern.RawText == "/api/projects/{projectName}/goals/{key}/decisions")
            .Metadata.GetMetadata<RequiredPermissionMetadata>()?.Permission);
        var ownerRoutes = routes.Where(route => route.Metadata.GetMetadata<StudioRoleRequirement>()?.MinimumRole == StudioRoles.Owner)
            .Select(route => route.RoutePattern.RawText).ToArray();
        Assert.Equal(5, ownerRoutes.Length);
        Assert.Contains("/api/projects/{projectName}/goals/{key}/draft-decision", ownerRoutes);
        Assert.Contains("/api/projects/{projectName}/goals/{key}/governance", ownerRoutes);
        Assert.Contains("/api/projects/{projectName}/goals/{key}/continue-as-guardrail", ownerRoutes);
        Assert.Contains("/api/projects/{projectName}/goals/{key}", ownerRoutes);
        Assert.Contains("/api/projects/{projectName}/goals", ownerRoutes);
        var writes = routes.Where(route => !ownerRoutes.Contains(route.RoutePattern.RawText)
            && !RoutePermissionCatalog.Methods(route).Contains("GET")).ToList();
        Assert.Equal(2, writes.Count);
        Assert.All(writes, route =>
        {
            Assert.Equal(StudioRoles.Operator, route.Metadata.GetMetadata<StudioRoleRequirement>()?.MinimumRole);
            Assert.Equal(IamPermissions.ProjectCardsWrite,
                RoutePermissionCatalog.Resolve(route, RoutePermissionCatalog.Methods(route)[0])?.Permission);
        });
    }

    private static async Task<HttpClient> OwnerClient(WebApplicationFactory<Program> factory)
    {
        var password = string.Join(' ', "goal", "owner", "battery", "staple!");
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        (await client.PostAsJsonAsync("/api/auth/bootstrap", new { username = "local.owner", password, displayName = "Local Owner" }))
            .EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/auth/login", new { username = "local.owner", password })).EnsureSuccessStatusCode();
        return client;
    }

    private WebApplicationFactory<Program> Factory()
    {
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = SecurityProfiles.Local,
                ["AllowedHosts"] = "*",
                ["WatchPaths:0:Name"] = "Project",
                ["WatchPaths:0:RootPath"] = _root,
                ["WatchPaths:0:Path"] = Path.Combine(_root, ".orchestrator", "jobs"),
            }));
        });
        _ = factory.Server;
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Path.Combine(_root, ".orchestrator", "jobs"), "Project", DefaultWorkspace.Id);
        return factory;
    }
}
