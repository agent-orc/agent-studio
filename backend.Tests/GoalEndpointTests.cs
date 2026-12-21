using System.Net;
using System.Net.Http.Headers;
using AgentStudio.Goals;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Security;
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
        Assert.Equal(8, writes.Count);
        Assert.All(writes, route =>
        {
            Assert.Equal(StudioRoles.Operator, route.Metadata.GetMetadata<StudioRoleRequirement>()?.MinimumRole);
            Assert.Equal(IamPermissions.ProjectCardsWrite,
                RoutePermissionCatalog.Resolve(route, RoutePermissionCatalog.Methods(route)[0])?.Permission);
        });
    }

    [Fact]
    // clock-independent: calendar dates are stored and moved, with no assertion on today or display state.
    public async Task Milestone_routes_record_history_and_refuse_invalid_changes()
    {
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        using var created = await client.PostAsJsonAsync("/api/projects/Project/goals", new
        {
            type = "outcome", title = "Restore", owner = "product-manager",
        });
        created.EnsureSuccessStatusCode();
        var goal = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal");
        var key = goal.GetProperty("key").GetString()!;
        var route = $"/api/projects/Project/goals/{key}/milestones";
        var firstRevision = goal.GetProperty("revision").GetString();
        using var anonymous = factory.CreateClient();
        using var forbidden = await anonymous.PostAsJsonAsync(route, new { title = "No", due = "2027-01-01", criteria = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.Unauthorized, forbidden.StatusCode);

        async Task Write(string suffix, object fields, bool edit = false)
        {
            var body = JsonSerializer.SerializeToNode(fields)!.AsObject();
            body["expectedRevision"] = goal.GetProperty("revision").GetString();
            var length = goal.GetProperty("history").GetArrayLength();
            using var response = edit
                ? await client.PutAsJsonAsync(route + suffix, body)
                : await client.PostAsJsonAsync(route + suffix, body);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var updated = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("goal");
            Assert.NotEqual(goal.GetProperty("revision").GetString(), updated.GetProperty("revision").GetString());
            Assert.Equal(length + 1, updated.GetProperty("history").GetArrayLength());
            Assert.Equal("milestone", updated.GetProperty("history")[length].GetProperty("field").GetString());
            goal = updated;
        }

        await Write("", new { title = "Review", due = "2027-01-01", criteria = new[] { "Proof" } });
        var service = factory.Services.GetRequiredService<AgentStudio.Goals.GoalService>();
        Assert.True(service.HoldsMilestone("Project", key, "M1"));
        Assert.False(service.HoldsMilestone("Project", key, "M9"));
        using var stale = await client.PostAsJsonAsync(route + "/M1/reach", new { expectedRevision = firstRevision });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("stale-revision", (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        using var open = await client.PostAsJsonAsync(route + "/M1/reach", new { });
        Assert.Equal(HttpStatusCode.Conflict, open.StatusCode);
        Assert.Equal("criteria-open", (await open.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        await Write("/M1", new { title = "Review complete" }, edit: true);
        await Write("/M1/criteria/C1", new { done = true, evidenceRef = "review:1" });
        await Write("/M1/move", new { toDue = "2027-01-02", reason = "More time" });
        await Write("/M1/reach", new { });
        await Write("", new { title = "Second", due = "2027-01-03", criteria = Array.Empty<string>() });
        await Write("/M2/miss", new { reason = "Missed target" });
        foreach (var id in new[] { "M1", "M2" })
        {
            using var terminal = await client.PostAsJsonAsync(route + $"/{id}/move", new { toDue = "2027-01-04", reason = "Late" });
            Assert.Equal(HttpStatusCode.Conflict, terminal.StatusCode);
            Assert.Equal("invalid-transition", (await terminal.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        }
    }

    [Fact]
    public async Task Milestone_routes_admit_project_operator_tokens_and_refuse_other_tokens()
    {
        using var factory = Factory(networked: true);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("goal.owner", "fixture password for goals!", null));
        var goals = factory.Services.GetRequiredService<GoalService>();
        var created = goals.Create("Project", new CreateGoalRequest
        {
            Type = "outcome", Title = "Restore", Owner = "product-manager",
        }, owner.User);
        Assert.True(created.Success, created.Error);
        var goal = created.Goal!;
        var route = $"/api/projects/Project/goals/{goal.Key}/milestones";
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"), HandleCookies = false,
        });
        var body = new { title = "Review", due = "2027-01-01", criteria = Array.Empty<string>(), expectedRevision = goal.Revision };

        async Task WriteAs(string role, string project, HttpStatusCode expected)
        {
            var token = security.CreateApiToken(new CreateApiTokenRequest("milestone " + project, role, [project]), owner.User.Id);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Secret);
            using var response = await client.PostAsJsonAsync(route, body);
            Assert.True(response.StatusCode == expected, await response.Content.ReadAsStringAsync());
        }

        await WriteAs(StudioRoles.Viewer, "Project", HttpStatusCode.Forbidden);
        await WriteAs(StudioRoles.Operator, "other", HttpStatusCode.Forbidden);
        await WriteAs(StudioRoles.Operator, "Project", HttpStatusCode.OK);
        var updated = goals.Get("Project", goal.Key)!;
        Assert.Single(updated.Milestones);
        Assert.Equal(goal.History.Length + 1, updated.History.Length);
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

    private WebApplicationFactory<Program> Factory(bool networked = false)
    {
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = networked ? SecurityProfiles.Networked : SecurityProfiles.Local,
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
