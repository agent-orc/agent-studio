using AgentStudio.TeamMembers;
using AgentStudio.Runner;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: The fixed decision timestamp only exercises serialization and ordering.

public sealed class StudioDecisionStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("studio-decisions-").FullName;

    [Fact]
    public async Task Concurrent_writers_allocate_unique_project_ids_and_deduplicate_the_same_source()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
        }).Build();
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, settings) => settings.AddConfiguration(config)));
        var projects = factory.Services.GetRequiredService<ProjectRegistry>();
        var first = new StudioDecisionStore(config, projects);
        var second = new StudioDecisionStore(config, projects);
        var ids = await Task.WhenAll(Task.Run(() => Create(first, "one", "AGT")),
            Task.Run(() => Create(second, "two", "AGT")), Task.Run(() => Create(second, "one", "AGT")));
        Assert.Equal(ids[0], ids[2]);
        Assert.NotEqual(ids[0], ids[1]);
        Assert.Equal(["DEC-AGT-1", "DEC-AGT-2"], ids.OfType<string>().Distinct().Order());
        Assert.Equal(2, first.List("card", "AGT-100").Count);
    }

    [Fact]
    public async Task Read_and_list_routes_expose_one_record_with_declared_project_read_permissions()
    {
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, settings) => settings.AddInMemoryCollection(
                new Dictionary<string, string?> { ["TaskRepository"] = _root, ["Security:Profile"] = "local" })));
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        Assert.Null(store.Create("failed-link", "AGT", "Retry a failed link?", [], new(), Step(), _ => false));
        var id = Create(store, "installation", null);
        Assert.Equal("DEC-INST-1", id);

        var record = await client.GetFromJsonAsync<StudioDecisionRecord>($"/api/decision-records/{id}");
        Assert.Equal(id, record!.Id);
        Assert.Equal("Choose the release target", record.Question);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, ".metadata", "decision-records.sqlite")}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE decisions SET places = json_remove(places, '$.goalKeys')";
            command.ExecuteNonQuery();
        }
        Assert.Empty(store.Read(id!)!.Places.GoalKeys);
        foreach (var query in new[] { "card&key=AGT-100", "team-member&key=prs_one", "document&key=docs%2Fplan.md" })
        {
            var rows = await client.GetFromJsonAsync<StudioDecisionRecord[]>("/api/decision-records?place=" + query);
            Assert.Equal(id, Assert.Single(rows!).Id);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/decision-records/DEC-AGT-999")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/decision-records?place=other&key=test")).StatusCode);

        var endpoints = factory.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Where(route =>
                route.RoutePattern.RawText?.StartsWith("/api/decision-records", StringComparison.Ordinal) == true).ToArray();
        // AGT-4976 added GET /changes, the decision log filter "Changes". AGT-4978 added GET and POST
        // /{id}/effect; its POST measures for any reader of the record and so declares project read.
        // AGT-4979 added GET and POST /{id}/comparison; its POST starts a paid run and is the Owner's.
        // AGT-4980 added POST /{id}/revert, the addressee's answer to a revert proposal.
        // AGT-5100 adds the Owner-only chat proposal choice.
        // AGT-5580 adds GET /{id}/chat-proposal, the open proposal with its preview, for the Owner only.
        Assert.Equal(18, endpoints.Length);
        Assert.All(endpoints, endpoint => Assert.Equal(
            endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains("POST")
                && endpoint.RoutePattern.RawText != "/api/decision-records/{id}/effect"
                || endpoint.RoutePattern.RawText == "/api/decision-records/{id}/chat-proposal"
                ? IamPermissions.WorkspaceAdminister : IamPermissions.ProjectRead,
            endpoint.Metadata.GetMetadata<RequiredPermissionMetadata>()?.Permission));
        using var refused = await client.PostAsJsonAsync($"/api/decision-records/{id}/override",
            new DecisionOverrideRequest(1, "other", "A request without an Owner session."));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Single(store.Read(id!)!.Timeline);
        Assert.False(store.Append(id!, "goal-link", Step(), _ => false, goalKeys: ["AGT-G1"]));
        Assert.Empty(store.Read(id!)!.Places.GoalKeys);
        Assert.True(store.Append(id!, "goal-link", Step(), goalKeys: ["AGT-G1"]));
        Assert.True(store.Append(id!, "goal-link", Step(), goalKeys: ["AGT-G1"]));
        Assert.Equal(["AGT-G1"], store.Read(id!)!.Places.GoalKeys);
        Assert.Equal(2, store.Read(id!)!.Timeline.Count);
    }

    [Fact]
    public async Task Team_member_recommendation_indexes_only_verified_citations_and_replays_once()
    {
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, settings) => settings.AddInMemoryCollection(
                new Dictionary<string, string?> { ["TaskRepository"] = _root, ["Security:Profile"] = "local" })));
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var items = factory.Services.GetRequiredService<TeamMemberItemStore>();
        const string reference = "dossier:AGT-100";
        const string path = "docs/release/index.html";
        var grounds = new TeamMemberGroundsV1(1, "run-1", "member", "role", "workspace", "1", "digest",
            [new(reference, "dossier", "AGT", 10, "Release plan", false) { DocumentPath = path },
                new("card:AGT-100", "card", "AGT", 10, "Release card", true)], [])
        {
            Notes = [new(new("N-1", "observation", "owner", new DateOnly(2026, 12, 10), null, [], "Keep history."), "note-revision")],
        };
        var evidence = TeamMemberGroundsPolicy.ReceiptEvidence(grounds, new(System.Text.Json.JsonSerializerDefaults.Web))
            with { DecisionReadSources = TeamMemberGroundsPolicy.DecisionSources(grounds) };
        var draft = new TeamMemberItemDraftV1(TeamMemberItemKinds.DecisionRequest, "Choose a release plan",
            "Recommend phased delivery.", "AGT", [new(reference)], 3, 3, 0.7, "release-plan",
            Options: ["phased", "all"], RecommendedOption: "phased")
        {
            GoalKeys = ["AGT-G1"],
            Citations = [new(reference, "decisive", "Release plan"), new("note::N-1", "cited", "Keep history."),
                new("document:missing", "decisive", "Missing excerpt")],
        };
        var at = DateTime.UnixEpoch;
        var item = items.Upsert("workspace", "member", "role", "run-1", draft, 0, at, evidence, replaySafe: true);
        Assert.NotNull(item.DecisionId);
        Assert.Equal(item.Id, items.Upsert("workspace", "member", "role", "run-1", draft, 0, at, evidence, replaySafe: true).Id);
        var decision = store.Read(item.DecisionId)!;
        Assert.Equal(["AGT-G1"], decision.Places.GoalKeys);
        var decider = Assert.Single(decision.Deciders);
        Assert.Equal("team-member", decider.Kind);
        Assert.StartsWith("sha256:", Assert.Single(decider.ReadSources!, source => source.Ref == reference).Revision);
        Assert.Equal("note-revision", Assert.Single(decider.ReadSources!, source => source.Kind == "note").Revision);
        Assert.Equal(["decisive", "cited", "decisive"], decider.Citations!.Select(citation => citation.Weight));
        Assert.Equal("document:missing", Assert.Single(decider.Citations!, citation => citation.MissingFromReadList).Ref);
        Assert.Equal(["cited", "decisive", "read"], decision.SourceInfluence.Select(source => source.Influence).Order());

        var accepted = items.RecordDecision("workspace", item.Id, "accepted", "Agree", at.AddMinutes(1));
        Assert.Equal(decision.Id, accepted!.DecisionId);
        Assert.Null(store.Read(decision.Id)!.Deciders.Last().ReadSources);
        var matches = await client.GetFromJsonAsync<System.Text.Json.JsonElement[]>(
            "/api/decision-records/citations?kind=document&key=" + Uri.EscapeDataString(path) + "&project=AGT");
        Assert.Equal(decision.Id, Assert.Single(matches!).GetProperty("id").GetString());
        Assert.Empty(store.ListCiting("document", path, "OTHER"));
        Assert.Empty(store.ListCiting("document", "document:missing", "AGT"));
    }

    [Fact]
    public async Task Dossier_query_matches_repository_path_and_existing_entry_id()
    {
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, settings) => settings.AddInMemoryCollection(
                new Dictionary<string, string?> { ["TaskRepository"] = _root, ["Security:Profile"] = "local" })));
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        const string path = "docs/release/index.html";
        var choice = store.Create("dossier-choice", "AGT", "Choose the release target", [],
            StudioDecisionWriter.DossierPlace(path, "D1", "decision"), Step());
        var gate = store.Create("dossier-gate", "AGT", "Confirm the release gate", [],
            StudioDecisionWriter.DossierPlace(path, "confirm-1", "gate"), Step());
        store.Create("other-project", "OTHER", "Another Dossier", [],
            StudioDecisionWriter.DossierPlace(path, "D1", "decision"), Step());

        async Task<StudioDecisionRecord[]> Read(string entry) =>
            (await client.GetFromJsonAsync<StudioDecisionRecord[]>("/api/decision-records?place=dossier&key="
                + Uri.EscapeDataString(path) + "&project=AGT&entryId=" + entry))!;
        Assert.Equal(choice, Assert.Single(await Read("D1")).Id);
        Assert.Equal(gate, Assert.Single(await Read("confirm-1")).Id);
        Assert.Empty(await Read("D2"));
    }

    [Fact]
    public void Orchestrator_journal_writes_one_record_for_a_replayed_decision_receipt()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
        var projects = new ProjectRegistry(config, Microsoft.Extensions.Logging.Abstractions.NullLogger<ProjectRegistry>.Instance);
        var store = new StudioDecisionStore(config, projects);
        var path = Path.Combine(_root, "project");
        var log = new OrchestratorLog(Microsoft.Extensions.Logging.Abstractions.NullLogger<OrchestratorLog>.Instance,
            config, decisions: store);
        var decision = new OrchestratorLogEntry
        {
            Kind = OrchestratorLogKinds.Decision, ReceiptId = "review-1", JobId = "AGT-1",
            Summary = "Reopen the review", Reasoning = "Evidence changed.",
        };
        bool SameReceipt(OrchestratorLogEntry entry) => entry.ReceiptId == decision.ReceiptId;
        Assert.True(log.Append(path, decision, SameReceipt));
        Assert.True(log.Append(path, decision, SameReceipt));
        var entry = Assert.Single(log.Read(path));
        var record = Assert.Single(store.List("card", "AGT-1"));
        Assert.Equal(record.Id, entry.DecisionId);
        Assert.Equal(decision.Reasoning, record.Reasons);
    }

    [Fact]
    public async Task Scoped_tokens_only_see_their_project_even_when_the_place_matches_other_records()
    {
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, settings) => settings.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _root,
                    ["Security:Profile"] = "networked",
                    ["AllowedHosts"] = "studio.test",
                    ["Secrets:KeyFile"] = Path.Combine(_root, "secrets.kek"),
                })));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        var services = factory.Services;
        var store = services.GetRequiredService<StudioDecisionStore>();
        var own = Create(store, "own-project", "AGT");
        var other = Create(store, "other-project", "OTHER");
        var installation = Create(store, "installation", null);
        var security = services.GetRequiredService<AccessSecurityStore>();
        var bootstrap = security.Bootstrap(new BootstrapRequest("first.owner", "correct horse battery staple!", null));
        var owner = security.AuthenticateSession(bootstrap.SessionToken)!;
        var (_, secret) = security.CreateApiToken(new("project reader", StudioRoles.Viewer, ["AGT"]), owner.User.Id);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);

        var rows = await client.GetFromJsonAsync<StudioDecisionRecord[]>(
            "/api/decision-records?place=team-member&key=prs_one");
        Assert.Equal(own, Assert.Single(rows!).Id);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/decision-records/{own}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/decision-records/{other}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/decision-records/{installation}")).StatusCode);
    }

    private static string? Create(StudioDecisionStore store, string source, string? project) =>
        store.Create(source, project, "Choose the release target", [new("staging", "Staging")],
            new() { CardKeys = ["AGT-100"], TeamMemberIds = ["prs_one"], DocumentPaths = ["docs/plan.md"] }, Step());

    private static StudioDecisionStep Step()
    {
        var now = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
        return new("chosen", now, "decided", "staging", "Validate the release first.",
            [new("owner", "alex", "staging", now)]);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
