using AgentStudio.Registry;
using AgentStudio.Security;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace AgentStudio.Operator;

/// <summary>AGT-5591: how busy every server is and whether something will run out. The route only reads.</summary>
internal static class ServersBriefEndpoints
{
    internal const string Path = "/api/operator/servers/brief";

    internal static void MapServersBriefEndpoints(this WebApplication app)
        => app.MapGet(Path, async (HttpContext context, ServersBriefReader reader, TimeProvider clock,
            IOptions<JsonOptions> json, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            // The capacity route hides the hosts from a reader without installation access; so does this one.
            var restricted = context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access
                && !access.Allows(IamPermissions.WorkspaceOperate, PermissionTarget.WorkspaceWide);
            return Results.Ok(restricted ? new ServersBriefResponse(clock.GetUtcNow().UtcDateTime, []) { Restricted = true }
                : ServersBriefRules.Fit(await reader.ReadAsync(ct), json.Value.SerializerOptions));
        }).RequirePermission(IamPermissions.ProjectRead);
}
