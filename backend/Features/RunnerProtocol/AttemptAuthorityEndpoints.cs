namespace AgentStudio.RunnerProtocol;

/// <summary>Typed Task Server control-plane API for canonical run and review attempt authority.</summary>
public static class AttemptAuthorityEndpoints
{
    public static void MapAttemptAuthorityEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/attempts");

        group.MapGet("/health", (AttemptAuthorityService authority) => Results.Ok(new
        {
            status = authority.RecoverySource is null ? "healthy" : "recovered",
            authorityEpoch = authority.AuthorityEpoch,
            recoverySource = authority.RecoverySource,
        }));

        group.MapPost("/checkpoint", (AttemptAuthorityService authority) =>
        {
            authority.CheckpointForMigration();
            return Results.Ok(new { status = "checkpointed", authorityEpoch = authority.AuthorityEpoch });
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);

        group.MapGet("/tasks/{taskKey}", (string taskKey, AttemptAuthorityService authority) =>
            Results.Ok(authority.GetTaskProjection(taskKey, includeArchived: true)));

        group.MapGet("/runs/{attemptId}", (string attemptId, AttemptAuthorityService authority) =>
            authority.GetRun(attemptId) is { } run ? Results.Ok(run) : Results.NotFound());

        group.MapGet("/reviews/{attemptId}", (string attemptId, AttemptAuthorityService authority) =>
            authority.GetReview(attemptId) is { } review ? Results.Ok(review) : Results.NotFound());

        // AGT-4790: current attempts whose completion the server has not acknowledged.
        group.MapGet("/pending-completions", (AttemptAuthorityService authority,
            PendingCompletionRecoveryService recovery) =>
        {
            var now = DateTime.UtcNow;
            var threshold = recovery.Threshold;
            return Results.Ok(new
            {
                thresholdMinutes = (int)threshold.TotalMinutes,
                attempts = authority.PendingCompletions()
                    .Select(run => new
                    {
                        attemptId = run.AttemptId,
                        taskKey = run.TaskKey,
                        state = run.State,
                        terminalOutcome = run.TerminalOutcome,
                        resultSha = run.ResultSha,
                        resultRef = run.ResultEnvelope?.ImmutableRemoteRef,
                        executorId = run.Lease?.ExecutorId,
                        leaseExpiresAt = run.Lease?.ExpiresAt,
                        pendingSince = PendingCompletionRecoveryPolicy.PendingSince(run),
                        overdue = PendingCompletionRecoveryPolicy.IsOverdue(run, now, threshold),
                    })
                    .OrderBy(item => item.pendingSince)
                    .ToList(),
            });
        });

        // AGT-4790: settle a completion pending longer than the threshold from
        // server evidence, or close a never-terminal attempt whose lease expired.
        group.MapPost("/runs/{attemptId}/recover-completion", (
            string attemptId,
            RecoverPendingCompletionRequest? request,
            HttpContext context,
            PendingCompletionRecoveryService recovery) =>
        {
            var result = recovery.RecoverForOperator(
                attemptId, TaskCrudEndpoints.OperatorActor(context), request?.Reason);
            var body = new
            {
                action = result.Action.ToString().ToLowerInvariant(),
                code = result.Code,
                message = result.Message,
                reviewSubject = result.ReviewSubject,
                receipt = result.Receipt,
                runAttempt = result.RunAttempt,
            };
            return result.Recovered ? Results.Ok(body)
                : result.Code == PendingCompletionRecoveryCodes.NotFound ? Results.NotFound(body)
                : result.Code == PendingCompletionRecoveryCodes.ReasonRequired ? Results.BadRequest(body)
                : Results.Conflict(body);
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);

        group.MapPost("/reviews", (CreateReviewAttemptRequest request, AttemptAuthorityService authority) =>
            ToHttp(authority.CreateReviewAttempt(request)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Review);

        group.MapPost("/reviews/{attemptId}/claim", (
            string attemptId,
            ClaimReviewAttemptRequest request,
            ReviewAttemptTaskLifecycleService reviewAttemptLifecycle) =>
            ToHttp(reviewAttemptLifecycle.ClaimReview(
                attemptId,
                request.ExecutorId,
                request.HostId,
                request.RequestedTtlSeconds,
                request.IdempotencyKey)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim);

        group.MapPost("/reviews/{attemptId}/settle", (string attemptId) =>
            Results.Conflict(new
            {
                code = "review-delivery-required",
                message = "Submit the fenced review report through the review plane. Authority settlement alone does not complete delivery.",
                attemptId,
            })).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);

        group.MapPost("/reviews/{attemptId}/renew", (
            string attemptId,
            RenewAttemptLeaseRequest request,
            AttemptAuthorityService authority) =>
        {
            if (!string.Equals(attemptId, request.Write.AttemptId, StringComparison.Ordinal))
                return Results.BadRequest(new AttemptWriteResult(
                    AttemptWriteStatus.Invalid, attemptId, "Route AttemptId must match the write reference."));
            return ToHttp(authority.RenewReview(request.Write, request.ExecutorId, request.RequestedTtlSeconds));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
    }

    private static IResult ToHttp(AttemptWriteResult result) => result.Status switch
    {
        AttemptWriteStatus.Accepted or AttemptWriteStatus.Duplicate => Results.Ok(result),
        AttemptWriteStatus.NotFound => Results.NotFound(result),
        AttemptWriteStatus.Invalid => Results.BadRequest(result),
        _ => Results.Conflict(result),
    };
}

/// <summary>AGT-4790: body of <c>POST /api/attempts/runs/{attemptId}/recover-completion</c>.</summary>
public sealed record RecoverPendingCompletionRequest(string? Reason);
