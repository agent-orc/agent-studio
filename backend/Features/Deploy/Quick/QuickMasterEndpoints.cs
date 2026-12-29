using AgentStudio.Security;

namespace AgentStudio.Deploy;

/// <summary>
/// AGT-5570: the routes of the program studio-quick. They accept only a deploy
/// reporter token with the scope <c>quick</c>, in every security profile.
/// </summary>
public static class QuickMasterEndpoints
{
    private const string Path = "/api/instance/quick";

    public static void MapQuickMasterEndpoints(this WebApplication app)
    {
        app.MapPost(Path + "/claim", (HttpContext context, QuickMasterService quick, AccessSecurityStore security) =>
            !IsAllowed(context, security) ? Unauthorized()
                : quick.Claim() is { } job ? Results.Ok(job) : Results.NoContent());

        app.MapGet(Path + "/{id}/bundle", (HttpContext context, string id, QuickMasterService quick,
            AccessSecurityStore security, AgentStudio.Git.GitService git) =>
        {
            if (!IsAllowed(context, security)) return Unauthorized();
            if (quick.ServerSource(id) is not { } change) return Results.NotFound();
            return git.QuickBundle(change.Project, change.CardKey, change.QuickCommit!, change.CheckedServerBase!) is { } bundle
                ? Results.Stream(bundle, "application/octet-stream") : Results.Conflict();
        });

        app.MapGet(Path + "/{id}/site", (HttpContext context, string id, QuickMasterService quick, AccessSecurityStore security) =>
        {
            if (!IsAllowed(context, security)) return Unauthorized();
            var site = quick.Site(id);
            return site.Kind != DeployOutcomeKind.Ok ? Results.NotFound(new { error = site.Error })
                : site.Value is { } path ? Results.File(path, "application/gzip")
                : Results.Json(new { error = QuickChangeLiveService.NoFiles }, statusCode: StatusCodes.Status410Gone);
        });

        app.MapPost(Path + "/{id}/report", (HttpContext context, string id, QuickMasterReport report,
            QuickMasterService quick, AccessSecurityStore security) =>
        {
            if (!IsAllowed(context, security)) return Unauthorized();
            var result = quick.Report(id, report);
            return result.Kind switch
            {
                DeployOutcomeKind.Ok => Results.Ok(new { state = result.Value }),
                DeployOutcomeKind.NotFound => Results.NotFound(new { error = result.Error }),
                DeployOutcomeKind.Invalid => Results.BadRequest(new { error = result.Error }),
                _ => Results.Conflict(new { error = result.Error }),
            };
        });
    }

    /// <summary>Routes the access middleware leaves to the token check here.</summary>
    public static bool IsQuickRoute(string method, string path)
    {
        if (!path.StartsWith(Path + "/", StringComparison.OrdinalIgnoreCase)) return false;
        var segments = path[Path.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length switch
        {
            1 => HttpMethods.IsPost(method) && Is(segments[0], "claim"),
            2 => HttpMethods.IsPost(method) && Is(segments[1], "report") || HttpMethods.IsGet(method) && (Is(segments[1], "site") || Is(segments[1], "bundle")),
            _ => false,
        };
    }

    private static bool Is(string segment, string name) => segment.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static bool IsAllowed(HttpContext context, AccessSecurityStore security)
        => InstanceDeployEndpoints.Reporter(context, security, DeployReporterScopes.Quick) is not null;

    private static IResult Unauthorized()
        => Results.Json(new { error = "quick-token-required",
                message = $"Send a deploy reporter token with the scope {DeployReporterScopes.Quick} as the bearer credential." },
            statusCode: StatusCodes.Status401Unauthorized);
}
