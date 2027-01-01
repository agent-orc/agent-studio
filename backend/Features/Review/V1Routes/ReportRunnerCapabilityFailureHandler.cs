using Microsoft.AspNetCore.Http;
using static AgentStudio.Review.V1ReviewPlaneEndpoints;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// POST /api/v1/runners/{runnerId}/capability-failures: records a runner capability failure
/// and the executor pause it causes.
/// </summary>
internal sealed class ReportRunnerCapabilityFailureHandler(
    V1ReviewExecutorRegistry registry,
    ILoggerFactory loggerFactory)
{
    public IResult Handle(HttpContext context, string runnerId, Contract.CapabilityFailureRequest request)
    {
        if (!RunnerMatches(context, runnerId))
            return Results.Unauthorized();
        if (!string.Equals(runnerId, request.RunnerId, StringComparison.Ordinal))
            return Results.BadRequest(new Contract.ApiError(
                "runner-id-mismatch",
                "Route and capability runner ids differ."));
        var logger = loggerFactory.CreateLogger(LoggerName);
        try
        {
            var response = registry.ReportCapabilityFailure(runnerId, request);
            logger.LogWarning(
                "v1 capability failure runner={RunnerId} capability={Capability} "
                + "classification={Classification} state={HealthState} cooldownUntil={CooldownUntil} "
                + "wholeHost={WholeHost} claim={ClaimKind}:{ClaimId} reason={Reason}",
                runnerId,
                response.CapabilityKey,
                request.Classification,
                response.HealthState,
                response.CooldownUntil,
                response.WholeHostDraining,
                request.ClaimKind ?? "none",
                request.ClaimId ?? "none",
                request.Reason);
            return Results.Ok(response);
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new Contract.ApiError("invalid-request", exception.Message));
        }
        catch (InvalidOperationException exception)
        {
            return Results.Conflict(new Contract.ApiError(
                "capability-failure-conflict",
                exception.Message));
        }
    }
}
