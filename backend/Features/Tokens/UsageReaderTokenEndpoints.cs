using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.Tokens;

public sealed record UsageReaderTokenRequest(string ProjectName, string? Name, DateTime? ExpiresAt);

public sealed record UsageReaderTokenResponse(string Id, string Name, string ProjectName,
    DateTime CreatedAt, string? CreatedBy, DateTime? ExpiresAt, DateTime? RevokedAt)
{
    public static UsageReaderTokenResponse From(UsageReaderToken token)
        => new(token.Id, token.Name, token.ProjectName, token.CreatedAt, token.CreatedBy, token.ExpiresAt, token.RevokedAt);
}

internal sealed record UsageReaderRoute;

public static class UsageReaderTokenEndpoints
{
    public const string Path = "/api/usage-reader-tokens";
    public const string UsagePath = "/api/projects/{projectName}/token-usage/by-phase";

    public static void MapUsageReaderTokenEndpoints(this WebApplication app)
    {
        var group = app.MapGroup(Path).WithMetadata(new UsageReaderRoute()).AddEndpointFilter(async (context, next) =>
        {
            var configuration = context.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
            if (!SecurityProfiles.IsLocal(configuration)
                && context.HttpContext.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal { User.Role: StudioRoles.Owner })
                return Results.StatusCode(403);
            return await next(context);
        });
        group.MapGet("", (AccessSecurityStore security) =>
            Results.Ok(security.ListUsageReaderTokens().Select(UsageReaderTokenResponse.From).ToArray()));
        group.MapPost("", (HttpContext context, UsageReaderTokenRequest request, AccessSecurityStore security,
            ProjectRegistry registry) =>
        {
            var project = registry.List().FirstOrDefault(item => !item.Archived
                && string.Equals(item.DisplayName, request.ProjectName, StringComparison.OrdinalIgnoreCase));
            if (project is null) return Results.NotFound(new { error = "Unknown project." });
            try
            {
                var actor = (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal)?.User.Id;
                var (token, secret) = security.CreateUsageReaderToken(project.Id, project.DisplayName,
                    request.Name, request.ExpiresAt, actor);
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(new { token = UsageReaderTokenResponse.From(token), secret });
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
