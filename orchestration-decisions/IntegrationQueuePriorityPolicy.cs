using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>
/// One red-develop incident as the post-merge record holds it: the repair card it registered,
/// its fingerprint and whether the incident is still open.
/// </summary>
public sealed record RedDevelopRepairRegistration(string RepairCard, string Fingerprint, bool Resolved);

/// <summary>
/// Frozen red-develop facts of one project, read by the host from its post-merge record.
/// <paramref name="DevelopState"/> is the recorded develop disposition (<c>green</c>, <c>red</c>,
/// <c>running</c>, <c>inconclusive</c>); <paramref name="LineStopped"/> is true while a line stop is recorded.
/// </summary>
public sealed record IntegrationRedDevelopFacts(string DevelopState, bool LineStopped,
    IReadOnlyList<RedDevelopRepairRegistration> Repairs)
{
    public IReadOnlyList<TestQuarantineHoldFact> ActiveQuarantines { get; init; } = [];

    /// <summary>No post-merge record: nothing is red, so nothing is a red-develop repair.</summary>
    public static IntegrationRedDevelopFacts None { get; } = new("green", false, []);
}

/// <summary>Queue tier of a waiting delivery. A lower value is dequeued first.</summary>
public enum IntegrationQueueClass
{
    /// <summary>The card holds a queued conflict-recovery reservation on this target.</summary>
    ConflictRecovery = 0,
    /// <summary>The card repairs an active quarantine or an open incident of the current red develop.</summary>
    RedDevelopRepair = 1,
    Ordinary = 2,
}

/// <summary>A registered repair carries its reason even when placed in the reservation tier.</summary>
public sealed record IntegrationQueuePlacement(IntegrationQueueClass Class, string? RedDevelopRepairReason)
{
    public bool IsRedDevelopRepair => RedDevelopRepairReason is not null;
}

/// <summary>
/// AGT-4656: the order of waiting deliveries in the integration lane. A running integration is never
/// preempted. Conflict-recovery reservations keep their place first; a registered red-develop repair
/// for the current red state or an active quarantine follows them, ahead of ordinary deliveries. Within
/// one tier the host's delivery order holds. Classification uses incident and quarantine records.
/// </summary>
public static class IntegrationQueuePriorityPolicy
{
    public const string RedDevelopRepairReason = "red-develop-repair";

    public static IntegrationQueuePlacement Place(string card, bool holdsConflictReservation,
        IntegrationRedDevelopFacts redDevelop)
    {
        ArgumentNullException.ThrowIfNull(redDevelop);
        var incident = IsRed(redDevelop)
            ? redDevelop.Repairs.FirstOrDefault(item => !item.Resolved
                && string.Equals(item.RepairCard, card, StringComparison.Ordinal))
            : null;
        var quarantine = redDevelop.ActiveQuarantines.FirstOrDefault(item =>
            string.Equals(item.RepairCardId, card, StringComparison.Ordinal));
        if (incident is null && quarantine is not null)
            return new(holdsConflictReservation ? IntegrationQueueClass.ConflictRecovery : IntegrationQueueClass.RedDevelopRepair,
                $"quarantine-repair: the card repairs {quarantine.Test} (quarantine {quarantine.QuarantineId}).");
        if (incident is null)
            return new(holdsConflictReservation ? IntegrationQueueClass.ConflictRecovery : IntegrationQueueClass.Ordinary,
                null);

        return new(holdsConflictReservation ? IntegrationQueueClass.ConflictRecovery : IntegrationQueueClass.RedDevelopRepair,
            $"{RedDevelopRepairReason}: the card repairs open red-develop incident {incident.Fingerprint} "
            + $"while develop is {(redDevelop.LineStopped ? "line-stopped" : redDevelop.DevelopState)}.");
    }

    /// <summary>
    /// Only evidence keeps the red state current: a recorded line stop or a recorded <c>red</c> disposition.
    /// <c>running</c> and <c>inconclusive</c> without a line stop do not show that develop is red.
    /// </summary>
    public static bool IsRed(IntegrationRedDevelopFacts redDevelop)
        => redDevelop.LineStopped || string.Equals(redDevelop.DevelopState, "red", StringComparison.Ordinal);

    /// <summary>
    /// The sort rank of a placement. Tiers only apply while a red-develop repair is waiting in the same
    /// queue; otherwise conflict-recovery holders and ordinary deliveries share one rank, so the existing
    /// reservation-time and delivery-time order decides between them.
    /// </summary>
    public static int Rank(IntegrationQueueClass placement, bool redRepairWaiting)
        => redRepairWaiting ? (int)placement : 0;
}
