using AgentStudio.Docs;
using AgentStudio.DecisionRecords;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.Goals;

/// <summary>Project goal reads and writes. Successful writes refresh the published Wiki content.</summary>
public static class GoalEndpoints
{
    public static void MapGoalEndpoints(this WebApplication app)
    {
        app.MapGet("/api/projects/{projectName}/goals", (string projectName, GoalService goals, GoalStateService states) =>
        {
            var list = goals.List(projectName);
            return list == null
                ? Results.NotFound(new { errorCode = "not-found", error = $"Unknown project '{projectName}'" })
                : Results.Ok(states.WithStates(projectName, list));
        });

        app.MapGet("/api/projects/{projectName}/goals/{key}", (string projectName, string key, GoalService goals) =>
        {
            var goal = goals.Get(projectName, key);
            return goal == null
                ? Results.NotFound(new { errorCode = "not-found", error = $"Goal {key} was not found." })
                : Results.Ok(goal);
        });

        // Owner decision E3 (21 December 2026): the state of an Outcome is computed from facts.
        app.MapGet("/api/projects/{projectName}/goals/{key}/status",
            (string projectName, string key, GoalStateService states) =>
                states.Status(projectName, key) is { } status
                    ? Results.Ok(status)
                    : Results.NotFound(new { errorCode = "not-found", error = $"Goal {key} was not found." }))
            .RequirePermission(IamPermissions.ProjectRead);

        app.MapGet("/api/projects/{projectName}/goals/{key}/decisions",
            (string projectName, string key, GoalService goals, StudioDecisionStore decisions,
                ProjectRegistry projects, HttpContext context) =>
            {
                if (goals.Get(projectName, key) is null)
                    return Results.NotFound(new { errorCode = "not-found", error = $"Goal {key} was not found." });
                return Results.Ok(decisions.ListGoal(projectName, key)
                    .Where(record => StudioDecisionEndpoints.CanRead(context, record, projects))
                    .Select(record => new GoalDecisionResponse(record.Id, record.Question, record.Status,
                        record.Choice, record.EffectiveStep.Deciders.LastOrDefault()?.Kind, record.EffectiveStep.AtUtc)));
            }).RequirePermission(IamPermissions.ProjectRead);

        // AGT-5284: the goal journal, newest first; nextBefore reads the next page.
        app.MapGet("/api/projects/{projectName}/goals/{key}/journal",
            (string projectName, string key, string? before, string? limit, GoalJournal journal,
                ProjectRegistry projects, HttpContext context) =>
            {
                if (GoalJournal.ParseQuery(before, limit, out var cursor, out var count) is { } error)
                    return Results.BadRequest(new { errorCode = "validation", error });
                var page = journal.Read(projectName, key, cursor, count,
                    record => StudioDecisionEndpoints.CanRead(context, record, projects));
                return page is null
                    ? Results.NotFound(new { errorCode = "not-found", error = $"Goal {key} was not found." })
                    : Results.Ok(page);
            }).RequirePermission(IamPermissions.ProjectRead);

        // AGT-5285: operators write journal entries. A team-lead report comes only
        // from the platform's team member publication path until AGT-5286 (GS-15).
        app.MapPost("/api/projects/{projectName}/goals/{key}/journal",
            async (string projectName, string key, AddGoalJournalEntryRequest body, GoalJournal journal,
                OperatorCoordinationStore log, ProjectRegistry projects, TimeProvider clock, ILogger<GoalJournal> logger,
                HttpContext context, CancellationToken ct) =>
            {
                var kind = body.Kind?.Trim();
                if (kind == GoalJournalKinds.TeamLeadReport)
                    return Results.Json(new { errorCode = "team-lead-report-platform-only",
                        error = "Team-lead reports come from the team member publication path." },
                        statusCode: StatusCodes.Status403Forbidden);
                if (kind != GoalJournalKinds.Operator)
                    return Results.BadRequest(new { errorCode = "validation",
                        error = $"kind must be {GoalJournalKinds.Operator} or {GoalJournalKinds.TeamLeadReport}." });
                if (GoalJournalEntryPolicy.Validate(body.Text, body.Refs) is { } invalid)
                    return Results.BadRequest(new { errorCode = "validation", error = invalid });
                if (!IsOperatorWriter(context, projectName, projects))
                    return Results.Json(new { errorCode = "role-denied", error = "An operator entry needs the operator role and project.cards.write." },
                        statusCode: StatusCodes.Status403Forbidden);

                var author = OperatorEndpoints.Actor(context);
                if (journal.AppendOperator(projectName, key, author, clock.GetUtcNow().UtcDateTime, body.Text!, body.Refs) is not { } entry)
                    return Results.NotFound(new { errorCode = "not-found", error = $"Goal {key} was not found." });

                // The journal entry is stored; the Activity copy in the operator log follows it.
                var logged = true;
                try
                {
                    await log.AppendAsync(author, new OperatorLogRequest(projectName, "observed",
                        $"{entry.Text} (goal {key})", entry.Refs.Where(IsCardKey).ToArray(), null), ct);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or ArgumentException)
                {
                    logged = false;
                    logger.LogWarning(error, "The journal entry {Entry} of goal {Goal} was stored but not copied to the operator log.",
                        entry.Id, key);
                }
                return Results.Ok(new GoalJournalWriteResponse(entry, logged));
            }).RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapPost("/api/projects/{projectName}/goals",
            (string projectName, CreateGoalRequest body, GoalService goals, ProjectDocsService docs,
                HttpContext context, AccessSecurityStore security) =>
                Written(goals.Create(projectName, body, Person(context, security)), projectName, docs))
            .RequireStudioRole(StudioRoles.Owner);

        app.MapPut("/api/projects/{projectName}/goals/{key}",
            (string projectName, string key, SetGoalFieldsRequest body, GoalService goals, ProjectDocsService docs,
                HttpContext context, AccessSecurityStore security) =>
                Written(goals.Set(projectName, key, body, Person(context, security)), projectName, docs))
            .RequireStudioRole(StudioRoles.Owner);

        app.MapPost("/api/projects/{projectName}/goals/{key}/move",
            (string projectName, string key, MoveGoalRequest body, GoalService goals, ProjectDocsService docs,
                HttpContext context, AccessSecurityStore security) =>
                Written(goals.Move(projectName, key, body, Person(context, security)), projectName, docs))
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapPost("/api/projects/{projectName}/goals/{key}/continue-as-guardrail",
            (string projectName, string key, ContinueAsGuardrailRequest body, GoalService goals, ProjectDocsService docs,
                HttpContext context, AccessSecurityStore security) =>
                Written(goals.ContinueAsGuardrail(projectName, key, body, Person(context, security)), projectName, docs))
            .RequireStudioRole(StudioRoles.Owner);

        // Rank, hard limits and threshold confirmation: no team member weighs a
        // hard limit against other goals, so only the Owner changes them.
        app.MapPut("/api/projects/{projectName}/goals/{key}/governance",
            (string projectName, string key, SetGoalGovernanceRequest body, GoalService goals, ProjectDocsService docs,
                HttpContext context, AccessSecurityStore security) =>
                Written(goals.SetGovernance(projectName, key, body, Person(context, security)), projectName, docs))
            .RequireStudioRole(StudioRoles.Owner);

        app.MapPost("/api/projects/{projectName}/goals/{key}/draft-decision",
            (string projectName, string key, DecideGoalDraftRequest body, GoalService goals, ProjectDocsService docs,
                HttpContext context, AccessSecurityStore security) => AccessSecurityEndpoints.Execute(() =>
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequireTeamMemberOwner(owner);
                return Written(goals.DecideDraft(projectName, key, body, owner.User.Id, owner.User), projectName, docs);
            }))
            .RequireStudioRole(StudioRoles.Owner);

