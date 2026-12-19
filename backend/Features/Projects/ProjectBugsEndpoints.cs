using System.Globalization;

namespace AgentStudio.Projects;

public static class ProjectBugsEndpoints
{
    public static void MapProjectBugsEndpoints(this WebApplication app)
    {
        app.MapGet("/api/projects/{projectName}/bugs", (
            string projectName, string? from, string? to, ProjectBugsService bugs) =>
        {
            if (!TryDate(from, out var start) || !TryDate(to, out var end) || start > end)
                return Results.BadRequest(new { error = "Use an ordered from and to date in yyyy-MM-dd format." });

            var response = bugs.Read(projectName, start, end);
            return response is null
                ? Results.NotFound(new { error = $"Unknown project '{projectName}'" })
                : Results.Ok(response);
        });
    }

    private static bool TryDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}
