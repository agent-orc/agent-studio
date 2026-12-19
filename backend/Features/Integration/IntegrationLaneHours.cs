namespace AgentStudio.Integration;

/// <summary>One lane delivery: the card and the lane sequence of that delivery.</summary>
public sealed record LaneDeliveryRef(string JobId, long Sequence);

/// <summary>One measured stage value of one delivery.</summary>
public sealed record LaneStageSample(string JobId, long Sequence, long Ms);

/// <summary>
/// Median and p90 of one stage over the deliveries that reached it in the
/// hour. <paramref name="Unknown"/> lists deliveries that reached the stage
/// but whose events (written before stage timings existed) carry no value.
/// </summary>
public sealed record LaneStageHour(string Stage, double? MedianMs, double? P90Ms,
    IReadOnlyList<LaneStageSample> Samples, IReadOnlyList<LaneDeliveryRef> Unknown);

/// <summary>
/// The deliveries of one project whose lane sequence ended in one UTC hour.
/// Conflict ejections are split by whether a gate verdict for the delivery
/// existed before the ejection. <paramref name="TrainShare"/> is the share of
/// integrated deliveries whose gate reused a post-merge train compile.
/// </summary>
public sealed record LaneHourRow(string Project, DateTimeOffset HourUtc,
    IReadOnlyList<LaneDeliveryRef> Integrated,
    IReadOnlyList<LaneDeliveryRef> ConflictBeforeGate,
    IReadOnlyList<LaneDeliveryRef> ConflictAfterGate,
    IReadOnlyList<LaneDeliveryRef> GateRed,
    IReadOnlyList<LaneDeliveryRef> TrainMembers, double? TrainShare,
    IReadOnlyList<LaneStageHour> Stages, int? PeakConcurrentStackedGates = null);

public sealed record LaneHoursResponse(DateTimeOffset AsOfUtc, DateTimeOffset FromUtc, int Hours,
    IReadOnlyList<LaneHourRow> Rows);

/// <summary>
/// Hourly integration-lane report from <c>integration-lane-events.jsonl</c>
/// (AGT-4658). A delivery counts once, in the hour of its terminal
/// <c>published</c> or <c>ejected</c> event, with every stage it reached.
/// </summary>
public static class IntegrationLaneHours
{
    public const int DefaultHours = 24;
    public const int MaxHours = 168;

    public const string QueueWait = "queueWait";
    public const string MergeLockWait = "mergeLockWait";
    public const string Merge = "merge";
    public const string GateTokenWait = "gateTokenWait";
    public const string GateRun = "gateRun";
    public const string Push = "push";
    public static readonly string[] Stages = [QueueWait, MergeLockWait, Merge, GateTokenWait, GateRun, Push];

    private const string PostMergeTrain = "post-merge-train";

    public static IReadOnlyList<LaneHourRow> Aggregate(
        IEnumerable<(string Project, IReadOnlyList<IntegrationLaneEvent> Events)> projects,
        DateTimeOffset fromUtc, DateTimeOffset nowUtc)
    {
        var rows = new List<LaneHourRow>();
        foreach (var (project, events) in projects)
        {
            var deliveries = events.GroupBy(row => (row.JobId, row.Sequence))
                .Select(group => Delivery(group.Key.JobId, group.Key.Sequence,
                    group.OrderBy(row => row.AtUtc).ToArray()))
                .OfType<DeliveryFacts>()
                .Where(delivery => delivery.EndedAtUtc >= fromUtc && delivery.EndedAtUtc <= nowUtc)
                .ToArray();
            rows.AddRange(deliveries.GroupBy(delivery => HourOf(delivery.EndedAtUtc))
                .OrderBy(hour => hour.Key)
                .Select(hour => Row(project, hour.Key, hour.OrderBy(d => d.EndedAtUtc).ToArray(), events)));
        }
        return rows;
    }

    public static DateTimeOffset HourOf(DateTimeOffset at)
    {
        var utc = at.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }

    private static LaneHourRow Row(string project, DateTimeOffset hour, DeliveryFacts[] deliveries,
        IReadOnlyList<IntegrationLaneEvent> events)
    {
        static IReadOnlyList<LaneDeliveryRef> Refs(IEnumerable<DeliveryFacts> rows)
            => rows.Select(row => row.Ref).ToArray();
        var integrated = deliveries.Where(d => d.Published).ToArray();
        var conflicts = deliveries.Where(d => !d.Published && d.Outcome is "Conflict" or "AgentRoundRequired").ToArray();
        var train = integrated.Where(d => d.TrainMember).ToArray();
        var stages = Stages.Select(stage =>
        {
            var reached = deliveries.Where(d => d.StagesMs.ContainsKey(stage)).ToArray();
            var samples = reached.Where(d => d.StagesMs[stage] is not null)
                .Select(d => new LaneStageSample(d.Ref.JobId, d.Ref.Sequence, d.StagesMs[stage]!.Value)).ToArray();
            var values = samples.Select(sample => (double)sample.Ms).ToArray();
            return new LaneStageHour(stage, PipelineBaselineMetrics.Percentile(values, .5),
                PipelineBaselineMetrics.Percentile(values, .9), samples,
                Refs(reached.Where(d => d.StagesMs[stage] is null)));
        }).ToArray();
        return new LaneHourRow(project, hour, Refs(integrated),
            Refs(conflicts.Where(d => !d.GateBeforeEnd)), Refs(conflicts.Where(d => d.GateBeforeEnd)),
            Refs(deliveries.Where(d => !d.Published && d.Outcome == "GateFailed")),
            Refs(train), integrated.Length == 0 ? null : (double)train.Length / integrated.Length,
            stages, PeakConcurrentStackedGates(events, hour));
    }

