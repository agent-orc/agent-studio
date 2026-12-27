using AgentStudio.Integration;

namespace AgentStudio.Projects;

/// <summary>One lane span for the episode sweep, with the priority it competes at.</summary>
public sealed record LaneFlowSpan(FlowSegment Segment, int Priority);

/// <summary>
/// Splits a card's integration lane time from its <c>integration-lane-events.jsonl</c>
/// (AGT-5393): waiting for the lane with the stored reason, the own integration
/// check, and merge and push. Waits before the coordinator stored reasons read
/// as <see cref="IntegrationLaneWaitReasons.NotRecorded"/>; a reason is never inferred
/// from timing. Pure: the caller reads the file.
/// </summary>
public static class IntegrationLaneFlowEvidence
{
    public const string Resource = "integrationLane";
    public const string CheckStep = "integrationCheck";
    public const string MergeStep = "integrationMerge";

    /// <summary>Above the review-slot fallback and the older verdict-to-start lane span.</summary>
    public const int QueuePriority = 30;
    /// <summary>Above the ledger's integration start-to-outcome span (120).</summary>
    public const int MergePriority = 121;
    public const int CheckPriority = 125;
    public const int HostWaitPriority = 126;

    private const string EnvironmentFailureOutcome = "GateEnvironmentFailure";

    private static readonly HashSet<string> OwnKinds = new(StringComparer.Ordinal)
    {
        "merge-lock-acquired", "merge-finished", "gate-requested", "gate-token-waiting", "gate-token-acquired",
        "gate-finished", "ready-to-publish", "publication-queued", "publication-lock-acquired", "published",
        "push-finished",
    };

    public static IReadOnlyList<LaneFlowSpan> Build(IReadOnlyList<IntegrationLaneEvent> events)
    {
        var spans = new List<LaneFlowSpan>();
        var sequences = events.Select((e, i) => (Event: e, Index: i))
            .OrderBy(x => x.Event.AtUtc).ThenBy(x => x.Index).Select(x => x.Event)
            .GroupBy(e => e.Sequence)
            .Select(g => g.ToList())
            .OrderBy(g => g[0].AtUtc)
            .ToList();
        for (var k = 0; k < sequences.Count; k++)
        {
            DateTimeOffset? nextStart = k + 1 < sequences.Count ? sequences[k + 1][0].AtUtc : null;
            Sequence(sequences[k], nextStart, spans);
            var last = sequences[k][^1];
            if (nextStart is { } next && last.Kind == "ejected"
                && string.Equals(last.Outcome, EnvironmentFailureOutcome, StringComparison.OrdinalIgnoreCase))
                AddWait(spans, last.AtUtc, next, new IntegrationLaneWait(IntegrationLaneWaitReasons.EnvironmentRetry,
                    Detail: last.Reason), QueuePriority);
        }
        return spans;
    }

