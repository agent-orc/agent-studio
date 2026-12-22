using AgentStudio.Registry;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5076: read-only Skill library routes of a workspace. The list answers every skill
/// package the installation delivers; the detail adds the cards whose runs recorded the
/// skill and the review findings that name it (AGT-5267). The export answers the skill version and its required skills as a zip (AGT-5268). A skill id has the form <c>namespace/name</c>, so the detail route takes both parts.
/// </summary>
internal static class SkillLibraryEndpoints
{
    internal static void MapSkillLibraryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/workspaces/{workspaceId}/skills").RequirePermission(IamPermissions.WorkspaceRead);
        group.MapGet("", (string workspaceId, WorkspaceRegistry workspaces, SkillLibraryService library) =>
            AccessSecurityEndpoints.Execute(() => workspaces.Find(workspaceId) is null
                ? UnknownWorkspace()
                : Results.Ok(library.List())));
        group.MapGet("/{skillNamespace}/{skillName}/deliveries", (string workspaceId, string skillNamespace,
            string skillName, string? projectId, string? version, string? mode, DateTimeOffset? from,
            DateTimeOffset? to, int? page, int? pageSize, HttpContext context, WorkspaceRegistry workspaces,
            ProjectRegistry projects, StudioDecisionStore decisions) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                if (workspaces.Find(workspaceId) is not { } workspace) return UnknownWorkspace();
                if (page is < 1 || pageSize is < 1 or > 200 || from > to)
                    return Results.BadRequest(new { error = "invalid-delivery-filter", message = "Invalid page, page size or date range." });
                var visible = projects.List().Where(project => project.WorkspaceId == workspace.Id
                    && (projectId is null || project.Id == projectId)
                    && StudioDecisionEndpoints.CanReadProject(context, project.Id, projects))
                    .Select(project => project.Id).ToArray();
                return Results.Ok(decisions.SkillDeliveries(skillNamespace + "/" + skillName, visible,
                    version, mode, from, to, page ?? 1, pageSize ?? 50));
            }));
        group.MapGet("/{skillNamespace}/{skillName}/outcomes", (string workspaceId, string skillNamespace,
            string skillName, string? projectId, DateTimeOffset? from, DateTimeOffset? to, HttpContext context,
            WorkspaceRegistry workspaces, ProjectRegistry projects, StudioDecisionStore decisions,
            AgentStudio.Tasks.TaskScannerService scanner, AgentStudio.Review.ReviewProjectionService reviews,
            AgentStudio.Tasks.TimelineLog timeline) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                if (workspaces.Find(workspaceId) is not { } workspace) return UnknownWorkspace();
                if (from > to)
                    return Results.BadRequest(new { error = "invalid-outcome-filter", message = "Invalid date range." });
                var visible = projects.List().Where(project => project.WorkspaceId == workspace.Id
                    && (projectId is null || project.Id == projectId)
                    && StudioDecisionEndpoints.CanReadProject(context, project.Id, projects)).ToArray();
                return Results.Ok(SkillOutcomes.Read(decisions, scanner, reviews, timeline,
                    skillNamespace + "/" + skillName, visible, from, to));
            }));
        // AGT-5267: preview only. The client creates the revision card through POST /api/tasks
        // after confirmation, so card creation keeps its own project write permission.
        group.MapGet("/{skillNamespace}/{skillName}/revision-proposal", (string workspaceId, string skillNamespace,
            string skillName, string? version, HttpContext context, WorkspaceRegistry workspaces,
            ProjectRegistry projects, SkillLibraryService library) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                if (workspaces.Find(workspaceId) is not { } workspace) return UnknownWorkspace();
                var proposal = library.Proposal(workspace.Id, skillNamespace + "/" + skillName, version,
                    project => ProjectAccessAuthorization.ShowsProject(context, project, projects));
                if (proposal is null)
                    return Results.NotFound(new { error = "unknown-skill", message = "This installation delivers no valid skill with that id." });
                return proposal.Findings == 0
                    ? Results.NotFound(new { error = "no-skill-findings", message = "No visible review finding names this skill version." })
                    : Results.Ok(proposal);
            }));
        // AGT-5268: the package version and its requires closure as a deterministic zip.
        group.MapGet("/{skillNamespace}/{skillName}/export", (string workspaceId, string skillNamespace,
            string skillName, string? version, WorkspaceRegistry workspaces, SkillLibraryService library) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                if (workspaces.Find(workspaceId) is null) return UnknownWorkspace();
                var requested = string.IsNullOrWhiteSpace(version) ? null : version;
                if (requested is not null && !RoleSkillValidator.IsVersion(requested))
                    return Results.BadRequest(new { error = "invalid-skill-version", message = "The version must be a semantic version, such as 1.0.0." });
                if (library.Export(skillNamespace + "/" + skillName, requested) is not { } export)
                    return Results.NotFound(new { error = "unknown-skill", message = "This installation delivers no valid skill with that id and version." });
                return Results.File(export.Archive, SkillExport.ContentType,
                    $"{skillNamespace}-{skillName}-{export.Manifest.Version}.zip");
            }));
        group.MapGet("/{skillNamespace}/{skillName}", (string workspaceId, string skillNamespace, string skillName,
            HttpContext context, WorkspaceRegistry workspaces, ProjectRegistry projects, SkillLibraryService library) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                if (workspaces.Find(workspaceId) is not { } workspace) return UnknownWorkspace();
                var detail = library.Detail(workspace.Id, skillNamespace + "/" + skillName,
                    project => ProjectAccessAuthorization.ShowsProject(context, project, projects));
                return detail is null
                    ? Results.NotFound(new { error = "unknown-skill", message = "This installation delivers no skill with that id." })
                    : Results.Ok(detail);
            }));
    }

    private static IResult UnknownWorkspace() =>
        Results.NotFound(new { error = "unknown-workspace", message = "The workspace does not exist." });
}
