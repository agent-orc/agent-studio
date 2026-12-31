using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Host;
using AgentStudio.Git;
using AgentStudio.Runner;
using AgentStudio.Security;

namespace AgentStudio.Projects;

public sealed record SettingsPatchRequest(JsonElement Changes, long? Version = null, string? ProjectName = null);
public sealed record RevertSettingsRequest(long Version);

internal static class SettingStandardsEndpoints
{
    internal static void MapSettingStandards(this WebApplication app)
    {
        app.MapGet("/api/settings/standards", (ProjectSettingsService settings) => Results.Ok(settings.Standards()))
            .RequirePermission(IamPermissions.WorkspaceRead);
        app.MapGet("/api/projects/{projectName}/settings/effective", (string projectName,
            ProjectSettingsService settings, TaskScannerService scanner) =>
            Find(scanner, projectName) is { } name ? Results.Ok(settings.Effective(name)) : Results.NotFound())
            .RequirePermission(IamPermissions.ProjectRead);
        app.MapGet("/api/settings/changes", (ProjectSettingsService settings) => Results.Ok(settings.Changes()))
            .RequirePermission(IamPermissions.WorkspaceRead);
        app.MapPost("/api/settings/preview", (SettingsPatchRequest request, HttpContext context,
            ProjectSettingsService settings, TaskScannerService scanner) =>
            Patch(request, request.ProjectName, true, context, settings, scanner)).RequirePermission(IamPermissions.WorkspaceRead);
        app.MapPut("/api/settings/standards", (SettingsPatchRequest request, HttpContext context,
            ProjectSettingsService settings, TaskScannerService scanner) =>
            Patch(request, null, false, context, settings, scanner)).RequirePermission(IamPermissions.ProjectSettingsWrite);
        app.MapPut("/api/projects/{projectName}/settings/own", (string projectName, SettingsPatchRequest request,
            HttpContext context, ProjectSettingsService settings, TaskScannerService scanner) =>
            Patch(request, projectName, false, context, settings, scanner)).RequirePermission(IamPermissions.ProjectSettingsWrite);
        app.MapPost("/api/settings/changes/{id:guid}/revert", (Guid id, RevertSettingsRequest request,
            HttpContext context, ProjectSettingsService settings, TaskScannerService scanner) =>
            settings.Undo(id) is { } mutation
                ? Handle(mutation, request.Version, context, settings, scanner)
                : Task.FromResult(Results.NotFound())).RequirePermission(IamPermissions.ProjectSettingsWrite);
    }

    private static string? Find(TaskScannerService scanner, string project) => scanner.GetWatchPaths().FirstOrDefault(
        path => string.Equals(path.Name, project, StringComparison.OrdinalIgnoreCase))?.Name;

    private static async Task<IResult> Patch(SettingsPatchRequest request, string? project, bool preview, HttpContext context,
        ProjectSettingsService settings, TaskScannerService scanner)
    {
        if (request.Changes.ValueKind != JsonValueKind.Object || !preview && (request.Version is null || request.ProjectName is not null))
            return Results.BadRequest(new { error = "Supply changes and use the read version for writes." });
        var patch = new Dictionary<string, JsonElement>();
        foreach (var item in request.Changes.EnumerateObject())
            if (!patch.TryAdd(item.Name, item.Value)) return Results.BadRequest(new { error = "Duplicate setting." });
        return await Handle(new(project, patch), preview ? null : request.Version, context, settings, scanner);
    }

    private static async Task<IResult> Handle(SettingsMutation mutation, long? version, HttpContext context,
        ProjectSettingsService settings, TaskScannerService scanner)
    {
        if (mutation.Project is { } requested)
        {
            if (Find(scanner, requested) is not { } name) return Results.NotFound();
            mutation = mutation with { Project = name };
        }
        var services = context.RequestServices;
        var configuration = services.GetRequiredService<IConfiguration>();
        var security = services.GetRequiredService<AccessSecurityStore>();
        var projects = scanner.GetWatchPaths().Select(path => path.Name).ToArray();
        var targets = mutation.Project is null ? projects : [mutation.Project];
        var definitions = mutation.Changes.Keys.Select(id => SettingCatalogue.ById.GetValueOrDefault(id)).ToArray();
        if (definitions.Any(d => d is null)) return Results.BadRequest(new { error = "Unknown setting." });
        var owner = PersonCaller.Is(context, configuration) && (SecurityProfiles.IsLocal(configuration)
            || AccessSecurityEndpoints.FindHuman(context, security) is { } human && security.IsActiveOwner(human.User.Id));
        if (version is not null)
        {
            if (context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access
                && targets.Any(name => !access.HoldsInProject(IamPermissions.ProjectSettingsWrite, name)))
                return Results.StatusCode(403);
            if (definitions.Any(d => d!.OwnerOnly) && !owner) return Results.StatusCode(403);
            if (definitions.Any(d => d!.Access is SettingAccess.Deploy or SettingAccess.Approval)
                && targets.Any(name => DeployEndpoints.Actor(context, name) is not { IsApprover: true, ApprovalRole: "Owner" }))
                return Results.StatusCode(403);
            if (definitions.Any(d => d!.Access == SettingAccess.Release)
                && context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not null) return Results.StatusCode(403);
            if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal { Operator: not null }
                && mutation.Changes.ContainsKey("testing")) return Results.StatusCode(403);
        }

