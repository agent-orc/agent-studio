using AgentStudio.TaskServer.Contracts;
using LocalReviewAttempt = AgentStudio.Shared.ReviewAttemptDto;

namespace AgentStudio.Runner;

public sealed partial class AttemptAuthorityService
{
    internal void ObserveReviewCapabilityBlockers(
        IEnumerable<(LocalReviewAttempt Attempt, IReadOnlyList<string> Missing)> observations, DateTime now)
    {
        lock (_gate)
        {
            var changed = false;
            foreach (var (observed, missing) in observations)
            {
                var review = FindReview(observed.AttemptId);
                if (review is null || !MatchesPendingBlockerReview(review, observed)
                    || (review.MissingCapabilities ?? []).SequenceEqual(missing)) continue;
                review.CapabilityBlockedSince = missing.Count == 0 ? null : review.CapabilityBlockedSince ?? now;
                review.MissingCapabilities = missing.Count == 0 ? null : missing;
                _dirtyRecordIds.Add("v:" + review.AttemptId);
                changed = true;
            }
            if (changed) PersistLocked();
        }
    }

    internal IReadOnlyList<ReviewCapabilityBlockerDto> ListReviewCapabilityBlockers(DateTime cutoff)
    {
        lock (_gate)
            return _state.ReviewAttempts.Where(review =>
                    review.State == AttemptLifecycleState.Pending && IsCurrentReview(review)
                    && review.CapabilityBlockedSince <= cutoff && review.MissingCapabilities is { Count: > 0 })
                .Select(review => MonolithTransitionAdapter.DescribeReviewCapabilityBlocker(review.AttemptId, review.TaskKey,
                    review.CapabilityBlockedSince!.Value, review.MissingCapabilities!))
                .ToArray();
    }

    internal AttemptWriteResult ReplaceBlockedReview(LocalReviewAttempt observed, ReviewPlanDto plan,
        DateTime cutoff, string reason)
    {
        lock (_gate)
        {
            var review = FindReview(observed.AttemptId);
            if (review is null || !MatchesPendingBlockerReview(review, observed)
                || review.CapabilityBlockedSince is not { } since || since > cutoff)
                return new(AttemptWriteStatus.InvalidState, observed.AttemptId, "The queued review or delivery changed.");

            ReviewPlanDto? sealedPlan;
            try { sealedPlan = SealReviewPlan(plan, review.Subject.ExpectedResultSha); }
            catch (ArgumentException exception)
            {
                return new(AttemptWriteStatus.Invalid, observed.AttemptId, exception.Message);
            }

            var now = _utcNow();
            var replacement = new ReviewAttemptRecord
            {
                AttemptId = NewId("review"),
                TaskKey = review.TaskKey,
                RepositoryId = review.RepositoryId,
                SourceRunAttemptId = review.SourceRunAttemptId,
                SourceReviewAttemptId = review.AttemptId,
                Priority = review.Priority,
                Subject = CopySubjectWithPlan(review.Subject, sealedPlan),
                State = AttemptLifecycleState.Pending,
                AuthorityEpoch = _state.AuthorityEpoch,
                CreatedAt = now,
            };
            review.State = AttemptLifecycleState.Superseded;
            review.Outcome = ReviewTerminalOutcome.Superseded;
            review.TerminalReason = reason;
            review.TerminalAt = now;
            _dirtyRecordIds.Add("v:" + review.AttemptId);
            _state.ReviewAttempts.Add(replacement);
            _state.CurrentReviewByTask[replacement.TaskKey] = replacement.AttemptId;
            _state.CurrentSubjectByTask[replacement.TaskKey] = replacement.Subject;
            PersistLocked();
            return new(AttemptWriteStatus.Accepted, replacement.AttemptId, ReviewAttempt: ToDto(replacement));
        }
    }

    private bool MatchesPendingBlockerReview(ReviewAttemptRecord review, LocalReviewAttempt observed)
        => review.State == AttemptLifecycleState.Pending && IsCurrentReview(review) && IsReviewedDeliveryCurrentLocked(review)
           && review.LastFence == observed.LastFence && review.AuthorityEpoch == observed.AuthorityEpoch
           && ReferenceEquals(review.Subject.Plan, observed.Subject.Plan);
}
