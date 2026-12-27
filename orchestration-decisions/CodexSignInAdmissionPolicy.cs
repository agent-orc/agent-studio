namespace AgentStudio.OrchestrationDecisions;

/// <summary>One Codex sign-in entry as the host last reported it.</summary>
public sealed record CodexSignInEntry(bool Valid, bool Busy);

/// <summary>
/// The Codex sign-ins of one host at a claim. <paramref name="Entries"/> is empty
/// when the runner does not report its sign-ins. <paramref name="ActiveSince"/>
/// holds the lease time of every coding run and review on that host that uses a
/// Codex sign-in, over all runner identities of the host.
/// </summary>
public sealed record CodexSignInFacts(IReadOnlyList<CodexSignInEntry> Entries, DateTime ReportedAt,
    IReadOnlyList<DateTime> ActiveSince);

public sealed record CodexSignInDecision(bool Admit, string Reason);

/// <summary>
/// AGT-5481: one Codex process uses one sign-in, so a Codex card starts only
/// where one is free. The report can be a minute old and a claimed run takes its
/// sign-in only after its preparation. The leases therefore count next to the
/// reported busy entries, and work leased after the report counts on top of them.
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
        var valid = facts.Entries.Count(entry => entry.Valid);
        if (valid == 0) return new(false, RequiredReason);
        var busy = facts.Entries.Count(entry => entry is { Valid: true, Busy: true });
        var leasedAfterReport = facts.ActiveSince.Count(since => since > facts.ReportedAt);
        var inUse = Math.Max(facts.ActiveSince.Count, busy + leasedAfterReport);
        return inUse < valid ? new(true, FreeReason) : new(false, BusyReason);
    }
}
