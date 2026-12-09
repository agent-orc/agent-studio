using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Shared;

namespace AgentStudio.Review;

public sealed partial class ReviewDecisionOrchestrator
{
    /// <summary>
    /// Names what a canonical remote-review card is actually waiting for
    /// (AGT-2860). The single old token said "executor" for every one of these,
    /// which was wrong for the two states that matter most after a restart: a
    /// review that already passed and an integration that already landed. Both
    /// are resumable by this backend, and <see cref="AutoReviewDeliveryResumeService"/>
    /// keys off exactly these reasons.
    /// </summary>
    private string ClassifyCanonicalReviewWait(TaskInfo info, string authorityKey)
    {
        var review = _attemptAuthority!.GetTaskProjection(authorityKey).CurrentReviewAttempt;
        var settlement = RemoteDeliverySettlementStore.Read(info.FolderPath);
        if (!RemoteDeliverySettlementStore.MatchesAttempt(settlement, review?.AttemptId))
            settlement = null;

        var integration = _integrationStatus?
            .BuildLookup([info])
            .GetValueOrDefault(info.TaskKey);
        var decision = AutoReviewResumePolicy.Decide(
            info.State,
            info.Fixture,
            review?.State,
            review?.Outcome,
            IntegrationStatuses.IsMerged(integration?.Status),
            settlement?.Stage,
            settlement?.ShouldIntegrate ?? false);

        return AutoReviewResumePolicy.ClassifyPostProcessingWait(decision);
    }
}
