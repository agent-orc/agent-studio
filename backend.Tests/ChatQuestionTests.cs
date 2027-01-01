using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Orchestrator;
using AgentStudio.Runner;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// clock-independent: the queued-at dates only order follow-ups and never meet now.
namespace AgentStudio.Tests;

/// <summary>
/// CH-9 (decision CH-D7 option A): the chat model asks a structured question
/// in a fenced <c>studio-question</c> block. The backend strips a valid block
/// from the reply and stores it on the turn; a malformed block stays in the
/// text. The person's choice arrives with the next user message as a
/// structured answer and is stored on that user turn.
/// </summary>
public sealed class ChatQuestionTests : IDisposable
{
    private const string Project = "demo";
    private const string ValidBlock = """
        Two targets fit.

        ```studio-question
        {"id": "deploy-target", "question": "Where should it run?", "options": [
          {"id": "staging", "label": "Staging", "detail": "Safe first stop.", "recommended": true},
          {"id": "production", "label": "Production", "recommended": true}
        ], "allowOther": true}
        ```
        """;

    private readonly string _workspace;
    private readonly string _watchPath;
    private readonly ScriptedRunner _runner = new();

    public ChatQuestionTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "chat-questions-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", Project);
        Directory.CreateDirectory(_watchPath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    // ---- parser -----------------------------------------------------------

    [Fact]
    public void Parser_strips_a_valid_block_and_keeps_only_the_first_recommended_option()
    {
        var parsed = ChatQuestionParser.Parse(ValidBlock);

        Assert.Equal("Two targets fit.", parsed.Text);
        var question = Assert.IsType<ChatQuestion>(parsed.Question);
        Assert.Equal("deploy-target", question.Id);
        Assert.Equal("Where should it run?", question.Question);
        Assert.True(question.AllowOther);
        Assert.Equal(["staging", "production"], question.Options.Select(option => option.Id));
        Assert.Equal("Safe first stop.", question.Options[0].Detail);
        Assert.Null(question.Options[1].Detail);
        Assert.Equal([true, false], question.Options.Select(option => option.Recommended));
    }

    [Fact]
    public void Parser_reads_allow_other_as_false_when_absent_and_keeps_later_blocks_as_text()
    {
        const string block = """
            ```studio-question
            {"id": "q1", "question": "Pick one", "options": [{"id": "a", "label": "A"}, {"id": "b", "label": "B"}]}
            ```
            """;
        var parsed = ChatQuestionParser.Parse(block + "\n" + block);

        Assert.False(parsed.Question!.AllowOther);
        Assert.Contains("```studio-question", parsed.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    [InlineData("""{"question": "Pick", "options": [{"id": "a", "label": "A"}, {"id": "b", "label": "B"}]}""")]
    [InlineData("""{"id": "q", "options": [{"id": "a", "label": "A"}, {"id": "b", "label": "B"}]}""")]
    [InlineData("""{"id": "q", "question": "Pick", "options": [{"id": "a", "label": "A"}]}""")]
    [InlineData("""{"id": "q", "question": "Pick", "options": [{"id": "a", "label": "A"}, {"id": "a", "label": "B"}]}""")]
    [InlineData("""{"id": "q", "question": "Pick", "options": [{"id": "a", "label": "A"}, {"id": "b"}]}""")]
    [InlineData("""{"id": "q", "question": "Pick", "options": [{"id": "a", "label": "A"}, "b"]}""")]
    [InlineData("""{"id": "q", "question": "Pick", "options": [{"id":"1","label":"1"},{"id":"2","label":"2"},{"id":"3","label":"3"},{"id":"4","label":"4"},{"id":"5","label":"5"},{"id":"6","label":"6"},{"id":"7","label":"7"}]}""")]
    public void Parser_falls_back_to_plain_text_for_a_malformed_block(string body)
    {
        var reply = $"Here is my question.\n\n```studio-question\n{body}\n```\n";

        var parsed = ChatQuestionParser.Parse(reply);

        Assert.Null(parsed.Question);
        Assert.Equal(reply, parsed.Text);
    }

    [Fact]
    public void Streamed_display_text_hides_a_valid_question_and_keeps_a_malformed_one()
    {
        Assert.Equal("Two targets fit.", ChatActionParser.StripForDisplay(ValidBlock));
        const string malformed = "Hm.\n\n```studio-question\nnot json\n```\n";
        Assert.Equal(malformed, ChatActionParser.StripForDisplay(malformed));
    }

    [Theory]
    [InlineData("q1", "a", null, true)]
    [InlineData("q1", null, " my own ", true)]
    [InlineData("q1", "a", "text", false)]
    [InlineData("q1", null, " ", false)]
    [InlineData(" ", "a", null, false)]
    public void Answer_carries_a_question_id_and_exactly_one_of_option_or_text(
        string questionId, string? optionId, string? text, bool valid)
    {
        var (answer, error) = ChatQuestionParser.NormalizeAnswer(new ChatQuestionAnswer(questionId, optionId, text));

        Assert.Equal(valid, error is null);
        if (valid) Assert.Equal(text?.Trim(), answer!.Text);
    }

    [Fact]
    public void Queued_follow_ups_keep_the_latest_answer_when_combined()
    {
        var answer = new ChatQuestionAnswer("q1", "a", null);
        var queuedAt = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        var combined = OrchestratorChatFollowUpPrompt.Combine(
        [
            new("f1", queuedAt, new SendOrchestratorChatRequest("Answer to question `q1`: A", null, Answer: answer, Artifact: true)),
            new("f2", queuedAt.AddSeconds(1), new SendOrchestratorChatRequest("And one more thing", null)),
        ]);

        Assert.Equal(answer, combined.Answer);
        Assert.True(combined.Artifact);
    }

    // ---- route round trip ---------------------------------------------------

    [Fact]
    public async Task A_question_is_stored_on_the_reply_and_the_answer_on_the_next_user_turn_after_reload()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        _runner.Reply = ValidBlock;

        var reply = await SendAsync(client, new { text = "Deploy the demo" });

        Assert.Equal("Two targets fit.", reply.GetProperty("text").GetString());
        var question = reply.GetProperty("question");
        Assert.Equal("deploy-target", question.GetProperty("id").GetString());
        Assert.Equal(2, question.GetProperty("options").GetArrayLength());
        Assert.True(question.GetProperty("options")[0].GetProperty("recommended").GetBoolean());
        Assert.True(question.GetProperty("allowOther").GetBoolean());
        Assert.Contains("```studio-question", _runner.Prompt, StringComparison.Ordinal);

        _runner.Reply = "Staging it is.";
        const string answerText = "Answer to question `deploy-target`: Staging (option `staging`)";
        await SendAsync(client, new
        {
            text = answerText,
            answer = new { questionId = "deploy-target", optionId = "staging" },
        });
        Assert.Contains(answerText, _runner.Prompt, StringComparison.Ordinal);

        var transcript = await client.GetFromJsonAsync<JsonElement>($"/api/runner/project:{Project}/orchestrator-chat");
        var turns = transcript.GetProperty("turns").EnumerateArray().ToArray();
        Assert.Equal(4, turns.Length);
        Assert.Equal("deploy-target", turns[1].GetProperty("question").GetProperty("id").GetString());
        var answer = turns[2].GetProperty("answer");
        Assert.Equal("deploy-target", answer.GetProperty("questionId").GetString());
        Assert.Equal("staging", answer.GetProperty("optionId").GetString());
        Assert.False(answer.TryGetProperty("text", out _));
        Assert.False(turns[3].TryGetProperty("question", out _));
    }

    [Fact]
    public async Task A_malformed_block_completes_the_turn_as_plain_text()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        _runner.Reply = "Pick one.\n\n```studio-question\n{\"id\": \"q\", \"question\": \"Pick\", \"options\": []}\n```";

        var reply = await SendAsync(client, new { text = "Ask me" });

        Assert.Equal(_runner.Reply, reply.GetProperty("text").GetString());
        Assert.False(reply.TryGetProperty("question", out _));
        Assert.False(reply.TryGetProperty("errorMessage", out var error) && error.ValueKind == JsonValueKind.String);
    }

    [Fact]
    public async Task An_answer_with_both_an_option_and_text_is_refused_before_any_turn_is_stored()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);

        using var response = await client.PostAsJsonAsync($"/api/runner/project:{Project}/orchestrator-chat/turns", new
        {
            text = "Both",
            answer = new { questionId = "q1", optionId = "a", text = "mine" },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("chat-question-answer-invalid", body.GetProperty("code").GetString());
        var transcript = await client.GetFromJsonAsync<JsonElement>($"/api/runner/project:{Project}/orchestrator-chat");
        Assert.Empty(transcript.GetProperty("turns").EnumerateArray());
    }

    // ---- helpers -----------------------------------------------------------

    private static async Task<JsonElement> SendAsync(HttpClient client, object body)
    {
        using var response = await client.PostAsJsonAsync($"/api/runner/project:{Project}/orchestrator-chat", body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reply");
    }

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
        public string Prompt { get; private set; } = "";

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
