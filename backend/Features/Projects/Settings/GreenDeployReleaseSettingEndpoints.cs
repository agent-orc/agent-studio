using AgentStudio.Security;

namespace AgentStudio.Projects;

public sealed record SetGreenDeployReleaseRequest(bool? Enabled);

/// <param name="CanEdit">The reader is the signed-in Owner; the write also needs a fresh second factor.</param>
public sealed record GreenDeployReleaseSettingResponse(bool Enabled, bool CanEdit);

/// <summary>
/// AGT-5469: the project setting "Release finished cards after a green deploy".
/// It widens what happens without a person, so only the Owner changes it, in
/// either direction, with a second factor verified for this one change.
/// </summary>
public static class GreenDeployReleaseSettingEndpoints
{
    private const string Route = "/api/projects/{projectName}/green-deploy-release";

    public static void MapGreenDeployReleaseSettingEndpoints(this WebApplication app)
    {
        app.MapGet(Route, (string projectName, HttpContext context, ProjectSettingsService settings,
                TaskScannerService scanner, AccessSecurityStore security) => Find(scanner, projectName) is { } project
            ? Results.Ok(View(context, project, settings, security))
            : Results.NotFound()).RequirePermission(IamPermissions.ProjectRead);

        app.MapPut(Route, (string projectName, SetGreenDeployReleaseRequest request, HttpContext context,
            ProjectSettingsService settings, TaskScannerService scanner, AccessSecurityStore security,
            ControlPlaneAuditLog audit) => AccessSecurityEndpoints.Execute(() =>
        {
            if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not null)
                throw new SecurityOperationException(403, "owner-required", "Only the Owner changes this setting, signed in as a person.");
            var owner = AccessSecurityEndpoints.RequireHuman(context, security);
            if (request.Enabled is not { } enabled)
                return Results.BadRequest(new { error = "enabled-required", message = "An enabled value is required." });
            if (Find(scanner, projectName) is not { } project) return Results.NotFound();
            security.ConsumeOwnerStepUp(owner, StepUpActions.GreenDeployReleaseSet,
                "Verify a second factor before changing the release after a green deploy.");
            var entry = new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator, TimelineActors.Human(owner.User.Id),
                "project.green-deploy-release.set", "requested", project,
                Details: new { before = settings.Get(project).ReleaseAfterGreenDeploy, after = enabled });
            audit.Append(entry);
            settings.SetReleaseAfterGreenDeploy(project, enabled);
            audit.Append(entry with { Outcome = "applied" });
            return Results.Ok(View(context, project, settings, security));
        })).RequirePermission(IamPermissions.WorkspaceAdminister);
    }

    private static string? Find(TaskScannerService scanner, string projectName)
        => scanner.GetWatchPaths().FirstOrDefault(path =>
            string.Equals(path.Name, projectName, StringComparison.OrdinalIgnoreCase))?.Name;

    private static GreenDeployReleaseSettingResponse View(HttpContext context, string project,
        ProjectSettingsService settings, AccessSecurityStore security)
        => new(settings.Get(project).ReleaseAfterGreenDeploy,
            context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is null
                && AccessSecurityEndpoints.FindHuman(context, security) is { } human && security.IsActiveOwner(human.User.Id));
}
