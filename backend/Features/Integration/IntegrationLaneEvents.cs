using System.Collections.Concurrent;
using System.Text.Json;

namespace AgentStudio.Integration;

/// <summary>Typed, append-only delivery evidence owned by the Task Server.</summary>
public sealed record IntegrationLaneEvent(
    string Project, string JobId, long Sequence, DateTimeOffset AtUtc, string Kind,
    DateTimeOffset? DeliveredAtUtc = null, long? MergeLockWaitMs = null,
    long? QueueWaitMs = null, long? DurationMs = null, long? PublicationLockWaitMs = null,
    string? Level = null,
    string? Outcome = null, string? ReuseToken = null, string? Reason = null,
    string? Receipt = null, string? HoldingProject = null, bool? CollisionDetected = null, IReadOnlyDictionary<string, long>? StageDurationsMs = null, DateTimeOffset? ReviewPassedAtUtc = null,
    int? GateAttempts = null, IReadOnlyList<string>? GateRetryReasons = null, bool StageTimingsIncomplete = false,
    string? DeliverySha = null, DateTimeOffset? GateStartedAtUtc = null, DateTimeOffset? GateCompletedAtUtc = null,
    string? WaitReason = null, string? BlockingJobId = null, string? QuarantineTest = null, string? RepairCardId = null);

public static class IntegrationLaneEvents
{
    private static readonly ConcurrentDictionary<string, object> Locks = new(StringComparer.Ordinal);
    private static readonly AsyncLocal<long?> Ambient = new();
    public const string FileName = "integration-lane-events.jsonl";

    /// <summary>The delivery sequence of the integration running on this async flow.</summary>
    public static long? CurrentSequence => Ambient.Value;

    /// <summary>
    /// Scopes the runner's events to the coordinator's delivery. An event with
    /// no explicit or ambient sequence belongs to no lane delivery (a local
    /// merge) and is not recorded, so it can never borrow another delivery's
    /// sequence from the file. Deferred workers must carry the sequence explicitly.
    /// </summary>
    public static IDisposable BeginDelivery(long sequence)
    {
        var previous = Ambient.Value;
        Ambient.Value = sequence;
        return new Scope(previous);
    }

    private sealed class Scope(long? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }

    public static void Append(string folder, string project, string jobId, string kind,
        long? sequence = null, DateTimeOffset? deliveredAtUtc = null,
        long? mergeLockWaitMs = null, long? queueWaitMs = null, long? durationMs = null,
        long? publicationLockWaitMs = null,
        string? level = null, string? outcome = null, string? reuseToken = null,
        string? reason = null, string? receipt = null, string? holdingProject = null,
        bool? collisionDetected = null, DateTimeOffset? atUtc = null,
        IReadOnlyDictionary<string, long>? stageDurationsMs = null, DateTimeOffset? reviewPassedAtUtc = null,
        int? gateAttempts = null, IReadOnlyList<string>? gateRetryReasons = null, bool stageTimingsIncomplete = false,
        string? deliverySha = null, DateTimeOffset? gateStartedAtUtc = null, DateTimeOffset? gateCompletedAtUtc = null,
        IntegrationLaneWait? wait = null)
    {
        var currentSequence = sequence ?? Ambient.Value;
        if (currentSequence is null || !Directory.Exists(folder)) return;
        try
        {
            var path = Path.Combine(folder, FileName);
            lock (Locks.GetOrAdd(path, _ => new object()))
            {
                var row = new IntegrationLaneEvent(project, jobId, currentSequence.Value,
                    atUtc ?? DateTimeOffset.UtcNow, kind, deliveredAtUtc, mergeLockWaitMs,
                    queueWaitMs, durationMs, publicationLockWaitMs, level, outcome, reuseToken, reason,
                    receipt, holdingProject, collisionDetected, stageDurationsMs, reviewPassedAtUtc, gateAttempts, gateRetryReasons, stageTimingsIncomplete,
                    deliverySha, gateStartedAtUtc, gateCompletedAtUtc,
                    wait?.Reason, wait?.BlockingJobId, wait?.QuarantineTest, wait?.RepairCardId);
                File.AppendAllText(path, JsonSerializer.Serialize(row) + "\n");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { SilentCatch.Note(ex, "IntegrationLaneEvents: event append unavailable"); }
    }

    /// <summary>Recover only the delivery queued for this exact approved SHA.</summary>
    public static long? PublicationSequence(string folder, string? approvedSha)
        => string.IsNullOrWhiteSpace(approvedSha) ? null : Read(folder)
            .LastOrDefault(e => e.Kind == "publication-queued"
                && string.Equals(e.Receipt, approvedSha, StringComparison.OrdinalIgnoreCase))?.Sequence;

    public static IReadOnlyList<IntegrationLaneEvent> Read(string folder)
    {
        var path = Path.Combine(folder, FileName);
        if (!File.Exists(path)) return [];
        var events = new List<IntegrationLaneEvent>();
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                try
                {
                    if (JsonSerializer.Deserialize<IntegrationLaneEvent>(line) is { } row)
                        events.Add(row);
                }
                catch (JsonException ex) { SilentCatch.Note(ex, "IntegrationLaneEvents: torn event ignored"); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { SilentCatch.Note(ex, "IntegrationLaneEvents: event read unavailable"); }
        return events;
    }
}
