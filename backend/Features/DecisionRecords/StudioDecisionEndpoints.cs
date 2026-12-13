using AgentStudio.Magazine;
using AgentStudio.Registry;
using AgentStudio.TeamMembers;
using AgentStudio.Security;
using System.Text.Json;

namespace AgentStudio.DecisionRecords;

internal static class StudioDecisionEndpoints
{
    private const string Prefix = "/api/decision-records";

    internal static bool Owns(string path) => path.Equals(Prefix, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Prefix + "/", StringComparison.OrdinalIgnoreCase);

    internal static void MapStudioDecisionEndpoints(this IEndpointRouteBuilder app)
    {
        var records = app.MapGroup(Prefix);
        records.MapGet("/team-changes", (HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, AccessSecurityStore security) =>
        {
            var owner = StudioDecisionContext.Owner(context, security) is not null;
            return Results.Ok(TeamEntries(context, store, projects, owner));
        }).RequirePermission(IamPermissions.ProjectRead);

        // AGT-4976: the decision log filter "Changes": change and team-change records, newest first.
        records.MapGet("/changes", (string? kind, int? days, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects) =>
        {
            var through = DateTime.UtcNow.AddMinutes(1);
            return Results.Ok(store.Changes(through.AddDays(-Math.Clamp(days ?? 90, 1, 3650)), through)
                .Where(entry => (kind is null || entry.Change?.ObjectKind == kind)
                    && CanReadProject(context, entry.ProjectId, projects))
                .Take(500));
        }).RequirePermission(IamPermissions.ProjectRead);

        records.MapPost("/{id}/seen", (string id, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, AccessSecurityStore security) =>
        {
            if (StudioDecisionContext.Owner(context, security) is null) return Results.StatusCode(403);
            if (store.Read(id) is not { } record || !CanRead(context, record, projects) || !IsTopChange(record))
                return Results.NotFound();
            store.SeeTeamChange(record.Id);
            return Results.NoContent();
        }).RequirePermission(IamPermissions.WorkspaceAdminister);

        records.MapPost("/{id}/approve-team-hire", (string id, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, AccessSecurityStore security, TeamHiring hiring) => AccessSecurityEndpoints.Execute(() =>
        {
            if (StudioDecisionContext.Owner(context, security) is not { } owner) return Results.StatusCode(403);
            if (store.Read(id) is not { } record || !CanRead(context, record, projects) || record.Timeline[0].TeamHireApproval is null)
                return Results.NotFound();
            return Results.Ok(hiring.Approve(record, owner));
        })).RequirePermission(IamPermissions.WorkspaceAdminister);

        records.MapGet("/citations", (string kind, string key, string? project, HttpContext context,
            StudioDecisionStore store, ProjectRegistry projects) =>
        {
            if (kind is not ("document" or "rule" or "note") || string.IsNullOrWhiteSpace(key)
                || (kind != "note" && string.IsNullOrWhiteSpace(project))
                || (project is not null && string.IsNullOrWhiteSpace(project)))
                return Results.BadRequest(new { error = "invalid-decision-source" });
            if (project is not null && !CanReadProject(context, store.ProjectKey(project), projects))
                return Results.NotFound();
            return Results.Ok(store.ListCiting(kind, key, project)
                .Where(record => CanRead(context, record, projects))
                .Select(record => new { record.Id, record.Question }));
        }).RequirePermission(IamPermissions.ProjectRead);

        records.MapGet("/{id}/cost", async (string id, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, StudioDecisionCostService costs, CancellationToken ct) =>
        {
            if (store.Read(id) is not { } record || !CanRead(context, record, projects))
                return Results.NotFound();
            var cost = await costs.ReadAsync(record, project => CanReadProject(context, project, projects), ct);
            return cost is null ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.Ok(cost);
        }).RequirePermission(IamPermissions.ProjectRead);

        // AGT-4978: figures before and after a watched change, its windows, what overlapped and the outcome.
        // GET returns the stored measurement only; POST measures an open window first (it reads team
        // definitions from the data repository, which no GET route may do).
        records.MapGet("/{id}/effect", (string id, HttpContext context, StudioDecisionStore store, ProjectRegistry projects) =>
        {
            if (store.Read(id) is not { } record || !CanRead(context, record, projects) || StudioDecisionStore.Entry(record) is null)
                return Results.NotFound();
            return store.Effect(record.Id) is { } effect ? Results.Ok(effect)
                : Results.NotFound(new { error = "change-effect-not-measured", message = "The effect of this change is not measured yet." });
        }).RequirePermission(IamPermissions.ProjectRead);

        records.MapPost("/{id}/effect", async (string id, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, ChangeEffectService effects, CancellationToken ct) =>
        {
            if (store.Read(id) is not { } record || !CanRead(context, record, projects) || StudioDecisionStore.Entry(record) is null)
                return Results.NotFound();
            try
            {
                return await effects.ReadAsync(record, ct) is { } effect ? Results.Ok(effect)
                    : Results.NotFound(new { error = "change-effect-unavailable", message = "This change has no measurable area." });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or Microsoft.Data.Sqlite.SqliteException)
            {
                // A failed measurement still shows the last stored one.
                return store.Effect(record.Id) is { } stored ? Results.Ok(stored)
                    : Results.Problem("The effect could not be measured.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).RequirePermission(IamPermissions.ProjectRead);

        records.MapGet("/{id}/context", (string id, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, WorkspaceRegistry workspaces, MagazineStore magazine, AccessSecurityStore security) =>
            store.Read(id) is { } record && CanRead(context, record, projects)
                ? Results.Ok(StudioDecisionContext.Read(record, context, security, projects, workspaces, magazine))
                : Results.NotFound()).RequirePermission(IamPermissions.ProjectRead);

        records.MapPost("/{id}/override", (string id, DecisionOverrideRequest request, HttpContext context,
            StudioDecisionStore store, ProjectRegistry projects, AccessSecurityStore security, TimeProvider clock,
            TeamMemberActivationStore activations, TeamDefinitionEditor editor, TeamChangeLog changes) =>
            AccessSecurityEndpoints.Execute(() => Override(id, request, context, store, projects, security, clock,
                activations, editor, changes)))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        // AGT-4975: each listed version then and today, marked when it changed since.
        records.MapGet("/{id}/versions", (string id, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, StudioVersionReader versions) =>
            store.Read(id) is { } record && CanRead(context, record, projects)
                ? Results.Ok(versions.Compare(record.Versions)
                    .Where(entry => StudioVersionEndpoints.CanRead(context, entry.Kind, entry.Id, projects)))
                : Results.NotFound()).RequirePermission(IamPermissions.ProjectRead);

        records.MapGet("/{id}", (string id, HttpContext context, StudioDecisionStore store, ProjectRegistry projects) =>
            store.Read(id) is { } record && CanRead(context, record, projects)
                ? Results.Ok(record) : Results.NotFound())
            .RequirePermission(IamPermissions.ProjectRead);

        records.MapGet("/", (string place, string key, string? entryId, string? project, HttpContext context, StudioDecisionStore store, ProjectRegistry projects) =>
            place is not ("card" or "team-member" or "document" or "dossier") || string.IsNullOrWhiteSpace(key)
                || entryId is not null && (place != "dossier" || string.IsNullOrWhiteSpace(entryId))
                || project is not null && (place != "dossier" || string.IsNullOrWhiteSpace(project))
                ? Results.BadRequest(new { error = "invalid-decision-place" })
                : Results.Ok(store.List(place, key, entryId, project).Where(record => CanRead(context, record, projects))))
            .RequirePermission(IamPermissions.ProjectRead);
    }

    private static IResult Override(string id, DecisionOverrideRequest request, HttpContext context,
        StudioDecisionStore store, ProjectRegistry projects, AccessSecurityStore security, TimeProvider clock,
        TeamMemberActivationStore activations, TeamDefinitionEditor editor, TeamChangeLog changes)
    {
        if (StudioDecisionContext.Owner(context, security) is not { } owner)
            return Results.Json(new { error = "owner-required", message = "Only the Owner can override a decision." }, statusCode: 403);
        if (store.Read(id) is not { } record || !CanRead(context, record, projects))
            return Results.NotFound();

        var choice = request.Choice?.Trim();
        var reason = request.Reason?.Trim().ReplaceLineEndings("\n");
        if (request.ExpectedSteps < 1 || string.IsNullOrEmpty(choice) || choice.Length > 300 || choice.Any(char.IsControl)
            || string.IsNullOrEmpty(reason) || reason.Length > 1600 || reason.Contains('\0')
            || reason.Split('\n').Any(line => line.StartsWith("## N-", StringComparison.Ordinal))
            || record.Options.Count > 0 && !record.Options.Any(option => option.Id == choice))
            return Results.BadRequest(new { error = "invalid-decision-override",
                message = "Choose a valid outcome and write a reason of up to 1,600 characters." });

        if (record.Timeline.Count == request.ExpectedSteps
            && (record.Status == StudioDecisionStatuses.Open || record.Choice == choice))
            return Results.Conflict(new { error = "decision-override-unavailable", message = "A settled decision needs a different outcome." });

        var workspace = record.Project is { } project ? projects.FindById(project)?.WorkspaceId : null;
        var recipients = record.Deciders.Where(decider => decider.Kind == "team-member" && !decider.Shadow)
            .Select(decider => StudioDecisionContext.MemberKey(decider.Identity))
            .Select(member => workspace is not null && !member.StartsWith("prs_", StringComparison.Ordinal)
                ? activations.FindByRecordKey(workspace, member)?.InstanceId ?? member : member)
            .Distinct(StringComparer.Ordinal).ToArray();
        var now = clock.GetUtcNow().UtcDateTime;
        var step = new StudioDecisionStep("owner-override", now, StudioDecisionStatuses.Overridden, choice, reason,
            [new("owner", "human:" + owner.User.Id, choice, now)],
            OverrideReference: $"override:{request.ExpectedSteps}");
        if (record.Timeline[0].TeamChange is not { } teamChange)
            return Response(store.Override(record, request.ExpectedSteps, step, recipients));
        if (choice != "undo")
            return Results.BadRequest(new { error = "invalid-team-change-override", message = "Choose undo to reverse a team change." });

        lock (changes.Gate)
            return Response(store.Override(record, request.ExpectedSteps, step, recipients, () =>
            {
                var scope = new TeamScope(teamChange.WorkspaceId, teamChange.ProjectId);
                if (teamChange.Action == "edit")
                    editor.Restore(scope, teamChange, TeamActor.Owner(owner));
                else
                {
                    var before = teamChange.Action == "retire"
                        ? teamChange.Before?.Deserialize<TeamRetirementSnapshot>(TeamDefinition.Json) : null;
                    activations.UndoTeamChange(scope.WorkspaceId, teamChange.MemberId!, teamChange.MemberHistoryCount!.Value,
                        before, owner.User.Id, record.Id);
                }
            }));

        IResult Response(bool saved) => saved
            ? Results.Ok(store.Read(record.Id))
            : Results.Conflict(new { error = "decision-changed", message = "The decision changed. Reload it before overriding." });
    }

    internal static IReadOnlyList<TeamDecisionEntry> TeamEntries(HttpContext context, StudioDecisionStore store,
        ProjectRegistry projects, bool owner)
    {
        var seen = owner ? store.SeenTeamChanges() : [];
        return store.TeamDecisions(approvals: owner)
            .Where(record => CanRead(context, record, projects)
                && (record.Timeline[0].TeamChange is not null || record.Status == StudioDecisionStatuses.Open))
            .Select(record =>
            {
                var first = record.Timeline[0];
                return new TeamDecisionEntry(record.Id, record.Question, first.Kind, first.AtUtc,
                    owner && (first.TeamHireApproval is not null || IsTopChange(record) && !seen.Contains(record.Id)),
                    first.TeamChange?.WeeklyCostChangeUsd ?? first.TeamHireApproval?.EstimatedWeeklyUsd ?? 0,
                    first.TeamHireApproval);
            })
            .OrderByDescending(entry => entry.Pinned).ThenByDescending(entry => entry.AtUtc).ToArray();
    }

    internal static bool IsTopChange(StudioDecisionRecord record) =>
        record.Timeline[0] is { TeamChange: not null } step && step.Deciders.Any(decider => decider.Kind == "team-member");

    internal static string? ResolveTrigger(HttpContext context, string? id)
    {
        if (id is null) return null;
        var store = context.RequestServices.GetRequiredService<StudioDecisionStore>();
        var projects = context.RequestServices.GetRequiredService<ProjectRegistry>();
        return store.Read(id) is { } record && CanRead(context, record, projects) ? record.Id : null;
    }

    private static bool CanRead(HttpContext context, StudioDecisionRecord record, ProjectRegistry projects)
        => CanReadProject(context, record.Project, projects);

    internal static bool CanReadProject(HttpContext context, string? project, ProjectRegistry projects)
    {
        if (context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access)
            return project is not null
                ? access.AllowsProject(IamPermissions.ProjectRead, project)
                : access.Allows(IamPermissions.WorkspaceRead, PermissionTarget.WorkspaceWide);

        return ProjectAccessAuthorization.ShowsProject(context, project, projects);
    }
}
