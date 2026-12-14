using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: descriptor and history dates are carried through as data; no fixture has a review whose age meets now.

/// <summary>
/// The hand-set document state, kind and owner (AGT-4766): the descriptor
/// write, the catalogue projection of labels and the derived state, and the
/// refusals that leave the descriptor untouched.
/// </summary>
public sealed class DocumentStateServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "document-state-" + Guid.NewGuid().ToString("N"));
    private readonly string _tasks;

    public DocumentStateServiceTests()
    {
        _tasks = Path.Combine(_root, ".orchestrator", "jobs");
        Directory.CreateDirectory(_root);
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(_tasks, state));
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public void Catalogue_ProjectsKindStateLabelsAndADerivedStateThatDiffers()
    {
        WriteDocument("delivery", "decided", kind: "plan", references: ["AGT-1", "AGT-2"]);
        WriteTask("AGT-1", TaskStates.Completed);
        WriteTask("AGT-2", TaskStates.Archive);
        var (catalogue, _) = Services();

        var item = Assert.Single(catalogue.List("Project")!.Items);

        Assert.Equal("plan", item.Kind);
        Assert.Equal("Plan", item.KindLabel);
        Assert.Equal("in-delivery", item.State);
        Assert.Equal("In delivery", item.StateLabel);
        Assert.Equal("in-delivery", item.Column);
        Assert.Equal("current", item.DerivedState);
        Assert.Equal("Current", item.DerivedStateLabel);
        Assert.Equal("Cards: 2 of 2 done", item.DerivedReason);
        Assert.True(item.StateCheck);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(item, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal("current", json.RootElement.GetProperty("derivedState").GetString());
        Assert.Equal("Cards: 2 of 2 done", json.RootElement.GetProperty("derivedReason").GetString());
        Assert.True(json.RootElement.GetProperty("stateCheck").GetBoolean());
    }

    [Fact]
    public void Catalogue_ShowsNoCheckWhereStoredAndDerivedAgree()
    {
        WriteDocument("delivery", "decided", kind: "plan", references: ["AGT-1"]);
        WriteTask("AGT-1", TaskStates.Progress);
        var (catalogue, _) = Services();

        var item = Assert.Single(catalogue.List("Project")!.Items);

        Assert.Equal("in-delivery", item.DerivedState);
        Assert.Equal("Cards: 0 of 1 done", item.DerivedReason);
        Assert.False(item.StateCheck);
    }

    [Fact]
    public void Catalogue_LoadsADraftAndARecordWithoutKindOrStateAndReadsItsHistory()
    {
        WriteDocument("draft-doc", "draft");
        WriteDocument("older", "documented");
        var older = Node("older");
        older["lifecycleHistory"] = new JsonArray(
            new JsonObject { ["state"] = "documented", ["editedBy"] = "operator", ["editedAt"] = "2026-12-07T12:00:00Z", ["note"] = "all cards terminal" },
            new JsonObject { ["state"] = "documented", ["editedBy"] = "operator" });
        Save("older", older);
        var (catalogue, _) = Services();

        var items = catalogue.List("Project", includeHistory: true)!.Items.ToDictionary(item => item.Id);

        Assert.True(items["draft-doc"].Valid, items["draft-doc"].Error);
        Assert.Equal("Draft", items["draft-doc"].StateLabel);
        Assert.Contains(catalogue.List("Project")!.Items, item => item.Id == "draft-doc");
        Assert.Null(items["older"].Kind);
        Assert.Equal("current", items["older"].State);
        Assert.Equal("Current", items["older"].StateLabel);
        var entry = Assert.Single(items["older"].LifecycleHistory!);
        Assert.Equal("all cards terminal", entry.Note);
    }

    [Fact]
    public void Move_WritesTheStateItsStatusAndAHistoryLineWithTheReason()
    {
        WriteDocument("delivery", "decided", kind: "plan");
        var (catalogue, states) = Services();

        var result = states.Move("Project", "delivery", new MoveDocumentStateRequest
        {
            State = "current",
            Reason = "Cards: 17 of 17 done",
            Actor = "Operator",
        });

        Assert.True(result.Success, result.Error);
        Assert.Equal("current", result.State);
        Assert.Equal("documented", result.Status);
        var descriptor = Node("delivery");
        Assert.Equal("current", descriptor["state"]!.GetValue<string>());
        Assert.Equal("documented", descriptor["status"]!.GetValue<string>());
        Assert.Equal("Cards: 17 of 17 done", descriptor["statusReason"]!.GetValue<string>());
        var history = Assert.Single(descriptor["lifecycleHistory"]!.AsArray())!.AsObject();
        Assert.Equal("current", history["state"]!.GetValue<string>());
        Assert.Equal("plan", history["kind"]!.GetValue<string>());
        Assert.Equal("Operator", history["editedBy"]!.GetValue<string>());
        Assert.Equal("Cards: 17 of 17 done", history["note"]!.GetValue<string>());
        var item = Assert.Single(catalogue.List("Project", includeHistory: true)!.Items);
        Assert.Equal("Current", item.StateLabel);
        Assert.Equal("Cards: 17 of 17 done", Assert.Single(item.LifecycleHistory!).Note);
    }

    [Theory]
    [InlineData("open", "decision-pending", "proposed")]
    [InlineData("assumed", "documented", "current")]
    public void Move_UsesTheKindsVocabulary(string state, string status, string column)
    {
        WriteDocument("question", "decided", kind: "decision");
        var (catalogue, states) = Services();

        var result = states.Move("Project", "question", Move(state, "The choice changed."));

        Assert.True(result.Success, result.Error);
        Assert.Equal(status, result.Status);
        var document = Assert.Single(catalogue.List("Project", includeHistory: true)!.Items);
        Assert.Equal(state, document.State);
        Assert.Equal(column, document.Column);
    }

    [Fact]
    public void Move_RefusesAStateTheKindDoesNotHaveAndNamesTheAllowedStates()
    {
        WriteDocument("area", "documented", kind: "guide");
        var (_, states) = Services();
        var before = File.ReadAllText(Descriptor("area"));

        var result = states.Move("Project", "area", Move("in-delivery", "Work started."));

        Assert.False(result.Success);
        Assert.Equal("invalid-state", result.ErrorCode);
        Assert.Contains("A Guide document has the states draft, current, archived.", result.Error);
        Assert.Equal(before, File.ReadAllText(Descriptor("area")));
        Assert.Equal(StatusCodes.Status400BadRequest, StatusCode(result));
    }

    [Theory]
    [InlineData("")]
    [InlineData("two\nlines")]
    public void Move_NeedsAOneLineReason(string reason)
    {
        WriteDocument("delivery", "decided", kind: "plan");
        var (_, states) = Services();
        var before = File.ReadAllText(Descriptor("delivery"));

        var result = states.Move("Project", "delivery", Move("current", reason));

        Assert.False(result.Success);
        Assert.Equal("validation", result.ErrorCode);
        Assert.Equal(before, File.ReadAllText(Descriptor("delivery")));
    }

    [Fact]
    public void Move_ToTheCurrentStateIsIdempotentAndWritesNothing()
    {
        WriteDocument("delivery", "decided", kind: "plan");
        var (_, states) = Services();
        var before = File.ReadAllText(Descriptor("delivery"));

        var result = states.Move("Project", "delivery", Move("in-delivery", "Still in delivery."));

        Assert.True(result.Success, result.Error);
        Assert.True(result.Idempotent);
        Assert.Equal(before, File.ReadAllText(Descriptor("delivery")));
    }

    [Fact]
    public void Move_RefusesASchemaTwoDescriptor()
    {
        WriteSchemaTwoDocument("modern");
        var (_, states) = Services();

        var result = states.Move("Project", "modern", Move("current", "Delivered."));

        Assert.False(result.Success);
        Assert.Equal("unsupported-schema", result.ErrorCode);
        Assert.Equal(StatusCodes.Status409Conflict, StatusCode(result));
    }

    [Fact]
    public void Move_OnAnUnknownDocumentReportsNotFound()
    {
        var (_, states) = Services();

        var result = states.Move("Project", "missing", Move("current", "Delivered."));

        Assert.Equal("not-found", result.ErrorCode);
        Assert.Equal(StatusCodes.Status404NotFound, StatusCode(result));
    }

    [Fact]
    public void SetKind_TurnsResearchIntoAPlanInProposedAndRecordsWhoWhenAndWhy()
    {
        WriteDocument("study", "active", kind: "research");
        var (catalogue, states) = Services();

        var result = states.SetKind("Project", "study", new SetDocumentKindRequest
        {
            Kind = "plan",
            Reason = "The analysis became a delivery plan.",
            Actor = "Operator",
        });

        Assert.True(result.Success, result.Error);
        Assert.Equal("plan", result.Kind);
        Assert.Equal("proposed", result.State);
        Assert.Equal("decision-pending", result.Status);
        var entry = Assert.Single(Node("study")["lifecycleHistory"]!.AsArray())!.AsObject();
        Assert.Equal("plan", entry["kind"]!.GetValue<string>());
        Assert.Equal("Kind research -> plan: The analysis became a delivery plan.", entry["note"]!.GetValue<string>());
        var item = Assert.Single(catalogue.List("Project")!.Items);
        Assert.Equal("Plan", item.KindLabel);
        Assert.Equal("Proposed", item.StateLabel);
    }

    [Fact]
    public void SetKind_RefusesAnUnknownKind()
    {
        WriteDocument("study", "active");
        var (_, states) = Services();

        var result = states.SetKind("Project", "study", new SetDocumentKindRequest
        {
            Kind = "report",
            Reason = "Old name.",
            Actor = "Operator",
        });

        Assert.False(result.Success);
        Assert.Contains("plan, decision, research, guide, story", result.Error);
    }

    [Fact]
    public void SetPeople_WritesOwnerAndContributorsAndTheCatalogueShowsTheirTitles()
    {
        WriteDocument("delivery", "decided", kind: "plan");
        var (catalogue, states) = Services();

        var result = states.SetPeople("Project", "delivery", new SetDocumentPeopleRequest
        {
            Owner = "product-manager",
            Contributors = ["quality-lead", "design-lead"],
        });

        Assert.True(result.Success, result.Error);
        var descriptor = Node("delivery");
        Assert.Equal("product-manager", descriptor["owner"]!.GetValue<string>());
        Assert.Equal(["quality-lead", "design-lead"],
            descriptor["contributors"]!.AsArray().Select(node => node!.GetValue<string>()));
        var item = Assert.Single(catalogue.List("Project")!.Items);
        Assert.Equal("product-manager", item.Owner);
        Assert.Equal("Product manager", item.OwnerTitle);
        Assert.Equal(["Quality lead", "Design lead"], item.ContributorTitles);
    }

    [Fact]
    public void SetPeople_ClearsTheFieldsWhenEmpty()
    {
        WriteDocument("delivery", "decided", kind: "plan");
        var (_, states) = Services();
        Assert.True(states.SetPeople("Project", "delivery", new SetDocumentPeopleRequest
        {
            Owner = "product-manager",
            Contributors = ["quality-lead"],
        }).Success);

        var result = states.SetPeople("Project", "delivery", new SetDocumentPeopleRequest());

        Assert.True(result.Success, result.Error);
        Assert.False(Node("delivery").ContainsKey("owner"));
        Assert.False(Node("delivery").ContainsKey("contributors"));
    }

    [Theory]
    [InlineData("not-a-team-member", new string[0], "Unknown team member 'not-a-team-member'")]
    [InlineData("product-manager", new[] { "ghost" }, "Unknown team member 'ghost'")]
    [InlineData("product-manager", new[] { "product-manager" }, "must not repeat the owner")]
    [InlineData(null, new[] { "quality-lead", "quality-lead" }, "must be unique")]
    public void SetPeople_RefusesTeamMembersThatAreNotInTheCatalogue(
        string? owner, string[] contributors, string expected)
    {
        WriteDocument("delivery", "decided", kind: "plan");
        var (_, states) = Services();
        var before = File.ReadAllText(Descriptor("delivery"));

        var result = states.SetPeople("Project", "delivery", new SetDocumentPeopleRequest
        {
            Owner = owner,
            Contributors = [.. contributors],
        });

        Assert.False(result.Success);
        Assert.Contains(expected, result.Error);
        Assert.Equal(before, File.ReadAllText(Descriptor("delivery")));
    }

    [Fact]
    public void Write_ReportsAFailedWriteAndLeavesTheDescriptor()
    {
        WriteDocument("delivery", "decided", kind: "plan");
        var (_, states) = Services(new FailingWriter());
        var before = File.ReadAllText(Descriptor("delivery"));

        var result = states.Move("Project", "delivery", Move("current", "Delivered."));

        Assert.False(result.Success);
        Assert.Equal("write-failed", result.ErrorCode);
        Assert.Equal(before, File.ReadAllText(Descriptor("delivery")));
    }

    private static MoveDocumentStateRequest Move(string state, string reason) =>
        new() { State = state, Reason = reason, Actor = "Operator" };

    private static int? StatusCode(DocumentStateResult result) =>
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(ProjectDocsEndpoints.DocumentStateHttpResult(result)).StatusCode;

    private void WriteDocument(string id, string status, string? kind = null, string[]? references = null)
    {
        var dir = Path.Combine(_root, "docs", "documents", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), $"<h1>{id}</h1>");
        var descriptor = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["id"] = id,
            ["title"] = "Delivery notes",
            ["summary"] = "Track implementation to completion.",
            ["entrypoint"] = "index.html",
            ["status"] = status,
            ["phase"] = "decision-ready",
            ["updatedAt"] = "2026-08-09T10:00:00Z",
            ["relatedTaskKeys"] = new JsonArray((references ?? []).Select(key => (JsonNode)key).ToArray()),
        };
        if (kind != null) descriptor["kind"] = kind;
        Save(id, descriptor);
    }

    private void WriteSchemaTwoDocument(string id)
    {
        var dir = Path.Combine(_root, "docs", "documents", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), $"<h1>{id}</h1>");
        File.WriteAllText(Descriptor(id), $$"""
          {
            "schemaVersion": 2,
            "id": "{{id}}",
            "title": "Modern notes",
            "summary": "A schema 2 descriptor.",
            "entrypoint": "index.html",
            "pageKind": "workbench",
            "lifecycleState": "in-progress",
            "editedBy": "Operator",
            "editedAt": "2026-08-09T10:00:00Z",
            "lifecycleHistory": [
              { "state": "in-progress", "editedBy": "Operator", "editedAt": "2026-08-09T10:00:00Z" }
            ]
          }
          """);
    }

    private void WriteTask(string key, string state)
    {
        var id = key.ToLowerInvariant();
        var dir = Path.Combine(_tasks, state, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "task.json"), JsonSerializer.Serialize(new
        {
            id,
            key,
            title = $"Task {key}",
            state,
            order = 1,
            agent = "codex",
        }));
    }

    private string Descriptor(string id) => Path.Combine(_root, "docs", "documents", id, "workbench.json");

    private JsonObject Node(string id) => JsonNode.Parse(File.ReadAllText(Descriptor(id)))!.AsObject();

    private void Save(string id, JsonObject descriptor) =>
        File.WriteAllText(Descriptor(id), descriptor.ToJsonString());

    private (WorkbenchCatalogueService Catalogue, DocumentStateService States) Services(
        IAtomicJsonFileWriter? writer = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "Project",
            ["WatchPaths:0:RootPath"] = _root,
            ["WatchPaths:0:Path"] = _tasks,
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var teamMembers = new TeamMemberCatalogue();
        var catalogue = new WorkbenchCatalogueService(scanner, registry, git, teamMembers: teamMembers);
        return (catalogue, new DocumentStateService(catalogue, teamMembers, git, writer));
    }

    private sealed class FailingWriter : IAtomicJsonFileWriter
    {
        public void Write(string path, string content) => throw new IOException("forced write failure");
    }
}
