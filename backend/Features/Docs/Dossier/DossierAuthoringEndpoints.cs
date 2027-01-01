using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Docs;

/// <summary>
/// Dossier authoring from the terminal (AGT-4761, Owner decision S3): create a
/// draft, publish a page, set fields, move the status or record an embedded decision, and delete a
/// Draft again (CH-8, the Undo of a create). Every write declares
/// <see cref="IamPermissions.ProjectDossiersWrite"/>, which the operator agent
/// role holds, and resolves to its own operator operation (dossier.create,
/// dossier.publish, dossier.set, dossier.move, dossier.decision) at confirmation level free;
/// deleting a Draft is data.delete, like deleting a card.
/// Contract: docs/operations/setup/studio-op.md, section "Dossiers".
/// </summary>
public static class DossierAuthoringEndpoints
{
    public const string KindsRoute = "/api/dossiers/kinds";
    public const string CreateRoute = "/api/projects/{projectName}/dossiers";
    public const string ReadRoute = "/api/projects/{projectName}/dossiers/{id}";
    public const string PageRoute = "/api/projects/{projectName}/dossiers/{id}/page";
    public const string FieldsRoute = "/api/projects/{projectName}/dossiers/{id}/fields";
    public const string MoveRoute = "/api/projects/{projectName}/dossiers/{id}/move";
    /// <summary>DELETE on the read route: removes a Dossier that is still a Draft (CH-8).</summary>
    public const string DeleteRoute = ReadRoute;

    public const string DecisionRoute = "/api/projects/{projectName}/dossiers/{id}/decisions";

    public static void MapDossierAuthoringEndpoints(this WebApplication app)
    {
        // The shared map of kinds, states and board columns for the Studio and studio-op doc.
        app.MapGet(KindsRoute, () => Results.Ok(DossierKinds.Map))
            .RequirePermission(IamPermissions.WorkspaceRead);

        // One Dossier with its revision (and with page=true its page) from the
        // published Wiki snapshot: no Git on this read, unlike the viewer read.
        app.MapGet(ReadRoute, (string projectName, string id, bool? page, ProjectDocsService docs) =>
            {
                var item = docs.GetWikiWorkbenchCatalogue(projectName, includeHistory: true)?.Items
                    .FirstOrDefault(candidate => candidate.Id == id);
                if (item == null) return Results.NotFound(new { errorCode = "not-found", error = $"No Dossier {id} in {projectName}." });
                return Results.Ok(new DossierReadResult(item, docs.ReadWikiWorkbenchRevision(projectName, item),
                    page == true && item.Valid ? docs.ReadWikiWorkbenchHtml(projectName, item) : null));
            })
            .RequirePermission(IamPermissions.ProjectRead);

        app.MapPost(CreateRoute, (HttpContext context, string projectName, CreateDossierRequest? body,
                DossierAuthoringService dossiers, ProjectDocsService docs) =>
            Answer(dossiers.Create(projectName, body ?? new(), Actor(context)), docs, projectName, created: true))
            .RequirePermission(IamPermissions.ProjectDossiersWrite);

        app.MapPut(PageRoute, (HttpContext context, string projectName, string id, PublishDossierPageRequest? body,
                DossierAuthoringService dossiers, ProjectDocsService docs) =>
            Answer(dossiers.PublishPage(projectName, id, body ?? new(), Actor(context)), docs, projectName))
            .RequirePermission(IamPermissions.ProjectDossiersWrite);

        app.MapPut(FieldsRoute, (HttpContext context, string projectName, string id, SetDossierFieldsRequest? body,
                DossierAuthoringService dossiers, ProjectDocsService docs) =>
            Answer(dossiers.SetFields(projectName, id, body ?? new(), Actor(context)), docs, projectName))
            .RequirePermission(IamPermissions.ProjectDossiersWrite);

        app.MapPost(DecisionRoute, (HttpContext context, string projectName, string id, DocumentDecisionChange body,
                DossierAuthoringService dossiers, ProjectDocsService docs) =>
            Answer(dossiers.ChangeDecision(projectName, id, body, Actor(context)), docs, projectName))
            .RequirePermission(IamPermissions.ProjectDossiersWrite);

        app.MapPost(MoveRoute, (HttpContext context, string projectName, string id, MoveDossierRequest? body,
                DossierAuthoringService dossiers, ProjectDocsService docs) =>
            Answer(dossiers.Move(projectName, id, body ?? new(), Actor(context)), docs, projectName))
            .RequirePermission(IamPermissions.ProjectDossiersWrite);

        // The revision rides in the query: a DELETE carries no body.
        app.MapDelete(DeleteRoute, (HttpContext context, string projectName, string id, string? expectedRevision,
                DossierAuthoringService dossiers, ProjectDocsService docs) =>
            Answer(dossiers.DeleteDraft(projectName, id, expectedRevision, Actor(context)), docs, projectName))
            .RequirePermission(IamPermissions.ProjectDossiersWrite)
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);
    }

    /// <summary>The answer of <see cref="ReadRoute"/>: the catalogue item, its revision and, on request, its page.</summary>
    public sealed record DossierReadResult(WorkbenchListItem Dossier, string? Revision, string? Page);

    private static string Actor(HttpContext context) => AgentStudio.Tasks.TaskCrudEndpoints.OperatorActor(context);

    private static IResult Answer(DossierWriteResult result, ProjectDocsService docs, string projectName, bool created = false)
    {
        // The descriptor and page are docs/ files: the warm Wiki cache must not keep the old bytes.
        if (result.Success && result.Changed) docs.InvalidateWikiContent(projectName);
        return HttpResult(result, created);
    }

    /// <summary>The status code of each outcome; studio-op maps 400 to exit 2, 404 to 5 and 409 to 6.</summary>
    internal static IResult HttpResult(DossierWriteResult result, bool created = false) => result switch
    {
        { Success: true } when created => Results.Json(result, statusCode: StatusCodes.Status201Created),
        { Success: true } => Results.Ok(result),
        { ErrorCode: "not-found" } => Results.NotFound(result),
        { ErrorCode: "stale-revision" or "decision-changed" or "slug-taken" or "dirty-descriptor" or "schema-unsupported" or "not-draft" or GoalDocumentPolicy.ErrorCode } => Results.Conflict(result),
        { ErrorCode: "revision-required" } => Results.Json(result, statusCode: StatusCodes.Status428PreconditionRequired),
        { ErrorCode: "write-failed" } => Results.Json(result, statusCode: StatusCodes.Status500InternalServerError),
        _ => Results.BadRequest(result),
    };
}
