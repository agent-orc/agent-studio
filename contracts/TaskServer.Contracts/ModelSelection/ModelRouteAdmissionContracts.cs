namespace AgentStudio.TaskServer.Contracts;

/// <summary>Claim-host facts sent to the installation's model routing authority.</summary>
public sealed record ModelRouteAdmissionRequest(SelectionRequest Request,
    IReadOnlyList<SelectionRoute> AcceptedRoutes, IReadOnlyList<string> UnavailableProviders);

/// <summary>The Task Server's committed assignment for a coding run or review command.</summary>
public sealed record ModelRouteAssignment(string SelectionId, string DecisionId, string AttemptId,
    string ExecutorId, string Host, string Project, string TaskKey, string? StepId, SelectionRoute Route);

/// <summary>Published by the Task Server after it accepts completion of an assigned route.</summary>
public sealed record ModelRouteExecutionReport(ModelRouteAssignment Assignment, bool ProviderFailure);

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
