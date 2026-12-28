using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.TeamMembers;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5580: what a member may propose for itself, the style text the server makes, and when it may propose again.</summary>
public sealed class TeamPresentationProposalTests
{
    private static readonly DateTime Now = new(2027, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void The_style_text_follows_the_same_cases_as_the_page()
    {
        using var file = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(RepositoryRoot.Find(), "testdata", "presentation-style-text.json")));
        var cases = file.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Assert.NotEmpty(cases);
        foreach (var row in cases)
        {
            var tone = row.GetProperty("tone").Deserialize<TeamMemberTone>(TeamDefinition.Json);
            var text = TeamPresentationProposal.StyleText(tone, row.GetProperty("habit").GetString());
            Assert.True(row.GetProperty("text").GetString() == text, $"{row.GetProperty("name").GetString()}: {text}");
            Assert.True(text.Length <= file.RootElement.GetProperty("maxLength").GetInt32());
        }
    }

    [Theory]
    [InlineData("""{"line":"Calm.","voice":"Shout."}""")]
    [InlineData("""{"line":"Calm.","portrait":"a"}""")]
    [InlineData("""{"line":"Calm.","presentationStyle":{"set":"toys"}}""")]
    [InlineData("""{"line":"Calm.","member":"@other"}""")]
    [InlineData("""{"tone":{"volume":9}}""")]
    [InlineData("""{"tone":{"warmth":"9"}}""")]
    [InlineData("""{"answerLength":{"chat":2,"mail":1}}""")]
    public void Any_other_field_is_refused(string args) =>
        Assert.Throws<JsonException>(() => TeamPresentationProposal.Parse(JsonDocument.Parse(args).RootElement));

    [Fact]
    public void Only_the_proposed_values_change_and_the_style_text_follows_tone_and_habit()
    {
        var current = new TeamMemberPresentation("Checks twice.", new(Warmth: 10, Length: 20), "Counts in hours", "Written by hand.",
            Portrait: new string('a', 64)) { Unknown = new() { ["later"] = JsonSerializer.SerializeToElement(1) } };

        var line = Apply("""{"line":" Checks once. ","answerLength":{"chat":4}}""");
        Assert.Equal(("Checks once.", "Written by hand."), (line.Line, line.Voice));
        Assert.Equal(new TeamMemberAnswerLength(4, 2), line.AnswerLength);

        var tone = Apply("""{"tone":{"length":80}}""");
        Assert.Equal((10, 80), (tone.Tone!.Warmth, tone.Tone.Length));
        Assert.Equal("Tone: cool, detailed. Habit: Counts in hours.", tone.Voice);
        Assert.Equal((current.Portrait, current.Line), (tone.Portrait, tone.Line));
        Assert.True(tone.Unknown!.ContainsKey("later"));
        Assert.Equal([("tone.length", "20 (brief)", "80 (detailed)"), ("voice", "Written by hand.", tone.Voice)],
            TeamPresentationProposal.Changes(current, tone).Select(row => (row.Field, row.Before!, row.After!)));

        Assert.Empty(TeamPresentationProposal.Changes(current, Apply("""{"line":"Checks twice."}""")));

        TeamMemberPresentation Apply(string args) =>
            TeamPresentationProposal.Apply(current, TeamPresentationProposal.Parse(JsonDocument.Parse(args).RootElement));
    }

    [Fact]
    public void One_proposal_is_open_and_a_rejection_pauses_fourteen_days()
    {
        Assert.True(TeamPresentationProposal.MayPropose([], Now));
        Assert.False(TeamPresentationProposal.MayPropose([Record(null, StudioDecisionStatuses.Open, Now.AddDays(-90))], Now));
        Assert.False(TeamPresentationProposal.MayPropose([Record("reject", StudioDecisionStatuses.Decided, Now.AddDays(-14).AddMinutes(1))], Now));
        Assert.True(TeamPresentationProposal.MayPropose([Record("reject", StudioDecisionStatuses.Decided, Now.AddDays(-14))], Now));
        Assert.True(TeamPresentationProposal.MayPropose([Record("approve", StudioDecisionStatuses.Decided, Now),
            Record(null, StudioDecisionStatuses.Decided, Now)], Now));
    }

    private static StudioDecisionRecord Record(string? choice, string status, DateTime at) =>
        new("DEC-1", null, "Change?", [], new(), [], [new("team-chat-proposal", at, status, choice, null, [])]);
}
