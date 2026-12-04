using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

public sealed partial class AttemptAuthorityService
{
    internal bool HoldReviewPlan(ReviewAttemptDto observed, ReviewPlanReaderIncompatibleException failure)
    {
        lock (_gate)
        {
            var review = FindReview(observed.AttemptId);
            if (review is null || !MatchesReviewPlanRead(review, observed)) return false;

            var current = IsCurrentReview(review) && IsReviewedDeliveryCurrentLocked(review);
            if (current)
            {
                var hold = failure.ToHold(_utcNow());
                if (review.PlanReaderHold is { } previous && previous.RequiredCapability == hold.RequiredCapability)
                    hold = hold with { Since = previous.Since };
                review.PlanReaderHold = hold;
            }
            if (observed.Lease is not null && observed.State == AttemptLifecycleState.Leased)
                ReleaseUndeliveredReviewClaimLocked(review);
            PersistLocked();
            return current;
        }
    }

    internal bool FreezeReadReviewPlan(ReviewAttemptDto observed, Contract.ReviewPlanDto plan)
    {
        lock (_gate)
        {
            var review = FindReview(observed.AttemptId);
            if (review is null || !MatchesReviewPlanRead(review, observed)) return false;
            if (!IsCurrentReview(review) || !IsReviewedDeliveryCurrentLocked(review))
            {
                ReleaseUndeliveredReviewClaimLocked(review);
                PersistLocked();
                return false;
            }

            review.Subject = CopySubjectWithPlan(review.Subject, plan);
            _state.CurrentSubjectByTask[review.TaskKey] = review.Subject;
            review.PlanReaderHold = null;
            PersistLocked();
            return true;
        }
    }

    internal IReadOnlyList<(string TaskKey, ReviewPlanReaderHold Hold)> ListReviewPlanReaderHolds()
    {
        lock (_gate)
        {
            return _state.ReviewAttempts
                .Where(review => review.PlanReaderHold is not null && IsCurrentReview(review)
                    && IsReviewedDeliveryCurrentLocked(review)
                    && (!Terminal(review.State) || review.PendingInfrastructureRetryAt is not null))
                .Select(review => (review.TaskKey, review.PlanReaderHold!)).ToArray();
        }
    }

    private static bool MatchesReviewPlanRead(ReviewAttemptRecord review, ReviewAttemptDto observed)
        => review.State == observed.State && review.LastFence == observed.LastFence
            && review.AuthorityEpoch == observed.AuthorityEpoch
            && Same(review.Lease?.LeaseId, observed.Lease?.LeaseId)
            && ReferenceEquals(review.Subject.Plan, observed.Subject.Plan)
            && review.PlanReaderHold == observed.PlanReaderHold
            && (!Terminal(review.State) || review.PendingInfrastructureRetryAt is not null);

    private void ReleaseUndeliveredReviewClaimLocked(ReviewAttemptRecord review)
    {
        if (!Blank(review.CurrentClaimDeliveryKey))
            review.IdempotencyKeys.Remove(review.CurrentClaimDeliveryKey!);
        _deferrableReviewClaims.Remove((review.AttemptId, review.Lease!.Fence));
        review.CurrentClaimDeliveryKey = null;
        review.Lease = null;
        review.State = AttemptLifecycleState.Pending;
    }
}
