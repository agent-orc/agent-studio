using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

internal static class TeamDefinitionEditorEndpoints
{
    internal static void MapTeamDefinitionEditorEndpoints(this IEndpointRouteBuilder app)
    {
        Map(app.MapGroup("/api/projects/{projectName}/team"), (context, services) =>
        {
            var name = (string)context.Request.RouteValues["projectName"]!;
            var projects = services.GetRequiredService<ProjectRegistry>();
            var project = projects.FindByIdOrDisplayName(name) ?? projects.FindByShortCode(name);
            return project is null ? null : new(project.WorkspaceId, project.Id);
        });
        Map(app.MapGroup("/api/workspaces/{workspaceId}/team"), (context, services) =>
        {
            var id = (string)context.Request.RouteValues["workspaceId"]!;
            var workspace = services.GetRequiredService<WorkspaceRegistry>().Find(id);
            return workspace is null ? null : new(workspace.Id);
        });
    }

    private static void Map(RouteGroupBuilder group, Func<HttpContext, IServiceProvider, TeamScope?> scope)
    {
        group.RequirePermission(IamPermissions.WorkspaceAdminister);
        group.MapPost("/load", (HttpContext context, TeamDefinitionEditor editor) =>
            Execute(context, scope, (team, owner) => Results.Ok(editor.Load(team, owner.User))));
        group.MapPost("/check", (HttpContext context, JsonElement draft, TeamDefinitionEditor editor) =>
            Execute(context, scope, (team, _) => Results.Ok(editor.Check(team, TeamDefinition.Parse(draft.GetRawText())))));
        group.MapPost("/publish", (HttpContext context, JsonElement request, TeamDefinitionEditor editor) =>
            Execute(context, scope, (team, owner) =>
            {
                var draft = request.Deserialize<TeamEditorDraft>(TeamDefinition.Json)
                    ?? throw new JsonException("A draft is required.");
                var result = editor.Publish(team, draft, owner.User);
                return Publication(result);
            }));
        group.MapPost("/templates/save", (HttpContext context, JsonElement request, TeamTemplateCatalog catalog) =>
            Execute(context, scope, (team, owner) => Results.Ok(catalog.Save(team, Read<TeamTemplateSave>(request), owner.User))));
        group.MapPost("/templates/load", (HttpContext context, JsonElement request, TeamTemplateCatalog catalog) =>
            Execute(context, scope, (team, owner) => Results.Ok(catalog.Preview(team, Read<TeamTemplateRef>(request), owner.User))));
        group.MapPost("/templates/check", (HttpContext context, JsonElement request, TeamTemplateCatalog catalog) =>
            Execute(context, scope, (team, owner) => Results.Ok(catalog.Check(team, Read<TeamTemplateDraft>(request), owner.User))));
        group.MapPost("/templates/publish", (HttpContext context, JsonElement request, TeamTemplateCatalog catalog) =>
            Execute(context, scope, (team, owner) => Publication(catalog.Publish(team, Read<TeamTemplateDraft>(request), owner))));

        var hiring = group.MapGroup("/hiring");
        hiring.MapPost("/brief", (HttpContext context, PeoplePartner partner) =>
            Execute(context, scope, (team, owner) => Results.Ok(partner.Brief(team, owner.User))));
        hiring.MapPost("/shortlist", (HttpContext context, HiringAnswers answers, PeoplePartner partner) =>
            Execute(context, scope, (team, owner) => Results.Ok(partner.Shortlist(team, answers, owner.User))));
        hiring.MapPost("/trial/quote", (HttpContext context, HiringSelection selection, TeamHiring service, HiringTrials trials) =>
            Execute(context, scope, (team, _) =>
            {
                var (list, candidate) = service.Select(team, selection);
                return Results.Ok(trials.Quote(list, candidate));
            }));
        hiring.MapPost("/trial", async (HttpContext context, HiringTrialConfirmation request, TeamHiring service, HiringTrials trials) =>
        {
            Task<HiringTrial>? run = null;
            var refused = Execute(context, scope, (team, _) =>
            {
                var (list, candidate) = service.Select(team, new(request.Id, request.Candidate));
                // RunAsync captures synchronous operation failures in its task. The result is handled below.
                run = trials.RunAsync(team, list, candidate, request.EstimatedUsd);
                return Results.Empty;
            });
            if (run is null) return refused;
            try { return Results.Ok(await run); }
            catch (SecurityOperationException error)
            {
                return AccessSecurityEndpoints.Execute(() => throw error);
            }
        });
        hiring.MapPost("/hire", (HttpContext context, HiringSelection selection, TeamHiring service) =>
            Execute(context, scope, (team, owner) => Results.Ok(service.Hire(team, selection, owner))));
        hiring.MapPost("/review", (HttpContext context, HiringReview review, TeamHiring service) =>
            Execute(context, scope, (team, owner) => Results.Ok(service.Review(team, review, owner))));
    }

    internal sealed record HiringTrialConfirmation(string Id, string Candidate, decimal EstimatedUsd);

    internal static T Read<T>(JsonElement request) where T : class =>
        request.Deserialize<T>(TeamDefinition.Json) ?? throw new JsonException("A request is required.");

    internal static IResult Publication(TeamEditorPublication result) =>
        result.Issues.Any(TeamDefinitionValidator.IsError) ? Results.UnprocessableEntity(result) : Results.Ok(result);

    internal static IResult Execute(HttpContext context, Func<HttpContext, IServiceProvider, TeamScope?> resolve,
        Func<TeamScope, HumanPrincipal, IResult> action) => AccessSecurityEndpoints.Execute(() =>
    {
        var services = context.RequestServices;
        var security = services.GetRequiredService<AccessSecurityStore>();
        var owner = AccessSecurityEndpoints.RequireHuman(context, security);
        security.RequireTeamMemberOwner(owner);
        if (resolve(context, services) is not { } scope) return Results.NotFound(new { error = "team-scope-not-found" });
        try { return action(scope, owner); }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "invalid-team-draft", message = "The team draft has an invalid JSON shape." });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            services.GetRequiredService<ILogger<TeamDefinitionEditor>>().LogWarning(error,
                "The Studio data repository could not serve the team editor for {Workspace} {Project}.", scope.WorkspaceId, scope.ProjectId);
            return Results.Problem("The Studio data repository could not complete the request. Try again after checking its state.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    });
}
