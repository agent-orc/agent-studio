using System.Text.Json;
using System.Text.Json.Nodes;

using AgentStudio.Tags;
using AgentStudio.TeamMembers;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Kind, owner and contributors of Wiki pages (AGT-4786, Owner decision E16):
/// the sidecar fields, the folder rules of <c>docs/app/wiki-page-rules.json</c>,
/// the Dossier descriptor, their order, the tree and folder projections, and
/// the sidecar writers that must keep the fields.
/// </summary>
[Trait("Category", "Guard")]
public sealed class WikiPageStewardshipTests : IDisposable
{
    private const string ProjectName = "StewardProj";

    private const string Rules = """
        {
          "schemaVersion": 1,
          "defaultOwner": "documentation-editor",
          "owners": [
            { "path": "operations", "owner": "operations-warden" },
            { "path": "operations/security", "owner": "security-officer" },
            { "path": "concepts", "owner": "product-manager" }
          ],
          "kinds": [
            { "path": "*/common-problems", "kind": "guide" },
            { "path": "operations/setup", "kind": "guide" },
            { "path": "concepts/proposals", "kind": "plan" },
            { "path": "operations/setup/history", "kind": "research" }
          ]
        }
        """;

    // clock-independent: the writers only store this stamp; nothing compares it with now.
    private static readonly DateTime StampedAt = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _tempDir;
    private readonly string _docsDir;

