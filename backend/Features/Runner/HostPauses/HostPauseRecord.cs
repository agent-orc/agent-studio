using AgentStudio.OrchestrationDecisions;

namespace AgentStudio.Runner;

/// <summary>What the server remembers about the environment preparations of one host.</summary>
internal sealed record HostPauseRecord(string Host)
{
    /// <summary>Runner and client ids that worked under this host name.</summary>
    public IReadOnlyList<string> RunnerIds { get; init; } = [];
    public IReadOnlyList<HostPreparationEvent> Events { get; init; } = [];
    public ActiveHostPause? Pause { get; init; }
    /// <summary>The pause a successful test card ended; the same attempt can still fail while its process starts.</summary>
    public EndedHostPause? Ended { get; init; }
    /// <summary>Cards that get their budget and their place in Ready back.</summary>
    public IReadOnlyList<HostPauseReturn> Returns { get; init; } = [];
    /// <summary>Activity entries that are decided but not written yet.</summary>
    public IReadOnlyList<HostPauseActivity> Activity { get; init; } = [];
}

/// <param name="Excused">The failure belongs to a pause and is not charged to the card.</param>
internal sealed record HostPreparationEvent(
    string AttemptId, string TaskId, string WatchPath, string TaskKey, bool Failed, DateTime At,
    string? Fingerprint = null, string? Reason = null, bool Settled = false, bool Excused = false)
{
    // A card id is unique within its project only.
    internal static string CardIdOf(string watchPath, string taskId) => watchPath + "|" + taskId;

    [System.Text.Json.Serialization.JsonIgnore]
    public string CardId => CardIdOf(WatchPath, TaskId);
    public HostPreparationResult ToResult() => new(CardId, Failed, At, Settled);
}

internal sealed record ActiveHostPause(
    DateTime StartedAt, TimeSpan Duration, string Reason, IReadOnlyList<HostPauseFailedCard> Cards,
    string WatchPath, string? TestAttemptId = null, string? TestLeaseKey = null, string? TestCard = null)
{
    public DateTime EndsAt => StartedAt + Duration;
}

internal sealed record HostPauseFailedCard(string CardId, string TaskKey, DateTime FailedAt, string Reason);

internal sealed record EndedHostPause(ActiveHostPause Pause, DateTime EndedAt);

internal sealed record HostPauseReturn(string TaskId, string WatchPath, string TaskKey, string Fingerprint, int Failures);

internal sealed record HostPauseActivity(string WatchPath, DateTime At, bool Begins, string Summary, string Reasoning);
