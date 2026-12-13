using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>
/// <c>POST /api/changes/preview</c> (AGT-4977): the consequences of a watched change before it
/// is saved. Every save it precedes needs <c>workspace.administer</c> or the Owner, so the
/// route declares <c>workspace.administer</c>. The answer carries the preview <c>id</c>; the
/// save sends it in the <c>X-Change-Preview</c> header and its change record stores it.
/// </summary>
internal static class ChangeImpactEndpoints
{
    internal const string Path = "/api/changes/preview";

    internal static void MapChangeImpactEndpoints(this IEndpointRouteBuilder app) =>
        app.MapPost(Path, (ChangePreviewRequest? request, HttpContext context, ChangeImpactService impact) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                if (request is null)
                    return Results.BadRequest(new { error = "invalid-change-preview", message = "Name the object kind and id." });
                try
                {
                    return Results.Ok(impact.Preview(request, StudioDecisionContext.ChangeActor(context).Identity));
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { error = "invalid-change-preview", message = "The proposed change has an invalid JSON shape." });
                }
            })).RequirePermission(IamPermissions.WorkspaceAdminister);
}
