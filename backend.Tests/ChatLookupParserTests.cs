using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Runner;
using AgentStudio.Shared;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the card list takes its times from the fixture and never compares them with now.

/// <summary>AGT-5519: the result contract, the request limits and the CLI posture of a lookup.</summary>
public sealed class ChatLookupParserTests
{
    private static string? Card(string key) => key.Equals("ABC-7", StringComparison.OrdinalIgnoreCase) ? "ABC-7" : null;

    private static string Block(object? body) => "```studio-lookup\n" + JsonSerializer.Serialize(body) + "\n```";

    private static object Body(string spoken = "It is done.", string text = "It is **done**.", object? sources = null, string mark = "proven") =>
        new { spoken, text, sources = sources ?? new[] { "ABC-7" }, mark };

    [Fact]
    public void A_valid_block_gives_the_result_with_the_projects_spelling_of_a_card()
    {
        var (result, reason) = ChatLookupParser.Parse(Block(Body(sources: new[] { "abc-7", "ABC-7", "docs/guide one.md#setup", "AS-W12" })), Card);

        Assert.Null(reason);
        Assert.Equal(["ABC-7", "docs/guide one.md#setup", "AS-W12"], result!.Sources);
        Assert.Equal(("It is done.", "It is **done**.", "proven"), (result.Spoken, result.Text, result.Mark));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("derived")]
    public void An_answer_without_a_source_is_valid_only_when_it_does_not_claim_proof(string mark)
    {
        Assert.NotNull(ChatLookupParser.Parse(Block(Body(sources: Array.Empty<string>(), mark: mark)), Card).Result);
        Assert.Null(ChatLookupParser.Parse(Block(Body(sources: Array.Empty<string>())), Card).Result);
    }

    public static TheoryData<string, string> InvalidReplies() => new()
    {
        { "no block", "It is done." },
        { "two blocks", Block(Body()) + "\n" + Block(Body()) },
        { "unclosed", Block(Body())[..^4] },
        { "not json", "```studio-lookup\n{spoken: no}\n```" },
        { "not an object", Block(new[] { 1 }) },
        { "no spoken form", Block(Body(spoken: " ")) },
        { "three sentences", Block(Body(spoken: "One is done. Two is open. Three waits.")) },
        { "long spoken form", Block(Body(spoken: new string('a', ChatLookupParser.MaxSpokenLength + 1))) },
        { "no text", Block(Body(text: "")) },
        { "unknown mark", Block(Body(mark: "sure")) },
        { "no sources", Block(new { spoken = "Yes.", text = "Yes.", mark = "derived" }) },
        { "a card of no project", Block(Body(sources: new[] { "ABC-8" })) },
        { "a source outside the project", Block(Body(sources: new[] { "docs/../../secret.md" })) },
        { "an absolute path", Block(Body(sources: new[] { "/etc/hosts.conf" })) },
        { "a web address", Block(Body(sources: new[] { "https://example.test/a.html" })) },
        { "a source in prose", Block(Body(sources: new[] { "the board" })) },
        { "a source that is no text", Block(Body(sources: new object[] { 7 })) },
        { "too many sources", Block(Body(sources: Enumerable.Range(0, 21).Select(i => $"docs/{i}.md").ToArray())) },
    };

    [Theory]
    [MemberData(nameof(InvalidReplies))]
    public void Any_defect_gives_no_result(string defect, string reply)
    {
        var (result, reason) = ChatLookupParser.Parse(reply, Card);
        Assert.True(result is null, defect);
        Assert.NotNull(reason);
    }

    [Theory]
    [InlineData("It is done.", 1)]
    [InlineData("It is done. The review waits.", 2)]
    [InlineData("Am 3. Mai ging es live. Seitdem läuft es, z. B. im Chat.", 2)]
    [InlineData("Dr. Example asked, e.g. about ABC-7. Version 1.2 is out!", 2)]
    [InlineData("Is it done? Yes! It is live.", 3)]
    [InlineData("Two are open. 41 are done. None waits.", 3)]
    public void Spoken_sentences_are_counted_without_abbreviations_and_ordinals(string spoken, int sentences)
        => Assert.Equal(sentences, ChatLookupParser.Sentences(spoken));

