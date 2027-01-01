namespace AgentStudio.Gates;

/// <summary>Sources that may drive one gate-environment integration replay.</summary>
public static class GateEnvironmentRetrySources
{
    /// <summary>The periodic bounded ladder.</summary>
    public const string Sweep = "sweep";

    /// <summary>The single automatic replay for inconclusive gate evidence.</summary>
    public const string GateEvidence = "gate-evidence";
    public const string GateEvidenceOperator = "gate-evidence-operator";

    /// <summary>The explicit "Retry integration" operator action.</summary>
    public const string Operator = "operator";

    /// <summary>
    /// Resumption of a gate this service's own stop interrupted. Not a rung:
    /// a planned restart says nothing about the gate host.
    /// </summary>
    public const string Shutdown = "shutdown";

    /// <summary>
    /// AGT-4805: replay of a merge refused because another delivery's
    /// integration handoff owned the ref. Not a rung: the card only waited.
    /// </summary>
    public const string HandoffHold = "handoff-hold";

    /// <summary>Sources that replay without spending a rung of the bounded ladder.</summary>
    public static bool SpendsNoRung(string? source) => source is Shutdown or HandoffHold or GateEnvironmentRetryReasons.HostRecovered;

    /// <summary>
    /// AGT-3792: the replay of a card the gate transport escalated, once the
    /// gate host answers again. Like the operator action it is the "retry the
    /// gate" the escalation asked for, so it restarts the bounded ladder.
    /// </summary>
    public const string TransportRecovered = "transport-recovered";

    /// <summary>Sources that restart the bounded ladder instead of spending a rung.</summary>
    public static bool RestartsLadder(string? source) => source is Operator or TransportRecovered;
}

/// <param name="AttemptsSpent">
/// Automatic rungs spent on the current ladder for this delivery SHA. An
/// operator retry starts a fresh ladder, so rungs before it do not count.
/// </param>
/// <param name="LastAttemptAt">Instant of the most recent ladder replay.</param>
/// <param name="Parked">Whether a parked receipt for this delivery SHA is already durable.</param>
/// <param name="EvidenceReplaySpent">Whether the automatic evidence replay advanced the merge step.</param>
/// <param name="ParkedAt">Instant of the current parked receipt, or null.</param>
/// <param name="ParkedReason">The current parked receipt's operator-facing reason, or null.</param>
public sealed record GateEnvironmentRetryLedger(
    int AttemptsSpent,
    DateTimeOffset? LastAttemptAt,
    bool Parked,
    bool EvidenceReplaySpent = false,
    DateTimeOffset? ParkedAt = null,
    string? ParkedReason = null)
{
    public static GateEnvironmentRetryLedger Empty { get; } = new(0, null, false);
}

/// <summary>
/// Durable receipts for the gate-environment ladder (AGT-2824), read from and
/// written to the card's own timeline.
/// <para>
/// <c>pipeline-execution.json</c> cannot carry the count: it keeps exactly one
/// row per step id, so every replay overwrites the previous merge attempt. The
/// timeline counts rungs, and the merge step confirms whether an automatic
/// evidence replay progressed beyond its triggering failure.
/// </para>
/// <para>
/// Receipts are scoped to the delivery SHA. A new delivery is a new review and
/// therefore a new ladder; the old rungs must not shorten it.
/// </para>
/// </summary>
public static class GateEnvironmentRetryReceipts
{
    /// <summary>Detail key carrying the delivery SHA a receipt belongs to.</summary>
    public const string DeliveryShaKey = "deliverySha";

    /// <summary>Detail key carrying <see cref="GateEnvironmentRetrySources"/>.</summary>
    public const string SourceKey = "source";

    /// <summary>Detail key carrying the 1-based rung this receipt represents.</summary>
    public const string RungKey = "rung";

    internal const string ReplayIdKey = "replayId";

    public static GateEnvironmentRetryLedger Read(
        TimelineLog timeline,
        string folderPath,
        string? deliverySha,
        DateTime? mergeCompletedAt = null)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        if (string.IsNullOrWhiteSpace(deliverySha)) return GateEnvironmentRetryLedger.Empty;

