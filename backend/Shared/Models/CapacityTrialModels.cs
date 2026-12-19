namespace AgentStudio.Shared;

internal sealed record CapacityTrialValue(int? Number, string? Profile)
{
    internal bool InRange(int min, int max) => Profile is null && Number >= min && Number <= max;
}

internal sealed record CapacityTrialPlan(string Host, string Field, CapacityTrialValue Target,
    int? ApprovedMin, int? ApprovedMax, string[]? ApprovedProfiles, DateTimeOffset EndsAt, string WorkloadMix,
    double StopLoadPerCore, string RestoreAuthority, string? LocalOperatorStep);

internal sealed record CapacityTrialTargets(int? MaxParallelism, int? TargetLoadPercent, string? Profile, DateTime? Revision)
{
    internal static CapacityTrialTargets From(ClientIdentity runner) =>
        new(runner.RunnerDesiredMaxParallelism, runner.RunnerTargetLoadPercent,
            runner.RunnerRampStrategy, runner.RunnerCapacityUpdatedAt);

    internal CapacityTrialTargets With(string field, CapacityTrialValue value) => field switch
    {
        "max-parallelism" => this with { MaxParallelism = value.Number },
        "target-load" => this with { TargetLoadPercent = value.Number },
        "profile" => this with { Profile = value.Profile },
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };
}

internal sealed record CapacityTrialObservation(string PhysicalHost, string HostRevision, DateTime? ObservedAt,
    int? EffectiveHostCeiling, int? ActiveSlots, double? LoadPerCore, double? LocalLoadLimit,
    string? LocalGate, double? MemoryPercent, int? Ready, string? Refusal);

internal sealed record CapacityTrialBaseline(CapacityTrialTargets Configured, CapacityTrialObservation Observed);

internal sealed record CapacityTrialClaim(string TaskKey, string LeaseId, DateTime AcquiredAt);

internal sealed record CapacityTrialRecord(Guid Id, OperatorFamilyScope Scope, CapacityTrialPlan Plan,
    string ApprovedDigest, string AppliedBy, DateTimeOffset StartedAt, CapacityTrialBaseline Before,
    CapacityTrialTargets After, CapacityTrialObservation AtApply, CapacityTrialObservation Latest,
    IReadOnlyList<CapacityTrialClaim> Claims, int? PeakActiveSlots, int? PeakEffectiveCeiling,
    DateTimeOffset? StoppedAt = null, string? StopReason = null,
    CapacityTrialTargets? Restored = null, DateTimeOffset? RestoredAt = null, string? RestoredBy = null,
    CapacityTrialComparison? Comparison = null)
{
    internal static int? Peak(int? previous, int? current) =>
        previous is { } peak && current is { } sample ? Math.Max(peak, sample) : previous ?? current;
}