    private static int? PeakConcurrentStackedGates(IReadOnlyList<IntegrationLaneEvent> events, DateTimeOffset hour)
    {
        var endOfHour = hour.AddHours(1);
        var edges = events
            .Where(row => row.GateStartedAtUtc is { } start && row.GateCompletedAtUtc is { } end
                && start < end && start < endOfHour && end > hour)
            .SelectMany(row => new[]
            {
                (At: row.GateStartedAtUtc!.Value < hour ? hour : row.GateStartedAtUtc.Value, Delta: 1),
                (At: row.GateCompletedAtUtc!.Value > endOfHour ? endOfHour : row.GateCompletedAtUtc.Value, Delta: -1),
            })
            .OrderBy(edge => edge.At).ThenBy(edge => edge.Delta);
        var peak = 0;
        var active = 0;
        foreach (var edge in edges)
        {
            active += edge.Delta;
            peak = Math.Max(peak, active);
        }
        return peak == 0 ? null : peak;
    }

    private sealed record DeliveryFacts(LaneDeliveryRef Ref, DateTimeOffset EndedAtUtc, bool Published,
        string? Outcome, bool GateBeforeEnd, bool TrainMember, IReadOnlyDictionary<string, long?> StagesMs);

    /// <summary>
    /// The facts of one delivery up to its last terminal event; null while it
    /// is still in the lane or after a hand-off to another sequence. A stage
    /// key is present when the delivery reached that stage; its value is null
    /// when the events do not carry the duration.
    /// </summary>
    private static DeliveryFacts? Delivery(string jobId, long sequence, IntegrationLaneEvent[] rows)
    {
        var terminal = rows.LastOrDefault(row => row.Kind is "published" or "ejected");
        if (terminal is null) return null;
        rows = rows.Where(row => row.AtUtc <= terminal.AtUtc).ToArray();
        var stages = new Dictionary<string, long?>(StringComparer.Ordinal);

        // Queue wait: every enqueue (or re-entry) until the dequeue that follows it.
        // A dequeue without a recorded enqueue before it leaves the wait unknown.
        DateTimeOffset? queuedAt = null;
        long queueMs = 0;
        bool? queueKnown = null;
        foreach (var row in rows)
        {
            if (row.Kind is "enqueued" or "agent-round-re-entry" or "requeued" or "held") queuedAt = row.AtUtc;
            else if (row.Kind == "dequeued")
            {
                if (queuedAt is { } queued && row.AtUtc >= queued)
                    queueMs += (long)(row.AtUtc - queued).TotalMilliseconds;
                queueKnown = queueKnown != false && queuedAt is { } start && row.AtUtc >= start;
                queuedAt = null;
            }
        }
        if (queueKnown is { } known) stages[QueueWait] = known ? queueMs : null;

        var locks = rows.Where(row => row.Kind == "merge-lock-acquired").ToArray();
        if (locks.Length > 0) stages[MergeLockWait] = SumOrUnknown(locks, row => row.MergeLockWaitMs);
        var merges = rows.Where(row => row.Kind == "merge-finished").ToArray();
        if (merges.Length > 0)
            stages[Merge] = SumOrUnknown(merges, row => Stage(row, Merge) ?? row.DurationMs);

        // A reused verdict (per-task verdict, train compile) records zero
        // attempts and leaves any outstanding request open. An unfinished
        // request makes both gate stages unknown even when another attempt finished.
        var gates = new List<IntegrationLaneEvent>();
        var gateRequested = false;
        var gateOpen = false;
        var gateIncomplete = false;
        foreach (var row in rows)
        {
            if (row.Kind == "gate-requested")
            {
                if (gateOpen) gateIncomplete = true;
                gateRequested = gateOpen = true;
            }
            else if (row.Kind == "gate-finished" && row.GateAttempts != 0)
            {
                gateOpen = false;
                gates.Add(row);
            }
        }
        if (gateOpen) gateIncomplete = true;
        if (gates.Count > 0 || gateRequested)
        {
            stages[GateTokenWait] = gateIncomplete ? null : SumOrUnknown(gates, row => row.QueueWaitMs);
            stages[GateRun] = gateIncomplete ? null : SumOrUnknown(gates, row => row.DurationMs);
        }

        var published = terminal.Kind == "published";
        var pushes = rows.Where(row => row.Kind == "push-finished").ToArray();
        if (pushes.Length > 0) stages[Push] = SumOrUnknown(pushes, row => Stage(row, Push));
        else if (published) stages[Push] = null;

        return new DeliveryFacts(new LaneDeliveryRef(jobId, sequence), terminal.AtUtc, published,
            terminal.Outcome,
            rows.Any(row => row.Kind == "gate-finished"),
            rows.Any(row => row.Kind == "gate-finished"
                && (row.ReuseToken == PostMergeTrain || row.Level == PostMergeTrain)),
            stages);
    }

    private static long? Stage(IntegrationLaneEvent row, string stage)
        => row.StageDurationsMs is { } stages && stages.TryGetValue(stage, out var value) && value >= 0
            ? value : null;

    private static long? SumOrUnknown(IEnumerable<IntegrationLaneEvent> rows, Func<IntegrationLaneEvent, long?> value)
    {
        long sum = 0;
        foreach (var row in rows)
        {
            if (value(row) is not { } measured || measured < 0) return null;
            sum += measured;
        }
        return sum;
    }
}