        var entries = timeline.ReadAll(folderPath)
            .Where(entry => IsForDelivery(entry, deliverySha))
            .OrderBy(entry => Utc(entry.Ts))
            .ToList();
        if (entries.Count == 0) return GateEnvironmentRetryLedger.Empty;

        var retries = entries
            .Where(entry => entry.Kind == TimelineEventKinds.IntegrationGateEnvironmentRetried)
            .ToList();

        var ladderRetries = retries.Where(entry => entry.Details?.GetValueOrDefault(SourceKey)
            is not (GateEnvironmentRetrySources.GateEvidence or GateEnvironmentRetrySources.GateEvidenceOperator))
            .ToArray();

        // An explicit operator retry means "I fixed the host, try again": it
        // restarts the bounded ladder instead of arriving into an already spent
        // budget that would park the card on its very next failure.
        var lastOperatorRetry = ladderRetries.LastOrDefault(entry =>
            GateEnvironmentRetrySources.RestartsLadder(entry.Details?.GetValueOrDefault(SourceKey)));
        var spent = ladderRetries.Count(entry =>
            !GateEnvironmentRetrySources.SpendsNoRung(entry.Details?.GetValueOrDefault(SourceKey))
            && (lastOperatorRetry is null || Utc(entry.Ts) > Utc(lastOperatorRetry.Ts)));

        var parked = entries.LastOrDefault(entry =>
            entry.Kind == TimelineEventKinds.IntegrationGateEnvironmentParked
            && (lastOperatorRetry is null || Utc(entry.Ts) > Utc(lastOperatorRetry.Ts)));

        return new GateEnvironmentRetryLedger(
            spent,
            ladderRetries.Length == 0 ? null : ladderRetries.Max(entry => Utc(entry.Ts)),
            parked is not null,
            EvidenceReplaySpent: mergeCompletedAt is { } completed && retries.Any(entry =>
                entry.Details?.GetValueOrDefault(SourceKey) == GateEnvironmentRetrySources.GateEvidence
                && Utc(completed) > Utc(entry.Ts)),
            ParkedAt: parked is null ? null : Utc(parked.Ts),
            ParkedReason: parked?.Summary);
    }

    public static bool RecordRetry(
        TimelineLog timeline,
        string folderPath,
        string deliverySha,
        string source,
        int rung,
        string summary,
        Dictionary<string, string>? details = null,
        string? replayId = null)
    {
        var receiptDetails = new Dictionary<string, string>(details ?? [])
        {
            [DeliveryShaKey] = deliverySha,
            [SourceKey] = source,
            [RungKey] = rung.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (replayId is not null) receiptDetails[ReplayIdKey] = replayId;
        return timeline.Append(folderPath, new TimelineEvent
        {
            Ts = DateTime.UtcNow,
            Kind = TimelineEventKinds.IntegrationGateEnvironmentRetried,
            Actor = TimelineActors.System,
            Summary = summary,
            Details = receiptDetails,
        }, replayId is null ? null : entry =>
            entry.Kind == TimelineEventKinds.IntegrationGateEnvironmentRetried
            && entry.Details?.GetValueOrDefault(ReplayIdKey) == replayId);
    }

    public static void RecordParked(
        TimelineLog timeline,
        string folderPath,
        string deliverySha,
        int attempts,
        string reason)
        => timeline.Append(
            folderPath,
            TimelineEventKinds.IntegrationGateEnvironmentParked,
            TimelineActors.System,
            reason,
            details: new Dictionary<string, string>
            {
                [DeliveryShaKey] = deliverySha,
                ["attempts"] = attempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    private static bool IsForDelivery(TimelineEvent entry, string deliverySha)
        => entry.Kind is TimelineEventKinds.IntegrationGateEnvironmentRetried
               or TimelineEventKinds.IntegrationGateEnvironmentParked
           && string.Equals(
               entry.Details?.GetValueOrDefault(DeliveryShaKey),
               deliverySha,
               StringComparison.OrdinalIgnoreCase);

    private static DateTimeOffset Utc(DateTime value)
        => new(value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime());
}
