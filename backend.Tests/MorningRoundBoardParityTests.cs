using System.Text.Json;
using AgentStudio.MorningRound;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5603: the board counts what the round page counts. <c>round-figures.parity.spec.ts</c> checks the page
/// against the same recording; <see cref="MorningRoundBoardEndpointTests"/> compares the routes of one host.
/// </summary>
[Trait("Category", "Guard")]
public sealed class MorningRoundBoardParityTests
{
    [Fact]
    public void The_recorded_figures_are_those_of_the_board()
    {
        using var recording = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "testdata", "morning-round", "figures.json")));
        var root = recording.RootElement;
        var clock = new RoundClock(MorningRoundPageFigures.Time(root, "now")!.Value, TimeZoneInfo.Utc);
        var project = root.GetProperty("projectId").GetString()!;
        Check("questions", answer => MorningRoundPageFigures.Questions(answer, project, clock));
        Check("deploys", answer => MorningRoundPageFigures.Deploys(answer.GetProperty("succeeded"), answer.GetProperty("failed"), clock));
        Check("environments", MorningRoundPageFigures.Environments);
        Check("bugs", MorningRoundPageFigures.Bugs);
        Check("review", MorningRoundPageFigures.Review);
        Check("quota", answer => MorningRoundPageFigures.Quota(answer, clock));

        void Check(string name, Func<JsonElement, RoundHeadline> figure)
        {
            var cases = root.GetProperty(name).EnumerateArray().ToArray();
            Assert.NotEmpty(cases);
            foreach (var row in cases)
            {
                var headline = figure(row.GetProperty("answer"));
                Assert.Equal((row.GetProperty("value").GetString(), row.GetProperty("note").GetString()), (headline.Value, headline.Compare));
            }
        }
    }
}