    public WikiPageStewardshipTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "wiki-stewardship-tests-" + Guid.NewGuid().ToString("N"));
        _docsDir = Path.Combine(_tempDir, "docs");
        Directory.CreateDirectory(_docsDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch { /* best-effort */ }
    }

    // ---- Folder rules ----

    [Fact]
    public void Owner_rules_take_the_longest_matching_path_and_fall_back_to_the_default()
    {
        var rules = WikiPageRules.Parse(Rules);

        Assert.Equal(("operations-warden", WikiStewardshipSources.FolderRule), rules.OwnerFor("operations/setup/install.md"));
        Assert.Equal(("security-officer", WikiStewardshipSources.FolderRule), rules.OwnerFor("operations/security/audit.md"));
        // A rule matches whole folder names: "operations/security-2026" is not under "operations/security".
        Assert.Equal(("operations-warden", WikiStewardshipSources.FolderRule), rules.OwnerFor("operations/security-2026/a.md"));
        Assert.Equal(("documentation-editor", WikiStewardshipSources.Default), rules.OwnerFor("start/README.md"));
        Assert.Equal((null, null), WikiPageRules.Empty.OwnerFor("operations/a.md"));
    }

    [Fact]
    public void Kind_rules_match_wildcard_segments_and_leave_unclear_folders_unset()
    {
        var rules = WikiPageRules.Parse(Rules);

        Assert.Equal("guide", rules.KindFor("operations/common-problems/stale-lock/README.md"));
        Assert.Equal("guide", rules.KindFor("system/common-problems/x.md"));
        Assert.Equal("guide", rules.KindFor("operations/setup/install.md"));
        Assert.Equal("research", rules.KindFor("operations/setup/history/2026.md"));
        Assert.Equal("plan", rules.KindFor("concepts/proposals/new-board.md"));
        Assert.Null(rules.KindFor("concepts/orchestrator-chat.md"));
        // A page file named like a rule folder is not under it.
        Assert.Null(rules.KindFor("operations/setup.md"));
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 2 }""")]
    [InlineData("""{ "schemaVersion": 1, "kinds": [ { "path": "a", "kind": "improvement" } ] }""")]
    [InlineData("""{ "schemaVersion": 1, "owners": [ { "path": "", "owner": "x" } ] }""")]
    [InlineData("""{ "schemaVersion": 1, "owners": { "path": "a" } }""")]
    public void Malformed_rules_are_rejected(string json)
    {
        Assert.Throws<InvalidDataException>(() => WikiPageRules.Parse(json));
    }

    [Fact]
    public void A_missing_or_unreadable_rules_file_means_no_rules()
    {
        Assert.Same(WikiPageRules.Empty, WikiPageRules.Load(_docsDir));
        WriteFile(WikiPageRules.RelativePath, "{ not json");
        Assert.Same(WikiPageRules.Empty, WikiPageRules.Load(_docsDir));
        WriteFile(WikiPageRules.RelativePath, """{ "schemaVersion": "one" }""");
        Assert.Same(WikiPageRules.Empty, WikiPageRules.Load(_docsDir));
    }

    // ---- Resolution order ----

    [Fact]
    public void Dossier_first_then_sidecar_then_folder_rule()
    {
        var resolver = new WikiPageStewardshipResolver(WikiPageRules.Parse(Rules), id => id == "quality-lead" ? "Quality lead" : null);
        var sidecar = Metadata(kind: "Research", owner: "quality-lead", contributors: ["historian"]);

        var fromSidecar = resolver.Resolve("operations/setup/install.md", sidecar, null);
        Assert.Equal(("research", WikiStewardshipSources.Sidecar), (fromSidecar.Kind, fromSidecar.KindSource));
        Assert.Equal(("quality-lead", WikiStewardshipSources.Sidecar), (fromSidecar.Owner, fromSidecar.OwnerSource));
        Assert.Equal("Quality lead", fromSidecar.OwnerTitle);
        Assert.Equal(["historian"], fromSidecar.Contributors);

        var fromDossier = resolver.Resolve("operations/setup/install.md", sidecar,
            new WikiDossierStewardship("decision", null, []));
        Assert.Equal(("decision", WikiStewardshipSources.Dossier), (fromDossier.Kind, fromDossier.KindSource));
        // The descriptor names no owner, so the sidecar's still counts.
        Assert.Equal(("quality-lead", WikiStewardshipSources.Sidecar), (fromDossier.Owner, fromDossier.OwnerSource));

        var inherited = resolver.Resolve("operations/setup/install.md", Metadata(kind: "improvement"), null);
        Assert.Equal(("guide", WikiStewardshipSources.FolderRule), (inherited.Kind, inherited.KindSource));
        Assert.Equal(("operations-warden", WikiStewardshipSources.FolderRule), (inherited.Owner, inherited.OwnerSource));
        Assert.Empty(inherited.Contributors);

        var unset = resolver.Resolve("concepts/orchestrator-chat.md", null, null);
        Assert.Null(unset.Kind);
        Assert.Null(unset.KindSource);
        Assert.Equal("product-manager", unset.Owner);
    }

    // ---- Tree and folder projection ----

    [Fact]
    public void Tree_and_folder_rows_carry_sidecar_rule_and_dossier_values()
    {
        WriteFile(WikiPageRules.RelativePath, Rules);
        WriteFile("operations/setup/install.md", "# Install\n");
        WriteFile("operations/setup/runbook.md", "# Runbook\n");
        WriteSidecar("operations/setup/runbook.md", new JsonObject
        {
            ["kind"] = "research",
            ["owner"] = "reliability-engineer",
            ["contributors"] = new JsonArray("historian", "historian", "quality-lead"),
        });
        WriteFile("concepts/idea.md", "# Idea\n");
        WriteFile("goal-page/index.html", "<html><head><title>Goal page</title></head><body></body></html>");
        WriteFile("goal-page/workbench.json", """{ "entrypoint": "index.html", "kind": "goal" }""");
        WriteFile("board-plan/index.html", "<html><head><title>Board plan</title></head><body></body></html>");
        WriteFile("board-plan/workbench.json", """
            { "entrypoint": "index.html", "kind": "story", "owner": "product-manager", "contributors": ["design-lead"] }
            """);

        var docs = BuildDocsService(new TeamMemberCatalogue());
        var tree = docs.GetWikiTree(ProjectName)!;

        var install = Page(tree.Root, "operations/setup/install.md").Stewardship!;
        Assert.Equal(("guide", WikiStewardshipSources.FolderRule), (install.Kind, install.KindSource));
        Assert.Equal(("operations-warden", WikiStewardshipSources.FolderRule), (install.Owner, install.OwnerSource));
        Assert.Equal("Operations warden", install.OwnerTitle);

        var runbook = Page(tree.Root, "operations/setup/runbook.md").Stewardship!;
        Assert.Equal(("research", WikiStewardshipSources.Sidecar), (runbook.Kind, runbook.KindSource));
        Assert.Equal(("reliability-engineer", WikiStewardshipSources.Sidecar), (runbook.Owner, runbook.OwnerSource));
        Assert.Equal(["historian", "quality-lead"], runbook.Contributors);

        var idea = Page(tree.Root, "concepts/idea.md").Stewardship!;
        Assert.Null(idea.Kind);
        Assert.Equal("product-manager", idea.Owner);

        var dossier = Page(tree.Root, "board-plan/index.html").Stewardship!;
        Assert.Equal(("story", WikiStewardshipSources.Dossier), (dossier.Kind, dossier.KindSource));
        Assert.Equal(("product-manager", WikiStewardshipSources.Dossier), (dossier.Owner, dossier.OwnerSource));
        Assert.Equal(["design-lead"], dossier.Contributors);
        Assert.Equal("goal", Page(tree.Root, "goal-page/index.html").Stewardship!.Kind);
        Assert.Null(WikiDocumentKinds.Normalize("goal"));

        var folder = docs.GetWikiFolder(ProjectName, "operations/setup")!;
        Assert.Equal(runbook, folder.Children.Single(child => child.Name == "runbook.md").Stewardship);
        Assert.Equal(install, folder.Children.Single(child => child.Name == "install.md").Stewardship);
    }

    [Fact]
    public void The_api_shows_resolved_values_once_and_not_the_raw_sidecar_fields()
    {
        WriteFile("guide.md", "# Guide\n");
        WriteSidecar("guide.md", new JsonObject { ["kind"] = "guide", ["owner"] = "quality-lead" });

        var tree = BuildDocsService().GetWikiTree(ProjectName)!;
        var json = JsonSerializer.SerializeToNode(tree, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var page = json["root"]!.AsArray().Single(node => node!["relPath"]!.GetValue<string>() == "guide.md")!;

        Assert.Equal("guide", page["stewardship"]!["kind"]!.GetValue<string>());
        Assert.Equal("sidecar", page["stewardship"]!["ownerSource"]!.GetValue<string>());
        Assert.Null(page["metadata"]!["kind"]);
        Assert.Null(page["metadata"]!["owner"]);
    }

    // ---- Writers ----

    [Fact]
    public void A_new_page_gets_the_kind_of_its_folder_rule_and_inherits_its_owner()
    {
        WriteFile(WikiPageRules.RelativePath, Rules);
        var store = new WikiCompanionStore();

        var created = store.WriteCreationClassification(
            _docsDir, "operations/common-problems/stale-lock/README.md", "Stale lock", "# Stale lock\n", "generiert", StampedAt);
        var unclear = store.WriteCreationClassification(
            _docsDir, "concepts/new-idea.md", "New idea", "# New idea\n", null, StampedAt);

        var sidecar = ReadSidecar("operations/common-problems/stale-lock/README.md");
        Assert.True(created.Changed);
        Assert.Equal("guide", sidecar["kind"]!.GetValue<string>());
        Assert.Null(sidecar["owner"]);
        Assert.Null(ReadSidecar("concepts/new-idea.md")["kind"]);
        Assert.True(unclear.Changed);
    }

    [Fact]
    public void Writers_keep_kind_owner_and_contributors_already_in_the_sidecar()
    {
        WriteFile(WikiPageRules.RelativePath, Rules);
        WriteFile("operations/setup/install.md", "# Install\n");
        WriteSidecar("operations/setup/install.md", new JsonObject
        {
            ["kind"] = "research",
            ["owner"] = "quality-lead",
            ["contributors"] = new JsonArray("historian"),
        });
        var store = new WikiCompanionStore();

        store.WriteCreationClassification(_docsDir, "operations/setup/install.md", "Install", "# Install\n", null, StampedAt);
        store.WriteClassificationStatus(_docsDir, "operations/setup/install.md", "Install", "# Install\n", "veraltet", StampedAt);
        store.WriteGrading(_docsDir, "operations/setup/install.md", "Install", "# Install\n",
            new WikiPageGradeVerdict("B", "Fine.", null, null, null, [], true, null),
            new WikiGradingRunRequest("claude", "test-model", null), "run-1", StampedAt);

        var sidecar = ReadSidecar("operations/setup/install.md");
        Assert.Equal("research", sidecar["kind"]!.GetValue<string>());
        Assert.Equal("quality-lead", sidecar["owner"]!.GetValue<string>());
        Assert.Equal(["historian"], sidecar["contributors"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal("veraltet", sidecar["classification"]!["status"]!.GetValue<string>());
        Assert.NotNull(sidecar["grading"]);
    }

    // ---- Shipped contract ----

    [Fact]
    public void The_shipped_rules_name_only_known_teamMembers_and_match_their_schema()
    {
        var root = AgentStudio.TestSupport.RepositoryRoot.Find();
        var path = Path.Combine(root, WikiPageRules.RepositoryPath.Replace('/', Path.DirectorySeparatorChar));
        var json = File.ReadAllText(path);
        using var schema = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(root, "docs", "app", "schemas", "wiki-page-rules.schema.json")));
        using var document = JsonDocument.Parse(json);

        Assert.Empty(JsonSchemaSubsetValidator.Validate(schema.RootElement, document.RootElement));
        var rules = WikiPageRules.Parse(json);
        var teamMembers = new TeamMemberCatalogue();
        Assert.NotNull(rules.DefaultOwner);
        Assert.All(rules.NamedOwners, owner => Assert.True(teamMembers.Find(owner) != null, $"Unknown team member '{owner}'."));
        Assert.Equal("guide", rules.KindFor("operations/common-problems/x/README.md"));
        Assert.Equal("guide", rules.KindFor("operations/setup/install.md"));
        Assert.Equal("decision", rules.KindFor("system/architecture/decisions/adr-archive.md"));
        Assert.Equal("plan", rules.KindFor("concepts/proposals/x.md"));
    }

    // Owner decision E18 (AGT-4789): one Guide per area, owned by the area's team member.
    [Theory]
    [InlineData("execution-and-runner", "reliability-engineer")]
    [InlineData("delivery-chain", "fleet-operator")]
    [InlineData("gates-and-review", "quality-lead")]
    [InlineData("observation", "reliability-engineer")]
    [InlineData("task-and-board-ui", "queue-keeper")]
    [InlineData("dossiers-and-documentation", "documentation-editor")]
    [InlineData("websites", "product-manager")]
    [InlineData("retention", "operations-warden")]
    [InlineData("token-economy", "cost-controller")]
    public void Every_area_guide_is_a_guide_owned_by_the_area_teamMember(string areaId, string owner)
    {
        var root = AgentStudio.TestSupport.RepositoryRoot.Find();
        var rules = WikiPageRules.Parse(File.ReadAllText(
            Path.Combine(root, WikiPageRules.RepositoryPath.Replace('/', Path.DirectorySeparatorChar))));
        var relPath = $"areas/{areaId}/guide.md";
        var source = Path.Combine(root, "docs", "areas", areaId, "guide.md");
        var sidecar = JsonNode.Parse(File.ReadAllText(source + ".meta.json"))!;

        Assert.Contains(AreaTaxonomy.ProductDefaults, area => area.Id == areaId);
        Assert.Equal("guide", rules.KindFor(relPath));
        // Other pages of an area (a contract page, the glossary) are not Guides.
        Assert.Null(rules.KindFor($"areas/{areaId}/execution-contract.md"));
        Assert.Null(rules.KindFor($"areas/{areaId}/glossary.md"));
        Assert.Equal((owner, WikiStewardshipSources.FolderRule), rules.OwnerFor(relPath));
        Assert.Equal($"docs/{relPath}", sidecar["source"]!["path"]!.GetValue<string>());
        Assert.Equal("guide", sidecar["kind"]!.GetValue<string>());
        Assert.Equal(owner, sidecar["owner"]!.GetValue<string>());
        var teamMembers = new TeamMemberCatalogue();
        Assert.All(sidecar["contributors"]!.AsArray(), contributor =>
            Assert.True(teamMembers.Find(contributor!.GetValue<string>()) != null, $"Unknown team member '{contributor}'."));
    }

    [Fact]
    public void The_sidecar_schema_accepts_the_new_fields_and_rejects_an_unknown_kind()
    {
        var root = AgentStudio.TestSupport.RepositoryRoot.Find();
        using var schema = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(root, "docs", "app", "schemas", "wiki-document-companion.schema.json")));
        var properties = schema.RootElement.GetProperty("properties");
        IReadOnlyList<string> Validate(string field, string json)
        {
            using var value = JsonDocument.Parse(json);
            return JsonSchemaSubsetValidator.Validate(properties.GetProperty(field), value.RootElement);
        }

        // The root forbids unknown properties, so the fields must be declared there.
        Assert.False(schema.RootElement.GetProperty("additionalProperties").GetBoolean());
        Assert.Empty(Validate("kind", "\"guide\""));
        Assert.NotEmpty(Validate("kind", "\"improvement\""));
        Assert.Empty(Validate("owner", "\"operations-warden\""));
        Assert.NotEmpty(Validate("owner", "\"\""));
        Assert.Empty(Validate("contributors", """["historian", "quality-lead"]"""));
        Assert.NotEmpty(Validate("contributors", """["historian", "historian"]"""));
    }

    // ---- Helpers ----

    private static WikiTreeMetadata Metadata(string? kind = null, string? owner = null, IReadOnlyList<string>? contributors = null) =>
        new(null, null, null, null, null, null, null, null, null, null, null, null, null, null,
            Kind: kind, Owner: owner, Contributors: contributors);

    private static WikiTreeNode Page(IEnumerable<WikiTreeNode> nodes, string relPath)
    {
        foreach (var node in nodes)
        {
            if (node.RelPath == relPath && node.Type != "folder") return node;
            if (node.Type == "folder" && relPath.StartsWith(node.RelPath + "/", StringComparison.Ordinal))
                return Page(node.Children, relPath);
        }
        throw new InvalidOperationException($"Page '{relPath}' is not in the tree.");
    }

    private void WriteFile(string relPath, string content)
    {
        var full = Path.Combine(_docsDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private void WriteSidecar(string relPath, JsonObject fields)
    {
        var companion = new JsonObject
        {
            ["$schema"] = "https://agent-taskboard.local/schemas/wiki-document-companion.schema.json",
            ["schemaVersion"] = "wiki-document-companion/v1",
            ["source"] = new JsonObject { ["path"] = "docs/" + relPath, ["type"] = "markdown" },
        };
        foreach (var (key, value) in fields) companion[key] = value?.DeepClone();
        WriteFile(relPath + ".meta.json", companion.ToJsonString());
    }

    private JsonObject ReadSidecar(string relPath) =>
        (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(
            _docsDir, (relPath + ".meta.json").Replace('/', Path.DirectorySeparatorChar))))!;

    private ProjectDocsService BuildDocsService(TeamMemberCatalogue? teamMembers = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = ProjectName,
                ["WatchPaths:0:RootPath"] = _tempDir,
                ["WatchPaths:0:Path"] = Path.Combine(_tempDir, ".orchestrator", "jobs"),
            })
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        return new ProjectDocsService(
            scanner,
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            NullLogger<ProjectDocsService>.Instance,
            teamMembers: teamMembers);
    }
}
