namespace AgentStudio.TaskServer.Contracts;

/// <summary>A point-in-time read of active attempt leases by the execution authority.</summary>
public sealed record ExecutionLeaseObservation(DateTime ObservedAt, IReadOnlyList<ExecutionAttemptLease> Attempts,
    bool Truncated)
{
    public const int Limit = 128;
    public const string TaskServerSegment = "/execution-attempts";
    public const string TaskServerPath = "/api/v1/management" + TaskServerSegment;
}

public sealed record ExecutionAttemptLease(string Kind, string AttemptId, string? ProjectId, string? CardId,
    string CardKey, string ExecutorId, string? InstanceId, string? HostId, DateTime AcquiredAt, DateTime ExpiresAt,
    string? CardReference = null);
