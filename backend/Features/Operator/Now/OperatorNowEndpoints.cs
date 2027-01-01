using AgentStudio.Registry;
using AgentStudio.Security;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace AgentStudio.Operator;

public static class OperatorNowEndpoints
{
    /// <summary>
    /// <c>GET /api/operator/now</c> (AGT-5398): the phone's Now page in one
    /// answer below 20 KB. It only reads; no route here starts or stops work.
    /// </summary>
    public static void MapOperatorNowEndpoints(this WebApplication app)
    {
        app.MapGet("/api/operator/now", async (HttpContext context, OperatorNowReader reader,
            IOptions<JsonOptions> json, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(OperatorNowProjection.Fit(await reader.ReadAsync(context, ct), json.Value.SerializerOptions));
        }).RequirePermission(IamPermissions.ProjectRead);
    }
}