    private static void Sequence(IReadOnlyList<IntegrationLaneEvent> rows, DateTimeOffset? nextStart, List<LaneFlowSpan> spans)
    {
        var waiting = false;
        var own = false;
        DateTimeOffset waitStart = default, ownStart = default, ownEnd = default;
        IntegrationLaneWait? reason = null;
        DateTimeOffset? checkStart = null, hostWaitStart = null;
        IntegrationLaneWait? hostWait = null;
        var hostWaitUntilNext = false;

        void CloseWait(DateTimeOffset at)
        {
            if (waiting) AddWait(spans, waitStart, at, reason, QueuePriority);
            waiting = false;
        }
        void CloseOwn()
        {
            if (!own) return;
            Add(spans, ownStart, ownEnd, "active", MergeStep, null, null, MergePriority);
            // A gate the attempt left without a finish row ran until the attempt ended.
            if (checkStart is { } openCheck) Add(spans, openCheck, ownEnd, "active", CheckStep, null, null, CheckPriority);
            if (hostWaitStart is { } open) AddWait(spans, open, ownEnd, hostWait, HostWaitPriority);
            own = false;
            hostWaitUntilNext = false;
            checkStart = hostWaitStart = null;
        }
        void OpenWait(DateTimeOffset at, IntegrationLaneWait? initial)
        {
            waiting = true;
            waitStart = at;
            reason = initial;
        }

        foreach (var row in rows)
        {
            if (own && hostWaitUntilNext && hostWaitStart is { } admissionStart)
            {
                // An admission wait ends with the runner's next event of this delivery.
                AddWait(spans, admissionStart, row.AtUtc, hostWait, HostWaitPriority);
                hostWaitStart = null;
                hostWaitUntilNext = false;
            }
            switch (row.Kind)
            {
                case "enqueued" or "agent-round-re-entry":
                    if (!waiting && !own) OpenWait(row.AtUtc, null);
                    break;
                case IntegrationLaneWaitReasons.EventKind:
                    if (own) break;
                    if (waiting) AddWait(spans, waitStart, row.AtUtc, reason, QueuePriority);
                    OpenWait(row.AtUtc, FromEvent(row));
                    break;
                case "dequeued":
                    CloseWait(row.AtUtc);
                    CloseOwn();
                    own = true;
                    ownStart = ownEnd = row.AtUtc;
                    break;
                case "held":
                    if (own) { ownEnd = row.AtUtc; CloseOwn(); }
                    CloseWait(row.AtUtc);
                    OpenWait(row.AtUtc, FromHeld(row));
                    break;
                case "ejected":
                    CloseWait(row.AtUtc);
                    if (own) { ownEnd = row.AtUtc; CloseOwn(); }
                    break;
                default:
                    if (!own) break;
                    if (OwnKinds.Contains(row.Kind) || row.Kind.EndsWith("-admission-waiting", StringComparison.Ordinal))
                        ownEnd = row.AtUtc;
                    if (row.Kind == "gate-requested") checkStart = row.AtUtc;
                    else if (row.Kind == "gate-finished")
                    {
                        var from = row.GateStartedAtUtc ?? checkStart;
                        var to = row.GateCompletedAtUtc ?? row.AtUtc;
                        if (from is { } start) Add(spans, start, to, "active", CheckStep, null, null, CheckPriority);
                        checkStart = null;
                    }
                    else if (row.Kind == "gate-token-waiting")
                    {
                        hostWaitStart = row.AtUtc;
                        hostWait = new(IntegrationLaneWaitReasons.GateHostUnavailable);
                        hostWaitUntilNext = false;
                    }
                    else if (row.Kind == "gate-token-acquired" && hostWaitStart is { } tokenWait)
                    {
                        AddWait(spans, tokenWait, row.AtUtc, hostWait, HostWaitPriority);
                        hostWaitStart = null;
                    }
                    else if (row.Kind.EndsWith("-admission-waiting", StringComparison.Ordinal))
                    {
                        hostWaitStart = row.AtUtc;
                        hostWait = new(IntegrationLaneWaitReasons.GateHostUnavailable,
                            Detail: row.Reason ?? row.Kind);
                        hostWaitUntilNext = true;
                    }
                    break;
            }
        }
        CloseOwn();
        // A wait the file never closed (a restart re-enqueued the delivery) ends where the next delivery starts.
        if (waiting && nextStart is { } next) CloseWait(next);
    }

    private static IntegrationLaneWait? FromEvent(IntegrationLaneEvent row)
        => string.IsNullOrWhiteSpace(row.WaitReason) ? null
            : new(row.WaitReason, row.BlockingJobId, row.QuarantineTest, row.RepairCardId, row.Reason);

    /// <summary>The outcome of a held attempt names its wait only for a quarantine or catalog hold.</summary>
    private static IntegrationLaneWait? FromHeld(IntegrationLaneEvent row) => row.Outcome switch
    {
        "BlockedFailingArea" => IntegrationLaneWaitReasons.FromQuarantine(row.Reason ?? ""),
        "RuntimeCatalogWaiting" => new(IntegrationLaneWaitReasons.OtherHold, Detail: row.Reason),
        _ => null,
    };

    private static void AddWait(List<LaneFlowSpan> spans, DateTimeOffset from, DateTimeOffset to,
        IntegrationLaneWait? wait, int priority)
    {
        var reason = wait is null || !IntegrationLaneWaitReasons.All.Contains(wait.Reason)
            ? IntegrationLaneWaitReasons.NotRecorded : wait.Reason;
        Add(spans, from, to, "resourceWait", null, Resource, reason, priority, wait);
    }

    private static void Add(List<LaneFlowSpan> spans, DateTimeOffset from, DateTimeOffset to,
        string @class, string? step, string? resource, string? kind, int priority, IntegrationLaneWait? wait = null)
    {
        if (to <= from) return;
        var start = from.UtcDateTime;
        var end = to.UtcDateTime;
        spans.Add(new LaneFlowSpan(new FlowSegment(@class, step, resource, kind, start, end, (end - start).TotalSeconds)
        {
            BlockingJobId = wait?.BlockingJobId,
            QuarantineTest = wait?.QuarantineTest,
            RepairCardId = wait?.RepairCardId,
        }, priority));
    }
}
