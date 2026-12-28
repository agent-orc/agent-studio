using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.Journal;

/// <summary>Marks a write that changes only when the caller last opened the journal, so a viewer may send it.</summary>
internal sealed class OwnJournalVisitRoute
{
    internal static readonly OwnJournalVisitRoute Instance = new();
    private OwnJournalVisitRoute() { }
}

/// <summary>AGT-5599: what changed, what the team learned and what waits, newest first. See <c>docs/operations/journal.md</c>.</summary>
internal static class JournalEndpoints
{
    internal const string Route = "/api/journal";
    internal const string EntryRoute = Route + "/entry";
    internal const string VisitRoute = Route + "/visit";

    internal static void AddJournal(this IServiceCollection registrations)
    {
        registrations.AddSingleton<JournalReader>();
        registrations.AddSingleton<JournalVisitStore>();
    }

    internal static void MapJournalEndpoints(this WebApplication app)
    {
        app.MapGet(Route, async (string? kind, string? workspace, string? project, string? before, HttpContext context,
            JournalReader journal, ProjectRegistry projects, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (kind is not null && !JournalKinds.All.Contains(kind))
                return Results.BadRequest(new { error = "invalid-journal-kind", message = $"kind is one of {string.Join(", ", JournalKinds.All)}." });
            JournalCursor? cursor = null;
            if (before is not null && !JournalCursor.TryParse(before, out cursor))
                return Results.BadRequest(new { error = "invalid-journal-cursor", message = "before is the value next of the page before." });
            string? projectId = null;
            if (project is not null)
            {
                if (projects.FindByIdOrDisplayName(project) is not { Archived: false } record || !journal.MayRead(context, record))
                    return Results.NotFound(new { error = "project-not-found" });
                projectId = record.Id;
            }
            return Results.Ok(await journal.Read(context, new(kind, workspace, projectId), cursor, JournalReader.PageSize, ct));
        }).RequirePermission(IamPermissions.ProjectRead);

        app.MapGet(EntryRoute, async (string? id, HttpContext context, JournalReader journal, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return !string.IsNullOrEmpty(id) && await journal.Find(context, id, ct) is { } entry
                ? Results.Ok(entry) : Results.NotFound(new { error = "journal-entry-not-found" });
        }).RequirePermission(IamPermissions.ProjectRead);

        app.MapPost(VisitRoute, (HttpContext context, JournalVisitStore visits, ILogger<JournalVisitStore> logger) =>
        {
            if (visits.Person(context) is not { } person)
                return Results.Json(new { error = "person-required", message = "Sign in as a person to record a visit." }, statusCode: 403);
            try
            {
                return Results.Ok(new JournalVisit(visits.Visit(person).Since));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "journal-visit-not-stored");
                return Results.Json(new { error = "journal-visit-unavailable", message = "The visit could not be stored." }, statusCode: 503);
            }
        }).WithMetadata(new RequiredPermissionMetadata(IamPermissions.ProjectRead, ProjectBindingsSuffice: true), OwnJournalVisitRoute.Instance);
    }
}