        app.MapPost("/api/projects/{projectName}/goals/{key}/milestones",
            (string projectName, string key, AddGoalMilestoneRequest body, GoalService goals, ProjectDocsService docs,
                HttpContext context, AccessSecurityStore security) =>
                MilestoneWrite(context, security, goals, projectName, key, docs,
                    user => goals.AddMilestone(projectName, key, body, user)))
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapPut("/api/projects/{projectName}/goals/{key}/milestones/{id}",
            (string projectName, string key, string id, EditGoalMilestoneRequest body, GoalService goals, ProjectDocsService docs,
                HttpContext context, AccessSecurityStore security) =>
                MilestoneWrite(context, security, goals, projectName, key, docs,
                    user => goals.EditMilestone(projectName, key, id, body, user)))
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapPost("/api/projects/{projectName}/goals/{key}/milestones/{id}/criteria/{cid}",
            (string projectName, string key, string id, string cid, CheckGoalMilestoneCriterionRequest body, GoalService goals, ProjectDocsService docs,
                HttpContext context, AccessSecurityStore security) =>
                MilestoneWrite(context, security, goals, projectName, key, docs,
                    user => goals.CheckMilestoneCriterion(projectName, key, id, cid, body, user)))
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapPost("/api/projects/{projectName}/goals/{key}/milestones/{id}/move",
            (string projectName, string key, string id, MoveGoalMilestoneRequest body, GoalService goals, ProjectDocsService docs,
                HttpContext context, AccessSecurityStore security) =>
                MilestoneWrite(context, security, goals, projectName, key, docs,
                    user => goals.MoveMilestone(projectName, key, id, body, user)))
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapPost("/api/projects/{projectName}/goals/{key}/milestones/{id}/reach",
            (string projectName, string key, string id, ReachGoalMilestoneRequest body, GoalService goals, ProjectDocsService docs,
                HttpContext context, AccessSecurityStore security) =>
                MilestoneWrite(context, security, goals, projectName, key, docs,
                    user => goals.ReachMilestone(projectName, key, id, body, user)))
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapPost("/api/projects/{projectName}/goals/{key}/milestones/{id}/miss",
            (string projectName, string key, string id, MissGoalMilestoneRequest body, GoalService goals, ProjectDocsService docs,
                HttpContext context, AccessSecurityStore security) =>
                MilestoneWrite(context, security, goals, projectName, key, docs,
                    user => goals.MissMilestone(projectName, key, id, body, user)))
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);

        // The Dossier side of the link: replace-all of workbench.json goals[].
        app.MapPut("/api/projects/{projectName}/workbenches/{id}/goals",
            (string projectName, string id, SetWorkbenchGoalsRequest body, WorkbenchGoalService links, ProjectDocsService docs) =>
            {
                var result = links.Set(projectName, id, body);
                if (result.Success) docs.InvalidateWikiContent(projectName);
                return result.Success ? Results.Ok(result)
                    : result.ErrorCode == "not-found" ? Results.NotFound(result)
                    : result.ErrorCode is "stale-revision" or "write-failed" or GoalDocumentPolicy.ErrorCode ? Results.Conflict(result)
                    : Results.BadRequest(result);
            })
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.ProjectCardsWrite);
    }

    private static IResult MilestoneWrite(HttpContext context, AccessSecurityStore security, GoalService goals,
        string projectName, string key, ProjectDocsService docs, Func<StudioUser?, GoalWriteResult> write)
    {
        var user = Person(context, security);
        var access = context.Items[AccessSecurityMiddleware.RequestAccessItem] as RequestAccess;
        var operation = context.GetEndpoint() is RouteEndpoint endpoint
            ? OperatorOperationCatalog.ResolveWrite(context.Request.Method, RoutePermissionCatalog.Normalize(endpoint.RoutePattern))?.OperationId
            : null;
        var account = context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] as ServiceAccountPrincipal;
        var hasCardsWrite = account?.Origin != ServiceAccountOrigins.TeamMember
            && access?.AllowsProject(IamPermissions.ProjectCardsWrite, projectName) == true;
        var isOperatorPrincipal = account != null && IamRoles.LegacyRole(access?.ProjectedRole) == StudioRoles.Operator;
        if (!goals.CanWriteMilestones(user, key, hasCardsWrite, operation, isOperatorPrincipal))
            return Results.Json(new { error = "role-denied" }, statusCode: 403);
        return Written(write(user), projectName, docs);
    }

    /// <summary>
    /// The route requires the operator role; an operator entry also needs
    /// <c>project.cards.write</c> on this project. Team member accounts are
    /// refused as on the milestone writes: their reports take the publication path.
    /// </summary>
    private static bool IsOperatorWriter(HttpContext context, string projectName, ProjectRegistry projects) =>
        (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] as ServiceAccountPrincipal)?.Origin
            != ServiceAccountOrigins.TeamMember
        && ProjectAccessAuthorization.AllowsTasks(context, [projectName], IamPermissions.ProjectCardsWrite, projects);

    /// <summary>Card keys of a journal entry's refs; decision and milestone ids stay in the journal.</summary>
    private static bool IsCardKey(string reference) =>
        !reference.StartsWith("DEC-", StringComparison.Ordinal) && !reference.StartsWith("MS-", StringComparison.Ordinal)
        && reference.Contains('-');

    /// <summary>The signed-in person, whose name a goal write commits under (AGT-4983); null for an API token.</summary>
    private static StudioUser? Person(HttpContext context, AccessSecurityStore security) =>
        AccessSecurityEndpoints.FindHuman(context, security, touch: false)?.User;

    internal static IResult Written(GoalWriteResult result, string projectName, ProjectDocsService docs)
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
            "owner-required" => Results.Json(result, statusCode: StatusCodes.Status403Forbidden),
            _ => Results.Conflict(result),
        };
    }
}
