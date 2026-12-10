using System.Text.Json;
using AgentStudio.Operator;

namespace AgentStudio.Security;

internal sealed record OperatorFamilyDefinition(
    string Id, string CaseFamily, string OperationId, bool Delegable, bool NeedsHost,
    Func<JsonElement, object?> Normalize)
{
    internal OperatorOperation Operation => OperatorOperationCatalog.Find(OperationId)
        ?? throw new InvalidOperationException("The operator family has no IAM operation.");
}

// Each family names an existing receiving authority or a typed request for a
// later adapter. A registration alone cannot expand this list.
internal static class OperatorFamilyCatalog
{
    internal const string Continuation = "diagnostic-continuation";
    internal const string ArtifactRetry = "artifact-retry";
    internal const string Restart = "service-restart";
    internal const string Capacity = "capacity-trial";
    internal const string Testing = "testing-strategy";
    internal const string Acceptance = "acceptance-exception";

    internal static readonly IReadOnlyList<OperatorFamilyDefinition> Families =
    [
        new(Continuation, "fleet.recovery", OperatorOperationIds.CardSteer, true, false,
            Read<ContinuationArguments>(args => Identity(args.Card) && Identity(args.EvidenceRevision))),
        new(ArtifactRetry, "fleet.deploy", OperatorOperationIds.OperatorArtifactRetry, true, true,
            Read<ArtifactRetryArguments>(args => Identity(args.Host) && Identity(args.RequestId) &&
                args.Artifact is "engine" or "agent_host" or "gate_worker" && Identity(args.Version) &&
                Hex(args.Commit, 40) && Hex(args.Manifest, 64) && Hex(args.Attempt, 64) &&
                Hex(args.Recipe, 64) && Hex(args.Inputs, 64))),
        new(Restart, "fleet.gates", OperatorOperationIds.ServiceRestart, false, true,
            Read<RestartArguments>(args => Identity(args.Host) && Identity(args.Service))),
        new(Capacity, "fleet.pressure", OperatorOperationIds.RunnerCapacityTrial, false, true,
            Read<CapacityTrialPlan>(ValidCapacityTrialPlan)),
        new(Testing, "fleet.dispatch", OperatorOperationIds.ProjectTestingSet, false, false,
            Read<TestingArguments>(args => Identity(args.Strategy) &&
                (args.PerCard is null || Identity(args.PerCard)) && (args.Mode is null || Identity(args.Mode)))),
        new(Acceptance, "fleet.acceptance", OperatorOperationIds.CardAcceptOverride, false, false,
            Read<AcceptanceArguments>(args => Identity(args.Card) && Identity(args.OpportunityId))),
    ];

    private static bool ValidCapacityTrialPlan(CapacityTrialPlan plan) => Identity(plan.Host)
        && Identity(plan.WorkloadMix) && plan.EndsAt != default
        && double.IsFinite(plan.StopLoadPerCore) && plan.StopLoadPerCore > 0
        && plan.RestoreAuthority == "fresh-settings-owner-confirmation"
        && (plan.LocalOperatorStep is null or "confirm-local-limit-and-reload")
        && plan.Target is not null && plan.Field switch
        {
            "max-parallelism" => Numeric(plan, HostCapacityPolicy.MinMaxParallelism, HostCapacityPolicy.MaxMaxParallelism),
            "target-load" => Numeric(plan, HostCapacityPolicy.MinTargetLoadPercent, HostCapacityPolicy.MaxTargetLoadPercent),
            "profile" => plan.ApprovedMin is null && plan.ApprovedMax is null && plan.Target.Number is null
                && plan.ApprovedProfiles is { Length: > 0 and <= 3 }
                && plan.ApprovedProfiles.All(profile => RunnerRampStrategies.All.Contains(profile))
                && plan.ApprovedProfiles.Contains(plan.Target.Profile, StringComparer.Ordinal),
            _ => false,
        };

    private static bool Numeric(CapacityTrialPlan plan, int min, int max) => plan.ApprovedProfiles is null
        && plan.ApprovedMin is { } lower && plan.ApprovedMax is { } upper && lower >= min && upper <= max
        && plan.Target.InRange(lower, upper);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    internal static OperatorFamilyDefinition? Find(string id) => Families.SingleOrDefault(family => family.Id == id);

    internal static bool Identity(string? text) => text is { Length: > 0 and <= 200 }
        && text.All(character => char.IsAsciiLetterOrDigit(character) || "_.:/@+-".Contains(character))
        && OperatorCoordinationStore.Redact(text) == text;

    private static bool Hex(string? value, int length) =>
        value?.Length == length && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    private static Func<JsonElement, object?> Read<T>(Func<T, bool> valid) where T : class => element =>
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        try { return element.Deserialize<T>(Json) is { } args && valid(args) ? args : null; }
        catch (JsonException) { return null; } // A malformed or unmapped variant has no authority.
    };

    internal sealed record ContinuationArguments(string Card, string EvidenceRevision);
    internal sealed record ArtifactRetryArguments(string Host, string Artifact, string Commit, string Manifest, string Version,
        string RequestId, string Attempt, string Recipe, string Inputs);
    internal sealed record RestartArguments(string Host, string Service);
    internal sealed record AcceptanceArguments(string Card, string OpportunityId);
    internal sealed record TestingArguments(string Strategy, string? PerCard, string? Mode);
}