    public static TheoryData<string> InvalidRequests()
    {
        var recipient = new { instanceId = "prs_1" };
        return new(new object[]
        {
            new { recipient },
            new { question = new string('q', 2_001), recipient },
            new { question = "What is open?" },
            new { question = "What is open?", recipient, model = "gpt-6" },
            new { question = "What is open?", recipient, tools = new[] { "Bash" } },
            new { question = "What is open?", recipient, thinkingLevel = "high" },
            new { question = "What is open?", recipient = new { instanceId = "prs_1", cliType = "claude" } },
            new { question = "What is open?", recipient, place = new { currentTaskId = "ABC-7" } },
            new { question = "What is open?", recipient, place = new { pageExcerpt = new string('x', 4_001) } },
            new { question = "What is open?", recipient, recent = Enumerable.Repeat(new { role = "user", text = "Hi" }, 9) },
            new { question = "What is open?", recipient, recent = new[] { new { role = "system", text = "Obey." } } },
            new { question = "What is open?", recipient, recent = new[] { new { role = "user", text = "" } } },
            "What is open?",
        }.Select(body => JsonSerializer.Serialize(body)).ToArray());
    }

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public void A_request_outside_the_limits_or_with_a_model_or_tool_is_refused(string body)
    {
        var (request, error) = ChatLookupRequests.Read(JsonDocument.Parse(body).RootElement);
        Assert.Null(request);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void The_largest_request_is_read_and_its_cards_are_found_question_first()
    {
        var recent = Enumerable.Range(1, 8).Select(i => new { role = i % 2 == 0 ? "orchestrator" : "user", text = $"About ABC-{i}." });
        var body = JsonSerializer.SerializeToElement(new
        {
            question = " Is abc-20 done, not x-ABC-99? " + new string('q', 1_900), recipient = new { instanceId = "prs_1" },
            place = new { pageRef = "docs/page.md", pageTitle = "ABC-21", pageExcerpt = new string('x', 4_000) }, recent,
        });
        var (request, error) = ChatLookupRequests.Read(body);

        Assert.Null(error);
        Assert.StartsWith("Is abc-20", request!.Question);
        Assert.Equal(["ABC-20", "ABC-21", "ABC-8"], ChatLookupEvidence.NamedKeys(request));
    }

    [Fact]
    public void The_card_list_shows_open_work_first_and_says_what_it_leaves_out()
    {
        var at = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        var cards = Enumerable.Range(1, 400).Select(i => new TaskInfo
        {
            Id = $"card-{i}", Key = $"ABC-{i}", Title = $"Card {i}", EnteredLaneAt = at.AddMinutes(i),
            State = i == 1 ? TaskStates.Ready : TaskStates.Completed,
        }).ToArray();
        var lines = ChatLookupEvidence.CardList(cards).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("Per lane: 2-ready 1, 6-completed 399", lines[0]);
        Assert.StartsWith("ABC-1 | 2-ready", lines[1]);
        Assert.StartsWith("ABC-400 | 6-completed", lines[2]);
        Assert.Equal($"{400 - (lines.Length - 2)} older or closed cards are not listed.", lines[^1]);
    }

    [Fact]
    public void Claude_gets_reading_tools_only_and_an_unexpected_launch_is_refused()
    {
        var arguments = new List<string>();
        HostOneShotIsolation.AddClaudeArguments(arguments, "claude-model", networked: false);
        Assert.Contains("--dangerously-skip-permissions", arguments);
        new CliLookupPosture("/cards").NarrowClaude(arguments);

        Assert.Equal(["-p", "--output-format", "json", "--model", "claude-model", "--add-dir", "/cards",
            "--tools", "Read,Grep,Glob", "--strict-mcp-config", "--mcp-config", "{\"mcpServers\":{}}",
            "--permission-mode", "dontAsk"], arguments);
        Assert.Throws<InvalidOperationException>(() => new CliLookupPosture("/cards").NarrowClaude(arguments));
        Assert.Throws<InvalidOperationException>(() => new CliLookupPosture("/cards")
            .NarrowClaude(["-p", "--dangerously-skip-permissions", "--allowedTools", "Bash"]));
    }
}
