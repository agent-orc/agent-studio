using AgentStudio.Registry;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5076: Skill library routes of a workspace. The list answers every skill package runs
/// in the workspace can receive, product and workspace packages (AGT-5259); the detail adds the cards whose runs recorded the
/// skill and the review findings that name it (AGT-5267). The export answers the skill version and its required skills as a zip (AGT-5268). A skill id has the form <c>namespace/name</c>, so the detail route takes both parts.
/// Workspace administrators add immutable workspace package versions and retire them (AGT-5259).
/// </summary>
internal static class SkillLibraryEndpoints
{
    internal static void MapSkillLibraryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/workspaces/{workspaceId}/skills").RequirePermission(IamPermissions.WorkspaceRead);
        group.MapGet("", (string workspaceId, WorkspaceRegistry workspaces, SkillLibraryService library) =>
            AccessSecurityEndpoints.Execute(() => workspaces.Find(workspaceId) is null
                ? UnknownWorkspace()
                : Results.Ok(library.List(workspaceId))));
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

    private static string? DecidingRole(HttpContext context, string workspace, string ownerRole)
    {
        if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal
            { Origin: ServiceAccountOrigins.TeamMember } account)
        {
            if (account.TeamMemberWorkspaceId != workspace || account.OccurrenceId is null
                || account.TeamMemberId is not { } key) return null;
            var member = context.RequestServices.GetRequiredService<TeamMemberActivationStore>()
                .FindByRecordKey(workspace, key);
            return member is { State: TeamMemberStates.Active } && (member.RoleId ?? member.Descriptor.Id) == ownerRole
                ? ownerRole : null;
        }
        // The group requires workspace.administer. Only occurrence-bound team members
        // receive the delegation floor and must pass the sidecar role check above.
        return "workspace-admin";
    }

    internal static void MapWorkspaceSkillEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/workspaces/{workspaceId}/skills").RequirePermission(IamPermissions.WorkspaceAdminister);
        group.MapPut("/{skillNamespace}/{skillName}/versions/{version}/status", (string workspaceId,
            string skillNamespace, string skillName, string version, SetSkillStatusRequest request, HttpContext context,
            WorkspaceRegistry workspaces, WorkspaceSkillStore skills, StudioDecisionStore decisions, TimeProvider clock, AccessSecurityStore security) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                if (workspaces.Find(workspaceId) is not { } workspace) return UnknownWorkspace();
                if (request.Status is not ("candidate" or "released" or "paused")
                    || string.IsNullOrWhiteSpace(request.Reason))
                    return Results.BadRequest(new { error = "invalid-skill-status", message = "Supply a status and a reason." });
                var id = skillNamespace + "/" + skillName;
                if (skills.Version(workspace.Id, id, version) is not { Sidecar: { } sidecar, Bundle: not null } package)
                    return Results.NotFound(new { error = "unknown-skill-version", message = "Unknown skill version." });
                if (DecidingRole(context, workspace.Id, sidecar.OwnerRoleId) is not { } role)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var actor = AccessSecurityMiddleware.ActorId(context, "local-owner");
                if (request.Override)
                {
                    if (request.Status != "released" || StudioDecisionContext.Owner(context, security) is not { } owner)
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    actor = "human:" + owner.User.Id;
                }
                if (!decisions.SetSkillRelease(workspace.Id, package, request.Status, role, actor,
                        request.Reason.Trim(), clock.GetUtcNow().UtcDateTime, request.Override))
                    return Results.Conflict(new { error = "skill-comparison-required",
                        message = "Release requires 20 matched coding pairs with no net loss on correctness or completeness, or an Owner override." });
                return Results.Ok(SkillLibrary.Entry(package with { ReleaseStatus = request.Status }));
            }))
            .WithMetadata(new TeamDelegation("skill.release"));
        group.MapPost("/import", async (string workspaceId, HttpContext context, WorkspaceRegistry workspaces,
            WorkspaceSkillStore store) =>
        {
            var query = context.Request.Query;
            var dryRun = true;
            if (query.TryGetValue("dryRun", out var value) && !bool.TryParse(value, out dryRun))
                return Refuse(new(400, "invalid-dry-run", "Use true or false for dryRun."));
            if (workspaces.Find(workspaceId) is not { } workspace) return UnknownWorkspace();
            var body = await ReadBoundedAsync(context.Request, SkillImport.MaxBytes, context.RequestAborted);
            if (body is null) return Refuse(SkillImport.Limit());
            var request = new SkillImportRequest(body, dryRun,
                query.TryGetValue("trust", out var trust) ? trust.ToString() : null);
            var (response, refusal) = store.Import(workspace.Id, request,
                AccessSecurityMiddleware.ActorId(context, "local-owner"));
            return response is null ? Refuse(refusal!) : Results.Ok(response);
        });
        group.MapPost("", async (string workspaceId, HttpContext context, WorkspaceRegistry workspaces,
            WorkspaceSkillStore store) =>
        {
            if (workspaces.Find(workspaceId) is null) return UnknownWorkspace();
            var body = await ReadBoundedAsync(context.Request, WorkspaceSkillUpload.MaxBytes, context.RequestAborted);
            var (request, invalid) = body is null
                ? (null, new WorkspaceSkillRefusal(400, WorkspaceSkillUpload.TooLarge,
                    $"A skill package holds at most {WorkspaceSkillUpload.MaxBytes / 1024} KB."))
                : WorkspaceSkillUpload.Parse(body);
            if (request is null) return Refuse(invalid!);
            var (stored, refusal) = store.Add(workspaceId, request, AgentStudio.Quota.WorkspaceQuotaEndpoints.Actor(context));
            return stored is null ? Refuse(refusal!)
                : stored.Created ? Results.Created($"/api/workspaces/{workspaceId}/skills/{stored.Skill.Id}", stored)
                : Results.Ok(stored);
        });
        group.MapDelete("/{skillNamespace}/{skillName}/{version}", (string workspaceId, string skillNamespace,
            string skillName, string version, HttpContext context, WorkspaceRegistry workspaces, WorkspaceSkillStore store) =>
        {
            if (workspaces.Find(workspaceId) is null) return UnknownWorkspace();
            return store.Retire(workspaceId, skillNamespace + "/" + skillName, version,
                AgentStudio.Quota.WorkspaceQuotaEndpoints.Actor(context))
                ? Results.NoContent()
                : Results.NotFound(new { error = "unknown-skill", message = "This workspace stores no skill with that id and version." });
        });
    }

    /// <summary>The body bytes, or null when they exceed <paramref name="limit"/>.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpRequest request, int limit, CancellationToken cancellation)
    {
        if (request.ContentLength > limit) return null;
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellation)) > 0)
        {
            if (buffer.Length + read > limit) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static IResult Refuse(WorkspaceSkillRefusal refusal) =>
        Results.Json(new { error = refusal.Error, message = refusal.Message }, statusCode: refusal.Status);

    private static IResult UnknownWorkspace() =>
        Results.NotFound(new { error = "unknown-workspace", message = "The workspace does not exist." });
}
