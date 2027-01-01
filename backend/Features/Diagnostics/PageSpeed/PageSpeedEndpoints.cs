using AgentStudio.Security;

namespace AgentStudio.Diagnostics;

/// <summary>Read route of the page speed table in Operations > Insights (AGT-5639). It starts no measurement.</summary>
internal static class PageSpeedEndpoints
{
    internal const string Route = "/api/diagnostics/page-speed";

    internal static void MapPageSpeedEndpoints(this WebApplication app)
        => app.MapGet(Route, (PageSpeedService pages) => pages.View() is { } view ? Results.Ok(view)
            : Results.Json(new { error = "studio-data-unavailable", message = "The Studio data repository is warming. Try again." },
                statusCode: StatusCodes.Status503ServiceUnavailable))
            .RequirePermission(IamPermissions.WorkspaceRead);
}
