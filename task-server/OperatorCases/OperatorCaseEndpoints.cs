using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

public sealed record OperatorCaseRequest(string Project, string Operation, Guid? CaseId = null,
    JsonElement? Body = null, string? Family = null, string? Provenance = null)
{
    public bool IsWrite => Body is not null;
}

public static class OperatorCaseEndpoints
{
    public const string TaskServerPrefix = "/api/v1/studio/projects";
    public const string Segment = "operator-cases";

    internal static void MapTaskServerOperatorCases(this RouteGroupBuilder studio)
    {
        var group = studio.MapGroup("/projects/{project}/" + Segment);
        group.MapGet("", (HttpContext context, string project, string? family, string? provenance) =>
            DispatchTaskServerAsync(context, new(project, "list", Family: family, Provenance: provenance)));
        group.MapGet("/export", (HttpContext context, string project, string? family, string? provenance) =>
            DispatchTaskServerAsync(context, new(project, "export", Family: family, Provenance: provenance)));
        group.MapGet("/{caseId:guid}", (HttpContext context, string project, Guid caseId) =>
            DispatchTaskServerAsync(context, new(project, "read", caseId)));
        group.MapPost("", (HttpContext context, string project, JsonElement body) =>
            DispatchTaskServerAsync(context, new(project, "create", Body: body))).RequireTaskServerScope(TaskServerScopes.TasksWrite);
        group.MapPost("/family-issuance", (HttpContext context, string project, OperatorCaseFamilyIssuance issuance) =>
            DispatchTaskServerAsync(context, new(project, "family-issuance", Body: JsonSerializer.SerializeToElement(issuance))))
            .RequireTaskServerScope(TaskServerScopes.Management);
        MapAppend("revisions");
        MapAppend("reviews");
        MapAppend("hold");

        void MapAppend(string operation) =>
            group.MapPost("/{caseId:guid}/" + operation,
                (HttpContext context, string project, Guid caseId, JsonElement body) =>
                    DispatchTaskServerAsync(context, new(project, operation, caseId, body)))
                .RequireTaskServerScope(TaskServerScopes.TasksWrite);
    }

    public static IResult Execute(OperatorCaseStore store, OperatorCaseRequest request, string workspace, string project,
        string actor)
    {
        try
        {
            return request.Operation switch
            {
                "create" => Results.Ok(store.Create(workspace, project, actor, request.Body!.Value)),
                "list" => Results.Ok(store.List(project, request.Family, request.Provenance)),
                "export" => Results.Ok(store.Export(project, request.Family, request.Provenance)),
                "read" => Results.Ok(store.Read(project, request.CaseId!.Value)),
                "family-issuance" => Results.Ok(store.RecordFamilyIssuance(project,
                    request.Body!.Value.Deserialize<OperatorCaseFamilyIssuance>()!)),
                _ => Results.Ok(store.Append(project, request.CaseId!.Value, actor, request.Body!.Value, request.Operation)),
            };
        }
        catch (OperatorCaseException exception)
        {
            return Results.Json(new { error = exception.Code }, statusCode: exception.Status);
        }
    }

    private static async Task<IResult> DispatchTaskServerAsync(HttpContext context, OperatorCaseRequest request)
    {
        context.Response.Headers.CacheControl = "no-store";
        var svc = context.RequestServices;
        var store = svc.GetRequiredService<TaskServerStore>();
        var ct = context.RequestAborted;
        var principal = context.TaskServerPrincipal();
        if (principal is not null && principal.Kind != TaskServerPrincipalKinds.Studio)
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (request.Project is "*" or TaskServerStore.UnscopedProjectToken)
            return Results.BadRequest(new { error = "project-required" });

        try
        {
            var token = StudioEndpoints.StudioSessionToken(context);
            var user = token is null ? null : (await store.GetStudioAuthStatusAsync(token, ct, touch: false)).User;
            if (token is not null && user is null) return Results.Unauthorized();
            var role = user?.Role ?? await StudioRoleGate.ResolveAsync(context, store,
                svc.GetRequiredService<TaskServerBootstrapOptions>(), ct);
            if (request.Operation is "hold" or "family-issuance" && (role is not (null or StudioUserRoles.Owner)
                || user is null && principal is not null && !principal.Scopes.Contains(TaskServerScopes.Management)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (request.IsWrite && role is StudioUserRoles.Viewer or StudioUserRoles.Contributor)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var project = await store.RequireProjectAsync(request.Project, ct);
            if (user is not null && role != StudioUserRoles.Owner
                && !user.ProjectIds.Contains(project.ProjectId, StringComparer.Ordinal))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (request.IsWrite) store.RequireWritable();

            var actor = user is not null ? "human:" + user.UserId
                : role is not null || principal is null ? TaskServerEndpoints.Actor(context)
                : principal.PrincipalId;
            return Execute(store.OperatorCases, request, project.WorkspaceId, project.ProjectId, actor);
        }
        catch (Exception exception) when (exception is KeyNotFoundException or TaskServerConflictException)
        {
            return TaskServerEndpoints.MapError(exception);
        }
    }
}
