using AgentStudio.Integration;

namespace AgentStudio.Projects;

/// <summary>A card named by the integration lane section, with what the page needs to open it.</summary>
public sealed record IntegrationLaneCardRef(string TaskKey, string? TaskId, string? WatchPath);

/// <summary>One part of the time between the end of coding and the merge, per card.</summary>
public sealed record IntegrationLanePart(string Id, string Label, CycleTimeStageAggregate Duration);

/// <summary>Share of the lane wait that one reason explains, over all cards of the window.</summary>
public sealed record IntegrationLaneReasonShare(string Reason, string Label, int Cards, double Seconds, double Share);

/// <summary>One of the longest lane waits, with its main reason and what held it.</summary>
public sealed record IntegrationLaneLongWait(
    string TaskId, string TaskKey, string WatchPath, string Title, DateTime CompletedAt,
    double Seconds, string Reason, string ReasonLabel,
    IntegrationLaneCardRef? BlockingCard, string? QuarantineTest, IntegrationLaneCardRef? RepairCard);

/// <summary>
/// The integration lane section of <c>GET /api/projects/{project}/cycle-time</c>
/// (AGT-5393): the five parts after coding, the lane wait with median and p90,
/// the shares of its reasons, and the longest waits.
/// </summary>
public sealed record IntegrationLaneSection(
    IReadOnlyList<IntegrationLanePart> AfterCoding,
    CycleTimeStageAggregate Wait,
    IReadOnlyList<IntegrationLaneReasonShare> Reasons,
    IReadOnlyList<IntegrationLaneLongWait> LongestWaits);

/// <summary>Pure rollup of the lane parts over the per-card episode segments.</summary>
public static class IntegrationLaneAggregates
{
    public const string ReviewSlotWait = "reviewSlotWait";
    public const string ReviewRuns = "reviewRuns";
    public const string LaneWait = "laneWait";
    public const string OwnCheck = "ownCheck";
    public const string MergePush = "mergePush";
    public const int LongestWaitCount = 5;

    private static readonly string[] ReviewSteps = ["reviewGate", "reviewAspects", "reviewOther", "reviewFailedAttempt"];

    /// <summary>The after-coding part of one segment, or null when it belongs to none of them.</summary>
    public static string? PartOf(FlowSegment segment) => segment switch
    {
        { Class: "resourceWait", Resource: "reviewSlot" } => ReviewSlotWait,
        { Class: "active" } when ReviewSteps.Contains(segment.Step) => ReviewRuns,
        { Class: "resourceWait", Resource: IntegrationLaneFlowEvidence.Resource } => LaneWait,
        { Class: "active", Step: IntegrationLaneFlowEvidence.CheckStep } => OwnCheck,
        // Older cards without lane events carry one undivided integration span.
        { Class: "active", Step: IntegrationLaneFlowEvidence.MergeStep or "integration" } => MergePush,
        _ => null,
    };

    public static string Label(string part) => part switch
    {
        ReviewSlotWait => "Waiting for a review slot",
        ReviewRuns => "Review runs",
        LaneWait => "Waiting for the integration lane",
        OwnCheck => "Own integration check",
        MergePush => "Merge and push",
        _ => part,
    };

    public static readonly IReadOnlyList<string> Parts = [ReviewSlotWait, ReviewRuns, LaneWait, OwnCheck, MergePush];

    public static IntegrationLaneSection Build(IReadOnlyList<TaskCycleTime> rows,
        Func<string, IntegrationLaneCardRef?>? resolve = null)
    {
        var cards = rows.Where(r => r.Flow is not null && r.Flow.Segments.Count > 0).ToList();
        var parts = Parts.Select(part => new IntegrationLanePart(part, Label(part),
            CycleTimeStatistics.Aggregate(part, "flow", "seconds",
                cards.Select(c => c.Flow!.Segments.Where(s => PartOf(s) == part).Sum(s => s.Seconds))
                    .Where(v => v > 0)) with { Label = Label(part) })).ToList();

        var waits = cards.Select(c => (Card: c, Segments: c.Flow!.Segments.Where(s => PartOf(s) == LaneWait).ToList()))
            .Where(x => x.Segments.Count > 0)
            .ToList();
        var total = waits.Sum(w => w.Segments.Sum(s => s.Seconds));
        var reasons = waits.SelectMany(w => w.Segments.Select(s => (w.Card.TaskId, Reason: ReasonOf(s), s.Seconds)))
            .GroupBy(x => x.Reason, StringComparer.Ordinal)
            .Select(g => new IntegrationLaneReasonShare(g.Key, IntegrationLaneWaitReasons.Label(g.Key),
                g.Select(x => x.TaskId).Distinct(StringComparer.Ordinal).Count(), Math.Round(g.Sum(x => x.Seconds), 1),
                total > 0 ? Math.Round(g.Sum(x => x.Seconds) / total, 4) : 0))
            .OrderByDescending(r => r.Seconds)
            .ThenBy(r => r.Reason, StringComparer.Ordinal)
            .ToList();

        var longest = waits
            .Select(w => (w.Card, w.Segments, Seconds: w.Segments.Sum(s => s.Seconds)))
            .OrderByDescending(w => w.Seconds)
            .ThenBy(w => w.Card.TaskKey, StringComparer.OrdinalIgnoreCase)
            .Take(LongestWaitCount)
            .Select(w => LongWait(w.Card, w.Segments, w.Seconds, resolve))
            .ToList();

        return new IntegrationLaneSection(parts,
            CycleTimeStatistics.Aggregate(LaneWait, "flow", "seconds", waits.Select(w => w.Segments.Sum(s => s.Seconds)))
                with { Label = Label(LaneWait) },
            reasons, longest);
    }

    private static IntegrationLaneLongWait LongWait(TaskCycleTime card, IReadOnlyList<FlowSegment> segments,
        double seconds, Func<string, IntegrationLaneCardRef?>? resolve)
    {
        var reason = segments.GroupBy(ReasonOf, StringComparer.Ordinal)
            .OrderByDescending(g => g.Sum(s => s.Seconds)).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;
        var main = segments.Where(s => ReasonOf(s) == reason).ToList();
        var blocker = Heaviest(main, s => s.BlockingJobId);
        var repair = Heaviest(main, s => s.RepairCardId);
        return new IntegrationLaneLongWait(card.TaskId, card.TaskKey, card.WatchPath, card.Title, card.CompletedAt,
            Math.Round(seconds, 1), reason, IntegrationLaneWaitReasons.Label(reason),
            blocker is null ? null : resolve?.Invoke(blocker) ?? new IntegrationLaneCardRef(blocker, null, null),
            Heaviest(main, s => s.QuarantineTest),
            repair is null ? null : resolve?.Invoke(repair) ?? new IntegrationLaneCardRef(repair, null, null));
    }

    private static string? Heaviest(IEnumerable<FlowSegment> segments, Func<FlowSegment, string?> key)
        => segments.Where(s => !string.IsNullOrWhiteSpace(key(s)))
            .GroupBy(s => key(s)!, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(s => s.Seconds)).ThenBy(g => g.Key, StringComparer.Ordinal)
            .FirstOrDefault()?.Key;

    private static string ReasonOf(FlowSegment segment)
        => segment.Kind is { } kind && IntegrationLaneWaitReasons.All.Contains(kind)
            ? kind : IntegrationLaneWaitReasons.NotRecorded;
}
