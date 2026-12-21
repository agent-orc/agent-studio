using AgentStudio.Security;

namespace AgentStudio.StudioData;

/// <summary>
/// Read routes for chat artifacts (AGT-5165). They sit under the project's route, so the access
/// middleware applies the same project read rules as the project's documents. A read starts no Git.
/// </summary>
public static class ChatArtifactEndpoints
{
    /// <summary>
    /// The policy for a served version: a sandboxed, opaque origin without network, the same
    /// posture as the isolated frame that shows it, even when the URL is opened directly.
    /// </summary>
    internal const string ContentSecurityPolicy =
        "sandbox allow-scripts; default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; " +
        "img-src data: blob:; font-src data:; media-src data: blob:; connect-src 'none'; object-src 'none'; " +
        "frame-src 'none'; child-src 'none'; worker-src 'none'; form-action 'none'; base-uri 'none'";

    public static void MapChatArtifactEndpoints(this WebApplication app)
    {
        app.MapGet("/api/projects/{projectName}/artifacts", (string projectName, ChatArtifactStore artifacts) =>
            Execute(() => Results.Ok(artifacts.List(Project(artifacts, projectName)))));

        app.MapGet("/api/projects/{projectName}/artifacts/{name}/versions", (string projectName, string name,
            ChatArtifactStore artifacts) => Execute(() =>
                artifacts.Versions(Project(artifacts, projectName), name) is { } versions
                    ? Results.Ok(versions)
                    : throw new SecurityOperationException(404, "artifact-not-found", $"Unknown artifact '{name}'.")));

        app.MapGet("/api/projects/{projectName}/artifacts/{name}/versions/{version:int}", (string projectName, string name,
            int version, HttpContext context, ChatArtifactStore artifacts) => Execute(() =>
            {
                var read = artifacts.Read(Project(artifacts, projectName), name, version)
                    ?? throw new SecurityOperationException(404, "artifact-not-found", $"Unknown artifact version '{name}/v{version}'.");
                var headers = context.Response.Headers;
                headers.ContentSecurityPolicy = ContentSecurityPolicy;
                headers.XContentTypeOptions = "nosniff";
                headers.CacheControl = "private, max-age=31536000, immutable";
                headers.ETag = "\"" + read.View.Sha256 + "\"";
                return Results.Content(read.Html, "text/html; charset=utf-8");
            }));
    }

    private static ProjectRecord Project(ChatArtifactStore artifacts, string projectName) =>
        artifacts.FindProject(projectName)
        ?? throw new SecurityOperationException(404, "not-found", $"Unknown project '{projectName}'");

    private static IResult Execute(Func<IResult> action) => AccessSecurityEndpoints.Execute(() =>
    {
        try { return action(); }
        catch (ChatArtifactNotReadyException error) { throw new SecurityOperationException(503, "artifact-not-ready", error.Message); }
        catch (IOException error) { throw new SecurityOperationException(503, "studio-data-unavailable", error.Message); }
    });
}
