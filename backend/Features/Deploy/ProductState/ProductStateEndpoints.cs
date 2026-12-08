using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.Deploy;

/// <summary>
/// <c>GET /api/product-state?project=&amp;cards=&amp;documents=&amp;paths=&amp;releases=</c>
/// (AGT-4785). Lists are comma separated or repeated. The read serves the
/// background facts of <see cref="ProductStateService"/> and starts no Git.
/// </summary>
public static class ProductStateEndpoints
{
    internal const int MaxSubjects = 500;

    public static void MapProductStateEndpoints(this WebApplication app)
    {
        app.MapGet("/api/product-state", (HttpContext context, ProductStateService states, ProjectRegistry projects,
            TaskScannerService scanner) =>
        {
            var query = context.Request.Query;
            var project = query["project"].ToString().Trim();
            if (project.Length == 0) return Results.BadRequest(new { error = "The project parameter is required." });
            var cards = List(query["cards"]);
            var documents = List(query["documents"]);
            var paths = List(query["paths"]);
            if (cards.Count + documents.Count + paths.Count > MaxSubjects)
                return Results.BadRequest(new { error = $"Ask for at most {MaxSubjects} cards, documents and paths at once." });
            if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
                && !ProjectAccessAuthorization.Allows(human.User, project, projects))
                return Results.Forbid();
            var known = scanner.GetWatchPaths().FirstOrDefault(item =>
                string.Equals(item.Name, project, StringComparison.OrdinalIgnoreCase))?.Name
                ?? projects.FindByIdOrDisplayName(project)?.DisplayName;
            if (known is null) return Results.NotFound(new { error = $"Unknown project '{project}'." });
            var releases = bool.TryParse(query["releases"].ToString(), out var include) && include;
            return Results.Ok(states.Read(known, cards, documents, paths, releases));
        });
    }

    private static IReadOnlyList<string> List(Microsoft.Extensions.Primitives.StringValues values)
        => values.SelectMany(value => (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries
                | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.Ordinal).ToArray();
}
