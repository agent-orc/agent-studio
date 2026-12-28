using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5539: the texts for a message about a version, and the finished message in the activity feed.</summary>
public sealed partial class StudioVersionStartEndpointTests
{
    private const string SummaryRoute = "/api/projects/demo/deploy/version-summary";

    [Fact]
    public async Task A_message_is_in_the_feed_of_the_Studio_project_once_also_after_a_restart()
    {
        var message = new
        {
            id = $"{Next}-waits-for-owner", @event = "waits-for-owner", atUtc = _clock.GetUtcNow(),
            text = "A new version waits for you.\nIt changes how Studio stores cards.\nTo do: Open it.",
        };
        // Both hosts read the same access state, so the people of the first one are enough.
        string token;
        await using (var host = Factory())
        {
            var people = new People(host);
            token = people.ApiToken(StudioRoles.Operator);
            using var deploy = people.Bearer(token);
            await Ok(deploy.PostAsJsonAsync(Route + "/messages", message));
            await Ok(deploy.PostAsJsonAsync(Route + "/messages", message));
        }
        await using var restarted = Factory();
        using var again = new People(restarted).Bearer(token);
        await Ok(again.PostAsJsonAsync(Route + "/messages", message));

        var feed = await again.GetFromJsonAsync<JsonElement>("/api/runner/orchestrator-feed");
        var row = Assert.Single(feed.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("topic").GetString() == OrchestratorLogTopics.StudioVersion);
        Assert.Equal(("demo", "alert", "A new version waits for you."), (row.GetProperty("project").GetString(),
            row.GetProperty("kind").GetString(), row.GetProperty("summary").GetString()));
        Assert.Equal("It changes how Studio stores cards.\nTo do: Open it.", row.GetProperty("reasoning").GetString());
    }

    [Fact]
    public async Task A_message_that_cannot_be_stored_is_not_accepted_and_is_stored_by_the_next_try()
    {
        // A file in the place of the journal folder blocks every write, also for root.
        var folder = Path.Combine(_root, "projects", "demo", Path.GetDirectoryName(OrchestratorLog.LegacyRelativePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        await File.WriteAllTextAsync(folder, "");
        await using var host = Factory();
        var people = new People(host);
        using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));
        var message = new { id = "one-live", @event = "live", text = "Text", atUtc = _clock.GetUtcNow() };
        using (var refused = await deploy.PostAsJsonAsync(Route + "/messages", message))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Equal("message-not-stored",
                (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }
        File.Delete(folder);
        await Ok(deploy.PostAsJsonAsync(Route + "/messages", message));
        var feed = await deploy.GetFromJsonAsync<JsonElement>("/api/runner/orchestrator-feed");
        Assert.Single(feed.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("topic").GetString() == OrchestratorLogTopics.StudioVersion);
    }

    [Fact]
    public async Task Only_the_deploy_service_reads_the_texts_and_sends_messages()
    {
        await using var host = Factory();
        var people = new People(host);
        using var owner = people.Owner();
        using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));
        using var viewer = people.Bearer(people.ApiToken(StudioRoles.Viewer));
        object Message(string kind = "live", string text = "Text") => new { id = "one", @event = kind, text, atUtc = _clock.GetUtcNow() };
        foreach (var client in new[] { owner, viewer })
        {
            await Forbidden(client.PostAsJsonAsync(Route + "/messages", Message()));
            await Forbidden(client.PostAsJsonAsync(Route + "/message-content", new { commit = Next, liveCommit = Live }));
        }
        await Forbidden(viewer.PostAsJsonAsync(SummaryRoute, new { commit = Next, text = "Text" }));
        foreach (var invalid in new[] { Message("other"), Message(text: " "), new { id = "one", @event = "live", text = "Text" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await deploy.PostAsJsonAsync(Route + "/messages", invalid)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await deploy.PostAsJsonAsync(Route + "/message-content", new { commit = "abc", liveCommit = Live })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await owner.PostAsJsonAsync(SummaryRoute, new { commit = Next, text = new string('x', 501) })).StatusCode);
    }

