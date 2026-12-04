using AgentStudio.Clients;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;

namespace AgentStudio.Operator;

internal sealed record CapacityTrialValue(int? Number, string? Profile)
{
    internal bool InRange(int min, int max) => Profile is null && Number >= min && Number <= max;
}

internal sealed record CapacityTrialPlan(string Host, string Field, CapacityTrialValue Target,
    int? ApprovedMin, int? ApprovedMax, string[]? ApprovedProfiles, DateTimeOffset EndsAt, string WorkloadMix,
    double StopLoadPerCore, string RestoreAuthority, string? LocalOperatorStep)
{
    internal bool IsValid() => OperatorFamilyCatalog.Identity(Host)
        && OperatorFamilyCatalog.Identity(WorkloadMix) && EndsAt != default
        && double.IsFinite(StopLoadPerCore) && StopLoadPerCore > 0
        && RestoreAuthority == "fresh-settings-owner-confirmation"
        && (LocalOperatorStep is null or "confirm-local-limit-and-reload")
        && Target is not null && Field switch
        {
            "max-parallelism" => Numeric(HostCapacityPolicy.MinMaxParallelism, HostCapacityPolicy.MaxMaxParallelism),
            "target-load" => Numeric(HostCapacityPolicy.MinTargetLoadPercent, HostCapacityPolicy.MaxTargetLoadPercent),
            "profile" => ApprovedMin is null && ApprovedMax is null && Target.Number is null
                && ApprovedProfiles is { Length: > 0 and <= 3 }
                && ApprovedProfiles.All(profile => RunnerRampStrategies.All.Contains(profile))
                && ApprovedProfiles.Contains(Target.Profile, StringComparer.Ordinal),
            _ => false,
        };

    private bool Numeric(int min, int max) => ApprovedProfiles is null
        && ApprovedMin is { } lower && ApprovedMax is { } upper && lower >= min && upper <= max
        && Target.InRange(lower, upper);
}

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

    internal string RestoreDigest => OperatorAdmissionJournal.Digest(new
    {
        Id, Scope, Plan.Host, Before.Configured, After, Plan.RestoreAuthority,
    });

    internal object Receipt(CapacityTrialTargets configured, CapacityTrialObservation observed) => new
    {
        trial = this, configured, observed, actualClaims = Claims.Count,
        unattainedTarget = Plan.Field == "max-parallelism" && (PeakActiveSlots is null || Plan.Target.Number > PeakActiveSlots)
            ? Plan.Target.Number : null,
        localOperatorStep = Plan.LocalOperatorStep ??
            (Plan.Field == "max-parallelism" && Plan.Target.Number > AtApply.EffectiveHostCeiling
                ? "confirm-local-limit-and-reload" : null),
        restoreDigest = RestoreDigest,
        restoreRequest = StoppedAt is not null && Restored is null && configured == After
            ? new { authority = Plan.RestoreAuthority, digest = RestoreDigest } : null,
        throughput = MonolithTransitionAdapter.CapacityTrialThroughput(Comparison, Plan.WorkloadMix, StartedAt, StoppedAt ?? RestoredAt),
    };
}

internal sealed record CapacityTrialConfirmation(string Digest, CapacityTrialComparison? Comparison = null);
