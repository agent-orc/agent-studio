using AgentStudio.OrchestrationDecisions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class CheckoutIncidentRecoveryPolicyTests
{
    // clock-independent: The policy uses the fixed historical incident timestamps.
    private static readonly DateTime AcceptedAt = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime IncidentAt = new(2026, 12, 22, 12, 34, 0, DateTimeKind.Utc);

    private static CheckoutIncidentRecoveryFacts MatchingFacts() => new(
        "Coding Agent Runner", TaskStates.HumanReview,
        new(TimelineActors.System, TaskStates.Completed, TaskStates.HumanReview,
            LaneChangeCauses.AcceptanceIntegrationFailed, "diverged from origin: a645c0e", IncidentAt),
        new("human:owner", TaskStates.HumanReview, TaskStates.Completed, LaneChangeCauses.Accepted, null, AcceptedAt),
        AcceptedAt.AddMinutes(-1));

    [Fact]
    public void EarlierAcceptanceIsRecoverable()
    {
        var facts = MatchingFacts();
        Assert.True(CheckoutIncidentRecoveryPolicy.Matches(facts));
        Assert.True(CheckoutIncidentRecoveryPolicy.Matches(facts with { ReviewCompletedAtUtc = null }));
        Assert.True(CheckoutIncidentRecoveryPolicy.Matches(facts with { ReviewCompletedAtUtc = AcceptedAt }));
    }

    [Fact]
    public void OnlyTheIncidentLaneMoveIsRecoverable()
    {
        var facts = MatchingFacts();
        var move = facts.LastMove!;
        var acceptance = facts.PreviousAcceptance!;
        CheckoutIncidentRecoveryFacts[] refused =
        [
            facts with { Project = "Other project" },
            facts with { State = TaskStates.Completed },
            facts with { LastMove = null },
            facts with { PreviousAcceptance = null },
            facts with { LastMove = move with { Actor = "human:owner" } },
            facts with { LastMove = move with { From = TaskStates.AutoReview } },
            facts with { LastMove = move with { To = TaskStates.Ready } },
            facts with { LastMove = move with { Cause = LaneChangeCauses.OperatorMove } },
            facts with { LastMove = move with { Reason = null } },
            facts with { LastMove = move with { Reason = "diverged from origin: other commit" } },
            facts with { LastMove = move with { Reason = "a645c0e" } },
            facts with { LastMove = move with { AtUtc = IncidentAt.AddMinutes(-20) } },
            facts with { LastMove = move with { AtUtc = IncidentAt.AddMinutes(3) } },
            facts with { PreviousAcceptance = acceptance with { To = TaskStates.HumanReview } },
            facts with { PreviousAcceptance = acceptance with { Actor = null } },
            facts with { PreviousAcceptance = acceptance with { AtUtc = default } },
            facts with { PreviousAcceptance = acceptance with { AtUtc = IncidentAt.AddSeconds(1) } },
            facts with { ReviewCompletedAtUtc = AcceptedAt.AddSeconds(1) },
        ];
        Assert.All(refused, candidate => Assert.False(CheckoutIncidentRecoveryPolicy.Matches(candidate)));
    }
}
