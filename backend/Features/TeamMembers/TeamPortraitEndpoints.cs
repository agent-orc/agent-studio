using System.Text;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;
using Microsoft.Net.Http.Headers;

namespace AgentStudio.TeamMembers;

/// <summary>
/// Stores and serves the drawn pictures of the members (AGT-5549). A picture is content-addressed:
/// it never changes, and a team file names it only after it is stored.
/// </summary>
internal static class TeamPortraitEndpoints
{
    internal const string Route = "/api/workspaces/{workspaceId}/portraits/{sha256}";
    private const string MediaType = "image/svg+xml";

    internal sealed record Response(string Sha256, string Url);

    internal static void MapTeamPortraitEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPut(Route, async (string workspaceId, string sha256, HttpContext context, WorkspaceRegistry workspaces,
            AccessSecurityStore security, StudioDataRepository data, ILogger<TeamPortraitValidator> logger) =>
        {
            var (content, refusal) = await ReadAsync(context.Request, context.RequestAborted);
            return AccessSecurityEndpoints.Execute(() =>
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequireTeamMemberOwner(owner);
                var workspace = Workspace(workspaces, workspaceId);
                if (refusal is not null) throw refusal;
                if (TeamPortrait.NameOf(content!) != sha256)
                    throw new SecurityOperationException(400, "portrait-hash-mismatch", "The name of a portrait is the lowercase SHA-256 of its content.");
                if (TeamPortrait.Error(content!) is { } error) throw Invalid(error);
                return Guard(logger, workspace, () =>
                {
                    Store(data, workspace, sha256, content!, owner.User);
                    return Results.Ok(new Response(sha256, TeamPortrait.UrlFor(workspace, sha256)));
                });
            });
        }).RequirePermission(IamPermissions.WorkspaceAdminister);

        app.MapGet(Route, (string workspaceId, string sha256, HttpContext context, WorkspaceRegistry workspaces,
            StudioProjectData data, ILogger<TeamPortraitValidator> logger) => AccessSecurityEndpoints.Execute(() =>
            {
                var workspace = Workspace(workspaces, workspaceId);
                return Guard(logger, workspace, () =>
                {
                    var files = data.Published().Files;
                    if (!TeamPortrait.IsName(sha256) || !files.TryGetValue(TeamPortrait.PathFor(workspace, sha256), out var content))
                        throw new SecurityOperationException(404, "portrait-not-found", "This portrait is not stored.");
                    var headers = context.Response.Headers;
                    headers.ContentSecurityPolicy = "default-src 'none'";
                    headers.XContentTypeOptions = "nosniff";
                    headers.CacheControl = "private, max-age=31536000, immutable";
                    return Results.Text(content, MediaType, Encoding.UTF8);
                });
            })).RequirePermission(IamPermissions.WorkspaceRead);
    }

    private static void Store(StudioDataRepository data, string workspace, string name, string content, StudioUser owner)
    {
        var path = TeamPortrait.PathFor(workspace, name);
        if (data.HasRemote) data.RefreshRemote();
        lock (data.Gate)
        {
            var snapshot = data.Observe();
            if (snapshot.Files.ContainsKey(path)) return;
            data.Write(snapshot.CommitSha, new Dictionary<string, string?> { [path] = content }, StudioDataAuthor.For(owner),
                $"Store portrait {name[..12]} for {workspace}");
        }
    }

    /// <summary>The body as text, or why it cannot be one. It reads at most one byte more than a portrait may have.</summary>
    private static async Task<(string? Content, SecurityOperationException? Refusal)> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) || type.MediaType != MediaType)
            return (null, new(415, "portrait-media-type", $"Send the portrait as {MediaType}."));
        var buffer = new byte[TeamPortrait.MaxBytes + 1];
        var length = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (length > TeamPortrait.MaxBytes)
            return (null, new(413, "portrait-too-large", $"A portrait has at most {TeamPortrait.MaxBytes / 1024} KB."));
        try
        {
            var content = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(buffer, 0, length);
            // Git reads drop a byte order mark, so the stored text would no longer match its name.
            return content.StartsWith('\uFEFF') ? (null, Invalid("A portrait has no byte order mark.")) : (content, null);
        }
        catch (DecoderFallbackException) { return (null, Invalid("A portrait must be UTF-8 text.")); }
    }

    private static string Workspace(WorkspaceRegistry workspaces, string id) => workspaces.Find(id)?.Id
        ?? throw new SecurityOperationException(404, "workspace-not-found", "This workspace does not exist.");

    private static SecurityOperationException Invalid(string message) => new(400, "invalid-portrait", message);

    private static IResult Guard(ILogger logger, string workspace, Func<IResult> action)
    {
        try { return action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "The Studio data repository could not serve a portrait of {Workspace}.", workspace);
            throw new SecurityOperationException(503, "studio-data-unavailable",
                "The Studio data repository could not complete the request. Try again after checking its state.");
        }
    }
}
