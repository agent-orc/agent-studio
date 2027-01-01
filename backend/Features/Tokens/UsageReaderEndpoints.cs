using AgentStudio.Security;
using AgentStudio.Registry;

namespace AgentStudio.Tokens;

public sealed record UsageReaderRoute;
public sealed record UsageReaderTokenRequest(string Project, string Name, DateTime? ExpiresAt);
public sealed record UsageReaderTokenResponse(string Id, string Name, string Project, DateTime CreatedAt,
    string? CreatedBy, DateTime? ExpiresAt, DateTime? RevokedAt)
{
    internal static UsageReaderTokenResponse From(UsageReaderToken token)
        => new(token.Id, token.Name, token.Project, token.CreatedAt, token.CreatedBy, token.ExpiresAt, token.RevokedAt);
}

public sealed record CreatedUsageReaderTokenResponse(UsageReaderTokenResponse Token, string Secret);

internal static class UsageReaderEndpoints
{
    internal static void MapUsageReaderEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/usage-reader-tokens");
        group.MapGet("", (AccessSecurityStore security) =>
            Results.Ok(security.ListUsageReaderTokens().Select(UsageReaderTokenResponse.From)));
        group.MapPost("", (UsageReaderTokenRequest request, HttpContext context, ProjectRegistry projects,
            AccessSecurityStore security) =>
        {
            var project = projects.FindById(request.Project);
            if (project is null || project.Archived) return Results.BadRequest(new { error = "unknown-project" });
            try
            {
                var actor = (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal)?.User.Id;
                var (token, secret) = security.CreateUsageReaderToken(project.Id, request.Name, request.ExpiresAt, actor);
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(new CreatedUsageReaderTokenResponse(UsageReaderTokenResponse.From(token), secret));
            }
            catch (SecurityOperationException ex)
            {
                return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.Status);
            }
        });
        group.MapDelete("/{tokenId}", (string tokenId, AccessSecurityStore security) =>
            security.RevokeUsageReaderToken(tokenId) ? Results.NoContent() : Results.NotFound());
    }
}
