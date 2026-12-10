using AgentStudio.Docs;
using AgentStudio.Security;

namespace AgentStudio.Goals;

/// <summary>
/// Goal API (AGT-4768). Reads need <c>project.read</c>. Writes need the
/// operator role and <c>project.cards.write</c>, the permission an operator
/// API token holds, and are catalogued as operator operation
/// <see cref="OperatorOperationIds.GoalChange"/>. The governance write (rank,
/// hard limit, threshold confirmation) is the Owner's. Goal files and Dossier
/// descriptors live under docs/, so every successful write drops the warm
/// Wiki cache of the project.
/// </summary>
public static class GoalEndpoints
{
    public static void MapGoalEndpoints(this WebApplication app)
    {
        app.MapGet("/api/projects/{projectName}/goals", (string projectName, GoalService goals) =>
        {
            var list = goals.List(projectName);
            return list == null
                ? Results.NotFound(new { errorCode = "not-found", error = $"Unknown project '{projectName}'" })
                : Results.Ok(list);
        });

        app.MapGet("/api/projects/{projectName}/goals/{key}", (string projectName, string key, GoalService goals) =>
        {
            var goal = goals.Get(projectName, key);
            return goal == null
                ? Results.NotFound(new { errorCode = "not-found", error = $"Goal {key} was not found." })
                : Results.Ok(goal);
        });

        app.MapPost("/api/projects/{projectName}/goals",
            (string projectName, CreateGoalRequest body, GoalService goals, ProjectDocsService docs) =>
                Written(goals.Create(projectName, body), projectName, docs))
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapPut("/api/projects/{projectName}/goals/{key}",
            (string projectName, string key, SetGoalFieldsRequest body, GoalService goals, ProjectDocsService docs) =>
                Written(goals.Set(projectName, key, body), projectName, docs))
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapPost("/api/projects/{projectName}/goals/{key}/move",
            (string projectName, string key, MoveGoalRequest body, GoalService goals, ProjectDocsService docs) =>
                Written(goals.Move(projectName, key, body), projectName, docs))
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapPost("/api/projects/{projectName}/goals/{key}/continue-as-guardrail",
            (string projectName, string key, ContinueAsGuardrailRequest body, GoalService goals, ProjectDocsService docs) =>
                Written(goals.ContinueAsGuardrail(projectName, key, body), projectName, docs))
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);

        // Rank, hard limits and threshold confirmation: no persona weighs a
        // hard limit against other goals, so only the Owner changes them.
        app.MapPut("/api/projects/{projectName}/goals/{key}/governance",
            (string projectName, string key, SetGoalGovernanceRequest body, GoalService goals, ProjectDocsService docs) =>
                Written(goals.SetGovernance(projectName, key, body), projectName, docs))
            .RequireStudioRole(StudioRoles.Owner);

        // The Dossier side of the link: replace-all of workbench.json goals[].
        app.MapPut("/api/projects/{projectName}/workbenches/{id}/goals",
            (string projectName, string id, SetWorkbenchGoalsRequest body, WorkbenchGoalService links, ProjectDocsService docs) =>
            {
                var result = links.Set(projectName, id, body);
                if (result.Success) docs.InvalidateWikiContent(projectName);
                return result.Success ? Results.Ok(result)
                    : result.ErrorCode == "not-found" ? Results.NotFound(result)
                    : result.ErrorCode is "stale-revision" or "write-failed" ? Results.Conflict(result)
                    : Results.BadRequest(result);
            })
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);
    }

    private static IResult Written(GoalWriteResult result, string projectName, ProjectDocsService docs)
    {
        if (result.Success)
        {
            docs.InvalidateWikiContent(projectName);
            return Results.Ok(result);
        }
        return result.ErrorCode switch
        {
            "not-found" => Results.NotFound(result),
            "validation" => Results.BadRequest(result),
            _ => Results.Conflict(result),
        };
    }
}
