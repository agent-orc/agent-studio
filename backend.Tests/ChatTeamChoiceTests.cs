using AgentStudio.Runner;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ChatTeamChoiceTests
{
    private static readonly ChatTeamCandidate Backend = new(new("api", "@kit", "Kit", "Backend lead"), "API");
    private static readonly ChatTeamCandidate Design = new(new("ui", "@lee", "Lee", "Design lead"), "Interface");
    private static readonly ChatTeamCandidate[] Roster = [Backend, Design];

    [Fact]
    public void Backend_question_leaves_design_out_with_a_reason_and_keeps_the_answer()
    {
        var prompt = ChatTeamChoice.Instructions(Roster);
        Assert.Contains("Design lead", prompt);
        Assert.Contains("Interface", prompt);
        var (answer, choice) = ChatTeamChoice.Parse("""
            Check the database.
            ```studio-team
            [{"id":"ui","answer":false,"reason":"No screen changes."},{"id":"api","answer":true}]
            ```
            """, Roster);
        Assert.Equal("Check the database.", answer);
        Assert.NotNull(choice);
        Assert.Equal("No screen changes.", choice["ui"]);
        Assert.Null(choice["api"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("""[{"id":"api","answer":false,"answer":true},{"id":"ui","answer":true}]""")]
    [InlineData("bad json")]
    [InlineData("""[{"id":"api","answer":true},{"id":"\uD800","answer":true}]""")]
    [InlineData("""[{"id":"api","answer":true},{"id":"ui","answer":false,"reason":"\uDC00"}]""")]
    [InlineData("""[{"id":"api","answer":true},{"id":"ui","answer":true,"\uD800":0}]""")]
    [InlineData("""[{"id":"api","answer":true}]""")]
    [InlineData("""[{"id":"api","answer":true},{"id":"api","answer":true}]""")]
    [InlineData("""[{"id":"api","answer":true},{"id":"unknown","answer":true}]""")]
    [InlineData("""[{"id":"chief","answer":true},{"id":"ui","answer":true}]""")]
    [InlineData("""[{"id":"ui","answer":false},{"id":"api","answer":true}]""")]
    public void Incomplete_or_invalid_choices_authorise_nobody(string json)
    {
        var (answer, choice) = ChatTeamChoice.Parse("Answer." + (json == "" ? "" : "\n```studio-team\n" + json + "\n```"), Roster);
        Assert.Equal("Answer.", answer);
        Assert.Null(choice);
    }

    [Fact]
    public void An_extra_block_or_a_broken_fence_falls_back_to_manual_requests()
    {
        const string valid = "\n```studio-team\n[{\"id\":\"api\",\"answer\":true},{\"id\":\"ui\",\"answer\":true}]\n```";
        Assert.Null(ChatTeamChoice.Parse("Answer." + valid + valid, Roster).Choice);
        Assert.Equal(("Answer.", (Dictionary<string, string?>?)null),
            ChatTeamChoice.Parse("Answer.\n```studio-team\n[", Roster));
    }

    [Fact]
    public void Studio_fallback_manual_addition_failure_and_stop_share_one_queue()
    {
        var question = new ChatTeamQuestion(new("Why?", null), new(null, Roster));
        OrchestratorChatTurnStream Begin(string? expected)
        {
            Assert.Equal(expected, question.NextRequest().Recipient!.InstanceId);
            var stream = new OrchestratorChatTurnStream("project:alpha", Guid.NewGuid().ToString("N"), "alpha");
            question.Started(stream);
            return stream;
        }
        Begin(null);
        question.Finish("completed", new() { Text = "Studio answered." }, null);
        Assert.False(question.Running);
        Assert.All(question.Snapshot().Answers.Skip(1), row => Assert.Equal("skipped", row.Status));
        Assert.False(question.AskToo("unknown"));
        Assert.True(question.AskToo("api"));
        Assert.False(question.AskToo("api"));
        Begin("api");
        Assert.True(question.AskToo("ui"));
        question.Finish("failed", null, "Budget exhausted.");
        Begin("ui");
        Assert.Contains("Studio answered.", question.Brief());
        question.Finish("completed", new() { Text = "Another answer." }, null);
        Assert.Equal("Budget exhausted.", question.Snapshot().Answers[1].Reason);
        Assert.False(question.AskToo("ui"));

        var stopped = new ChatTeamQuestion(new("When?", null), new(null, Roster));
        stopped.Started(new("project:alpha", "first", "alpha"));
        stopped.Choice = new() { ["api"] = null, ["ui"] = null };
        stopped.Finish("completed", new() { Text = "Today." }, null);
        stopped.Started(new("project:alpha", "second", "alpha"));
        stopped.Stop();
        stopped.Finish("stopped", null, null);
        Assert.False(stopped.Running);
        Assert.All(stopped.Snapshot().Answers.Skip(1), row => Assert.Equal("stopped", row.Status));
    }
}
