using Microsoft.AspNetCore.Http;
using static AgentStudio.Review.V1ReviewPlaneEndpoints;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// PUT /api/v1/runners/{runnerId}/outbox-status: keeps the latest outbox diagnosis of a run.
/// </summary>
internal sealed class ReportRunnerOutboxStatusHandler(
    V1ReviewExecutorRegistry registry,
    ILoggerFactory loggerFactory)
{
    public IResult Handle(HttpContext context, string runnerId, Contract.RunnerOutboxStatusRequest request)
    {
        if (!RunnerMatches(context, runnerId))
            return Results.Unauthorized();
        var logger = loggerFactory.CreateLogger(LoggerName);
        try
        {
            var status = registry.RecordOutboxStatus(runnerId, request);
            logger.LogInformation(
                "v1 runner outbox status runner={RunnerId} instance={InstanceId} run={RunId} "
                + "sequence={LastSequence} acknowledged={AcknowledgedSequence} backlog={Backlog} "
                + "handoff={HandoffState}",
                status.RunnerId,
                status.InstanceId,
                status.RunId,
                status.LastSequence,
                status.LastAcknowledgedSequence,
                status.BacklogCount,
                status.FinalHandoffState);
            return Results.Ok(status);
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new Contract.ApiError("invalid-request", exception.Message));
        }
        catch (InvalidOperationException exception)
        {
            return Results.Conflict(new Contract.ApiError("stale-outbox-status", exception.Message));
        }
    }
}
