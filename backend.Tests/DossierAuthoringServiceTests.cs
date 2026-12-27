using AgentStudio.DecisionRecords;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Tags;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// clock-independent: the fixture descriptors carry a fixed updatedAt that is only stored, never compared with now.
namespace AgentStudio.Tests;

/// <summary>
/// AGT-4761: Dossier authoring from the terminal. Create, publish, set and
/// move write through the managed write path the other Dossier writes use,
/// and each refusal leaves the files as they were. The routine tests use a
/// plain folder, where that path writes without a commit; the one
/// machine-bound test proves the commits in a real git repository.
/// </summary>
public sealed class DossierAuthoringServiceTests : IDisposable
{
    private const string Actor = "service-account:operator";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dossier-authoring-" + Guid.NewGuid().ToString("N"));

    public DossierAuthoringServiceTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "docs"));
        File.WriteAllText(Path.Combine(_root, "docs", "README.md"), "# Docs\n");
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, true);
        }
        catch { /* best-effort */ }
    }

    [Fact]
    public void Embedded_decisions_use_explicit_state_and_apply_audited_changes()
    {
        WriteDossier("review", "PRO-W1", descriptor =>
        {
            descriptor["goals"] = JsonNode.Parse("""["PRO-G1", "PRO-G2"]""");
            descriptor["openDecisions"] = JsonNode.Parse("""
                [
                  {"id":"D1","title":"Retry","options":{"A":"Once","B":"Twice"},"recommended":"A"},
                  {"id":"D2","status":"assumed","assumedOption":"B"},
                  {"id":"D3","status":"superseded"}
                ]
                """);
            descriptor["decisions"] = JsonNode.Parse("""[{"id":"D2"}, {"id":"D4","selectedOption":"A"}]""");
        });
        var (catalogue, dossiers) = Services(out var records);
        WorkbenchListItem Read() => catalogue.List("Project", includeHistory: true)!.Items.Single();
        DocumentDecisionEntry Entry(string id) => Read().DecisionEntries!.Single(entry => entry.Id == id);
        DossierWriteResult Change(DocumentDecisionChange request) =>
            dossiers.ChangeDecision("Project", "review", request with { ExpectedRevision = Read().DecisionRevision }, Actor);

        Assert.Equal((1, 1), (Read().OpenDecisionCount, Read().AssumedDecisionCount));
        Assert.Equal("superseded", Entry("D3").Status);
        Assert.Equal("decided", Entry("D4").Status);
        Assert.True(Change(new() { Action = "edit", DecisionId = "D1", Title = "Retry budget" }).Success);
        Assert.Equal("Retry budget", Entry("D1").Title);
        Assert.Null(Entry("D1").History);
        Assert.True(Change(new() { Action = "edit", DecisionId = "D2", Question = "Which budget?" }).Success);
        Assert.Null(Entry("D2").History);
        var before = Read().DecisionRevision;
        Assert.False(Change(new() { Action = "confirm-assumed", DecisionIds = ["D2", "D4"] }).Success);
        Assert.Equal(before, Read().DecisionRevision);

        Assert.True(Change(new() { Action = "confirm-assumed", DecisionIds = ["D2"] }).Success);
        Assert.Equal(("decided", "B", Actor), (Entry("D2").Status, Entry("D2").SelectedOption, Entry("D2").ConfirmedBy));
        Assert.True(Change(new() { Action = "decide", DecisionId = "D1" }).Success);
        Assert.Equal("A", Entry("D1").SelectedOption);
        var original = Assert.Single(records.List("dossier", Read().EntryPath, "D1", "Project"));
        Assert.Equal("A", original.Choice);
        Assert.Empty(records.List("dossier", Read().EntryPath, "D4", "Project"));
        Assert.Null(Entry("D1").DecisionId);
        Assert.False(Change(new() { Action = "decide", DecisionId = "D1", Option = "B" }).Success);

        Assert.True(Change(new() { Action = "edit", DecisionId = "D1", Title = "Retry limit", Reason = "Use product terminology." }).Success);
        var edit = Entry("D1").History![1]!;
        Assert.Equal(("edited", Actor, "Use product terminology."),
            ((string?)edit["state"], (string?)edit["editedBy"], (string?)edit["note"]));
        Assert.Equal("Retry budget", (string?)edit["changes"]!["title"]!["from"]);
        Assert.Equal("Retry limit", (string?)edit["changes"]!["title"]!["to"]);
        Assert.NotEmpty((string?)edit["editedAt"] ?? "");
        Assert.True(Change(new() { Action = "reopen", DecisionId = "D1", Reason = "Reconsider." }).Success);
        Assert.Equal("open", Entry("D1").Status);
        Assert.Null(Entry("D1").SelectedOption);
        Assert.Equal("reopened", (string?)Entry("D1").History![2]!["state"]);
        var replay = dossiers.AssumeFromAcceptedCard(new TaskInfo
        {
            ProjectName = "Project", Key = "PRO-4", State = TaskStates.Completed,
            Dossier = new() { Path = "docs/review/index.html", Decision = "D1" },
        }, Actor, DateTime.UnixEpoch);
        Assert.True(replay is { Success: true, Changed: false }, replay?.Error);
        Assert.Equal("open", Entry("D1").Status);
        Assert.True(Change(new() { Action = "decide", DecisionId = "D1", Option = "B" }).Success);
        Assert.True(Change(new() { Action = "supersede", DecisionId = "D1", ReplacementId = "D5" }).Success);
        Assert.Equal(("superseded", "D5", "B"), (Entry("D1").Status, Entry("D1").SupersededBy, Entry("D1").SelectedOption));
        Assert.Equal(("open", "D1", null), (Entry("D5").Status, Entry("D5").Supersedes, Entry("D5").SelectedOption));
        var superseded = Assert.Single(records.List("dossier", Read().EntryPath, "D1", "Project"));
        Assert.Equal(original.Id, superseded.Id);
        Assert.Equal(["PRO-G1", "PRO-G2"], superseded.Places.GoalKeys);
        Assert.Equal(StudioDecisionStatuses.Overridden, superseded.Status);
        Assert.Equal("B", superseded.Choice);
        Assert.Equal(StudioDecisionStatuses.Open, Assert.Single(records.List("dossier", Read().EntryPath, "D5")).Status);
        Assert.DoesNotContain(original.Id, File.ReadAllText(Path.Combine(_root, "docs/review/workbench.json")));
    }

    // --- create ---------------------------------------------------------------

    [Fact]
    public void Create_commits_a_draft_folder_with_a_key_and_an_index_md_the_catalogue_lists()
    {
        var (catalogue, dossiers) = Services();

        var result = dossiers.Create("Project", new CreateDossierRequest
        {
            Title = "Gate retry budget", Kind = "decision", Area = "gates-and-review", Tags = ["incident"],
        }, Actor);

        Assert.True(result.Success, result.Error);
        Assert.Equal("gate-retry-budget", result.Id);
        Assert.Equal("docs/gate-retry-budget/index.md", result.Path);
        Assert.Matches("^[A-Z0-9]+-W[0-9]+$", result.Key);
        Assert.Equal(("draft", "decision", "draft", "draft"), (result.Status, result.Kind, result.State, result.Column));
        Assert.Equal(["gates-and-review", "incident"], result.Tags);
        Assert.False(string.IsNullOrEmpty(result.Revision));
        Assert.Equal("# Gate retry budget\n\nGate retry budget\n", File.ReadAllText(Folder("gate-retry-budget", "index.md")));

        var item = Assert.Single(catalogue.List("Project")!.Items, candidate => candidate.Id == "gate-retry-budget");
        Assert.True(item.Valid, item.Error);
        Assert.Equal(("draft", "decision", "draft", "draft", DossierEntryFormats.Markdown),
            (item.Status, item.Kind, item.State, item.Column, item.EntryFormat));
        Assert.Equal(result.Key, item.Key);
        var history = Assert.Single(item.LifecycleHistory!);
        Assert.Equal((Actor, "Created as a draft."), (history.EditedBy, history.Note));
        Assert.Equal(result.Revision, catalogue.Read("Project", "gate-retry-budget")!.Fingerprint);
    }

    [Fact]
    public void Create_issues_a_new_key_above_every_existing_one()
    {
        WriteDossier("older", key: "PRO-W41");
        var (_, dossiers) = Services();

        var result = dossiers.Create("Project", new CreateDossierRequest { Title = "Newer" }, Actor);

        Assert.True(result.Success, result.Error);
        Assert.EndsWith("-W42", result.Key);
    }

    [Theory]
    [InlineData("docs/taken/notes.txt")]
    [InlineData("docs/operations/taken/workbench.json")]
    public void Create_refuses_a_slug_collision_and_never_overwrites(string existing)
    {
        var path = Path.Combine(_root, existing.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "keep me");
        var (_, dossiers) = Services();

        var result = dossiers.Create("Project", new CreateDossierRequest { Title = "Taken", Slug = "taken" }, Actor);

        Assert.False(result.Success);
        Assert.Equal("slug-taken", result.ErrorCode);
        Assert.Equal("keep me", File.ReadAllText(path));
        Assert.Equal(StatusCodes.Status409Conflict, StatusOf(result));
    }

    [Theory]
    [InlineData("", null, null, null, "validation")]
    [InlineData("Title", "epic", null, null, "unknown-kind")]
    [InlineData("Title", "report", null, null, "unknown-kind")]
    [InlineData("Title", null, "incident", null, "unknown-area")]
    [InlineData("Title", null, "no-such-area", null, "unknown-area")]
    [InlineData("Title", null, null, "no-such-tag", "unknown-tag")]
    [InlineData("Title", null, null, "gates-and-review", "validation")]
    public void Create_validates_title_kind_area_and_tags_before_any_write(
        string title, string? kind, string? area, string? tag, string expected)
    {
        var (_, dossiers) = Services();

        var result = dossiers.Create("Project", new CreateDossierRequest
        {
            Title = title, Kind = kind, Area = area, Tags = tag is null ? null : [tag],
        }, Actor);

        Assert.False(result.Success);
        Assert.Equal(expected, result.ErrorCode);
        Assert.Equal(["README.md"], Directory.EnumerateFileSystemEntries(Path.Combine(_root, "docs")).Select(Path.GetFileName));
        if (expected == "unknown-kind") Assert.Equal(DossierKinds.KindIds, result.Allowed);
        if (expected == "unknown-area") Assert.Contains("token-economy", result.Allowed!);
    }

    [Fact]
    public void Create_refuses_a_page_over_two_mebibytes_or_with_a_remote_script()
    {
        var (_, dossiers) = Services();

        var large = dossiers.Create("Project", new CreateDossierRequest
        {
            Title = "Large", Body = new string('x', DossierPagePolicy.MaxPageBytes + 1),
        }, Actor);
        var remote = dossiers.Create("Project", new CreateDossierRequest
        {
            Title = "Remote", Format = "html", Body = "<html><script src=\"https://cdn.example.com/x.js\"></script></html>",
        }, Actor);

        Assert.Equal("page-too-large", large.ErrorCode);
        Assert.Equal("remote-resource", remote.ErrorCode);
        Assert.Contains("https://cdn.example.com/x.js", remote.Error);
        Assert.False(Directory.Exists(Path.Combine(_root, "docs", "large")));
        Assert.False(Directory.Exists(Path.Combine(_root, "docs", "remote")));
    }

    // --- publish --------------------------------------------------------------

    [Fact]
    public void Publish_replaces_the_page_switches_the_format_and_removes_the_old_entry()
    {
        var (catalogue, dossiers) = Services();
        var created = dossiers.Create("Project", new CreateDossierRequest { Title = "Runbook" }, Actor);

        var result = dossiers.PublishPage("Project", created.Id, new PublishDossierPageRequest
        {
            Format = "html", Content = "<!doctype html><h1>Runbook</h1><script>console.log(1)</script>",
            ExpectedRevision = created.Revision,
        }, Actor);

        Assert.True(result.Success, result.Error);
        Assert.Equal("docs/runbook/index.html", result.Path);
        Assert.NotEqual(created.Revision, result.Revision);
        Assert.False(File.Exists(Folder("runbook", "index.md")));
        var item = Assert.Single(catalogue.List("Project")!.Items, candidate => candidate.Id == "runbook");
        Assert.Equal((DossierEntryFormats.Html, "docs/runbook/index.html"), (item.EntryFormat, item.EntryPath));
        Assert.Equal(result.Revision, catalogue.Read("Project", "runbook")!.Fingerprint);
    }

    [Fact]
    public void Publish_refuses_a_stale_or_missing_revision_and_a_remote_stylesheet_without_writing()
    {
        var (_, dossiers) = Services();
        var created = dossiers.Create("Project", new CreateDossierRequest { Title = "Runbook" }, Actor);
        var before = File.ReadAllText(Folder("runbook", "index.md"));

        var stale = dossiers.PublishPage("Project", "runbook",
            new PublishDossierPageRequest { Format = "markdown", Content = "# New", ExpectedRevision = "0000" }, Actor);
        var missing = dossiers.PublishPage("Project", "runbook",
            new PublishDossierPageRequest { Format = "markdown", Content = "# New" }, Actor);
        var remote = dossiers.PublishPage("Project", "runbook", new PublishDossierPageRequest
        {
            Format = "html", ExpectedRevision = created.Revision,
            Content = "<link href='//fonts.example.com/a.css' rel='stylesheet'><h1>x</h1>",
        }, Actor);

        Assert.Equal("stale-revision", stale.ErrorCode);
        Assert.Equal(created.Revision, stale.Revision);
        Assert.Equal("revision-required", missing.ErrorCode);
        Assert.Equal("remote-resource", remote.ErrorCode);
        Assert.Equal(before, File.ReadAllText(Folder("runbook", "index.md")));
        Assert.Equal(StatusCodes.Status409Conflict, StatusOf(stale));
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(remote));
    }

    // --- set ------------------------------------------------------------------

    [Fact]
    public void Set_replaces_the_area_keeps_facets_and_sets_title_and_summary()
    {
        var (catalogue, dossiers) = Services();
        var created = dossiers.Create("Project", new CreateDossierRequest
        {
            Title = "Budget", Area = "observation", Tags = ["incident"],
        }, Actor);

        var result = dossiers.SetFields("Project", created.Id, new SetDossierFieldsRequest
        {
            Area = "token-economy", Title = "Token budget", Summary = "How much a run may spend.",
            ExpectedRevision = created.Revision,
        }, Actor);

        Assert.True(result.Success, result.Error);
        Assert.Equal(["token-economy", "incident"], result.Tags);
        var item = Assert.Single(catalogue.List("Project")!.Items, candidate => candidate.Id == "budget");
        Assert.Equal(("Token budget", "How much a run may spend."), (item.Title, item.Summary));
        Assert.Equal(["token-economy", "incident"], item.Tags);
    }

    [Fact]
    public void Set_refuses_an_unknown_area_and_a_stale_revision_without_writing()
    {
        var (_, dossiers) = Services();
        var created = dossiers.Create("Project", new CreateDossierRequest { Title = "Budget" }, Actor);
        var before = File.ReadAllText(Folder("budget", "workbench.json"));

        var unknown = dossiers.SetFields("Project", "budget",
            new SetDossierFieldsRequest { Area = "not-an-area", ExpectedRevision = created.Revision }, Actor);
        var stale = dossiers.SetFields("Project", "budget",
            new SetDossierFieldsRequest { Title = "Other", ExpectedRevision = "stale" }, Actor);
        var missingDossier = dossiers.SetFields("Project", "missing",
            new SetDossierFieldsRequest { Title = "Other", ExpectedRevision = created.Revision }, Actor);

        Assert.Equal("unknown-area", unknown.ErrorCode);
        Assert.Equal("stale-revision", stale.ErrorCode);
        Assert.Equal("not-found", missingDossier.ErrorCode);
        Assert.Equal(before, File.ReadAllText(Folder("budget", "workbench.json")));
        Assert.Equal(StatusCodes.Status404NotFound, StatusOf(missingDossier));
    }

    [Fact]
    public void Set_kind_maps_the_state_records_the_reason_and_needs_one_to_replace_a_kind()
    {
        var (catalogue, dossiers) = Services();
        var created = dossiers.Create("Project", new CreateDossierRequest { Title = "Spend audit", Kind = "research" }, Actor);
        var moved = dossiers.Move("Project", created.Id,
            new MoveDossierRequest { To = "in-progress", Reason = "Measuring started.", ExpectedRevision = created.Revision }, Actor);
        Assert.True(moved.Success, moved.Error);

        var withoutReason = dossiers.SetFields("Project", created.Id,
            new SetDossierFieldsRequest { Kind = "plan", ExpectedRevision = moved.Revision }, Actor);
        var asPlan = dossiers.SetFields("Project", created.Id,
            new SetDossierFieldsRequest { Kind = "plan", Reason = "The audit became a plan.", ExpectedRevision = moved.Revision }, Actor);

        Assert.Equal("reason-required", withoutReason.ErrorCode);
        Assert.True(asPlan.Success, asPlan.Error);
        Assert.Equal(("plan", "proposed", "proposed", "decision-pending"), (asPlan.Kind, asPlan.State, asPlan.Column, asPlan.Status));
        var item = Assert.Single(catalogue.List("Project")!.Items, candidate => candidate.Id == "spend-audit");
        var last = item.LifecycleHistory![^1];
        Assert.Equal(("proposed", "The audit became a plan.", Actor), (last.State, last.Note, last.EditedBy));

        var toGuide = dossiers.SetFields("Project", created.Id,
            new SetDossierFieldsRequest { Kind = "guide", Reason = "Wrong kind.", ExpectedRevision = asPlan.Revision }, Actor);
        Assert.Equal("state-required", toGuide.ErrorCode);
        Assert.Equal(["draft", "current", "archived"], toGuide.Allowed);
    }

    // --- move -----------------------------------------------------------------

    [Fact]
    public void Move_writes_the_status_and_appends_the_reason_to_the_history()
    {
        var (catalogue, dossiers) = Services();
        var created = dossiers.Create("Project", new CreateDossierRequest { Title = "Retention" }, Actor);

        var result = dossiers.Move("Project", created.Id,
            new MoveDossierRequest { To = "documented", Reason = "Shipped with AGT-1.", ExpectedRevision = created.Revision }, Actor);

        Assert.True(result.Success, result.Error);
        Assert.Equal(("documented", "current"), (result.Status, result.Column));
        var item = Assert.Single(catalogue.List("Project", includeHistory: true)!.Items, candidate => candidate.Id == "retention");
        Assert.Equal("documented", item.Status);
        Assert.Equal(["draft", "documented"], item.LifecycleHistory!.Select(entry => entry.State));
        Assert.Equal("Shipped with AGT-1.", item.LifecycleHistory![^1].Note);
        Assert.Empty(catalogue.List("Project")!.Items.Where(candidate => candidate.Id == "retention"));
    }

    [Fact]
    public void Move_refuses_a_missing_reason_a_state_the_kind_lacks_and_a_stale_revision()
    {
        var (_, dossiers) = Services();
        var created = dossiers.Create("Project", new CreateDossierRequest { Title = "Choice", Kind = "decision" }, Actor);
        var before = File.ReadAllText(Folder("choice", "workbench.json"));

        var noReason = dossiers.Move("Project", "choice",
            new MoveDossierRequest { To = "open", ExpectedRevision = created.Revision }, Actor);
        var notInKind = dossiers.Move("Project", "choice",
            new MoveDossierRequest { To = "documented", Reason = "Done.", ExpectedRevision = created.Revision }, Actor);
        var stale = dossiers.Move("Project", "choice",
            new MoveDossierRequest { To = "open", Reason = "Ready.", ExpectedRevision = "stale" }, Actor);

        Assert.Equal("reason-required", noReason.ErrorCode);
        Assert.Equal("state-not-in-kind", notInKind.ErrorCode);
        Assert.Equal(["draft", "open", "decided", "superseded"], notInKind.Allowed);
        Assert.Contains("draft, open, decided, superseded", notInKind.Error);
        Assert.Equal("stale-revision", stale.ErrorCode);
        Assert.Equal(before, File.ReadAllText(Folder("choice", "workbench.json")));
        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(noReason));
    }

    [Fact]
    public void Move_to_archived_and_an_existing_dossier_without_a_kind_both_work()
    {
        WriteDossier("legacy", key: "PRO-W3");
        var (catalogue, dossiers) = Services();
        var revision = catalogue.Read("Project", "legacy")!.Fingerprint;

        var result = dossiers.Move("Project", "legacy",
            new MoveDossierRequest { To = "archived", Reason = "Superseded by AGT-W9.", ExpectedRevision = revision }, Actor);

        Assert.True(result.Success, result.Error);
        Assert.Equal(("archived", "archived", null), (result.Status, result.Column, result.Kind));
    }

    // --- the commit path in a real repository ---------------------------------

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Every_write_is_one_managed_commit_and_leaves_the_checkout_clean()
    {
        File.WriteAllText(Path.Combine(_root, ".gitignore"), ".orchestrator/\n");
        Git("init", "-q");
        Git("add", "--", "docs", ".gitignore");
        Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "initial");
        var (_, dossiers) = Services();

        var created = dossiers.Create("Project", new CreateDossierRequest { Title = "Retention", Area = "retention" }, Actor);
        Assert.True(created.Success, created.Error);
        Assert.Equal(2, CommitCount());
        Assert.Equal(created.CommitSha, Git("rev-parse", "HEAD").Trim());
        Assert.Equal("docs/retention/index.md\ndocs/retention/workbench.json\n",
            Git("show", "--name-only", "--format=", "HEAD"));
        var published = dossiers.PublishPage("Project", "retention",
            new PublishDossierPageRequest { Format = "html", Content = "<h1>Retention</h1>", ExpectedRevision = created.Revision }, Actor);
        var moved = dossiers.Move("Project", "retention",
            new MoveDossierRequest { To = "documented", Reason = "Shipped.", ExpectedRevision = published.Revision }, Actor);
        var refused = dossiers.Create("Project", new CreateDossierRequest { Title = "Retention" }, Actor);

        Assert.True(published.Success && moved.Success, published.Error ?? moved.Error);
        Assert.Equal("slug-taken", refused.ErrorCode);
        Assert.Equal(4, CommitCount());
        Assert.Empty(Git("status", "--porcelain"));
        Assert.Contains("Agent-Studio-Operation: managed-write", Git("log", "-1", "--format=%B"));
    }

    // --- catalogue compatibility ------------------------------------------------

    [Fact]
    public void An_unknown_stored_kind_reads_as_absent_and_keeps_the_dossier_valid()
    {
        WriteDossier("improvement", key: "PRO-W5", extra: descriptor => descriptor["kind"] = "improvement");
        var (catalogue, _) = Services();

        var item = Assert.Single(catalogue.List("Project")!.Items);

        Assert.True(item.Valid, item.Error);
        Assert.Null(item.Kind);
        Assert.Equal("in-delivery", item.Column);
        Assert.Equal(DossierEntryFormats.Html, item.EntryFormat);
    }

    private int StatusOf(DossierWriteResult result) =>
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(DossierAuthoringEndpoints.HttpResult(result)).StatusCode!.Value;

    private string Folder(string id, string file) => Path.Combine(_root, "docs", id, file);

    private void WriteDossier(string id, string key, Action<JsonObject>? extra = null)
    {
        var folder = Path.Combine(_root, "docs", id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.html"), $"<h1>{id}</h1>");
        var descriptor = new JsonObject
        {
            ["schemaVersion"] = 1, ["id"] = id, ["key"] = key, ["title"] = id, ["summary"] = "Summary",
            ["entrypoint"] = "index.html", ["status"] = "decided", ["updatedAt"] = "2026-12-01T10:00:00Z",
        };
        extra?.Invoke(descriptor);
        File.WriteAllText(Path.Combine(folder, "workbench.json"), descriptor.ToJsonString());
    }

    private int CommitCount() => int.Parse(Git("rev-list", "--count", "HEAD").Trim());

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _root, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException(error);
        return output;
    }

    private (WorkbenchCatalogueService, DossierAuthoringService) Services() => Services(out _);

    private (WorkbenchCatalogueService Catalogue, DossierAuthoringService Authoring) Services(out StudioDecisionStore records)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, ".orchestrator"),
            ["WatchPaths:0:Name"] = "Project",
            ["WatchPaths:0:RootPath"] = _root,
            ["WatchPaths:0:Path"] = Path.Combine(_root, ".orchestrator", "jobs"),
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        registry.EnsureProjectForStorage(Path.Combine(_root, ".orchestrator", "jobs"), "Project", DefaultWorkspace.Id);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var catalogue = new WorkbenchCatalogueService(scanner, registry, git, configuration: config);
        var areas = new AreaRegistryService(
            new TagRegistryService(NullLogger<TagRegistryService>.Instance, config),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config));
        records = new StudioDecisionStore(config, registry);
        return (catalogue, new DossierAuthoringService(catalogue, areas, new ManagedRepositoryMutationService(git), decisions: records));
    }
}
