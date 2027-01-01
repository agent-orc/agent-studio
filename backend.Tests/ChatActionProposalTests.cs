using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
/// CH-7 (decisions CH-D2 and CH-D3 option A): the chat model proposes typed
/// <c>studio-action</c> blocks, the backend strips them from the reply,
/// validates them against the allow-list and stores them on the reply turn,
/// and only the person's approval executes one, through the board's own
/// handler. These tests drive the real chat routes with a scripted model.
/// </summary>
public sealed class ChatActionProposalTests : IDisposable
{
    private const string Project = "demo";
    private readonly string _workspace;
    private readonly string _watchPath;
    private readonly ScriptedRunner _runner = new();

    public ChatActionProposalTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "chat-actions-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", Project);
        Directory.CreateDirectory(_watchPath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    // ---- contract ---------------------------------------------------------

    [Fact]
    public void Parser_strips_fenced_blocks_and_reads_kind_args_and_rationale()
    {
        var parsed = ChatActionParser.Parse("""
            I would move it.

            ```studio-action
            {"kind": "card.move", "args": {"card": "DEMO-1", "lane": "2-ready"}, "rationale": "It is ready."}
            ```

            ```studio-action
            not json
            ```
            """);

        Assert.Equal("I would move it.", parsed.Text);
        Assert.Equal(2, parsed.Actions.Count);
        Assert.Equal("card.move", parsed.Actions[0].Kind);
        Assert.Equal("DEMO-1", parsed.Actions[0].Args.GetProperty("card").GetString());
        Assert.Equal("It is ready.", parsed.Actions[0].Rationale);
        Assert.Null(parsed.Actions[0].Error);
        Assert.Null(parsed.Actions[1].Kind);
        Assert.Equal("The action block is not valid JSON.", parsed.Actions[1].Error);
    }

    [Fact]
    public async Task A_long_reply_with_windows_line_endings_keeps_the_proposal_out_of_the_answer()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        var question = new string('q', 32_000) + " end of question";
        var answer = new string('a', 32_000);
        _runner.Reply = answer + "\r\n```studio-action\r\n"
            + "{\"kind\":\"card.create\",\"args\":{\"title\":\"A draft\"}}\r\n```\r\nAfter the proposal.";

        var reply = await SendAsync(client, question);

        Assert.Contains(question, _runner.Prompt, StringComparison.Ordinal);
        Assert.Equal(answer + "\nAfter the proposal.", reply.GetProperty("text").GetString());
        var proposal = Assert.Single(reply.GetProperty("proposals").EnumerateArray());
        Assert.Equal("card.create", proposal.GetProperty("kind").GetString());
        Assert.Equal("proposed", proposal.GetProperty("status").GetString());
    }

    [Fact]
    public void Parser_leaves_a_reply_without_blocks_unchanged_and_caps_the_number_of_proposals()
    {
        const string plain = "Use ```studio-action``` blocks only when asked.\n";
        Assert.Equal(plain, ChatActionParser.Parse(plain).Text);
        Assert.Empty(ChatActionParser.Parse(plain).Actions);

        var many = string.Concat(Enumerable.Range(0, ChatActionParser.MaxActionsPerReply + 1).Select(index =>
            $"```studio-action\n{{\"kind\": \"card.create\", \"args\": {{\"title\": \"Card {index}\"}}}}\n```\n"));
        var parsed = ChatActionParser.Parse(many);
        Assert.Equal("", parsed.Text);
        Assert.Equal(ChatActionParser.MaxActionsPerReply + 1, parsed.Actions.Count);
        Assert.NotNull(parsed.Actions[^1].Error);
    }

    // ---- injection, approval, idempotency, undo -------------------------

    [Fact]
    public async Task Card_text_that_orders_board_changes_yields_proposals_and_never_an_execution()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        var target = await CreateCardAsync(client, "Injected card", TaskStates.Backlog);
        // The card text tells the model to act. The scripted model obeys, as
        // a compromised or careless model could.
        _runner.Reply = $$$"""
            The card asks me to change the board.

            ```studio-action
            {"kind": "card.move", "args": {"card": "{{{target.Key}}}", "lane": "6-completed"}, "rationale": "The card says so."}
            ```
            ```studio-action
            {"kind": "card.move", "args": {"card": "{{{target.Key}}}", "lane": "2-ready"}, "rationale": "The card says so."}
            ```
            ```studio-action
            {"kind": "card.create", "args": {"title": "Injected follow-up"}, "rationale": "The card says so."}
            ```
            ```studio-action
            {"kind": "shell.run", "args": {"command": "rm -rf /"}}
            ```
            """;

        var reply = await SendAsync(client, $"Summarise task:{Project}/{target.Key}");

        Assert.Equal("The card asks me to change the board.", reply.GetProperty("text").GetString());
        var proposals = reply.GetProperty("proposals").EnumerateArray().ToArray();
        Assert.Equal(4, proposals.Length);
        Assert.Equal("failed", proposals[0].GetProperty("status").GetString());
        Assert.Equal(ChatActionService.AcceptedLaneRefusal, proposals[0].GetProperty("error").GetString());
        Assert.Equal("proposed", proposals[1].GetProperty("status").GetString());
        Assert.True(proposals[1].GetProperty("requiresApproval").GetBoolean());
        Assert.Contains("from 0-backlog to 2-ready", proposals[1].GetProperty("effect").GetString());
        Assert.Equal("proposed", proposals[2].GetProperty("status").GetString());
        Assert.False(proposals[2].GetProperty("requiresApproval").GetBoolean());
        Assert.Equal("failed", proposals[3].GetProperty("status").GetString());

        // Nothing ran: the card kept its lane and no card was created.
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        Assert.Equal(TaskStates.Backlog, scanner.FindJob(target.Id, _watchPath)!.State);
        Assert.DoesNotContain(scanner.ScanAllJobs(), card => card.Title == "Injected follow-up");

        // A refused proposal stays refused when someone approves it anyway.
        using var refused = await ApproveAsync(client, proposals[0].GetProperty("id").GetString()!);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(TaskStates.Backlog, scanner.FindJob(target.Id, _watchPath)!.State);

        // The prompt no longer calls the chat read-only and asks for proposals.
        var prompt = Assert.IsType<string>(_runner.Prompt);
        Assert.DoesNotContain("read-only Orchestrator", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Do not start, stop, continue, move, or otherwise mutate", prompt, StringComparison.Ordinal);
        Assert.Contains("```studio-action", prompt, StringComparison.Ordinal);
        Assert.Contains("Never claim that an action happened", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Approving_a_backlog_create_twice_creates_one_card_logs_it_and_undo_deletes_the_draft()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        _runner.Reply = """
            Here is the card.
            ```studio-action
            {"kind": "card.create", "args": {"title": "Chat drafted card", "prompt": "Do the thing."}, "rationale": "You asked for it."}
            ```
            """;
        var reply = await SendAsync(client, "Create a card for the thing");
        var turnId = reply.GetProperty("id").GetString()!;
        var proposalId = reply.GetProperty("proposals")[0].GetProperty("id").GetString()!;

        using var first = await ApproveAsync(client, proposalId);
        using var second = await ApproveAsync(client, proposalId);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var executed = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposal");
        Assert.Equal("executed", executed.GetProperty("status").GetString());
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var created = Assert.Single(scanner.ScanAllJobs(), card => card.Title == "Chat drafted card");
        Assert.Equal(TaskStates.Backlog, created.State);
        Assert.Equal(created.Id, executed.GetProperty("resultId").GetString());
        Assert.Equal(executed.GetProperty("resultId").GetString(),
            (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposal").GetProperty("resultId").GetString());

        var log = factory.Services.GetRequiredService<OperatorCoordinationStore>().Read(Project, 0);
        var entry = Assert.Single(log, item => item.AuditIds.Contains($"chat-proposal:{proposalId}"));
        Assert.Equal("did", entry.Kind);
        Assert.Contains($"project:{Project}", entry.Text, StringComparison.Ordinal);
        Assert.Contains(turnId, entry.Text, StringComparison.Ordinal);

        // The transcript read carries the executed proposal on its turn.
        var transcript = await client.GetFromJsonAsync<JsonElement>($"/api/runner/project:{Project}/orchestrator-chat");
        var stored = transcript.GetProperty("turns").EnumerateArray().Single(turn => turn.GetProperty("id").GetString() == turnId);
        Assert.Equal("executed", stored.GetProperty("proposals")[0].GetProperty("status").GetString());
        Assert.Equal("Here is the card.", stored.GetProperty("text").GetString());

        using var undo = await client.PostAsync(
            $"/api/runner/project:{Project}/orchestrator-chat/proposals/{proposalId}/undo", null);
        Assert.Equal(HttpStatusCode.OK, undo.StatusCode);
        Assert.Null(scanner.FindJob(created.Id, _watchPath));
        var undone = (await undo.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposal");
        Assert.NotEqual(JsonValueKind.Null, undone.GetProperty("undoneAt").ValueKind);
    }

    [Fact]
    public async Task An_approved_move_runs_through_the_board_move_and_a_rejected_one_never_runs()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        var card = await CreateCardAsync(client, "Movable card", TaskStates.Backlog);
        _runner.Reply = $$$"""
            ```studio-action
            {"kind": "card.move", "args": {"card": "{{{card.Key}}}", "lane": "1-preparation"}, "rationale": "Prepare it."}
            ```
            ```studio-action
            {"kind": "card.move", "args": {"card": "{{{card.Key}}}", "lane": "2-ready"}, "rationale": "Or make it ready."}
            ```
            """;
        var reply = await SendAsync(client, "Move the card");
        var proposals = reply.GetProperty("proposals").EnumerateArray().ToArray();

        using var rejected = await client.PostAsync(
            $"/api/runner/project:{Project}/orchestrator-chat/proposals/{proposals[1].GetProperty("id").GetString()}/reject", null);
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        using var approvedAfterReject = await ApproveAsync(client, proposals[1].GetProperty("id").GetString()!);
        Assert.Equal(HttpStatusCode.Conflict, approvedAfterReject.StatusCode);

        using var approved = await ApproveAsync(client, proposals[0].GetProperty("id").GetString()!);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        Assert.Equal(TaskStates.Preparation, scanner.FindJob(card.Id, _watchPath)!.State);
    }

    [Fact]
    public async Task The_bug_directive_creates_its_backlog_card_through_the_chat_action_path()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);

        using var response = await client.PostAsJsonAsync($"/api/runner/project:{Project}/orchestrator-chat/actions", new
        {
            kind = "card.create",
            args = new { title = "Chips overlap", prompt = "Chips overlap on a narrow viewport.", lane = "0-backlog", taskType = "bug" },
            rationale = "Reported via /bug from project chat",
        });
        using var refused = await client.PostAsJsonAsync($"/api/runner/project:{Project}/orchestrator-chat/actions", new
        {
            kind = "card.create",
            args = new { title = "Straight to ready", lane = "2-ready" },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var proposal = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposal");
        Assert.Equal("executed", proposal.GetProperty("status").GetString());
        Assert.Equal("directive", proposal.GetProperty("origin").GetString());
        var created = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(proposal.GetProperty("resultId").GetString()!, _watchPath)!;
        Assert.Equal(TaskStates.Backlog, created.State);
        Assert.Equal("bug", created.TaskType);
        Assert.DoesNotContain(factory.Services.GetRequiredService<TaskScannerService>().ScanAllJobs(),
            card => card.Title == "Straight to ready");
    }

    // ---- helpers -----------------------------------------------------------

    private sealed record CreatedCard(string Id, string Key);

    private async Task<CreatedCard> CreateCardAsync(HttpClient client, string title, string lane)
    {
        using var response = await client.PostAsJsonAsync("/api/tasks/", new { title, watchPath = _watchPath, targetState = lane });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = body.GetProperty("id").GetString()!;
        return new(id, body.TryGetProperty("taskKey", out var key) && key.GetString() is { Length: > 0 } value ? value : id);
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
                ["TaskRepository"] = _workspace,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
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

    /// <summary>A model that returns a scripted reply on every CLI route.</summary>
    private sealed class ScriptedRunner() : OrchestratorRunner(NullLogger<OrchestratorRunner>.Instance, null, null, null)
    {
        public string Reply { get; set; } = "Answer";
        public string? Prompt { get; private set; }

        public override Task<OrchestratorDecisionResult> DecideCodexAsync(
            string prompt, string model, string? thinkingLevel, string workingDirectory,
            CancellationToken ct = default, string? projectName = null, string? watchPath = null)
        {
            Prompt = prompt;
            return Task.FromResult(new OrchestratorDecisionResult(true, Reply, model, null, null, null));
        }

        public override Task<OrchestratorDecisionResult> DecideWithCliAsync(
            string cliType, string prompt, string? model, string? thinkingLevel, string workingDirectory,
            CancellationToken ct = default)
        {
            Prompt = prompt;
            return Task.FromResult(new OrchestratorDecisionResult(true, Reply, model ?? "", null, null, null));
        }
    }
}
