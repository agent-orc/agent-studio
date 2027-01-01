using Microsoft.AspNetCore.Http;
using static AgentStudio.Review.V1ReviewPlaneEndpoints;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// POST /api/v1/reviews/attempts/{attemptId}/lease/renew: renews the fenced review lease of its holder.
/// </summary>
internal sealed class RenewReviewLeaseHandler(
    AttemptAuthorityService authority)
{
    public IResult Handle(HttpContext context, string attemptId, Contract.ReviewLeaseRenewRequest request)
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
                out var error))
            return error!;

        if (!request.HasValidCodexCounts())
            return Results.BadRequest(new Contract.ApiError("invalid-codex-steps",
                "Codex counts must be non-negative and waiting steps must be part of the total."));

        var renewed = authority.RenewReview(
            new AttemptWriteReference(
                attemptId,
                request.Fence,
                request.AuthorityEpoch,
                request.IdempotencyKey),
            request.ExecutorId,
            request.RequestedTtlSeconds, request.CodexSteps, request.CodexWaitingSteps);
        return renewed.Accepted && renewed.ReviewAttempt is not null
            ? Results.Ok(ToLease(authority, renewed.ReviewAttempt))
            : AttemptError(renewed);
    }
}
