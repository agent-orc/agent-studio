using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Operator;

internal static class SubAppReviewEndpoints
{
    internal static void MapSubAppReviews(this RouteGroupBuilder group)
    {
        group.MapGet("/sub-apps/reviews", (HttpContext context, SubAppReviews reviews) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(reviews.Dates());
        }).RequirePermission(IamPermissions.ProjectRead);

        group.MapPost("/attention/sub-app-review", (HttpContext context, SubAppReviewRequest request, SubAppReviews reviews)
            => reviews.Answer(context, request)).RequirePermission(IamPermissions.WorkspaceAdminister)
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);
    }
}
