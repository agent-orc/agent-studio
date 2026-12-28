using System.Net;
using System.Text.Json.Nodes;
using AgentStudio.Operator;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5587: <c>GET /api/operator/cards/{key}/brief</c> over the real host and task folders.</summary>
public sealed partial class OperatorNowEndpointTests
{
    private static string Brief(string key) => $"/api/operator/cards/{key}/brief";

    [Fact]
    public async Task A_finished_card_shows_its_steps_result_and_pictures_and_stays_far_below_the_card_detail()
    {
        var folder = WriteCard("ALPHA-1", TaskStates.Completed, At.AddHours(-1), "The list opens **faster**",
            "The list took four seconds. ALPHA-2 and ALPHA-W1 describe why.");
        WriteCard("ALPHA-2", TaskStates.Completed, At.AddHours(-9), "Measure the list");
        File.WriteAllText(Path.Combine(folder, "prompt.md"), string.Concat(Enumerable.Repeat("A long line of the prompt.\n", 2500)));
        LaneChange(folder, At.AddHours(-4), TaskStates.Progress);
        LaneChange(folder, At.AddHours(-3), TaskStates.AutoReview);
        LaneChange(folder, At.AddHours(-1), TaskStates.Completed);
        File.WriteAllText(Path.Combine(folder, "status.md"),
            "# Report\n\n- Result: success\n\n## Overview\n\n- Problem: It was slow.\n- Solution: The list now opens in **half a second**. ALPHA-2 measured it.\n");
        var results = Directory.CreateDirectory(Path.Combine(folder, "results")).FullName;
        for (var index = 0; index < OperatorCardBriefProjection.MaxPictures + 2; index++)
            File.WriteAllBytes(Path.Combine(results, $"screen {index}.png"), [1]);
        File.WriteAllText(Path.Combine(results, "notes.txt"), "text");

        using var factory = Build();
        var projects = factory.Services.GetRequiredService<ProjectRegistry>();
        projects.SetShortCode(projects.FindByIdOrDisplayName("Alpha project")!.Id, "ALPHA");
        using var http = Client(factory);
        using var response = await http.GetAsync(Brief("alpha-1"));
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var card = await Body(response);
        Assert.Equal(("ALPHA-1", "Alpha project", "The list opens faster", "finished", false), ((string)card["key"]!,
            (string)card["project"]!, (string)card["title"]!, (string)card["state"]!, (bool)card["running"]!));
        Assert.Equal(["coding", "review", "finished"], card["steps"]!.AsArray().Select(step => (string)step!["step"]!));
        Assert.Equal(At.AddHours(-3), (DateTime)card["steps"]![0]!["endedAt"]!);
        // Other cards appear with their title, never with their key.
        Assert.Contains("Measure the list", (string)card["summary"]!);
        Assert.Contains("a document", (string)card["summary"]!);
        Assert.DoesNotContain("ALPHA-", (string)card["summary"]! + (string)card["result"]!);
        Assert.StartsWith("The list now opens in half a second.", (string)card["result"]!);
        Assert.Equal((OperatorCardBriefProjection.MaxPictures + 2, OperatorCardBriefProjection.MaxPictures),
            ((int)card["pictureCount"]!, card["pictures"]!.AsArray().Count));
        Assert.Null(card["version"]);
        Assert.Empty(card["unavailable"]!.AsArray());
        using var picture = await http.GetAsync((string)card["pictures"]![0]!);
        Assert.Equal((HttpStatusCode.OK, "image/png"), (picture.StatusCode, picture.Content.Headers.ContentType?.MediaType));

        // Why the route exists: the detail of the same card carries the prompt and more.
        var bytes = (await http.GetByteArrayAsync(Brief("ALPHA-1"))).Length;
        var detail = (await http.GetByteArrayAsync("/api/tasks/ALPHA-1")).Length;
        Assert.True(bytes < 8 * 1024, $"{bytes} bytes");
        Assert.True(detail > 40 * 1024, $"{detail} bytes");
    }

