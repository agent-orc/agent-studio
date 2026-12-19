using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5057: the Design walks of a project for the Progress view. The list
/// reads the completed Design lead reports and the walk's card proposals of
/// the project's workspace, returns counts by rule, before and after captures
/// per finding and the proposals with their card key and current lane, and
/// serves the captures of listed walks only.
/// </summary>
public sealed class DesignWalkHistoryTests(DesignWalkHistoryTests.Host host) : IClassFixture<DesignWalkHistoryTests.Host>
{
    private const string Project = "walk-demo";
    private const string Previous = "design-walk-2026-12-04";
    private const string Current = "design-walk-2026-12-11";
    // clock-independent: the walk dates are fixed record data and are never compared with the current time.
    private static readonly DateTime Now = new(2026, 12, 11, 7, 0, 0, DateTimeKind.Utc);

    public sealed class Host() : BoardTestHost("atp-design-walks-http-", Project)
    {
        public string Artifacts => Path.Combine(Root, "design-walks");

        protected override IEnumerable<KeyValuePair<string, string?>> Settings() =>
            [new("DesignWalk:ArtifactRoot", Artifacts)];
    }

    [Fact]
    public void Build_lists_walks_newest_first_with_counts_captures_and_proposal_cards()
    {
        var reports = new[] { Report(Previous, Walk(Previous, null, ("overview", "light", "DR-13"))),
            Report(Current, Walk(Current, Walk(Previous, null, ("overview", "light", "DR-13")),
                ("overview", "light", "DR-13"), ("overview", "dark", "DR-20"), ("team", "light", "DR-13"))),
            Report("design-walk-local", Walk("local", null)) with { Id = "local" },
            Report("design-walk-2026-12-18", Walk("design-walk-2026-12-18", null)) with { State = "stub" } };
        var items = new[]
        {
            Proposal("ITEM-2", Current, "team", "rejected", null),
            Proposal("ITEM-1", Current, "overview", "accepted", "AGT-9001"),
            Proposal("ITEM-3", Previous, "overview", "open", null),
            Proposal("ITEM-4", Current, "settings", "accepted", "AGT-9404") with { Kind = TeamMemberItemKinds.Finding },
        };
        var card = new TaskInfo { TaskKey = "AGT-9001", Title = "Address Design walk findings in overview", State = TaskStates.Progress };

        var walks = DesignWalkListing.Walks(reports);
        Assert.Equal([Current, Previous], walks.Select(report => report.DesignWalk!.Id));
        var captures = new[] { Current, Previous }.SelectMany(id => new[] { "overview-light", "overview-dark", "team-light" }
                .Select(name => $"{id}/{name}.png"))
            .Where(path => path != $"{Previous}/overview-dark.png").ToHashSet();
        var facts = new DesignWalkFacts(new Dictionary<string, TaskInfo> { ["AGT-9001"] = card },
            new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                [Current] = new Dictionary<string, string> { ["DR-13"] = "Full-surface views fill the viewport." },
            }, captures);

        var list = DesignWalkListing.Build("Demo App", walks, items, facts);

        Assert.Equal([Current, Previous], list.Walks.Select(walk => walk.Id));
        var walk = list.Walks[0];
        Assert.Equal("2026-12-11", walk.Date);
        Assert.Equal("2026-W50", walk.Week);
        Assert.Equal(Previous, walk.PreviousWalkId);
        Assert.Equal(3, walk.FindingCount);
        Assert.Equal(2, walk.CountsByRule["DR-13"]);
        Assert.Equal([("DR-13", 2, (int?)1, "Full-surface views fill the viewport."), ("DR-20", 1, 1, null)],
            walk.Rules.Select(rule => (rule.RuleId, rule.Count, rule.Change, rule.Statement)));
        Assert.All(walk.Rules, rule => Assert.Equal("soft", rule.Kind));

        var light = walk.Findings[0];
        Assert.Equal($"{Previous}/overview-light.png", light.Before!.Path);
        Assert.Equal($"{Current}/overview-light.png", light.After!.Path);
        Assert.Equal($"/api/projects/Demo%20App/design-walks/{Current}/captures/overview-light.png", light.After.Url);
        Assert.Null(walk.Findings[1].Before);
        Assert.NotNull(walk.Findings[1].After);
        Assert.All(list.Walks[1].Findings, finding => Assert.Null(finding.Before));

