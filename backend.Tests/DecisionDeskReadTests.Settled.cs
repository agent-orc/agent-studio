using System.Net;
using AgentStudio.Operator;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DecisionDeskReadTests
{
    /// <summary>
    /// AGT-5744: a decided decision card's detail stays readable once the
    /// card moves on to the archive, the normal next lifecycle step after
    /// Completed (the read model already treats Completed and Archive as the
    /// same "finished" state everywhere else, e.g. DecisionDeskReadModel.IsFinished).
    /// </summary>
    [Fact]
    public async Task An_archived_decided_decision_card_still_shows_its_recorded_choice()
    {
        const string key = "ALPHA-20";
        var decided = new DecisionContent
        {
            Question = "Ship now or wait?",
            Options =
            [
                new DecisionOption { Id = "ship", Label = "Ship now" },
                new DecisionOption { Id = "wait", Label = "Wait" },
            ],
            Status = DecisionStatuses.Decided,
            ChosenOptionId = "ship",
            Rationale = "Risk is acceptable.",
            DecidedBy = "owner",
            DecidedAt = At,
            History = [new DecisionHistoryEntry(DecisionStatuses.Decided, "ship", "Risk is acceptable.", "owner", At, null)],
        };
        WriteCard(key, TaskStates.Archive, TaskModes.Coding, decision: decided);

        using var factory = Build();
        using var http = LocalClient(factory);
        var occurrence = $"{OperatorDecisionTypes.DecisionCardOpened}|{Project}|{key}|0";

        using var response = await Read(http, occurrence, key);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var detail = await Body(response);
        var choice = detail["recordedChoice"]!;
        Assert.Equal("known", Value(choice, "state"));
        Assert.Equal("ship", Assert.Single(choice["value"]!["optionIds"]!.AsArray())!.GetValue<string>());
        Assert.Equal("owner", Value(choice["value"]!, "actor"));
    }
}
