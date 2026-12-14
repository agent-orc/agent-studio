using Microsoft.AspNetCore.Http;
using static AgentStudio.Review.V1ReviewPlaneEndpoints;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// PUT /api/v1/runners/{runnerId}/quota/report: records a host quota reading under its probe lease.
/// </summary>
internal sealed class ReportHostQuotaHandler(
    V1ReviewExecutorRegistry registry,
    Contract.HostQuotaCoordinator quota,
    QuotaService quotaService)
{
    public IResult Handle(HttpContext context, string runnerId, Contract.HostQuotaReportRequest request)
    {
        if (!RunnerMatches(context, runnerId)) return Results.Unauthorized();
        var holds = registry.HoldsQuotaCapability(runnerId, request.InstanceId,
            request.Provider, healthyOnly: false);
        if (!quota.Report(runnerId, request, DateTime.UtcNow, holds))
            return Results.Conflict(new Contract.ApiError("quota-report-rejected",
                "Quota probe lease or provider capability is invalid."));
        var reading = quota.Readings().FirstOrDefault(item => item.Provider == request.Provider
            && item.SubscriptionKey == request.SubscriptionKey);
        if (reading is not null) quotaService.IngestHostReading(reading);
        return Results.Ok(new { recorded = true });
    }
}