    [Fact]
    public async Task A_waiting_card_names_what_it_waits_for_and_a_report_that_is_missing_stays_empty()
    {
        WriteCard("ALPHA-1", TaskStates.Ready, At.AddHours(-1));
        Extend("ALPHA-1", TaskStates.Ready, task => task["references"] = new JsonObject
            { ["dependsOn"] = new JsonArray("ALPHA-2", "ALPHA-3",
                new JsonObject { ["key"] = "ALPHA-5", ["releaseGate"] = true }, "ALPHA-9") });
        WriteCard("ALPHA-2", TaskStates.Progress, At.AddMinutes(-5), "Build the base");
        WriteCard("ALPHA-3", TaskStates.Completed, At.AddMinutes(-5));
        WriteCard("ALPHA-4", TaskStates.Escalated, At.AddMinutes(-5));
        WriteCard("ALPHA-5", TaskStates.Completed, At.AddMinutes(-5), "Finished but held");

        using var factory = Build();
        using var http = Client(factory);
        var card = await Body(await http.GetAsync(Brief("ALPHA-1")));
        Assert.Equal("in-line", (string?)card["state"]);
        Assert.Empty(card["steps"]!.AsArray());
        Assert.Equal([("ALPHA-2", "Build the base", "in-work"), ("ALPHA-5", "Finished but held", "waits-for-release"), (null, null, null)],
            card["waitsFor"]!.AsArray().Select(row => ((string?)row!["key"], (string?)row["title"], (string?)row["state"])));
        var running = await Body(await http.GetAsync(Brief("ALPHA-2")));
        Assert.True((bool)running["running"]!);
        Assert.Equal("coding", (string?)Assert.Single(running["steps"]!.AsArray())!["step"]);

        var stuck = await Body(await http.GetAsync(Brief("ALPHA-4")));
        Assert.Equal("stuck", (string?)stuck["state"]);
        Assert.Null(stuck["result"]);
        Assert.Empty(stuck["unavailable"]!.AsArray());
    }

    [Fact]
    public async Task A_part_that_cannot_be_read_is_named_and_the_rest_is_answered()
    {
        WriteCard("ALPHA-1", TaskStates.Completed, At.AddHours(-1), "Kept");
        foreach (var project in new[] { "alpha", "Alpha project" })
        {
            var folder = Path.Combine(_root, "deployments", "projects", ProjectEnvironmentService.SafeProjectName(project));
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "deployments.json"), "{ broken");
        }

        using var factory = Build();
        using var http = Client(factory);
        var card = await Body(await http.GetAsync(Brief("ALPHA-1")));
        Assert.Equal(["version"], card["unavailable"]!.AsArray().Select(part => (string)part!));
        // Not known to be live, so the page does not say it.
        Assert.Equal(("Kept", "finished"), ((string)card["title"]!, (string)card["state"]!));
        Assert.Null(card["version"]);
    }

    [Fact]
    public async Task An_unknown_card_is_not_found_and_another_project_is_forbidden()
    {
        WriteCard("ALPHA-1", TaskStates.Progress, At.AddMinutes(-5));
        using var factory = Build(networked: true);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("owner.account", "owner password phrase!", null));
        var invite = security.InviteUser(new InviteUserRequest("beta.viewer", "Beta", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject("beta"))]), owner.User.Id);
        var other = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, "viewer password phrase!"));

        using var signedOut = Client(factory);
        Assert.Equal(HttpStatusCode.Unauthorized, (await signedOut.GetAsync(Brief("ALPHA-1"))).StatusCode);
        using var mine = Client(factory, owner.SessionToken, owner.CsrfToken);
        Assert.Equal(HttpStatusCode.OK, (await mine.GetAsync(Brief("ALPHA-1"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mine.GetAsync(Brief("ALPHA-99"))).StatusCode);
        using var http = Client(factory, other.SessionToken, other.CsrfToken);
        using var refused = await http.GetAsync(Brief("ALPHA-1"));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Empty(await refused.Content.ReadAsStringAsync());
    }

    private void Extend(string key, string state, Action<JsonNode> change)
    {
        var path = Path.Combine(_root, "tasks", state, key, "task.json");
        var task = JsonNode.Parse(File.ReadAllText(path))!;
        change(task);
        File.WriteAllText(path, task.ToJsonString());
    }
}
