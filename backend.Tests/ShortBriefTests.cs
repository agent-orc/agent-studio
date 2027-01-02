using System.Text.Json;
using AgentStudio.Tasks;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the one date is text inside an appended round and never meets "now".
/// <summary>AGT-5865: reading a short brief from the brief, and the rules an answer of the model has to meet.</summary>
public sealed class ShortBriefTests
{
    private static readonly HashSet<string> Known = ["AGT-5870", "AGT-5860"];

    private const string Brief = """
        ## Summary

        Text for the board.

        ## Goal

        The tab opens in a **short** form. The full text is one click away.

        ## Why

        The Owner asked for it in `PromptMarkdown`.

        ## Do

        1. Show the goal first.
        2. Show four panels:
           - the goal
           - the result

        3. Keep the full text one click away.

        ## Not in this card

        - The state of each condition: AGT-5870 ("Each card shows what proves it").
        - Changing how people write briefs. No card is planned.

        ## Acceptance

        - [ ] The tab opens in the short form.
        - A reload shows the short form again.
        """;

    [Fact]
    public void A_brief_with_all_sections_is_read_without_a_model()
    {
        var read = ShortBriefReader.Read(Brief, Known);
        Assert.NotNull(read);
        Assert.Equal("The tab opens in a short form. The full text is one click away.", read.Goal);
        Assert.Equal(["Show the goal first.", "Show four panels:", "Keep the full text one click away."], read.Built);
        Assert.Equal(["The tab opens in the short form.", "A reload shows the short form again."], read.Accepted);
        Assert.Equal([new("The state of each condition", "AGT-5870"),
            new("Changing how people write briefs. No card is planned.", null)], read.LeftOut);
    }

    [Fact]
    public void Each_row_of_an_acceptance_table_is_one_condition()
    {
        var brief = Replace("Acceptance", """
            | Width | Result |
            | --- | --- |
            | 1440 pixels | two panels stand side by side |
            | 390 pixels | the panels stack |
            """);
        Assert.Equal(["1440 pixels: two panels stand side by side", "390 pixels: the panels stack"],
            ShortBriefReader.Read(brief, Known)!.Accepted);
        Assert.Equal(2, ShortBriefReader.Conditions(brief).Count);
    }

    [Theory]
    [InlineData("Do", "1. Change `CardBrief`.")]
    [InlineData("Do", "1. Change prompt.md and the worker.")]
    [InlineData("Do", "1. Change the CardShortVersionWorker.")]
    [InlineData("Do", "1. Read the answer of /api/tasks.")]
    [InlineData("Do", "1. Show the parts\n   - in task.json")]
    [InlineData("Do", "1. One\n2. Two\n3. Three\n4. Four\n5. Five\n6. Six\n7. Seven")]
    [InlineData("Do", "1. This line is longer than the ninety characters that one line of a short brief may have at most.")]
    [InlineData("Do", "Some text before the list.\n\n1. Show the goal.")]
    [InlineData("Goal", "One sentence. Two sentences. Three sentences.")]
    [InlineData("Not in this card", "- The ticks: AGT-9999.")]
    [InlineData("Not in this card", "- The ticks and the chat: AGT-5870, AGT-5860.")]
    public void One_line_that_breaks_a_rule_leaves_the_whole_brief_to_the_model(string section, string body)
        => Assert.Null(ShortBriefReader.Read(Replace(section, body), Known));

    [Fact]
    public void A_brief_without_sections_is_not_read_and_has_no_conditions()
    {
        const string brief = "# Fix the login\n\nPeople cannot sign in.\n\n- Look at the form.";
        Assert.Null(ShortBriefReader.Read(brief, Known));
        Assert.Empty(ShortBriefReader.Conditions(brief));
    }

    [Fact]
    public void Nested_entries_and_headings_in_code_do_not_count_as_conditions()
    {
        var brief = Replace("Acceptance", "- One\n  - detail\n  - detail\n- Two\n\n```\n## Goal\n- three\n```");
        Assert.Equal(["One", "Two"], ShortBriefReader.Conditions(brief));
        Assert.Null(ShortBriefReader.Read(brief, Known));
    }

    [Fact]
    public void An_exclusion_section_that_lists_nothing_is_empty()
        => Assert.Empty(ShortBriefReader.Read(Replace("Not in this card", "None."), Known)!.LeftOut);

    [Fact]
    public void A_valid_answer_is_accepted()
    {
        var answer = Read();
        Assert.Equal(ShortVersionOutcome.Generated, answer.Outcome);
        Assert.Equal(["A", "B on GitHub"], answer.Brief!.Accepted);
        Assert.Equal("AGT-5870", Assert.Single(answer.Brief.LeftOut).Key);
    }

    [Theory]
    [InlineData("conditions")]
    [InlineData("key")]
    [InlineData("long")]
    [InlineData("code")]
    [InlineData("invented")]
    [InlineData("cannot")]
    public void An_answer_that_breaks_a_rule_is_refused_as_a_whole(string rule)
    {
        var answer = rule switch
        {
            "conditions" => Read(accepted: ["A"]),
            "key" => Read(key: "AGT-9999"),
            "long" => Read(built: [new string('x', 91)]),
            "code" => Read(built: ["Changes the CardShortVersionWorker"]),
            "invented" => Read(built: ["Follows AGT-1234"]),
            _ => Read(cannot: true),
        };
        Assert.True(answer.Refused);
        Assert.Null(answer.Brief);
        Assert.NotEmpty(answer.Error!);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Here is the short brief.")]
    [InlineData("""{"goal":"A goal."}""")]
    [InlineData("""{"goal":"A goal.","built":[null],"accepted":["A","B"],"leftOut":[]}""")]
    [InlineData("""{"goal":"A goal.","built":"text","accepted":["A","B"],"leftOut":[]}""")]
    public void An_answer_without_the_form_is_refused(string reply)
        => Assert.True(ShortBrief.ReadReply(reply, Brief, 2, Known).Refused);

    [Fact]
    public void Rounds_the_platform_appended_are_not_part_of_the_brief()
        => Assert.Equal("Brief.", CardBrief.Authored(
            "Brief.\n\n---\n\n## Continuous Session Note - 2026-12-28 04:33\n\nFix the finding.\n"));

    private static ShortBriefAnswer Read(string[]? built = null, string[]? accepted = null, string key = "AGT-5870", bool cannot = false)
        => ShortBrief.ReadReply(JsonSerializer.Serialize(new
        {
            goal = "People read the brief faster.",
            built = built ?? ["A short form"],
            accepted = accepted ?? ["A", "B on GitHub"],
            leftOut = new[] { new { line = "The ticks", key } },
            cannotSummarize = cannot,
        }), Brief, 2, Known);

    private static string Replace(string section, string body)
    {
        var start = Brief.IndexOf($"## {section}\n", StringComparison.Ordinal);
        var end = Brief.IndexOf("\n## ", start + 1, StringComparison.Ordinal);
        return Brief[..start] + $"## {section}\n\n{body}\n" + (end < 0 ? "" : Brief[end..]);
    }
}
