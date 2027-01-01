using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Docs;
using AgentStudio.Operator;
using AgentStudio.Runner;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// CH-8 (decision CH-D3 option A): a chat <c>document.create</c> runs on one
/// click and leaves a Draft through <see cref="DossierAuthoringService"/>, the
/// service behind <c>studio-op doc</c>; Undo deletes the Draft; publishing is
/// a separate <c>document.publish</c> proposal that runs only after Approve;
/// <c>document.move</c> shows the approval block too. The tests drive the real
/// chat routes with a scripted model against a project checkout with a
/// <c>docs/</c> folder.
/// </summary>
public sealed class ChatDocumentActionTests : IDisposable
{
    private const string Project = "Project";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chat-documents-" + Guid.NewGuid().ToString("N"));
    private readonly string _repository;
    private readonly ScriptedRunner _runner = new();

    public ChatDocumentActionTests()
    {
        _repository = Path.Combine(_root, "repo");
        Directory.CreateDirectory(Path.Combine(_repository, "docs"));
        File.WriteAllText(Path.Combine(_repository, "docs", "README.md"), "# Docs\n");
        File.WriteAllText(Path.Combine(_repository, ".gitignore"), ".orchestrator/\n");
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch { /* best-effort */ }
    }

    [Fact]
    public async Task A_one_click_document_create_leaves_a_draft_off_the_published_list_and_undo_deletes_it()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        _runner.Reply = """
            I wrote the options up as a page.
            ```studio-action
            {"kind": "document.create", "args": {"title": "Export retention options", "body": "# Export retention options\n\n| Option | Cost |\n|---|---|\n| A | low |\n"}, "rationale": "You asked for a comparison."}
            ```
            """;
        var reply = await SendAsync(client, "Compare the export retention options");
        var proposal = reply.GetProperty("proposals")[0];
        Assert.Equal("proposed", proposal.GetProperty("status").GetString());
        Assert.False(proposal.GetProperty("requiresApproval").GetBoolean());
        Assert.True(proposal.GetProperty("undoable").GetBoolean());
        Assert.Contains("Draft document \"Export retention options\"", proposal.GetProperty("effect").GetString());
        // Nothing exists before the click.
        Assert.False(Directory.Exists(Path.Combine(_repository, "docs", "export-retention-options")));

        var id = proposal.GetProperty("id").GetString()!;
        using var first = await ApproveAsync(client, id);
        using var second = await ApproveAsync(client, id);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var executed = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposal");
        Assert.Equal("executed", executed.GetProperty("status").GetString());
        Assert.Equal("export-retention-options", executed.GetProperty("resultId").GetString());
        Assert.Equal("docs/export-retention-options/index.md", executed.GetProperty("resultPath").GetString());
        Assert.Matches("-W[0-9]+$", executed.GetProperty("resultKey").GetString());

