using Microsoft.AspNetCore.Http;
using static AgentStudio.Review.V1ReviewPlaneEndpoints;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// POST /api/v1/reviews/attempts/{attemptId}/reclaim: re-fences a handed-off review lease for
/// the replacement instance after a planned restart.
/// </summary>
internal sealed class ReclaimReviewLeaseHandler(
    V1ReviewExecutorRegistry registry,
    AttemptAuthorityService authority,
    ILoggerFactory loggerFactory)
{
    public IResult Handle(HttpContext context, string attemptId, Contract.ReviewReClaimRequest request)
    {
        if (string.IsNullOrWhiteSpace(attemptId)
            || string.IsNullOrWhiteSpace(request.ExecutorId)
            || string.IsNullOrWhiteSpace(request.InstanceId)
            || string.IsNullOrWhiteSpace(request.PreviousLeaseId)
            || request.PreviousFence <= 0
            || string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return Results.BadRequest(new Contract.ApiError(
                "invalid-request",
                "AttemptId, ExecutorId, InstanceId, previous lease identity, and IdempotencyKey are required."));
        }
        if (!RunnerMatches(context, request.ExecutorId))
            return Results.Unauthorized();

        // Authentication remains the outer boundary, but an exact
        // committed response belongs to the executor across daemon
        // generations. Resolve only that replay before requiring the old
        // request instance to still be the current registry generation.
        var replay = authority.LookupReviewReClaimReplay(
            attemptId,
            request.ExecutorId,
            request.InstanceId,
            request.PreviousLeaseId,
            request.PreviousFence,
            request.IdempotencyKey,
            request.RequestedTtlSeconds);
        if (replay.Status == ReviewReClaimReplayStatus.Conflict)
        {
            return Results.Conflict(new Contract.ApiError(
                "idempotency-conflict",
                replay.Message ?? "Review reclaim idempotency payload does not match."));
        }
        if (replay.Status == ReviewReClaimReplayStatus.Replayed)
            return Results.Ok(ToReClaimResponse(replay));

        if (!registry.TryGetReviewExecutor(request.ExecutorId, request.InstanceId, out var executor))
            return Results.Conflict(new Contract.ApiError(
                "review-executor-not-registered",
                "Register this identity with the review-executor capability before re-claiming."));

        var reclaimed = authority.ReClaimReview(
            attemptId,
            request.ExecutorId,
            executor.HostId,
            request.InstanceId,
            request.PreviousLeaseId,
            request.PreviousFence,
            request.RequestedTtlSeconds,
            request.IdempotencyKey);
        if (!reclaimed.Accepted || reclaimed.ReviewAttempt is null)
            return AttemptError(reclaimed);

        loggerFactory.CreateLogger(LoggerName).LogWarning(
            "review-lease-re-claimed attempt={AttemptId} executor={ExecutorId} instance={InstanceId} "
            + "previousFence={PreviousFence} fence={Fence}",
            attemptId,
            request.ExecutorId,
            request.InstanceId,
            request.PreviousFence,
            reclaimed.ReviewAttempt.LastFence);
        // The immutable subject is deliberately absent: the running worker
        // already materialized it, and handing back a rebuilt plan would
        // invite a mid-flight plan swap.
        return Results.Ok(new Contract.ReviewClaimResponse(
            "claimed",
            ToAttempt(reclaimed.ReviewAttempt),
            Lease: ToLease(authority, reclaimed.ReviewAttempt)));
    }
}
