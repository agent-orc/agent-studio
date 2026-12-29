using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Cli;

public sealed record QuotaOutlookWindow(
    string CliType, string? SubscriptionKey, string WindowLabel,
    double? UsedPct, DateTime? ResetAt, double? HoursToReset,
    int CapPct, int CodingCapPct, double? HeadroomPoints,
    double? ProjectedAtResetPct, double? UnusedAtResetPoints,
    string? ProjectionWarning, string Evidence, double? MedianPointsPerCard);

public static class QuotaOutlook
{
    public static IReadOnlyList<QuotaOutlookWindow> Compute(
        IEnumerable<QuotaSnapshot> snapshots, IQuotaCapTable caps, int shortStepReservePoints,
        DateTime nowUtc, TimeSpan ttl,
        IReadOnlyDictionary<(string CliType, string WindowLabel), double>? medianPoints = null)
    {
        return snapshots
            .SelectMany(snapshot => snapshot.Windows.Select(window => (snapshot, window)))
            .GroupBy(item => (item.snapshot.CliType, item.snapshot.SubscriptionKey, item.window.Label))
            .Select(group => group.MaxBy(item => item.snapshot.FetchedAt))
            .Select(item => Build(item.snapshot, item.window, caps, shortStepReservePoints, nowUtc, ttl, medianPoints))
            .ToArray();
    }

    private static QuotaOutlookWindow Build(QuotaSnapshot snapshot, QuotaWindow window,
        IQuotaCapTable caps, int reserve, DateTime nowUtc, TimeSpan ttl,
        IReadOnlyDictionary<(string CliType, string WindowLabel), double>? medians)
    {
        var cap = caps.GetCap(snapshot.CliType, window.Label, snapshot.SubscriptionKey, window.ResetAt);
        // Evidence rates the reading only. A confirmed reading of a young window stays usable without a projection.
        var conflict = SelectionQuotaMath.FindReadingConflict(window, snapshot.FetchedAt);
        var evidence = snapshot.Suspicious || conflict is not null ? "suspicious"
            : window.UsedPct is null ? "missing"
            : !HostQuotaCoordinator.IsFreshForAdmission(snapshot.FetchedAt, snapshot.Error, nowUtc,
                    HostQuotaCoordinator.AdmissionTtl(snapshot.Windows.Select(item => item.UsedPct), ttl, snapshot.Suspicious))
                || window.ResetAt <= nowUtc ? "stale" : "fresh";
        var projected = evidence == "fresh"
            ? SelectionQuotaMath.Project(window, snapshot.FetchedAt, cap)?.ProjectedUsedPct : null;
        var warning = evidence switch
        {
            "suspicious" => conflict ?? snapshot.SuspiciousReason ?? "Unconfirmed quota reading.",
            "stale" => "Quota reading is no longer current.",
            "missing" => "Usage is unavailable.",
            _ when projected is null && window.ResetAt is not null
                && SelectionQuotaMath.InferWindowLength(window.Label) is not null => "Too early in the window for a projection.",
            _ when projected is null => "Insufficient evidence for a projection.",
            _ => null
        };
        return new(snapshot.CliType, snapshot.SubscriptionKey, window.Label, window.UsedPct,
            window.ResetAt, window.ResetAt is { } reset ? Math.Max(0, (reset - nowUtc).TotalHours) : null,
            cap, SelectionQuotaMath.EffectiveCap(cap, reserve),
            window.UsedPct is { } used ? Math.Max(0, cap - used) : null,
            projected, projected is { } prediction ? Math.Max(0, cap - prediction) : null,
            warning, evidence,
            medians is not null && medians.TryGetValue((snapshot.CliType, window.Label), out var median) ? median : null);
    }
}
