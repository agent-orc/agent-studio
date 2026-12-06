using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Runner;

/// <summary>Applies the accepted review's Git evidence through integration recovery.</summary>
public sealed class ReviewTargetMergeConflictHandoff(
    AttemptAuthorityService authority,
    TaskScannerService scanner,
    ProjectSettingsService settings,
    IntegrationAgentRoundService rounds,
    HumanReviewEscalation escalation)
{
    internal static string ParkKey(string attemptId) => $"review-target-merge-conflict:{attemptId}";

    internal static bool WasHandled(IEnumerable<TimelineEvent> entries, string attemptId)
        => entries.Any(entry =>
            (entry.Kind == TimelineEventKinds.IntegrationRecoveryQueued
             && entry.Details?.GetValueOrDefault("reviewAttemptId") == attemptId)
            || (entry.Kind == TimelineEventKinds.LaneChanged
                && entry.Details?.GetValueOrDefault("idempotencyKey") == ParkKey(attemptId)));

    public async Task ApplyAsync(TaskInfo task, ReviewAttemptDto review, RemoteReviewSettlementEntry entry,
        Func<bool> ownsReview, CancellationToken ct)
    {
        var integrationBranch = TaskIntegrationBranch.Name(review.Subject.Plan?.IntegrationRef, fallback: string.Empty);
        if (review.Outcome != ReviewTerminalOutcome.DeliveryMergeConflict
            || !RemoteReviewSettlementPolicy.MatchesAcceptedReview(entry, review)
            || entry.Report.TargetMergeConflict is not { } conflict
            || integrationBranch.Length == 0)
            throw new InvalidDataException("The accepted review has no matching target merge conflict evidence.");

        if (task.State != TaskStates.AutoReview || !ownsReview()) return;
        IntegrationAgentRoundStartResult? round = null;
        var summary = entry.Report.Summary ?? conflict.Summary();
        authority.TryApplyForCurrentReviewedDelivery(review.AttemptId, () =>
        {
            if (!ownsReview() || scanner.FindJob(task.Id, task.WatchPath) is not { State: TaskStates.AutoReview } current)
                return;
            var project = settings.Get(current.ProjectName);
            var subject = ReviewSubjectStore.Read(current.FolderPath);
            var request = new RemoteDeliveryIntegrationRequest(current.ProjectName, current.Id, current.FolderPath,
                current.WatchPath, integrationBranch,
                project.IntegrationStrategy, PipelineTypes.Resolve(current),
                subject?.CompletedAtUtc ?? entry.ReceivedAtUtc, review.AttemptId, review.Subject.ExpectedResultSha);
            var result = MergeIntoIntegrationResult.Conflicted(conflict.Files, summary) with
            {
                PreviousIntegrationSha = conflict.IntegrationTipSha,
            };
            // This service prepares and publishes Ready synchronously under the current-delivery fence.
            round = rounds.TryStartAsync(request, result).GetAwaiter().GetResult();
        });
        if (round is not { Started: false } || !ownsReview() || !authority.IsReviewedDeliveryCurrent(review.AttemptId))
            return;

        var moved = await escalation.EscalateAsync(task.Id, task.WatchPath, task.ProjectName,
            HumanReviewEscalationCategories.AutoReviewEscalation, $"{summary} {round.Reason}", ct,
            authorityWrite: new AttemptWriteReference(review.AttemptId, review.LastFence,
                review.AuthorityEpoch, ParkKey(review.AttemptId)),
            expectedSourceState: TaskStates.AutoReview);
        if (moved.Status is not (MoveJobStatus.Success or MoveJobStatus.SourceStateMismatch))
            throw new IOException($"The review conflict could not be parked: {moved.Message}");
    }
}
