using Microsoft.AspNetCore.Http;
using static AgentStudio.Review.V1ReviewPlaneEndpoints;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// PUT /api/v1/runners/{runnerId}/checkout-read-probe: renews the checkout-read probe token of
/// a registered review executor instance.
/// </summary>
internal sealed class ReportCheckoutReadProbeHandler(
    V1ReviewExecutorRegistry registry)
{
    public IResult Handle(HttpContext context, string runnerId, Contract.CheckoutReadProbeRequest request)
    {
        if (!RunnerMatches(context, runnerId)) return Results.Unauthorized();
        var token = registry.RenewCheckoutReadProbe(runnerId, request.InstanceId);
        return token is not null
            ? Results.Ok(new Contract.CheckoutReadProbeResponse(token))
            : Results.Conflict(new Contract.ApiError("review-executor-not-registered",
                "Register this review executor instance before requesting a checkout-read probe."));
    }
}