        // One Draft, written by the shared Dossier service: status draft, column draft, the model's page.
        var descriptor = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(_repository, "docs", "export-retention-options", "workbench.json"))).RootElement;
        Assert.Equal("draft", descriptor.GetProperty("status").GetString());
        Assert.Contains("| A | low |", File.ReadAllText(Path.Combine(_repository, "docs", "export-retention-options", "index.md")));
        var listed = await DocumentAsync(client, "export-retention-options");
        Assert.Equal("draft", listed.GetProperty("column").GetString());
        // The person's audit names the chat context, not a card.
        var log = factory.Services.GetRequiredService<OperatorCoordinationStore>().Read(Project, 0);
        var entry = Assert.Single(log, item => item.AuditIds.Contains($"chat-proposal:{id}"));
        Assert.Empty(entry.CardKeys);

        using var undo = await client.PostAsync($"/api/runner/project:{Project}/orchestrator-chat/proposals/{id}/undo", null);
        Assert.Equal(HttpStatusCode.OK, undo.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(_repository, "docs", "export-retention-options")));
        Assert.Null(await DocumentOrNullAsync(client, "export-retention-options"));
        var undone = (await undo.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposal");
        Assert.NotEqual(JsonValueKind.Null, undone.GetProperty("undoneAt").ValueKind);
    }

    [Fact]
    public async Task Publish_is_a_separate_proposal_that_runs_only_after_approve_and_then_undo_is_refused()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        var (created, turnId) = await CreateDraftAsync(client, "Gate retry budget");

        // The Publish button stores a document.publish proposal on the same reply. It waits.
        using var publishClick = await PublishClickAsync(client, turnId, created);
        Assert.Equal(HttpStatusCode.OK, publishClick.StatusCode);
        var publish = (await publishClick.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposal");
        Assert.Equal(("proposed", true, "person"), (publish.GetProperty("status").GetString(),
            publish.GetProperty("requiresApproval").GetBoolean(), publish.GetProperty("origin").GetString()));
        Assert.Contains("moves it from Draft to documented", publish.GetProperty("effect").GetString());
        Assert.Equal("draft", (await DocumentAsync(client, created)).GetProperty("column").GetString());
        // A second click returns the waiting proposal instead of a second one.
        using var again = await PublishClickAsync(client, turnId, created);
        Assert.Equal(publish.GetProperty("id").GetString(),
            (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposal").GetProperty("id").GetString());
        // The proposal shows on the reply turn of the Draft, beside it.
        var transcript = await client.GetFromJsonAsync<JsonElement>($"/api/runner/project:{Project}/orchestrator-chat");
        var turn = transcript.GetProperty("turns").EnumerateArray().Single(item => item.GetProperty("id").GetString() == turnId);
        Assert.Contains(turn.GetProperty("proposals").EnumerateArray(),
            item => item.GetProperty("id").GetString() == publish.GetProperty("id").GetString());

        using var approved = await ApproveAsync(client, publish.GetProperty("id").GetString()!);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var published = await DocumentAsync(client, created);
        Assert.Equal(("documented", "current"), (published.GetProperty("status").GetString(), published.GetProperty("column").GetString()));
        Assert.Contains("Approved chat proposal", published.GetProperty("lifecycleHistory").EnumerateArray().Last()
            .GetProperty("note").GetString());

        // Undo of the create now refuses: the document is no longer a Draft.
        using var undo = await client.PostAsync(
            $"/api/runner/project:{Project}/orchestrator-chat/proposals/{turnId}-1/undo", null);
        Assert.Equal(HttpStatusCode.Conflict, undo.StatusCode);
        Assert.Equal("not-draft", (await undo.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.True(File.Exists(Path.Combine(_repository, "docs", created, "workbench.json")));

        // Publishing what is published is refused at the click.
        using var twice = await PublishClickAsync(client, turnId, created);
        Assert.Equal(HttpStatusCode.BadRequest, twice.StatusCode);
    }

    [Fact]
    public async Task A_document_move_shows_the_approval_block_and_moves_only_after_approve()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        var (created, _) = await CreateDraftAsync(client, "Retention guide", kind: "guide");
        _runner.Reply = $$$"""
            ```studio-action
            {"kind": "document.move", "args": {"document": "{{{created}}}", "to": "current"}, "rationale": "It is ready."}
            ```
            ```studio-action
            {"kind": "document.move", "args": {"document": "{{{created}}}", "to": "archived"}, "rationale": "Or drop it."}
            ```
            ```studio-action
            {"kind": "document.move", "args": {"document": "{{{created}}}", "to": "published"}}
            ```
            ```studio-action
            {"kind": "document.publish", "args": {"document": "no-such-document"}}
            ```
            """;
        var proposals = (await SendAsync(client, "Move the guide")).GetProperty("proposals").EnumerateArray().ToArray();

        Assert.All(proposals[..2], item =>
        {
            Assert.Equal("proposed", item.GetProperty("status").GetString());
            Assert.True(item.GetProperty("requiresApproval").GetBoolean());
        });
        Assert.Contains("from draft to current", proposals[0].GetProperty("effect").GetString());
        Assert.Equal("failed", proposals[2].GetProperty("status").GetString());
        Assert.Contains("has no state published", proposals[2].GetProperty("error").GetString());
        Assert.Equal("failed", proposals[3].GetProperty("status").GetString());
        Assert.Equal("draft", (await DocumentAsync(client, created)).GetProperty("state").GetString());

        using var rejected = await client.PostAsync(
            $"/api/runner/project:{Project}/orchestrator-chat/proposals/{proposals[1].GetProperty("id").GetString()}/reject", null);
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Equal("draft", (await DocumentAsync(client, created)).GetProperty("state").GetString());

        using var approved = await ApproveAsync(client, proposals[0].GetProperty("id").GetString()!);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var moved = await DocumentAsync(client, created);
        Assert.Equal(("current", "current"), (moved.GetProperty("state").GetString(), moved.GetProperty("column").GetString()));
    }

    [Fact]
    public async Task The_shared_delete_route_needs_the_revision_and_refuses_a_published_dossier()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        using var create = await client.PostAsJsonAsync($"/api/projects/{Project}/dossiers", new { title = "Terminal draft" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var revision = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revision").GetString()!;

        using var noRevision = await client.DeleteAsync($"/api/projects/{Project}/dossiers/terminal-draft");
        Assert.Equal(HttpStatusCode.PreconditionRequired, noRevision.StatusCode);
        using var stale = await client.DeleteAsync($"/api/projects/{Project}/dossiers/terminal-draft?expectedRevision=0000");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var deleted = await client.DeleteAsync(
            $"/api/projects/{Project}/dossiers/terminal-draft?expectedRevision={Uri.EscapeDataString(revision)}");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(_repository, "docs", "terminal-draft")));

        var (published, turnId) = await CreateDraftAsync(client, "Published page");
        using var click = await PublishClickAsync(client, turnId, published);
        using var approve = await ApproveAsync(client,
            (await click.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposal").GetProperty("id").GetString()!);
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        var current = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{Project}/dossiers/{published}");
        using var refused = await client.DeleteAsync(
            $"/api/projects/{Project}/dossiers/{published}?expectedRevision={Uri.EscapeDataString(current.GetProperty("revision").GetString()!)}");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("not-draft", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Create_undo_and_publish_from_chat_are_backend_commits_and_leave_the_checkout_clean()
    {
        Git("init", "-q");
        Git("add", "--", "docs", ".gitignore");
        Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "initial");
        using var factory = CreateFactory();
        using var client = Client(factory);

        var (undone, undoTurn) = await CreateDraftAsync(client, "Undone draft");
        Assert.Equal(2, CommitCount());
        Assert.Contains("docs/undone-draft/workbench.json", Git("show", "--name-only", "--format=", "HEAD"));
        using var undo = await client.PostAsync($"/api/runner/project:{Project}/orchestrator-chat/proposals/{undoTurn}-1/undo", null);
        Assert.Equal(HttpStatusCode.OK, undo.StatusCode);
        Assert.Equal(3, CommitCount());
        Assert.Contains($"delete draft", Git("log", "-1", "--format=%s"));
        Assert.Empty(Git("ls-files", "--", $"docs/{undone}"));

        var (kept, turnId) = await CreateDraftAsync(client, "Kept draft");
        using var click = await PublishClickAsync(client, turnId, kept);
        Assert.Equal(4, CommitCount());
        using var approve = await ApproveAsync(client,
            (await click.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposal").GetProperty("id").GetString()!);
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        Assert.Equal(5, CommitCount());
        Assert.Contains("Agent-Studio-Operation: managed-write", Git("log", "-1", "--format=%B"));
        Assert.Empty(Git("status", "--porcelain"));
    }

    // ---- helpers -----------------------------------------------------------

    private async Task<(string Id, string TurnId)> CreateDraftAsync(HttpClient client, string title, string? kind = null)
    {
        var args = kind is null
            ? $$"""{"title": "{{title}}", "body": "# {{title}}\n"}"""
            : $$"""{"title": "{{title}}", "body": "# {{title}}\n", "kind": "{{kind}}"}""";
        _runner.Reply = $"Here is the page.\n```studio-action\n{{\"kind\": \"document.create\", \"args\": {args}}}\n```\n";
        var reply = await SendAsync(client, $"Write {title}");
        var turnId = reply.GetProperty("id").GetString()!;
        using var approved = await ApproveAsync(client, $"{turnId}-1");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var proposal = (await approved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposal");
        Assert.Equal("executed", proposal.GetProperty("status").GetString());
        return (proposal.GetProperty("resultId").GetString()!, turnId);
    }

    private static Task<HttpResponseMessage> PublishClickAsync(HttpClient client, string turnId, string document)
        => client.PostAsJsonAsync($"/api/runner/project:{Project}/orchestrator-chat/actions", new
        {
            kind = "document.publish",
            args = new { document },
            turnId,
            rationale = "Publish button on the Draft in chat.",
        });

    private static async Task<JsonElement> DocumentAsync(HttpClient client, string id)
        => await DocumentOrNullAsync(client, id) ?? throw new Xunit.Sdk.XunitException($"Document {id} is not listed.");

    /// <summary>The document as the Documents list reads it (GET /api/workbenches, every section).</summary>
    private static async Task<JsonElement?> DocumentOrNullAsync(HttpClient client, string id)
    {
        var overview = await client.GetFromJsonAsync<JsonElement>($"/api/workbenches?project={Project}");
        foreach (var item in overview.GetProperty("items").EnumerateArray())
        {
            var workbench = item.GetProperty("workbench");
            if (workbench.GetProperty("id").GetString() == id) return workbench.Clone();
        }
        return null;
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, string text)
    {
        using var response = await client.PostAsJsonAsync($"/api/runner/project:{Project}/orchestrator-chat", new { text });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reply");
    }

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, string proposalId)
        => client.PostAsync($"/api/runner/project:{Project}/orchestrator-chat/proposals/{proposalId}/approve", null);

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    private WebApplicationFactory<Program> CreateFactory()
    {
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, settings) => settings.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = Path.Combine(_repository, ".orchestrator"),
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:RootPath"] = _repository,
                ["WatchPaths:0:Path"] = Path.Combine(_repository, ".orchestrator", "jobs"),
                ["ReviewDecisionOrchestrator:Enabled"] = "false",
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<OrchestratorRunner>();
                services.AddSingleton<OrchestratorRunner>(_runner);
            });
        });
        factory.Services.GetRequiredService<TaskStateMachine>().EnsureStateFoldersAndMigrate();
        return factory;
    }

    private int CommitCount() => int.Parse(Git("rev-list", "--count", "HEAD").Trim());

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repository, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException(error);
        return output;
    }

    /// <summary>A model that returns a scripted reply on every CLI route.</summary>
    private sealed class ScriptedRunner() : OrchestratorRunner(NullLogger<OrchestratorRunner>.Instance, null, null, null)
    {
        public string Reply { get; set; } = "Answer";

        public override Task<OrchestratorDecisionResult> DecideCodexAsync(
            string prompt, string model, string? thinkingLevel, string workingDirectory,
            CancellationToken ct = default, string? projectName = null, string? watchPath = null)
            => Task.FromResult(new OrchestratorDecisionResult(true, Reply, model, null, null, null));

        public override Task<OrchestratorDecisionResult> DecideWithCliAsync(
            string cliType, string prompt, string? model, string? thinkingLevel, string workingDirectory,
            CancellationToken ct = default)
            => Task.FromResult(new OrchestratorDecisionResult(true, Reply, model ?? "", null, null, null));
    }
}
