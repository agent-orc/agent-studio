using System.Text.Json.Nodes;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the one date is only written and read back.
/// <summary>AGT-5397: the words and the size of the team view.</summary>
public sealed class TeamBriefTextTests
{
    private static readonly TeamBriefText Text = new(key => key switch
    {
        "ALPHA-12" => new("card", "Restore a server"),
        "ALPHA-G3" => new("goal", "A new version every day"),
        "ALPHA-W7" => new("document", null),
        _ => null,
    });

    [Theory]
    [InlineData("Checked card ALPHA-12 for ALPHA-G3. More follows.", "Checked “Restore a server” for “A new version every day”.")]
    [InlineData("Wrote ALPHA-W7 in UTF-8.", "Wrote a document in UTF-8.")]
    [InlineData("**Moved** it to 5-human-review (prs_0123456789ab).", "Moved it to human review.")]
    [InlineData("## Status\n\nThe quota allows more work.", "The quota allows more work.")]
    public void A_sentence_has_titles_and_no_machine_ids(string text, string expected) => Assert.Equal(expected, Text.Sentence(text));

    [Theory]
    [InlineData(30, 20, false)]
    [InlineData(45, 45, true)]
    public void A_large_team_stays_below_40_KB_and_keeps_every_row(int members, int goals, bool shorter)
    {
        var at = new DateTime(2026, 12, 27, 9, 0, 0, 123, DateTimeKind.Utc);
        var longText = string.Join(' ', Enumerable.Repeat("Prüfung der Wiederherstellung", 20));
        var title = longText[..TeamBriefText.TitleLimit];
        var sentence = longText[..TeamBriefText.SentenceLimit];
        var project = "project-" + new string('p', 24);
        var bytes = TeamBriefWire.Write(new(new(TeamStandings.Working, at, null, at, TeamPermissionStates.Valid,
                AgentStudio.Security.TeamGrantDurations.UntilEnded, true, members, members),
            Enumerable.Range(1, goals).Select(n => new TeamBriefGoal(project, "Agent Studio", $"ALPHA-G{n}", title, TeamBriefGoalKinds.Goal, "running")
                { Steps = 20, StepsDone = 3, Next = title, WaitsFor = title, Since = at }).ToArray(),
            Enumerable.Range(1, members).Select(n => new TeamBriefMember($"prs_{n:D32}", $"Member number {n}", "Reliability engineer", "reliability", TeamStandings.Working)
                { LastRun = new(at, sentence), NextRunAt = at, Chat = new($"@member-{n}", "Agent Studio") }).ToArray(),
            Enumerable.Range(1, 20).Select(n => new TeamBriefResult(at, $"prs_{n:D32}", sentence)
                { Target = new(TeamBriefTargets.Card, title, project, $"ALPHA-{n}") }).ToArray()));

        Assert.InRange(bytes.Length, 1, 40_000);
        var answer = JsonNode.Parse(bytes)!;
        Assert.Equal((goals, members, 20), (answer["goals"]!.AsArray().Count, answer["members"]!.AsArray().Count, answer["activity"]!.AsArray().Count));
        Assert.Equal(shorter, ((string)answer["goals"]![0]!["title"]!).EndsWith('…'));
        Assert.Equal("2026-12-27T09:00:00Z", (string)answer["team"]!["since"]!);
    }
}
