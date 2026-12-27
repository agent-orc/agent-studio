namespace AgentStudio.Review;

public sealed partial class AttemptAuthorityService
{
    /// <summary>Whether one more attempt may start on this CLI and sign-in now (AGT-5225).</summary>
    internal bool HasClaudeRoom(ProviderLeaseUse use)
    {
        lock (_gate) return HasClaudeRoomLocked(use, _utcNow());
    }

    /// <summary>
    /// Books the Claude steps of a selected review on its lease, or refuses when
    /// the sign-in is full. A review's route is resolved only after its lease
    /// was taken, so this is the counting step of a review claim. The caller
    /// relinquishes the lease on false.
    /// </summary>
    internal bool TryBookClaudeReview(string attemptId, long fence, ProviderLeaseUse use)
    {
        lock (_gate)
        {
            var review = FindReview(attemptId);
            if (review is not { State: AttemptLifecycleState.Leased, Lease: { } lease } || lease.Fence != fence)
                return false;
            if (!HasClaudeRoomLocked(use, _utcNow())) return false;
            lease.ProviderUse = use;
            PersistLocked();
            return true;
        }
    }

    // Runs and reviews of every host share this store and its gate, so two
    // claims cannot both take the last place.
    private bool HasClaudeRoomLocked(ProviderLeaseUse use, DateTime now)
        => ClaudeParallelCap.HasRoom(
            ActiveExecutorLeases(now).Select(attempt => attempt.Lease.ProviderUse).OfType<ProviderLeaseUse>(), use);
}
