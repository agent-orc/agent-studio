using System.Collections.Concurrent;
using System.Globalization;

namespace AgentStudio.Integration;

/// <summary>One row of a project's delivery integration queue, in drain order.</summary>
public sealed record DeliveryIntegrationQueueRow(string JobId, string Activity, DateTimeOffset? SinceUtc)
{
    internal string? ReviewAttemptId { get; init; }
    internal string? ResultSha { get; init; }
    internal string? Target { get; init; }
    internal DateTimeOffset? HoldsObservedAtUtc { get; init; }
    internal IReadOnlyList<ObservedConflictHold> Holds { get; init; } = [];
    internal string? WaitReason { get; init; }
    internal bool InLane => Holds.Count == 0 && WaitReason is null;
}

public sealed record IntegrationConflictReservationStatus(
    string JobId, string CardKey, string Target, DateTimeOffset SinceUtc,
    IReadOnlyList<string> Paths, IReadOnlyList<string> HeldDeliveries);

internal sealed record DeliveryIntegrationQueueSnapshot(
    IReadOnlyList<DeliveryIntegrationQueueRow> Rows, DateTimeOffset PublishedAtUtc,
    IReadOnlyList<IntegrationConflictReservationStatus> Reservations);

/// <summary>Where one card stands in its project's delivery integration queue.</summary>
public sealed record DeliveryIntegrationQueuePosition(
    int Position, int Total, IReadOnlyList<DeliveryIntegrationQueueRow> Ahead, string? PreviousFailure,
    string Activity = DeliveryIntegrationQueueBoard.Waiting)
{
    internal IReadOnlyList<ObservedConflictHold> Holds { get; init; } = [];
    internal string? WaitReason { get; init; }
    internal bool IsHeld => Holds.Count > 0;

    /// <summary>
    /// The queue sentence on the card (AGT-4020): its position, what is in
    /// front of it and, after a failed attempt, why that attempt failed.
    /// </summary>
    public string Describe()
    {
        var text = IsHeld ? DescribeHold(Holds[0], Holds.Count > 1)
            : WaitReason ?? (Ahead.Count == 0
            ? Activity == DeliveryIntegrationQueueBoard.Waiting
                ? $"integration queue position 1 of {Total}; nothing in front"
                : $"integration queue position 1 of {Total}; {Activity} now"
            : $"integration queue position {Position} of {Total}; in front: "
              + string.Join(", ", Ahead.Take(MaxNamed).Select(DescribeRow))
              + (Ahead.Count > MaxNamed ? $" and {Ahead.Count - MaxNamed} more" : ""));
        return string.IsNullOrWhiteSpace(PreviousFailure)
            ? text
            : $"{text}; previous attempt failed: {Trim(PreviousFailure)}";
    }

    private const int MaxNamed = 4;
    private const int MaxHoldPaths = 3;

    private static string DescribeHold(ObservedConflictHold hold, bool hasOtherHolders)
    {
        var files = string.Join(", ", hold.ConflictPaths.Take(MaxHoldPaths));
        var remaining = hold.ConflictPaths.Count - MaxHoldPaths;
        if (remaining > 0) files += $" and {remaining} more file{(remaining == 1 ? "" : "s")}";
        var fileReason = files.Length == 0 ? "" : $" for {files}";
        var since = hold.HeldSinceUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        return $"held by the conflict recovery of {hold.CardKey}{fileReason} since {since}. "
            + $"Released when {hold.CardKey} lands or leaves Ready, Progress and Auto Review."
            + (hasOtherHolders ? " Other conflict recoveries also hold this delivery." : "");
    }

    private static string DescribeRow(DeliveryIntegrationQueueRow row)
        => row.Activity == DeliveryIntegrationQueueBoard.Waiting
            ? row.JobId
            : row.SinceUtc is { } since
                ? $"{row.JobId} ({row.Activity} since {since.UtcDateTime.ToString("HH:mm:ss'Z'", CultureInfo.InvariantCulture)})"
                : $"{row.JobId} ({row.Activity})";

    private static string Trim(string value)
    {
        var line = value.ReplaceLineEndings(" ").Trim();
        return line.Length <= 240 ? line : line[..237] + "...";
    }
}

/// <summary>
/// The live delivery integration queue per project, published by
/// <see cref="RemoteDeliveryIntegrationCoordinator"/> and read by the card's
/// live status. Before AGT-4020 a waiting card said only "waiting for delivery
/// integration", so six accepted cards behind one 55-minute gate looked idle.
/// </summary>
public sealed class DeliveryIntegrationQueueBoard(TimeProvider? time = null, GateSlotUsageTracker? gateRuns = null)
{
    public const string Waiting = "waiting";
    public const string Integrating = "integrating";

