namespace AgentStudio.Review;

public sealed partial class AttemptAuthorityService
{
    /// <summary>Whether one more attempt may start on this CLI and sign-in now (AGT-5225).</summary>
    internal bool HasClaudeRoom(ProviderLeaseUse use) => ClaudeRefusal(use) is null;

    /// <summary>Why one more attempt on this CLI and sign-in must wait now, or null when it may start.</summary>
    internal string? ClaudeRefusal(ProviderLeaseUse use)
    {
        var limit = ClaudeLimit(use);
        lock (_gate) return ClaudeRefusalLocked(use, limit, _utcNow());
    }

    /// <summary>
    /// Books the Claude steps of a selected review on its lease, or returns why
    /// it must wait. A review's route is resolved only after its lease was
    /// taken, so this is the counting step of a review claim. The caller
    /// relinquishes the lease on a refusal.
    /// </summary>
    internal string? BookClaudeReview(string attemptId, long fence, ProviderLeaseUse use)
    {
        var limit = ClaudeLimit(use);
        lock (_gate)
        {
            var review = FindReview(attemptId);
            if (review is not { State: AttemptLifecycleState.Leased, Lease: { } lease } || lease.Fence != fence)
                return $"{ClaudeParallelCap.Code}: the review lease ended before its Claude steps were counted; "
                    + "the review waits for the next claim.";
            if (ClaudeRefusalLocked(use, limit, _utcNow()) is { } refusal) return refusal;
            lease.ProviderUse = use;
            PersistLocked();
            return null;
        }
    }

    /// <summary>The live coding and review leases that run on Claude, over all hosts and sign-ins.</summary>
    internal int ActiveClaudeAttempts()
    {
        lock (_gate) return ActiveProviderUses(_utcNow()).Count(use => use.CliType == CliTypes.Claude);
    }

    // The stored limit (AGT-5482). Read before _gate: the first policy read can
    // migrate settings files, and no lock order may form with the policy store.
    private int? ClaudeLimit(ProviderLeaseUse? use)
        => use?.CliType == CliTypes.Claude && _policy is not null
            ? ClaudeParallelSetting.Of(_policy.Get()) : ClaudeParallelSetting.Default;

    // Runs and reviews of every host share this store and its gate, so two
    // claims cannot both take the last place.
    private string? ClaudeRefusalLocked(ProviderLeaseUse use, int? limit, DateTime now)
        => ClaudeParallelCap.Refusal(ActiveProviderUses(now), use, limit);

    private IEnumerable<ProviderLeaseUse> ActiveProviderUses(DateTime now)
        => ActiveExecutorLeases(now).Select(attempt => attempt.Lease.ProviderUse).OfType<ProviderLeaseUse>();
}