    /// <summary>The answers that docs/operations/studio-versions.md names for the message routes.</summary>
    [Fact]
    public async Task The_message_routes_answer_as_documented()
    {
        await using var host = Factory();
        var people = new People(host);
        using var owner = people.Owner();
        using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));
        async Task<string> Answer(HttpClient client, string path, object body, HttpStatusCode status = HttpStatusCode.OK)
        {
            using var response = await client.PostAsJsonAsync(path, body);
            Assert.Equal(status, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }
        static string Error(string body) => JsonDocument.Parse(body).RootElement.GetProperty("error").GetString()!;

        var message = new { id = "one-live", @event = "live", text = " First. ", atUtc = _clock.GetUtcNow() };
        Assert.Equal("""{"id":"one-live"}""", await Answer(deploy, Route + "/messages", message));
        Assert.Equal("""{"id":"one-live"}""", await Answer(deploy, Route + "/messages", message with { text = "Other." }));
        var feed = await deploy.GetFromJsonAsync<JsonElement>("/api/runner/orchestrator-feed");
        Assert.Equal("First.", Assert.Single(feed.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("topic").GetString() == OrchestratorLogTopics.StudioVersion).GetProperty("summary").GetString());
        Assert.Equal("deploy-service-required", Error(await Answer(owner, Route + "/messages", message, HttpStatusCode.Forbidden)));

        Assert.Equal($$"""{"commit":"{{Next}}","text":"Tabs."}""",
            await Answer(owner, SummaryRoute, new { commit = Next.ToUpperInvariant(), text = " Tabs. " }));
        Assert.Equal("""{"timeZone":"UTC","summary":"Tabs.","cards":null,"backup":null}""",
            await Answer(deploy, Route + "/message-content", new { commit = Next, liveCommit = Live }));
        Assert.Equal("This project is not the source of Studio.", Error(await Answer(owner,
            SummaryRoute.Replace("demo", "other"), new { commit = Next, text = "Tabs." }, HttpStatusCode.NotFound)));
    }

    [Fact]
    public async Task A_summary_is_added_to_a_state_file_from_before_the_messages_and_keeps_its_hold()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
        await File.WriteAllTextAsync(StatePath, """{"hold":{"on":true,"by":"human:owner","reason":"holiday"},"versionsPerDay":2}""");
        await using var host = Factory();
        var people = new People(host);
        using var owner = people.Owner();
        // Built at runtime, so that no source file holds a value that looks like a credential.
        var credential = "ghp_" + new string('a', 36);
        await Ok(owner.PostAsJsonAsync(SummaryRoute, new { commit = Next, text = $"Tabs {credential}" }));
        var state = host.Services.GetRequiredService<StudioVersionStore>().Read();
        Assert.Equal((true, "holiday", 2), (state.Hold.On, state.Hold.Reason, state.VersionsPerDay));
        Assert.StartsWith("Tabs ", Assert.Single(state.Summaries).Text);
        Assert.DoesNotContain(credential, await File.ReadAllTextAsync(StatePath));
    }

    [Fact]
    public async Task A_team_member_without_a_live_grant_may_not_write_a_summary()
    {
        await using var host = Factory();
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        bool May(ServiceAccountPrincipal? principal)
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] = principal;
            return DeployRecordEndpoints.MayRecord(context, security);
        }
        Assert.False(May(new("account", "Release manager", "token", ServiceAccountOrigins.TeamMember,
            TeamMemberWorkspaceId: "workspace", TeamMemberId: "release-manager")));
        // The route permission decides about everyone else.
        Assert.True(May(new("account", "studio-deploy", "token")));
        Assert.True(May(null));
    }

    [Fact]
    public async Task A_refused_message_or_summary_stores_nothing()
    {
        await using var host = Factory();
        var people = new People(host);
        using var owner = people.Owner();
        using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));
        object Message(string id, string text) => new { id, @event = "live", text, atUtc = _clock.GetUtcNow() };
        foreach (var invalid in new[] { Message("", "Text"), Message(new('x', 201), "Text"), Message("one", new('x', 4_001)) })
            Assert.Equal(HttpStatusCode.BadRequest, (await deploy.PostAsJsonAsync(Route + "/messages", invalid)).StatusCode);
        foreach (var invalid in new object[] { new { commit = "abc", text = "Text" }, new { commit = Next, text = " " }, new { commit = Next } })
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(SummaryRoute, invalid)).StatusCode);
        Assert.False(File.Exists(StatePath));
        var feed = await deploy.GetFromJsonAsync<JsonElement>("/api/runner/orchestrator-feed");
        Assert.DoesNotContain(feed.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("topic").GetString() == OrchestratorLogTopics.StudioVersion);
        await Ok(deploy.PostAsJsonAsync(Route + "/messages", Message(new('x', 200), new('x', 4_000))));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task The_texts_come_from_the_cards_of_the_version_and_the_summary_of_its_commit()
    {
        using var repository = new CheckoutFileFixture("studio-version-message");
        string Commit(string message)
        {
            CheckoutFileFixture.Git(repository.Root, "commit", "--allow-empty", "-qm", message);
            return CheckoutFileFixture.Git(repository.Root, "rev-parse", "HEAD").Trim();
        }
        var live = Commit("Integrate DEMO-1: live");
        Commit("Integrate DEMO-2: with a text");
        Commit("Integrate DEMO-3: without a text");
        var next = Commit("Integrate DEMO-4: repair");
        WriteMessageCard("DEMO-1", "feature", "Already live.");
        WriteMessageCard("DEMO-2", "feature", "Project settings have tabs.");
        WriteMessageCard("DEMO-3", "feature", null);
        WriteMessageCard("DEMO-4", "bug", "A repair.");
        await using var host = Factory(repository.Root);
        var people = new People(host);
        using var owner = people.Owner();
        using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));
        async Task<StudioVersionMessageContentResponse> Content(string commit)
        {
            using var response = await deploy.PostAsJsonAsync(Route + "/message-content", new { commit, liveCommit = live });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<StudioVersionMessageContentResponse>())!;
        }

        var content = await Content(next);
        Assert.Equal([new("DEMO-2", "Project settings have tabs.", false), new("DEMO-3", null, false), new("DEMO-4", "A repair.", true)],
            content.Cards!);
        Assert.Equal(("UTC", null, null), (content.TimeZone, content.Summary, content.Backup));

        await Ok(owner.PostAsJsonAsync(SummaryRoute, new { commit = next, text = "First text" }));
        await Ok(owner.PostAsJsonAsync(SummaryRoute, new { commit = next, text = " Tabs for the settings. " }));
        Assert.Equal("Tabs for the settings.", (await Content(next)).Summary);
        var other = await Content(new('c', 40));
        Assert.Equal((null, null), (other.Summary, other.Cards));
        // The question of the deploy service and the page of the Owner do not change by reading the texts.
        Assert.Null((await View(owner, Route)).Next);
    }

    [Fact]
    public async Task The_health_route_announces_a_switch_while_admission_is_closed()
    {
        await using var host = Factory();
        var people = new People(host);
        using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));
        using var watcher = people.Client();
        async Task<bool> Announced()
        {
            using var health = await watcher.GetAsync("/healthz");
            health.EnsureSuccessStatusCode();
            return health.Headers.Contains(HostRecoveryRoutes.PlannedSwitchHeader);
        }

        const string window = "/api/operator/deploy/integration-switch-window";
        Assert.False(await Announced());
        await Ok(deploy.PostAsJsonAsync(window, new { untilUtc = _clock.GetUtcNow().AddMinutes(15) }));
        Assert.True(await Announced());
        await Ok(deploy.PostAsJsonAsync(window, new { open = true }));
        Assert.False(await Announced());
    }

    private void WriteMessageCard(string key, string type, string? text)
    {
        var folder = Path.Combine(_root, "projects", "demo", TaskStates.Completed, key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = key, state = TaskStates.Completed, order = 1, agent = "codex", kind = "task", taskType = type,
            shortVersion = text,
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Fixture card.");
    }
}
