namespace AgentStudio.OrchestrationDecisions;

/// <summary>One Codex sign-in entry as the host last reported it.</summary>
public sealed record CodexSignInEntry(bool Valid, bool Busy, int? PlacesInUse = null, int? PlaceLimit = null)
{
    private bool ReportsPlaces => PlaceLimit is >= 1 and <= 6 && PlacesInUse >= 0;
    internal int Capacity => ReportsPlaces ? PlaceLimit!.Value : 1;
    // AGT-5789: a lowered limit can leave more places in use than the new limit allows for a
    // while. Such a report is full, never invalid - it is clamped to capacity rather than
    // rejected or treated as a negative free count.
    internal int Occupied => Busy || (ReportsPlaces && PlacesInUse!.Value >= Capacity) ? Capacity
        : ReportsPlaces ? PlacesInUse!.Value : 0;
}

/// <summary>A review lease can hold several places when its agent aspects overlap.</summary>
public sealed record CodexReviewReservation(DateTime AcquiredAt, int Places);

/// <summary>
/// The Codex sign-ins of one host at a claim. <paramref name="Entries"/> is empty
/// when the runner does not report its sign-ins. <paramref name="ActiveSince"/>
/// holds coding lease times across runner identities. Review places include
/// parallel Codex steps that are waiting for admission or already executing.
/// </summary>
public sealed record CodexSignInFacts(IReadOnlyList<CodexSignInEntry> Entries, DateTime ReportedAt,
    IReadOnlyList<DateTime> ActiveSince, IReadOnlyList<CodexReviewReservation>? Reviews = null)
{
    public long ReviewPlaces => Reviews?.Sum(review => (long)review.Places) ?? 0;
}

public sealed record CodexSignInDecision(bool Admit, string Reason);

/// <summary>
/// A Codex card needs one place on a valid sign-in. The report can be a minute old and a claimed run takes its
/// sign-in only after its preparation. The leases therefore count next to the
/// reported occupied places, and work leased after the report counts on top of them.
/// </summary>
public static class CodexSignInAdmissionPolicy
{
    public const string NotReportedReason = "codex-sign-ins-not-reported";
    public const string FreeReason = "codex-sign-in-free";
    public const string BusyReason = "codex-sign-in-busy";
    public const string RequiredReason = "codex-sign-in-required";

    public static CodexSignInDecision Decide(CodexSignInFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.Entries.Count == 0) return new(true, NotReportedReason);
        var valid = facts.Entries.Where(entry => entry.Valid).Sum(entry => entry.Capacity);
        if (valid == 0) return new(false, RequiredReason);
        var busy = facts.Entries.Where(entry => entry.Valid).Sum(entry => entry.Occupied);
        var leasedAfterReport = facts.ActiveSince.Count(since => since > facts.ReportedAt);
        var reviewsAfterReport = facts.Reviews?.Where(review => review.AcquiredAt > facts.ReportedAt)
            .Sum(review => (long)review.Places) ?? 0;
        var inUse = Math.Max(facts.ActiveSince.Count + facts.ReviewPlaces, busy + leasedAfterReport + reviewsAfterReport);
        return inUse < valid ? new(true, FreeReason) : new(false, BusyReason);
    }
}