        void Validate(SettingDefinition setting, JsonElement value)
        {
            if (setting.Property == nameof(ProjectSettings.ExecutionLocation))
            {
                var location = value.GetString();
                if (location != (ExecutionRunnerAssignment.NormalizeAndValidate(location, services.GetRequiredService<ClientIdentityStore>())
                    ?? ExecutionLocations.Local)) throw new ArgumentException("Use a canonical execution location.");
            }
            if (setting.Property == nameof(ProjectSettings.BatchGate) && value.Deserialize<BatchGateFormationOptions>(SettingCatalogue.Web)!.Enabled)
            {
                try { _ = RemoteGateOptions.Read(configuration); }
                catch (InvalidOperationException ex) { throw new ArgumentException(ex.Message, ex); }
            }
        }

        var source = mutation.Changes.ContainsKey("quickScope")
            ? services.GetService<InstanceDeployService>()?.SourceProject : null;

        void CheckDeployment(string name, DeploySettingsResponse old, DeploySettingsResponse next)
        {
            if (old.QuickScope != next.QuickScope && next.QuickScope == QuickScopes.InterfaceAndServer
                && !string.Equals(source, name, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Only the Studio installation can switch its own server.");
        }

        void Confirm(SettingPlan preview)
        {
            if (!owner && preview.Changes.Any(edit => edit.OwnerOnly))
                throw new SecurityOperationException(403, "owner-required", "Only the Owner can turn off remote execution.");
            if (!definitions.Any(d => d!.SecondFactor)) return;
            var person = AccessSecurityEndpoints.RequireHuman(context, security);
            security.ConsumeOwnerStepUp(person, StepUpActions.GreenDeployReleaseSet,
                "Verify a second factor before changing the release after a green deploy.");
        }

        var pilot = version is not null && mutation.Changes.ContainsKey("testing")
            ? services.GetRequiredService<BatchGatePilotService>() : null;
        return pilot is null ? Apply() : await pilot.WithStrategyLockAsync(Apply, context.RequestAborted);

        IResult Apply() => AccessSecurityEndpoints.Execute(() =>
        {
            SettingPlan? plan;
            try
            {
                plan = settings.Process(mutation, version, OperatorEndpoints.Actor(context), projects, Validate, CheckDeployment, Confirm);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (ProjectPersistenceException)
            {
                return Results.Problem("Could not save settings.");
            }
            // Only a published plan can drive runtime effects. A callback failure must not
            // turn an already committed request into an invalid patch.
            if (plan is null) return Results.Conflict(new { error = "Settings changed. Read the current version." });
            if (version is not null)
                ApplyEffects(plan, services, pilot, settings);
            return Results.Ok(plan);
        });
    }

    private static void ApplyEffects(SettingPlan plan, IServiceProvider services, BatchGatePilotService? pilot,
        ProjectSettingsService settings)
    {
        var replans = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in plan.Changes)
        {
            foreach (var impact in change.Projects)
            {
                var name = impact.Project;
                switch (SettingCatalogue.ById[change.Id].Property)
                {
                    case nameof(ProjectSettings.Testing):
                        pilot!.ApplyStrategyChange(name, impact.OldValue.GetString()!, impact.NewValue.GetString()!);
                        replans.Add(name);
                        break;
                    case nameof(ProjectSettings.BatchGate):
                        replans.Add(name);
                        break;
                    case nameof(ProjectSettings.PickupMode):
                        services.GetRequiredService<TaskRunnerService>().RequestModeChange(name,
                            PickupModes.ToRunnerMode(impact.NewValue.GetString()), "settings");
                        break;
                    case nameof(ProjectSettings.CauseBreakerEnabled) when !impact.NewValue.GetBoolean():
                        services.GetRequiredService<CauseBreakerService>().CloseForDisabledProject(name);
                        break;
                    case nameof(DeploySettingsResponse.HoldAutomatic) when impact.NewValue.GetBoolean():
                        services.GetRequiredService<DeployService>().StopHeldBetaRelease(name);
                        break;
                }
            }
        }
        foreach (var project in replans)
            ProjectSettingsEndpoints.ReplanQueuedReviewAttempts(project, settings, services.GetRequiredService<ProjectRegistry>(),
                services.GetRequiredService<GitService>(), services.GetRequiredService<RemoteReviewPlanBuilder>(),
                services.GetRequiredService<ReviewAttemptTaskLifecycleService>());
    }
}
