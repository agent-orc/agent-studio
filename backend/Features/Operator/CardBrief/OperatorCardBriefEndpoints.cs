using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.Operator;

public static class OperatorCardBriefEndpoints
{
    /// <summary>
    /// <c>GET /api/operator/cards/{key}/brief</c> (AGT-5587): the card page of
    /// the phone. It needs the permission of the card detail and only reads.
    /// </summary>
    public static void MapOperatorCardBriefEndpoints(this WebApplication app)
    {
        app.MapGet("/api/operator/cards/{key}/brief", async (string key, HttpContext context, TaskIndexCache index,
            OperatorCardBriefReader reader, ProjectRegistry projects, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var facts = await index.GetDetailFactsAsync(key, null, ct);
            if (facts.Info is null)
                return facts.Warming
                    ? Results.Json(new { state = "warming" }, statusCode: StatusCodes.Status503ServiceUnavailable)
                    : Results.NotFound();
            return ProjectAccessAuthorization.AllowsTasks(context, [facts.Info.ProjectName], IamPermissions.ProjectRead, projects)
                ? Results.Ok(reader.Read(context, facts.Info))
                : Results.StatusCode(StatusCodes.Status403Forbidden);
        }).RequirePermission(IamPermissions.ProjectRead);
    }
}
