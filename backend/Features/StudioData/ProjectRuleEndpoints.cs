using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.StudioData;

/// <summary>
/// A project's own rules for agents in the data repository (AGT-4983). The shipped defaults
/// stay in the product and apply when a project has no rule file of its own.
/// </summary>
public static class ProjectRuleEndpoints
{
    public static void MapProjectRuleEndpoints(this WebApplication app)
    {
        app.MapGet("/api/projects/{projectName}/prompt-rules", (string projectName, ProjectRegistry projects,
            StudioProjectData data) => AccessSecurityEndpoints.Execute(() =>
            {
                var project = projects.FindByIdOrDisplayName(projectName)
                    ?? throw new SecurityOperationException(404, "not-found", $"Unknown project '{projectName}'");
                try { return Results.Ok(data.ListRules(project)); }
                catch (IOException ex) { throw new SecurityOperationException(503, "studio-data-unavailable", ex.Message); }
            }));

        app.MapPut("/api/projects/{projectName}/prompt-rules/{id}", (string projectName, string id, SetProjectRuleRequest body,
            HttpContext context, AccessSecurityStore security, ProjectRegistry projects, StudioProjectData data,
            TimeProvider time, StudioDecisionStore? versions) => AccessSecurityEndpoints.Execute(() =>
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                var project = projects.FindByIdOrDisplayName(projectName)
                    ?? throw new SecurityOperationException(404, "not-found", $"Unknown project '{projectName}'");
                return Write(project, id, body, data, owner.User, time.GetUtcNow().UtcDateTime, versions);
            }))
            .RequireStudioRole(StudioRoles.Owner);
    }

    internal static IResult Write(ProjectRecord project, string id, SetProjectRuleRequest body, StudioProjectData data,
        StudioUser owner, DateTime at, StudioDecisionStore? versions, string? reason = null)
    {
        try { return Results.Ok(data.WriteRule(project, id, body, owner, at, versions, reason)); }
        catch (IOException ex) { throw new SecurityOperationException(409, "project-rule-write-failed", ex.Message); }
    }
}
