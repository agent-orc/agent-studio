using AgentStudio.MorningRound;
using AgentStudio.Runner;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5546: the mark an answer in the morning round ends in, and what counts as none.</summary>
public sealed class ChatMarkParserTests
{
    private const string Proven = """{"mark": "proven", "sources": [{"kind": "card", "ref": "FIX-31"}]}""";

    [Fact]
    public void Valid_block_leaves_the_text_and_becomes_the_mark()
    {
        var (text, mark) = ChatMarkParser.Parse("FIX-31 first.\n\n" + Block(
            """{"mark":"derived","sources":[{"kind":"card","ref":" FIX-31 "},{"kind":"goal","ref":"GOAL-1"},{"kind":"card","ref":"FIX-31"}]}"""), true);
        Assert.Equal("FIX-31 first.", text);
        Assert.Equal("derived", mark!.Mark);
        Assert.Equal([new RoundSource("card", "FIX-31"), new RoundSource("goal", "GOAL-1")], mark.Sources);
    }

    [Theory]
    [InlineData("card")]
    [InlineData("goal")]
    [InlineData("deploy")]
    [InlineData("report")]
    [InlineData("figure")]
    public void Every_agreed_kind_of_source_is_known(string kind)
        => Assert.Equal(kind, Assert.Single(Mark($$"""{"mark":"proven","sources":[{"kind":"{{kind}}","ref":"x"}]}""")!.Sources).Kind);

    [Theory]
    [InlineData("""{"mark":"unknown","sources":[]}""")]
    [InlineData("""{"mark":"unknown"}""")]
    public void Unknown_needs_no_source(string body) => Assert.Empty(Mark(body)!.Sources);

    [Theory]
    [InlineData("""{"mark":"certain","sources":[{"kind":"card","ref":"FIX-31"}]}""")]
    [InlineData("""{"mark":"Proven","sources":[{"kind":"card","ref":"FIX-31"}]}""")]
    [InlineData("""{"sources":[{"kind":"card","ref":"FIX-31"}]}""")]
    [InlineData("""{"mark":"proven","sources":[]}""")]
    [InlineData("""{"mark":"proven"}""")]
    [InlineData("""{"mark":"derived","sources":[]}""")]
    [InlineData("""{"mark":"proven","sources":"FIX-31"}""")]
    [InlineData("""{"mark":"proven","sources":["FIX-31"]}""")]
    [InlineData("""{"mark":"proven","sources":[{"kind":"web","ref":"x"}]}""")]
    [InlineData("""{"mark":"proven","sources":[{"kind":"card","ref":" "}]}""")]
    [InlineData("""{"mark":"proven","sources":[{"kind":"card"}]}""")]
    [InlineData("""{"mark":"proven","sources":[{"kind":"card","ref":"FIX-31"}]""")]
    [InlineData("""["proven"]""")]
    [InlineData("not json")]
    public void Invalid_block_is_hidden_and_marks_nothing(string body)
    {
        var reply = "Text.\n\n" + Block(body);
        Assert.Equal(("Text.", (ChatAnswerMark?)null), ChatMarkParser.Parse(reply, true));
        Assert.Equal("Text.", ChatActionParser.StripForDisplay(reply, true));
    }

    [Fact]
    public void Two_blocks_an_unfinished_one_and_text_after_the_block_mark_nothing()
    {
        Assert.Equal(("Text.", (ChatAnswerMark?)null), ChatMarkParser.Parse($"Text.\n{Block(Proven)}\n{Block(Proven)}", true));
        Assert.Equal(("Text.", (ChatAnswerMark?)null), ChatMarkParser.Parse($"Text.\n```studio-mark\n{Proven}", true));
        Assert.Equal(("Text.", (ChatAnswerMark?)null), ChatMarkParser.Parse($"Text.\n{Block(Proven)}\n```studio-mark\n{Proven}", true));
        Assert.Equal(("Text.\nOne more thing.", (ChatAnswerMark?)null),
            ChatMarkParser.Parse($"Text.\n{Block(Proven)}\nOne more thing.", true));
        Assert.Null(ChatMarkParser.Parse($"Text.\n{Block(Proven)}\n```json\n{{}}\n```", true).Mark);
        Assert.Null(ChatMarkParser.Parse($"Text.\n{Block(Proven)}\n```studio-notes\n{{}}\n```\nMore.", true).Mark);
    }

    [Fact]
    public void Missing_block_keeps_the_text_and_marks_nothing()
        => Assert.Equal(("Nobody measures it.", (ChatAnswerMark?)null), ChatMarkParser.Parse("Nobody measures it.", true));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Other_studio_blocks_stand_on_either_side_and_are_still_read(bool markLast)
    {
        const string others = "```studio-verdict\n{\"position\":\"x\",\"stance\":\"yes\"}\n```\n\n```studio-notes\n{\"noteChanges\":[]}\n```";
        var reply = markLast ? $"Text.\n\n{others}\n\n{Block(Proven)}" : $"Text.\r\n\r\n{Block(Proven).ReplaceLineEndings("\r\n")}\r\n\r\n{others.ReplaceLineEndings("\r\n")}\r\n";
        var (text, mark) = ChatMarkParser.Parse(reply, true);
        Assert.Equal("proven", mark!.Mark);
        Assert.Equal($"Text.\n\n{others}", text);
        Assert.Equal("Text.", ChatActionParser.StripForDisplay(reply, true));
    }

    [Fact]
    public void Studio_chat_replies_keep_their_text()
        => Assert.Equal((Block(Proven), (ChatAnswerMark?)null), ChatMarkParser.Parse(Block(Proven), false));

    [Fact]
    public void Only_a_page_of_the_round_is_a_round_turn_and_its_excerpt_is_bounded()
    {
        var page = new ChatNavigationContext(PageRef: "apps/morning-round/alpha/quality-lead", PageExcerpt: new string('x', 5_000));
        Assert.True(ChatRoundTurn.Asks(page));
        Assert.Equal(ChatRoundTurn.MaxPageExcerptLength, ChatRoundTurn.Excerpt(page)!.Length);
        var document = page with { PageRef = "docs/apps/morning-round/index.html" };
        Assert.False(ChatRoundTurn.Asks(document));
        Assert.Null(ChatRoundTurn.Excerpt(document));
        Assert.False(ChatRoundTurn.Asks(null));
    }

    [Theory]
    [InlineData("apps/morning-round/alpha/all", true)]
    [InlineData("apps/morning-round/all/all", true)]
    [InlineData("apps/morning-round/all/quality-lead", false)]
    [InlineData("apps/morning-round/alpha/all/more", false)]
    [InlineData("docs/apps/morning-round/alpha/all", false)]
    [InlineData(null, false)]
    public void Only_the_start_page_of_the_round_asks_the_whole_team(string? pageRef, bool team)
        => Assert.Equal(team, ChatRoundTurn.AsksTeam(new ChatNavigationContext(PageRef: pageRef)));

    private static ChatAnswerMark? Mark(string body) => ChatMarkParser.Parse("Text.\n" + Block(body), true).Mark;

    private static string Block(string body) => $"```studio-mark\n{body}\n```";
}
