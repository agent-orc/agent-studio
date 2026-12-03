namespace AgentStudio.OrchestrationDecisions;

public sealed record CapacityTrialArm(DateTimeOffset Start, DateTimeOffset End, int CodingPublications,
    string WorkloadMix, string EvidenceReference);

public sealed record CapacityTrialComparison(CapacityTrialArm Baseline, CapacityTrialArm Trial);

public sealed record CapacityTrialStopFacts(bool Ended, bool ConfiguredRevisionMatches,
    bool HostRevisionMatches, string? Refusal);

public static class CapacityTrialPolicy
{
    public static string? PressureRefusal(double? load, double? localLimit, string? gate, double stopLimit)
    {
        if (load is not { } measured || !double.IsFinite(measured) || measured < 0 ||
            localLimit is not { } limit || !double.IsFinite(limit) || limit <= 0 ||
            gate is not ("open" or "closed")) return "host-pressure-unavailable";
        if (gate == "closed" || measured >= limit) return "local-pressure-limit";
        return measured >= stopLimit ? "trial-pressure-threshold" : null;
    }

    public static string? StopReason(CapacityTrialStopFacts facts) => facts.Ended ? "trial-ended"
        : !facts.ConfiguredRevisionMatches ? "target-revision-changed"
        : !facts.HostRevisionMatches ? "host-revision-changed"
        : facts.Refusal;

    public static string Assess(CapacityTrialComparison? comparison, string workloadMix,
        DateTimeOffset started, DateTimeOffset? stopped)
    {
        if (comparison is not { Baseline: { } baseline, Trial: { } trial } || stopped is null ||
            !Comparable(baseline) || !Comparable(trial) ||
            baseline.End > started || trial.Start < started || trial.End > stopped ||
            baseline.End - baseline.Start != trial.End - trial.Start)
            return "inconclusive";
        return trial.CodingPublications > baseline.CodingPublications ? "higher-throughput" : "no-higher-throughput";

        bool Comparable(CapacityTrialArm arm) => arm.End - arm.Start >= TimeSpan.FromDays(1)
            && arm.CodingPublications >= 20 && arm.WorkloadMix == workloadMix
            && !string.IsNullOrWhiteSpace(arm.EvidenceReference);
    }
}
