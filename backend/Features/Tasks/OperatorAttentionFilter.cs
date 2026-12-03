using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

/// <summary>Card write precondition for API-token actors.</summary>
public sealed class OperatorAttentionFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation,
        EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        var request = context.Request;
        var addressed = context.GetEndpoint()?.Metadata.GetMetadata<TaskProjectAddress>();
        ResolvedTaskProject? project = null;
        if (addressed is not null)
        {
            var projectValues = request.Query["project"];
            var pathValues = request.Query["watchPath"];
            if (projectValues.Count > 1 || pathValues.Count > 1)
                return ProjectSelectorConflict();

            if (projectValues.Count > 0 || pathValues.Count > 0)
            {
                var projects = context.RequestServices.GetRequiredService<ProjectRegistry>();
                var selection = ResolveTaskProject(projects,
                    context.RequestServices.GetRequiredService<TaskScannerService>(),
                    projectValues.FirstOrDefault(), pathValues.FirstOrDefault());
                if (selection.Error is { } error) return error;
                project = selection.Project!;
                var permission = (context.Items[AccessSecurityMiddleware.RequestAccessItem] as RequestAccess)?.Permission
                    ?? addressed.Permission;
                if (!ProjectAccessAuthorization.AllowsTasks(context, [project.Id], permission, projects))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                context.Items[typeof(ResolvedTaskProject)] = project;
            }
        }

        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)
            || HttpMethods.IsOptions(request.Method)
            || request.Path.Value?.EndsWith("/attention", StringComparison.OrdinalIgnoreCase) == true
            || !context.Request.RouteValues.TryGetValue("jobId", out var rawId)
            || rawId is not string jobId)
            return await next(invocation);

        var scanner = context.RequestServices.GetRequiredService<TaskScannerService>();
        var watchPath = project?.WatchPath;
        if (addressed is null)
        {
            watchPath = request.Query["watchPath"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(watchPath)
                && request.Query["project"].FirstOrDefault() is { Length: > 0 } legacyProject)
                watchPath = context.RequestServices.GetRequiredService<ProjectRegistry>()
                    .FindByIdOrDisplayName(legacyProject)?.StorageLocation;
        }
        var card = scanner.FindJob(jobId, watchPath);
        if (card is null) return await next(invocation);
        var store = context.RequestServices.GetRequiredService<OperatorCoordinationStore>();
        var service = context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] as ServiceAccountPrincipal;
        // SM-1 operator sessions still pass through the operation catalogue,
        // standing-grant and Owner-approval policy in access middleware. The
        // OP-7 card precondition is for API tokens, whose project writes use
        // the attention lease and card revision contract.
        var operatorWrite = service is { Origin: ServiceAccountOrigins.ApiToken };
        if (operatorWrite)
        {
            if (store.Current(card.TaskKey)?.Holder != service!.ActorId)
                return Results.Conflict(new { error = "attention-lease-required" });
            if (request.Headers.IfMatch.Count == 0)
                return Results.Json(new { error = "card-revision-required" },
                    statusCode: StatusCodes.Status428PreconditionRequired);
            if (!string.Equals(request.Headers.IfMatch.ToString(),
                    OperatorCoordinationStore.Revision(card.FolderPath), StringComparison.Ordinal))
                return Results.Json(new { error = "stale-card-revision" },
                    statusCode: StatusCodes.Status412PreconditionFailed);
        }
        var result = await next(invocation);
        if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
            && human.User.Role == StudioRoles.Owner
            && (result as IStatusCodeHttpResult)?.StatusCode is null or < 400)
            await store.OwnerActionAsync(card.TaskKey, project?.Id ?? card.ProjectName,
                OperatorEndpoints.Actor(context), context.RequestAborted);
        return result;
    }
}