    public static string CompilingTrain(int cards) => $"compiling the combined tree of {cards} cards";

    private readonly ConcurrentDictionary<string, DeliveryIntegrationQueueSnapshot> _queues =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _completions = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    internal DateTimeOffset ObservationTime => _time.GetUtcNow();

    public int WaitingCount => _queues.Values.Sum(snapshot => snapshot.Rows.Count(row => row.Activity == Waiting));

    public void Publish(string project, IReadOnlyList<DeliveryIntegrationQueueRow> rows)
        => Publish(project, rows, []);

    internal void Publish(string project, IReadOnlyList<DeliveryIntegrationQueueRow> rows,
        IReadOnlyList<IntegrationConflictReservationStatus> reservations)
    {
        var held = rows.SelectMany(row => row.Holds.Select(hold => (hold.Holder, hold.Target, row.JobId)))
            .ToLookup(item => (item.Holder, item.Target), item => item.JobId);
        _queues[project] = new(rows.ToArray(), ObservationTime, reservations.Select(reservation => reservation with
        {
            HeldDeliveries = held[(reservation.JobId, reservation.Target)].Distinct(StringComparer.Ordinal).ToArray(),
        }).ToArray());
    }

    internal DeliveryIntegrationQueueSnapshot? ReadProject(string project)
        => _queues.GetValueOrDefault(project) is { } snapshot
            ? snapshot with { Rows = WithGateOverrun(project, snapshot.Rows) }
            : null;

    /// <summary>
    /// AGT-4696: the running delivery of a project whose gate is past its class
    /// budget reads <c>gate running longer than usual (stage, minutes)</c>, so a
    /// stalled gate is visible on the lane instead of looking like normal work.
    /// </summary>
    private IReadOnlyList<DeliveryIntegrationQueueRow> WithGateOverrun(string project,
        IReadOnlyList<DeliveryIntegrationQueueRow> rows)
    {
        if (gateRuns?.Overrun(project) is not { } overrun) return rows;
        var running = rows.FirstOrDefault(row => row.Activity != Waiting);
        if (running is null) return rows;
        var label = running.Activity == Integrating
            ? overrun.Describe()
            : $"{running.Activity}; {overrun.Describe()}";
        return rows.Select(row => ReferenceEquals(row, running) ? row with { Activity = label } : row).ToArray();
    }

    internal void RecordCompletion(string project) => _completions[project] = ObservationTime;

    internal DateTimeOffset? LastCompletion(string project)
        => _completions.TryGetValue(project, out var completed) ? completed : null;

    /// <summary>A detached fleet snapshot, including current work and pending deliveries.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<DeliveryIntegrationQueueRow>> Read()
        => _queues.ToDictionary(item => item.Key,
            item => (IReadOnlyList<DeliveryIntegrationQueueRow>)WithGateOverrun(item.Key, item.Value.Rows).ToArray(),
            StringComparer.OrdinalIgnoreCase);

    public void Clear(string project) => _queues.TryRemove(project, out _);

    /// <summary>Remembers the failure of the card's last attempt; a success forgets it.</summary>
    public void RecordOutcome(string project, string jobId, string? failure)
    {
        var key = project + "\0" + jobId;
        if (string.IsNullOrWhiteSpace(failure)) _failures.TryRemove(key, out _);
        else _failures[key] = failure;
    }

    public DeliveryIntegrationQueuePosition? PositionOf(string project, string jobId)
    {
        if (!_queues.TryGetValue(project, out var snapshot)) return null;
        var rows = WithGateOverrun(project, snapshot.Rows);
        var row = rows.FirstOrDefault(item => string.Equals(item.JobId, jobId, StringComparison.OrdinalIgnoreCase));
        if (row is null) return null;
        var lane = rows.Where(item => item.InLane).ToArray();
        var ahead = row.InLane ? lane.TakeWhile(item => !ReferenceEquals(item, row)).ToArray() : [];
        _failures.TryGetValue(project + "\0" + jobId, out var failure);
        return new DeliveryIntegrationQueuePosition(row.InLane ? ahead.Length + 1 : 0, lane.Length, ahead, failure,
            row.Activity) { Holds = row.Holds, WaitReason = row.WaitReason };
    }
}
