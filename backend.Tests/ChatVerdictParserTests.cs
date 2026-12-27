using AgentStudio.Runner;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ChatVerdictParserTests
{
    [Fact]
    public void Valid_block_leaves_the_text_and_becomes_the_verdict()
    {
        var (text, verdict) = ChatVerdictParser.Parse(
            "Use B.\n\n```studio-verdict\n{\"position\":\"B is cheaper.\",\"stance\":\"Yes\",\"optionId\":\"B\"}\n```\n\n```studio-notes\n{}\n```", true);
        Assert.Equal("Use B.\n\n```studio-notes\n{}\n```", text);
        Assert.Equal(new ChatVerdict("B is cheaper.", "yes", "b"), verdict);
    }

    [Theory]
    [InlineData("Text.\n```studio-verdict\n{\"position\":\"x\",\"stance\":\"maybe\"}\n```")]
    [InlineData("Text.\n```studio-verdict\nnot json\n```")]
    [InlineData("Text.\n```studio-verdict\n{\"position\":\"x\"")]
    public void Malformed_or_unfinished_block_is_hidden_and_states_no_verdict(string reply)
    {
        Assert.Equal(("Text.", (ChatVerdict?)null), ChatVerdictParser.Parse(reply, true));
        Assert.Equal("Text.", ChatActionParser.StripForDisplay(reply, true));
    }

    [Fact]
    public void Streamed_text_hides_the_verdict_and_the_handover_block_of_one_reply()
    {
        const string reply = "Text.\n\n```studio-handover\n{\"to\":\"@dana\",\"reason\":\"Docs\"}\n```\n\n```studio-verdict\n{\"position\":\"x\",\"stance\":\"yes\"}\n```";
        Assert.Equal("Text.", ChatActionParser.StripForDisplay(reply, true));
        Assert.Equal("@dana", ChatHandoverParser.Parse(ChatVerdictParser.Parse(reply, true).Text, true).Handover!.To);
    }

    [Fact]
    public void Studio_chat_replies_keep_their_text()
    {
        const string reply = "```studio-verdict\n{}\n```";
        Assert.Equal((reply, (ChatVerdict?)null), ChatVerdictParser.Parse(reply, false));
    }

    [Fact]
    public void Listed_options_come_from_the_question()
    {
        var options = ChatVerdictParser.ListedOptions("Which one?\nA) Keep SQLite\n- Option B: Move to Postgres");
        Assert.Equal(["a", "b", "none"], options.Select(option => option.Id));
        Assert.Equal("Keep SQLite", options[0].Label);
        Assert.Empty(ChatVerdictParser.ListedOptions("Shall we ship?\n1. Only one line"));
    }
}
