namespace AgentStudio.OrchestrationDecisions;

/// <summary>
/// Frozen facts about one test that a settled review found red on the integration branch.
/// <paramref name="AlreadyRecorded"/>: an incident already carries this review for this test.
/// <paramref name="NamedByOpenRepair"/>: an open incident or an open repair card names the test.
/// <paramref name="RepairedAfterComparison"/>: a completed repair of the test is published, and the
/// compared commit does not contain it.
/// </summary>
public sealed record ReviewRedTestFacts(
    bool AlreadyRecorded,
    bool ComparedCommitOnIntegrationBranch,
    bool NamedByOpenRepair,
    bool Quarantined,
    bool PassedOnLaterTip,
    bool RepairedAfterComparison);

public enum ReviewRedTestAction { OpenRepair, AddEvidence, Drop }

public sealed record ReviewRedTestDecision(ReviewRedTestAction Action, string Reason);

/// <summary>
/// AGT-5621: what a review's red integration branch means for one named test. The result is a repair,
/// evidence on the repair that already exists, or nothing. It never quarantines a test, stops the
/// develop line or accepts a card; only a post-merge run decides about the first two.
/// </summary>
public static class ReviewRedTestPolicy
{
    public static ReviewRedTestDecision Decide(ReviewRedTestFacts facts)
    {
        if (facts.AlreadyRecorded)
            return new(ReviewRedTestAction.Drop, "This review is already recorded for the test.");
        if (!facts.ComparedCommitOnIntegrationBranch)
            return new(ReviewRedTestAction.Drop, "The compared commit is not on the integration branch.");
        if (facts.NamedByOpenRepair)
            return new(ReviewRedTestAction.AddEvidence, "An open incident or repair card already names the test.");
        if (facts.Quarantined)
            return new(ReviewRedTestAction.Drop, "The test is quarantined.");
        if (facts.PassedOnLaterTip)
            return new(ReviewRedTestAction.Drop, "A post-merge run passed the test on a tip that contains the compared commit.");
        if (facts.RepairedAfterComparison)
            return new(ReviewRedTestAction.Drop, "A completed repair of the test is newer than the compared commit.");
        return new(ReviewRedTestAction.OpenRepair, "The test is red on the integration branch and nothing repairs it.");
    }

    /// <summary>
    /// A review incident has no receipt of its own, so its settled repair card closes it. Once a
    /// post-merge run has added its receipt, the rules for that run apply instead.
    /// </summary>
    public static bool ClosesWithRepair(string? repairLane)
        => RedDevelopRepairPolicy.RecurringCard(repairLane) == RecurringRepairCardAction.CreateNew;
}
