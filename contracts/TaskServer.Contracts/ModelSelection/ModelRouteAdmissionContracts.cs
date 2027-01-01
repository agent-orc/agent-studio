using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>Claim-host facts sent to the installation's model routing authority.</summary>
public sealed record ModelRouteAdmissionRequest(SelectionRequest Request,
    IReadOnlyList<SelectionRoute> AcceptedRoutes, IReadOnlyList<string> UnavailableProviders)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HostProbeEvidence? HostProbes { get; init; }

    public bool Accepts(string cli, string? model)
        => !UnavailableProviders.Contains(cli) && HostProbes?.CheckingProviders.Contains(cli) != true
            && AcceptedRoutes.Any(route => route.CliType == cli && (string.IsNullOrWhiteSpace(model) || route.Model == model));

    public ModelAcceptanceAdmission Admission(string cli, string? model)
    {
        if (Accepts(cli, model)) return ModelAcceptanceAdmission.Accepted;
        if (HostProbes is not { } probes || (UnavailableProviders.Contains(cli) && !probes.CheckingProviders.Contains(cli))
            || probes.RefusedRoutes.Any(route => route.CliType == cli && route.Model == model))
            return ModelAcceptanceAdmission.Unavailable;
        return probes.WithinGrace ? ModelAcceptanceAdmission.Pending : ModelAcceptanceAdmission.Refused;
    }
}

public sealed record HostProbeEvidence(bool WithinGrace,
    IReadOnlyList<string> CheckingProviders, IReadOnlyList<SelectionRoute> RefusedRoutes);

/// <summary>The Task Server's committed assignment for a coding run or review command.</summary>
public sealed record ModelRouteAssignment(string SelectionId, string DecisionId, string AttemptId,
    string ExecutorId, string Host, string Project, string TaskKey, string? StepId, SelectionRoute Route);

/// <summary>Published by the Task Server after it accepts completion of an assigned route.</summary>
public sealed record ModelRouteExecutionReport(ModelRouteAssignment Assignment, bool ProviderFailure,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cause = null)
{
    /// <summary>A Task Server that sends no cause counted every nonzero exit, so its failure has no known cause.</summary>
    [JsonIgnore]
    public string EffectiveCause => Cause is not null ? ProviderCallCauses.Normalize(Cause)
        : ProviderFailure ? ProviderCallCauses.Unknown : ProviderCallCauses.Completed;
}

public static class ModelRouteAuthorityPaths
{
    public const string Plan = "/api/model-selection/plan";
    public const string Executions = "/api/model-selection/executions";
    public const string VerifyService = "/api/v1/management/model-routing/verify-service";
}

public sealed record ModelRouteServiceProof(string Digest);

public interface IModelRouteAdmission
{
    IReadOnlyList<ConfiguredModelRouteDto> ConfiguredRoutes => [];
    Task<SelectionResult> SelectAsync(ModelRouteAdmissionRequest request, CancellationToken ct);
}
