using Microsoft.AspNetCore.Http;
using static AgentStudio.Review.V1ReviewPlaneEndpoints;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// POST /api/v1/runners/{runnerId}/quota/claim: hands out a host quota probe lease.
/// </summary>
internal sealed class ClaimHostQuotaHandler(
    V1ReviewExecutorRegistry registry,
    Contract.HostQuotaCoordinator quota,
    RunnerSignInRegistry signIns)
{
    public IResult Handle(HttpContext context, string runnerId, Contract.HostQuotaClaimRequest request)
    {
        if (!RunnerMatches(context, runnerId)) return Results.Unauthorized();
        signIns.Observe(runnerId, request.Provider, request.SubscriptionKey);
        var healthy = registry.HealthyQuotaHosts(request.Provider);
        var canProbe = registry.HoldsQuotaCapability(runnerId, request.InstanceId,
            request.Provider, healthyOnly: true);
        return Results.Ok(quota.Claim(runnerId, request, DateTime.UtcNow, canProbe, healthy));
    }
}
