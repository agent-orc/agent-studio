using AgentStudio.DecisionRecords;
using AgentStudio.Tokens;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.ModelRouting;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Tags;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

internal static class TeamMemberMemoryEndpoints
{
    private static readonly SemaphoreSlim RuleDraftIntake = new(1, 1);
    internal static void Map(RouteGroupBuilder group, Func<HttpContext, string> scope,
        Func<HttpContext, AccessSecurityStore, HumanPrincipal> owner, bool projectNotes)
    {
        if (projectNotes) MapNotes(group, scope, owner);
        group.MapGet("/{instanceId}/profile", (string instanceId, HttpContext context,
            AccessSecurityStore security, TeamMemberActivationStore activations, TeamMemberSchedulingService scheduling,
            TeamMemberNotesService notes, TeamMemberItemStore items, TeamMemberGoalDecisionStore goals,
            StudioDecisionStore decisions, ITokenPricing pricing, TimeProvider time) => Execute(() =>
            {
                owner(context, security);
                var team = scope(context);
                var member = activations.RequireInstance(team, instanceId);
                var id = member.InstanceId!;
                var now = time.GetUtcNow().UtcDateTime;
                var currentNotes = projectNotes && notes.IsAvailable(member)
                    ? notes.ReadForOwner(member).Select(row => row.Note).ToArray() : [];
                var (log, ledger) = scheduling.ProfileRecords(team, member);
                var budget = scheduling.Budget(team, now, null, [member]).TeamMembers.GetValueOrDefault(id);
                return Results.Ok(TeamMemberProfile.Build(member, log, currentNotes, ReadDecisions(team, id, items, goals),
                    decisions.List("team-member", id), ledger, budget, now, pricing));
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapGet("/{instanceId}/decisions", (string instanceId, HttpContext context,
            AccessSecurityStore security, TeamMemberActivationStore activations, TeamMemberItemStore items,
            TeamMemberGoalDecisionStore goals) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                owner(context, security);
                var team = scope(context);
                var id = activations.RequireInstance(team, instanceId).InstanceId!;
                return Results.Ok(ReadDecisions(team, id, items, goals)
                    .OrderByDescending(entry => entry.OwnerDecision?.AtUtc ?? entry.CreatedAtUtc)
                    .ThenByDescending(entry => entry.Id, StringComparer.Ordinal).ToArray());
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapGet("/{instanceId}/decision-lessons", (string instanceId, HttpContext context,
            AccessSecurityStore security, TeamMemberActivationStore activations, StudioDecisionStore decisions,
            ProjectRegistry projects) => AccessSecurityEndpoints.Execute(() =>
            {
                owner(context, security);
                var member = activations.RequireInstance(scope(context), instanceId);
                return Results.Ok(decisions.ReadLessons(member.InstanceId!,
                    project => StudioDecisionEndpoints.CanReadProject(context, project, projects)));
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapGet("/{instanceId}/log", (string instanceId, long? before, int? limit, HttpContext context,
            AccessSecurityStore security, TeamMemberActivationStore activations, TeamMemberSchedulingService scheduling) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                owner(context, security);
                var team = scope(context);
                var member = activations.RequireInstance(team, instanceId);
                if (before is <= 0 || limit is < 1 or > 100)
                    return Results.BadRequest(new { error = "invalid-team-member-log-page" });
                var page = scheduling.ReadLog(team, member.InstanceId!, before, limit ?? 50);
                return Results.Ok(page with { NameHistory = before is null ? member.NameHistory : [] });
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapGet("/{instanceId}/log/verify", (string instanceId, HttpContext context,
            AccessSecurityStore security, TeamMemberActivationStore activations, TeamMemberSchedulingService scheduling) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                owner(context, security);
                var team = scope(context);
                var member = activations.RequireInstance(team, instanceId);
                return Results.Ok(scheduling.VerifyLog(team, member.InstanceId!));
            })).RequirePermission(IamPermissions.WorkspaceAdminister);
    }

    private static TeamMemberDecisionV1[] ReadDecisions(string team, string id, TeamMemberItemStore items,
        TeamMemberGoalDecisionStore goals) =>
        items.List(team).Where(item => item.InstanceId == id && TeamMemberDecisionV1.Includes(item))
            .Select(TeamMemberDecisionV1.FromItem).Concat(goals.Read(id)).ToArray();

    private static void MapNotes(RouteGroupBuilder group, Func<HttpContext, string> scope,
        Func<HttpContext, AccessSecurityStore, HumanPrincipal> owner)
    {
        group.MapGet("/{instanceId}/notes", (string instanceId, HttpContext context,
            AccessSecurityStore security, TeamMemberActivationStore activations, TeamMemberNotesService notes) =>
            Execute(() =>
            {
                owner(context, security);
                return Results.Ok(notes.ReadForOwner(activations.RequireInstance(scope(context), instanceId)));
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapPut("/{instanceId}/notes/{noteId}", (string instanceId, string noteId,
            TeamMemberNoteEdit edit, HttpContext context, AccessSecurityStore security,
            TeamMemberActivationStore activations, TeamMemberNotesService notes, TimeProvider time) =>
            Execute(() =>
            {
                var actor = owner(context, security);
                notes.ChangeByOwner(activations.RequireInstance(scope(context), instanceId), noteId,
                    edit.Revision, edit, actor.User, time.GetUtcNow().UtcDateTime);
                return Results.NoContent();
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapDelete("/{instanceId}/notes/{noteId}", (string instanceId, string noteId, string revision,
            HttpContext context, AccessSecurityStore security, TeamMemberActivationStore activations, TeamMemberNotesService notes,
            TimeProvider time) => Execute(() =>
            {
                var actor = owner(context, security);
                notes.ChangeByOwner(activations.RequireInstance(scope(context), instanceId), noteId,
                    revision, null, actor.User, time.GetUtcNow().UtcDateTime);
                return Results.NoContent();
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapPost("/{instanceId}/notes/{noteId}/propose-rule", async (string instanceId, string noteId,
            TeamMemberNoteRuleProposal proposal, HttpContext context, AccessSecurityStore security,
            TeamMemberActivationStore activations, TeamMemberNotesService notes, ProjectRegistry projects,
            TaskScannerService scanner, CancellationToken ct) =>
        {
            CreateTaskRequest? card = null;
            var validation = Execute(() =>
            {
                owner(context, security);
                var teamMember = activations.RequireInstance(scope(context), instanceId);
                var note = notes.Read(teamMember).FirstOrDefault(row => row.Note.Id == noteId);
                if (note is null)
                    return Results.NotFound(new { error = "team-member-note-not-found", message = "Team member note not found." });
                if (!note.Note.HasRevision(proposal.Revision))
                    return Results.Conflict(new { error = "team-member-note-changed", message = "The note changed. Reload it and try again." });
                var path = notes.DataPath(teamMember);
                var reference = path + "#" + noteId.ToLowerInvariant();
                var quoted = string.Join('\n', note.Note.Text.Split('\n').Select(line => "> " + line));
                card = new()
                {
                    Title = $"Propose a project rule from {teamMember.Handle} {noteId}",
                    Project = teamMember.Place!.Id,
                    TargetState = TaskStates.Backlog,
                    Summary = $"Review team member note {noteId} and record the proposed team rule in the project's rule data.",
                    CreationSource = $"team-member-note-rule:{instanceId}:{noteId}:{note.Revision}",
                    PromptMarkdown = $"""
                        ## Goal

                        Review team member note {noteId} in the Studio data repository at `{reference}`.
                        Record the approved rule using the project's established rule format.
                        Review the wording and scope before making the change.

                        ## Source note

                        {quoted}
                        """,
                };
                return Results.Ok();
            });

            if (card is null) return validation;
            var project = projects.FindById(card.Project!);
            if (project is null || project.Archived)
                return Results.NotFound(new { error = "team-member-note-project-unavailable" });
            if (!ProjectAccessAuthorization.AllowsTasks(context, [project.Id], IamPermissions.ProjectCardsWrite, projects))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            await RuleDraftIntake.WaitAsync(ct);
            try
            {
                bool SameDraft(TaskInfo task) => task.CreationSource == card.CreationSource &&
                    WatchPathComparison.PathsEqual(task.WatchPath, project.StorageLocation);
                var existing = scanner.GetResidentIdentityFacts().FirstOrDefault(SameDraft)
                    ?? scanner.ScanWatchPathRaw(project.StorageLocation).FirstOrDefault(SameDraft);
                if (existing is not null) return Results.Ok(new { existing.Id, taskKey = existing.Key });

                var services = context.RequestServices;
                return await TaskCrudEndpoints.CreateTask(card, context, services.GetRequiredService<TaskMutationService>(),
                    projects, services.GetRequiredService<ComponentRoutingService>(), services.GetRequiredService<AreaRegistryService>(),
                    services.GetRequiredService<ModelRoutingPolicyRegistry>(), services.GetRequiredService<IModelRoutingModeProvider>(),
                    services.GetRequiredService<CliRouter>(), services.GetRequiredService<QuotaAdmissionService>(),
                    services.GetRequiredService<AutoTagCreationWorker>(), services.GetRequiredService<IConfiguration>(), ct);
            }
            finally { RuleDraftIntake.Release(); }
        }).RequirePermission(IamPermissions.WorkspaceAdminister);
    }

    private static IResult Execute(Func<IResult> operation)
    {
        try { return AccessSecurityEndpoints.Execute(operation); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Warn(ex, "Team member notes repository operation failed.");
            return Results.Problem("The team member notes could not be read or changed. Check the Studio data repository and try again.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    internal sealed record TeamMemberNoteRuleProposal(string Revision);
}
