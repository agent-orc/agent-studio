namespace AgentStudio.TaskServer.Contracts;

/// <summary>One fenced attempt as the Task Server issued it.</summary>
public sealed record AttemptExecutionKey(string AttemptId, string LeaseId, long Fence);

/// <summary>What a caller submits: the attempt, its role and the choice persisted before launch.</summary>
public sealed record AttemptExecutionRequest(string Role, AttemptExecutionKey Key, AttemptExecutionChoice Choice);

/// <summary>
/// <see cref="Choice"/> is null only for a ledger entry written before the
/// choice existed; such an entry still loads and reports its state.
/// </summary>
public sealed record AttemptExecutionStatus(
    AttemptExecutionKey Key, string Executor, AttemptExecutionState State,
    AttemptExecutionChoice? Choice, string? Reason, DateTime UpdatedAtUtc);

/// <summary>The executor's result for one fence. <see cref="Digest"/> identifies it across duplicates and restarts.</summary>
public sealed record AttemptExecutionResult(
    AttemptExecutionKey Key, string Executor, string Outcome, int? ExitCode, string Digest, string Payload);

public sealed class AttemptExecutionException(AttemptExecutionErrorClass error, string message) : Exception(message)
{
    public AttemptExecutionErrorClass Error { get; } = error;
    public string Code => AttemptExecutionContract.Code(Error);
}

/// <summary>
/// The shared execution contract (AGT-5038). Every operation is keyed by the
/// attempt, lease and fence; a lower fence is stale and a duplicate call
/// returns the recorded state instead of acting twice. Reference:
/// <c>docs/areas/execution-and-runner/execution-contract.md</c>.
/// </summary>
public interface IAttemptExecutor
{
    string Kind { get; }
    Task<AttemptExecutionStatus> LookupAsync(AttemptExecutionKey key, CancellationToken ct);
    Task<AttemptExecutionStatus> CancelAsync(AttemptExecutionKey key, string reason, CancellationToken ct);
    /// <summary>Null while the attempt still runs.</summary>
    Task<AttemptExecutionResult?> CollectResultAsync(AttemptExecutionKey key, CancellationToken ct);
    Task<AttemptExecutionStatus> AcknowledgeAsync(AttemptExecutionKey key, string resultDigest, CancellationToken ct);
}

/// <summary>Submit carries the executor-specific work description.</summary>
public interface IAttemptExecutor<in TWork> : IAttemptExecutor
{
    Task<AttemptExecutionStatus> SubmitAsync(AttemptExecutionRequest request, TWork work, CancellationToken ct);
}

