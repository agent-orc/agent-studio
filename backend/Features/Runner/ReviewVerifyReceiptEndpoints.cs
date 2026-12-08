using AgentStudio.Security;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>
/// Review verification receipts on the Task Server review plane (AGT-4753).
/// Both routes are review-executor routes: the caller proves a live, fenced
/// lease on the review attempt it names, with the executor credentials and
/// registration the report route already requires. A coding agent holds no
/// review lease, so it can neither read nor write receipts, and the executor
/// that coded the reviewed delivery is refused like its verdict is (SM-11).
/// </summary>
public static class ReviewVerifyReceiptEndpoints
{
    public static void MapReviewVerifyReceiptEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1");

        api.MapPost("/reviews/attempts/{attemptId}/verify-receipts/lookup", (
            HttpContext context,
            string attemptId,
            Contract.ReviewVerifyReceiptLookupRequest request,
            AttemptAuthorityService authority,
            V1ReviewExecutorRegistry registry,
            ReviewVerifyReceiptStore store) =>
        {
            if (request.Keys is null || request.Keys.Count > Contract.ReviewVerifyReceiptPolicy.MaximumBatch)
                return Invalid($"Between 0 and {Contract.ReviewVerifyReceiptPolicy.MaximumBatch} keys are required.");
            if (Authorize(context, attemptId, request.ExecutorId, request.InstanceId, request.LeaseId,
                    request.Fence, request.AuthorityEpoch, authority, registry, out var review) is { } refused)
                return refused;
            if (request.Keys.Any(key => !SameRepository(key, review!)))
                return Invalid("Every key must name a valid tree of the review attempt's repository.");
            return Results.Ok(new Contract.ReviewVerifyReceiptLookupResponse(store.Lookup(request.Keys)));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        api.MapPost("/reviews/attempts/{attemptId}/verify-receipts", (
            HttpContext context,
            string attemptId,
            Contract.ReviewVerifyReceiptPublishRequest request,
            AttemptAuthorityService authority,
            V1ReviewExecutorRegistry registry,
            ReviewVerifyReceiptStore store) =>
        {
            if (request.Results is null || request.Results.Count > Contract.ReviewVerifyReceiptPolicy.MaximumBatch)
                return Invalid($"Between 0 and {Contract.ReviewVerifyReceiptPolicy.MaximumBatch} results are required.");
            if (Authorize(context, attemptId, request.ExecutorId, request.InstanceId, request.LeaseId,
                    request.Fence, request.AuthorityEpoch, authority, registry, out var review) is { } refused)
                return refused;
            if (request.Results.Any(result => !SameRepository(result.Key, review!)
                    || string.IsNullOrWhiteSpace(result.StdoutSha256) || string.IsNullOrWhiteSpace(result.StderrSha256)
                    || result.FinishedAt < result.StartedAt))
                return Invalid("Every result must name a valid tree of the review attempt's repository and its output digests.");
            var lease = review!.Lease!;
            return Results.Ok(store.Publish(
                new ReviewVerifyReceiptWriter(
                    review.AttemptId,
                    review.RepositoryId,
                    review.Subject.ExpectedResultSha,
                    lease.ExecutorId,
                    lease.HostId),
                request.Results));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
    }

    private static IResult? Authorize(
        HttpContext context,
        string attemptId,
        string executorId,
        string instanceId,
        string leaseId,
        long fence,
        long authorityEpoch,
        AttemptAuthorityService authority,
        V1ReviewExecutorRegistry registry,
        out ReviewAttemptDto? review)
    {
        review = null;
        if (string.IsNullOrWhiteSpace(executorId) || string.IsNullOrWhiteSpace(instanceId)
            || string.IsNullOrWhiteSpace(leaseId) || fence <= 0)
            return Invalid("ExecutorId, InstanceId, LeaseId and Fence are required.");
        if (!V1ReviewPlaneEndpoints.RunnerMatches(context, executorId))
            return Results.Unauthorized();
        if (!registry.TryGetReviewExecutor(executorId, instanceId, out _))
            return Results.Conflict(new Contract.ApiError(
                "review-executor-not-registered",
                "Only a registered review executor may read or write verification receipts."));
        if (!V1ReviewPlaneEndpoints.TryValidateLease(
                authority, attemptId, executorId, instanceId, leaseId, fence, authorityEpoch, out review, out var error))
            return error;
        var separation = Contract.ReviewPrincipalSeparationPolicy.Decide(
            new Contract.DeliveryCodingPrincipal(authority.GetRun(review!.SourceRunAttemptId)?.Lease?.ExecutorId, null),
            new Contract.ReviewVerdictReporter(review.Lease!.ExecutorId, null, null));
        return separation.Accepted
            ? null
            : Results.Conflict(new Contract.ApiError(separation.Code!, separation.Message!));
    }

    private static bool SameRepository(Contract.ReviewVerifyReceiptKeyDto? key, ReviewAttemptDto review)
        => Contract.ReviewVerifyReceiptPolicy.IsValidKey(key)
           && string.Equals(key!.RepositoryId, review.RepositoryId, StringComparison.Ordinal);

    private static IResult Invalid(string message)
        => Results.BadRequest(new Contract.ApiError("invalid-request", message));
}
