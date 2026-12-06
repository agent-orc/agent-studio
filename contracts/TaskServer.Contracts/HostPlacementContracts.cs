namespace AgentStudio.TaskServer.Contracts;

/// <summary>One physical host's tested placement facts. Repository mirrors are hints only.</summary>
public sealed record HostPlacementAdvertisement(
    string HostId,
    string RunnerId,
    string InstanceId,
    IReadOnlyList<string> Roles,
    string OperatingSystem,
    string Architecture,
    IReadOnlyList<string> Executors,
    IReadOnlyList<string> ToolchainDigests,
    IReadOnlyList<string> ProviderBindings,
    IReadOnlyList<string> RepositoryIds,
    IReadOnlyList<string> WarmRepositoryIds,
    long Version,
    DateTime UpdatedAt,
    bool RunnerObserved = false);

public sealed record UpsertHostPlacementRequest(
    string RunnerId,
    string InstanceId,
    IReadOnlyList<string> Roles,
    string OperatingSystem,
    string Architecture,
    IReadOnlyList<string> Executors,
    IReadOnlyList<string> ToolchainDigests,
    IReadOnlyList<string> ProviderBindings,
    IReadOnlyList<string> RepositoryIds,
    IReadOnlyList<string> WarmRepositoryIds,
    long ExpectedVersion,
    bool RunnerObserved = false);

public static class HostPlacementProtocol
{
    public const string Capability = "host-placement-observation";
    public static readonly TimeSpan RepositoryProofLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ObservationLifetime = TimeSpan.FromMinutes(3);
}

public sealed record PlacementShadowReceipt(
    long Id,
    string TaskId,
    string RunnerId,
    string HostId,
    string ActualStatus,
    string ShadowStatus,
    IReadOnlyList<string> MatchedRequirements,
    IReadOnlyList<string> RejectedReasons,
    long AllocationVersion,
    int GrantHalfCores,
    string? LeaseId,
    long? Fence,
    long AuthorityEpoch,
    DateTime ObservedAt,
    string? ProjectId = null,
    CodingPlacementEvidence? CodingEvaluation = null);

public sealed record CodingPlacementEvidence(
    DateTime? EnteredReadyAt,
    string Reason,
    bool CanaryEnforced,
    string? WarmPeerHostId,
    string? WarmPeerReason);
