using Microsoft.AspNetCore.Http;
using static AgentStudio.Review.V1ReviewPlaneEndpoints;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// GET /api/v1/reviews/attempts/{attemptId}: reads one review attempt for its claimant or a
/// caller with project read access.
/// </summary>
internal sealed class GetReviewAttemptHandler(
    AttemptAuthorityService authority,
    TaskScannerService scanner,
    ProjectRegistry projects)
{
    public IResult Handle(HttpContext context, string attemptId)
    {
        var review = authority.GetReview(attemptId);
        if (review is null)
            return Results.NotFound(new Contract.ApiError("not-found", "ReviewAttempt was not found."));
        // SM-9: a runner reads only the review attempt it claimed.
        if (RunnerProjectBinding.Runner(context) is { } reader
            && !string.Equals(review.Lease?.ExecutorId, reader.RunnerId, StringComparison.Ordinal))
            return Results.Json(new Contract.ApiError("runner-not-claimant",
                "A runner may act on a review attempt only when it holds that claim."), statusCode: StatusCodes.Status403Forbidden);
        if (context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access
            && !access.Allows(IamPermissions.ProjectRead, PermissionTarget.WorkspaceWide))
        {
            var project = ReviewAttemptProject(review.TaskKey, projects, scanner);
            if (project is null || !ProjectAccessAuthorization.AllowsTasks(
                    context, [project], IamPermissions.ProjectRead, projects))
                return Results.NotFound(new Contract.ApiError("not-found", "ReviewAttempt was not found."));
        }
        return Results.Ok(ToAttempt(review));
    }
}
