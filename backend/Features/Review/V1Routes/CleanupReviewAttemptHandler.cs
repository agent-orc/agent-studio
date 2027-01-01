using Microsoft.AspNetCore.Http;
using static AgentStudio.Review.V1ReviewPlaneEndpoints;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// POST /api/v1/reviews/attempts/{attemptId}/cleanup: acknowledges the workspace cleanup of a
/// review attempt under its lease.
/// </summary>
internal sealed class CleanupReviewAttemptHandler(
    AttemptAuthorityService authority)
{
    public IResult Handle(HttpContext context, string attemptId, Contract.ReviewCleanupRequest request)
    {
        if (!RunnerMatches(context, request.ExecutorId))
            return Results.Unauthorized();
        if (!TryValidateLease(
                authority,
                attemptId,
                request.ExecutorId,
                request.InstanceId,
                request.LeaseId,
                request.Fence,
                request.AuthorityEpoch,
                out var review,
                out var error,
                allowTerminal: true))
            return error!;
        return Results.Ok(new Contract.ReviewCleanupResponse(
            request.WorkspaceRemoved ? "cleaned" : "cleanup-failed",
            attemptId,
            DateTime.UtcNow,
            !request.WorkspaceRemoved
            && review!.Outcome == ReviewTerminalOutcome.InfrastructureFailure));
    }
}
