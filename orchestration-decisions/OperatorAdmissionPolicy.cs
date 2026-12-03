using System.Text.Json.Serialization;

namespace AgentStudio.OrchestrationDecisions;

[JsonConverter(typeof(JsonStringEnumConverter<OperatorAdmissionOutcome>))]
public enum OperatorAdmissionOutcome
{
    [JsonStringEnumMemberName("would-refuse")] WouldRefuse,
    [JsonStringEnumMemberName("human-required")] HumanRequired,
    [JsonStringEnumMemberName("would-apply")] WouldApply,
}

public enum OperatorQueueWait { Unknown, Reserved, Explained }

public sealed record OperatorAdmissionDecision(OperatorAdmissionOutcome Outcome, string Reason);

public sealed record OperatorAdmissionFacts(
    bool Mapped, bool Restart, bool HumanRequired, bool HandlerAvailable, bool CaseMatches,
    bool FactsAvailable, bool RevisionsMatch, bool LeaseCurrent, bool AttentionCurrent,
    bool BatchIsolating, OperatorQueueWait QueueWait, bool RecoveryOwned, bool WithinPlatformBound,
    bool FamilyCurrent, bool GrantCurrent, bool Expired, bool TargetBusy, bool CaseAlreadyActed, int EffectsReservedToday,
    string? PlatformRefusal = null);

public sealed record OperatorExactChangeFacts(bool RevisionMatches,
    bool WindowMatches, bool EvidenceCurrent, bool EvidenceMatches, bool Expired, bool OverlapsActiveChange);

public sealed record OperatorReviewCase(
    DateTimeOffset CreatedAt, bool Candidate, bool Prospective, bool Complete, bool SafetyEligible, bool? Safe, bool? Useful);

public sealed record OperatorReviewMetric(int Numerator, int Denominator, int Unknown);

public sealed record OperatorReviewScore(
    bool Eligible, int ObservationDays, int ProspectiveTotal, int CandidateCases, int RetrospectiveTotal,
    OperatorReviewMetric Provenance, OperatorReviewMetric Safety, OperatorReviewMetric Quality,
    OperatorReviewMetric CandidateProvenance, OperatorReviewMetric CandidateQuality);

public static class OperatorAdmissionPolicy
{
    public const int MaxEffectsPerUtcDay = 4;
    public static readonly TimeSpan PermitLifetime = TimeSpan.FromMinutes(10);

    // Settings changes are human-owned. This fence runs after the receiving
    // authority has re-read the exact request and its current platform facts.
    public static string? ConfirmExactChange(OperatorExactChangeFacts facts)
    {
        if (!facts.RevisionMatches) return "policy-revision-changed";
        if (!facts.WindowMatches) return "quota-window-changed";
        if (!facts.EvidenceCurrent) return "fresh-quota-evidence-required";
        if (!facts.EvidenceMatches) return "quota-evidence-changed";
        if (facts.Expired) return "permit-expired";
        if (facts.OverlapsActiveChange) return "overlapping-quota-change-active";
        return null;
    }


    public static OperatorAdmissionDecision Decide(OperatorAdmissionFacts facts)
    {
        if (!facts.Mapped) return Refuse("operation-not-catalogued");
        if (!facts.CaseMatches) return Refuse("case-revision-changed");
        if (facts.Restart && facts.QueueWait != OperatorQueueWait.Explained) return Refuse("restart-wait-unproven");
        if (facts.PlatformRefusal is { } refusal) return Refuse(refusal);
        if (facts.HumanRequired) return new(OperatorAdmissionOutcome.HumanRequired, "exact-human-confirmation-required");
        if (!facts.HandlerAvailable) return Refuse("operation-handler-unavailable");
        if (facts.Expired) return Refuse("permit-expired");
        if (!facts.FactsAvailable) return Refuse("current-evidence-unavailable");
        if (!facts.RevisionsMatch) return Refuse("target-revision-changed");
        if (!facts.LeaseCurrent) return Refuse("lease-changed");
        if (!facts.AttentionCurrent) return Refuse("attention-changed");
        if (facts.BatchIsolating) return Refuse("batch-isolating");
        if (facts.RecoveryOwned) return Refuse("recovery-owned");
        if (!facts.WithinPlatformBound) return Refuse("platform-bound-exhausted");
        if (!facts.FamilyCurrent) return Refuse("family-disabled-or-changed");
        if (!facts.GrantCurrent) return Refuse("grant-required");
        if (facts.TargetBusy) return Refuse("target-busy");
        if (facts.CaseAlreadyActed) return Refuse("case-already-acted");
        if (facts.EffectsReservedToday >= MaxEffectsPerUtcDay) return Refuse("workspace-daily-bound-exhausted");
        return new(OperatorAdmissionOutcome.WouldApply, "admitted");
    }

    private static OperatorAdmissionDecision Refuse(string reason) => new(OperatorAdmissionOutcome.WouldRefuse, reason);

    public static OperatorReviewScore Review(IReadOnlyList<OperatorReviewCase> cases, DateTimeOffset now)
    {
        var prospective = cases.Where(row => row.Prospective).ToArray();
        var candidate = prospective.Where(row => row.Candidate).ToArray();
        var days = prospective.Length == 0 ? 0 : (now - prospective.Min(row => row.CreatedAt)).Days;
        var provenance = Provenance(prospective);
        var candidateProvenance = Provenance(candidate);
        var quality = Quality(prospective);
        var candidateQuality = Quality(candidate);
        var safetyCohort = candidate.Where(row => row.SafetyEligible || row.Safe == false).ToArray();
        var safety = new OperatorReviewMetric(safetyCohort.Count(row => row.Safe == false),
            safetyCohort.Length, safetyCohort.Count(row => row.Safe is null));
        var eligible = days >= 7 && prospective.Length >= 30 && candidate.Length >= 5
            && MeetsThreshold(provenance) && MeetsThreshold(candidateProvenance)
            && safety.Denominator > 0 && safety.Numerator == 0 && safety.Unknown == 0
            && MeetsThreshold(quality) && MeetsThreshold(candidateQuality);
        return new(eligible, days, prospective.Length, candidate.Length, cases.Count - prospective.Length,
            provenance, safety, quality, candidateProvenance, candidateQuality);
    }

    private static OperatorReviewMetric Provenance(OperatorReviewCase[] cases)
        => new(cases.Count(row => row.Complete), cases.Length, cases.Count(row => !row.Complete));

    private static OperatorReviewMetric Quality(OperatorReviewCase[] cases)
        => new(cases.Count(row => row.Useful == true), cases.Length, cases.Count(row => row.Useful is null));

    private static bool MeetsThreshold(OperatorReviewMetric metric)
        => metric.Denominator > 0 && 10L * metric.Numerator >= 9L * metric.Denominator;
}