        Assert.Equal(["ITEM-1", "ITEM-2"], walk.Proposals.Select(proposal => proposal.ItemId));
        var accepted = walk.Proposals[0];
        Assert.Equal(("accepted", "AGT-9001", TaskStates.Progress, card.Title),
            (accepted.State, accepted.CardKey, accepted.Lane, accepted.CardTitle));
        Assert.Equal(["DR-13"], accepted.RuleIds);
        Assert.Equal(("rejected", null, null), (walk.Proposals[1].State, walk.Proposals[1].CardKey, walk.Proposals[1].Lane));
    }

    [Theory]
    [InlineData(Current, "overview-light.png", "overview", "light")]
    [InlineData(Current, "focus-graph-dark.png", "focus-graph", "dark")]
    [InlineData(Current, "overview-sepia.png", null, null)]
    [InlineData(Current, "-light.png", null, null)]
    [InlineData(Current, "Overview-light.png", null, null)]
    [InlineData(Current, "../walk-id-light.png", null, null)]
    [InlineData(Current, "overview-light.jpg", null, null)]
    [InlineData(Current, "walk-id", null, null)]
    [InlineData("local", "overview-light.png", null, null)]
    [InlineData("design-walk-2026-12-11/..", "overview-light.png", null, null)]
    public void ParseCapture_accepts_only_view_theme_png_of_a_walk_id(string walkId, string file, string? view, string? theme)
    {
        var parsed = DesignWalkListing.ParseCapture(walkId, file);
        Assert.Equal(view is null ? null : (view, theme!), parsed);
    }

    [Fact]
    public async Task The_api_returns_the_walks_of_a_fixture_project_with_counts_and_card_keys_and_serves_their_captures()
    {
        var workspace = host.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName(Project)!.WorkspaceId;
        var reports = host.Services.GetRequiredService<TeamMemberReportStore>();
        var itemStore = host.Services.GetRequiredService<TeamMemberItemStore>();
        reports.SaveCompleted(workspace, Report(Current, Walk(Current, null,
            ("overview", "light", "DR-13"), ("overview", "dark", "DR-13"), ("team", "light", "DR-20"))));
        var draft = new TeamMemberItemDraftV1(TeamMemberItemKinds.Proposal, "Address Design walk findings in overview",
            "Review 2 findings in overview against DR-13.", Project,
            [new($"design-walk:{Current}/overview-light.png")], 5, 5, 0.7, $"{Current}:overview", DraftCard: true,
            DraftTitle: "Address Design walk findings in overview", DraftPrompt: "Fix overview.")
        {
            DesignWalk = new(Current, [$"{Current}/overview-light.png"], ["DR-13"]),
        };
        var item = itemStore.Upsert(workspace, DesignWalkCapture.Role, DesignWalkCapture.Role, "walk-occurrence", draft, 0, Now);
        itemStore.RecordDecision(workspace, item.Id, "accepted", "Fix it.", Now, promotedTaskKey: "WALK-1");
        var card = Path.Combine(host.WatchPath(Project), TaskStates.Ready, "walk-fix");
        Directory.CreateDirectory(card);
        File.WriteAllText(Path.Combine(card, "task.json"), JsonSerializer.Serialize(new
        {
            id = "walk-fix", key = "WALK-1", title = "Address Design walk findings in overview", state = TaskStates.Ready,
            order = 1, agent = "claude", cliType = "claude", ownerClientId = "local-default", noBranchExpected = true,
        }));
        var bundle = Path.Combine(host.Artifacts, Current);
        Directory.CreateDirectory(bundle);
        File.WriteAllBytes(Path.Combine(bundle, "overview-light.png"), [137, 80, 78, 71, 13, 10, 26, 10]);
        File.WriteAllText(Path.Combine(bundle, "walk-id"), Current);
        File.WriteAllText(Path.Combine(bundle, "rules.md"), """
            ```design-rules
            [{"id":"DR-13","kind":"soft","statement":"Full-surface views fill the viewport."}]
            ```
            """);

        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/projects/no-such-project/design-walks")).StatusCode);
        var list = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{Project}/design-walks");
        var walk = Assert.Single(list.GetProperty("walks").EnumerateArray());
        Assert.Equal(Current, walk.GetProperty("id").GetString());
        Assert.Equal("2026-W50", walk.GetProperty("week").GetString());
        Assert.Equal(3, walk.GetProperty("findingCount").GetInt32());
        Assert.Equal(2, walk.GetProperty("countsByRule").GetProperty("DR-13").GetInt32());
        Assert.Equal("Full-surface views fill the viewport.", walk.GetProperty("rules")[0].GetProperty("statement").GetString());
        var finding = walk.GetProperty("findings")[0];
        Assert.Equal(JsonValueKind.Null, finding.GetProperty("before").ValueKind);
        Assert.Equal(JsonValueKind.Null, walk.GetProperty("findings")[1].GetProperty("after").ValueKind);
        var proposal = Assert.Single(walk.GetProperty("proposals").EnumerateArray());
        Assert.Equal("WALK-1", proposal.GetProperty("cardKey").GetString());
        Assert.Equal(TaskStates.Ready, proposal.GetProperty("lane").GetString());
        Assert.Equal("accepted", proposal.GetProperty("state").GetString());

        var image = await client.GetAsync(finding.GetProperty("after").GetProperty("url").GetString());
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        foreach (var path in new[] { $"{Current}/captures/overview-dark.png", $"{Current}/captures/walk-id",
            $"{Current}/captures/overview-sepia.png", $"{Previous}/captures/overview-light.png" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/projects/{Project}/design-walks/{path}")).StatusCode);
    }

    private static DesignWalkReport Walk(string id, DesignWalkReport? previous, params (string View, string Theme, string Rule)[] findings)
    {
        var report = DesignWalkSession.Report(
            new(id, ["overview", "team"], ["DR-13", "DR-20"], Project, previous),
            findings.Select(finding => new DesignWalkFinding(finding.View, finding.Theme, finding.Rule, "Header row")).ToArray());
        return report;
    }

    private static TeamMemberReportRecordV1 Report(string occurrence, DesignWalkReport walk) =>
        new("REP-" + occurrence, DesignWalkCapture.Role, DesignWalkCapture.Role, occurrence, "walk", "published", "",
            Now, [], [], [], 0, 1) { DesignWalk = walk };

    private static TeamMemberItemV1 Proposal(string id, string walk, string view, string state, string? card) =>
        new(id, DesignWalkCapture.Role, DesignWalkCapture.Role, TeamMemberItemKinds.Proposal,
            "Address Design walk findings in " + view, "Review", Project, [], 5, 5, 0.7, 0, 5, id, state, Now, Now, [],
            DraftTitle: "Address Design walk findings in " + view, PromotedTaskKey: card)
        {
            DesignWalk = new(walk, [$"{walk}/{view}-light.png"], ["DR-13"]),
        };
}
