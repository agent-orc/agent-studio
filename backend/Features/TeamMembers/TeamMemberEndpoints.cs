using AgentStudio.DecisionRecords;
using AgentStudio.Clients;
using AgentStudio.Security;
using AgentStudio.Quota;
using AgentStudio.Magazine;
using AgentStudio.Registry;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberRatingRequest(string Rating);

/// <summary>GP-D9 B: <c>revert</c> or <c>keep</c>, confirmed against the current integration revision.</summary>
public sealed record SteeringReconcileRequest(string? Resolution, string? Head);

/// <summary>
/// Workspace team member catalogue and activation (team member team PT-1). The list
/// shows the Agent roles and their compatibility activation, plus the full set of Team members.
/// Writes need a human Owner session; the store asks for a fresh step-up on
/// activation and on adopting into a live activation, and for nothing more on
/// pause, resume, deactivate and fork. Refusals answer
/// <c>{ error, message }</c> with the store's status, for example
/// <c>403 step-up-required</c>, and one given for another request with
/// <c>403 step-up-other-action</c>.
/// </summary>
public static class TeamMemberEndpoints
{
    public static void MapTeamMemberEndpoints(this WebApplication app)
    {
        var teamMembers = app.MapGroup("/api/workspaces/{id}/team-members");
        teamMembers.AddEndpointFilter((context, next) =>
            string.Equals(context.HttpContext.Request.RouteValues["id"] as string,
                InstallationModelWatch.ScopeId, StringComparison.OrdinalIgnoreCase)
                ? ValueTask.FromResult<object?>(Results.NotFound(new { error = "workspace-not-found" }))
                : next(context));
        MapInstances(teamMembers.MapGroup("/instances"), installation: false);
        MapInstances(app.MapGroup("/api/team-members/installation/instances"), installation: true);
        TeamMemberManagerEndpoints.Map(teamMembers);
        OperatorBriefEndpoints.Map(teamMembers);
        TeamBriefEndpoints.Map(teamMembers);
        TeamMemberOperatorEndpoints.Map(teamMembers);
        PresentationSampleEndpoints.Map(teamMembers);

        teamMembers.MapGet("/items", (string id, TeamMemberItemStore items) => Results.Ok(items.List(id)))
            .RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapGet("/items/{itemId}", (string id, string itemId, TeamMemberItemStore items) =>
            items.Find(id, itemId) is { } item
                ? Results.Ok(item) : Results.NotFound()).RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapPost("/items/{itemId}/decision", (string id, string itemId, TeamMemberItemDecision request,
            HttpContext context, AccessSecurityStore security, TeamMemberActivationStore activations,
            TeamMemberItemStore items, TeamMemberProposalLifecycle lifecycle) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequireTeamMemberOwner(owner);
                var source = items.Find(id, itemId);
                if (source is not null && activations.FindByRecordKey(id, source.TeamMemberId)?.State == TeamMemberStates.Retired)
                    return Results.Conflict(new { error = "team-member-retired", message = "A retired team member is read-only." });
                try
                {
                    var item = lifecycle.Decide(id, itemId, request, DateTime.UtcNow, owner.User.Id);
                    security.AppendTeamMemberAudit(owner.User.Id, "team-member.item.decide", id, itemId, request);
                    return Results.Ok(item);
                }
                catch (KeyNotFoundException) { return Results.NotFound(); }
                catch (ArgumentException ex) { return Results.BadRequest(new { error = "invalid-team-member-item-decision", message = ex.Message }); }
                catch (TeamMemberDecisionConflictException ex) { return Results.Conflict(new { error = ex.Code, message = ex.Message }); }
            })).RequirePermission(IamPermissions.WorkspaceAdminister);
        teamMembers.MapGet("/departments", (string id, TeamMemberActivationStore activations, TeamMemberReportStore reports,
            TeamMemberSchedulingService scheduling, WorkspaceSettingsService settings, TimeProvider time) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(
                DepartmentOverview.Read(id, activations, reports, scheduling, settings, time.GetUtcNow().UtcDateTime))))
            .RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapGet("/reports", (string id, TeamMemberReportStore reports,
            TeamMemberActivationStore activations, StudioDecisionStore decisions) =>
            Results.Ok(CardStewardHoldReport.List(id, reports, activations, decisions)))
            .RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapGet("/reports/ratings", (string id, TeamMemberReportRatingStore ratings) =>
            Results.Ok(ratings.List(id))).RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapPost("/reports/{reportId}/rating", (string id, string reportId,
            TeamMemberRatingRequest request, HttpContext context, AccessSecurityStore security,
            TeamMemberReportStore reports, TeamMemberReportRatingStore ratings, TeamMemberActivationStore activations,
            StudioDecisionStore decisions) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequireTeamMemberOwner(owner);
                var report = CardStewardHoldReport.List(id, reports, activations, decisions)
                    .FirstOrDefault(row => row.Id == reportId);
                if (report is null) return Results.NotFound();
                if (activations.FindByRecordKey(id, report.TeamMemberId)?.State == TeamMemberStates.Retired)
                    return Results.Conflict(new { error = "team-member-retired", message = "A retired team member is read-only." });
                if (request.Rating is not ("useful" or "not-useful"))
                    return Results.BadRequest(new { error = "invalid-report-rating" });
                var rating = ratings.Rate(id, report, request.Rating, DateTime.UtcNow);
                security.AppendTeamMemberAudit(owner.User.Id, "team-member.report.rate", id, reportId, rating);
                return Results.Ok(rating);
            })).RequirePermission(IamPermissions.WorkspaceAdminister);
        teamMembers.MapGet("/{teamMemberId}/sheet", (string id, string teamMemberId,
            TeamMemberActivationStore activations, TeamMemberItemStore items,
            TeamMemberSchedulingService scheduling, TeamMemberReportStore reports, TaskScannerService scanner,
            TeamMemberReportRatingStore ratings, ITokenPricing pricing, WorkspaceSettingsService settings, TimeProvider time) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var team = activations.Instances(id);
                var activation = activations.FindInstance(id, teamMemberId);
                if (activation is null) return Results.NotFound();
                var allItems = items.List(id);
                var receipts = scheduling.Receipts(id);
                var cards = scanner.GetResidentIdentityFacts();
                var now = time.GetUtcNow().UtcDateTime;
                var projectName = activations.ProjectName(activation);
                return Results.Ok(TeamMemberStatsProjection.Build(activation, allItems, receipts, reports.List(id),
                    now, cards, pricing, projectName) with
                {
                    Value = TeamMemberValueProjection.Build(id, activation, team, allItems, receipts,
                        ratings.List(id), cards, now, pricing: pricing, projectName: projectName),
                    NextWake = TeamMemberSchedulingService.NextWake(id, activation, receipts, now,
                        TeamMemberSchedulingService.WorkspaceZone(settings, id)),
                });
            })).RequirePermission(IamPermissions.WorkspaceRead);

        // AGT-5408: the text of an answer with a wrong format, under the rule of the member's reports.
        teamMembers.MapGet("/{teamMemberId}/refused-answers/{answerId}", (string id, string teamMemberId, string answerId,
            TeamMemberActivationStore activations, TeamMemberOccurrenceService occurrences) =>
            AccessSecurityEndpoints.Execute(() => activations.FindInstance(id, teamMemberId) is { } activation
                && occurrences.ReadRefusedAnswer(id, activation, answerId) is { } answer
                    ? Results.Text(answer, "text/plain; charset=utf-8") : Results.NotFound()))
            .RequirePermission(IamPermissions.WorkspaceRead);

        teamMembers.MapGet("/issues", (string id, WeeklyIssueService issues) =>
            Results.Ok(issues.List(id))).RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapGet("/issues/{issueId}", (string id, string issueId, WeeklyIssueService issues) =>
            AccessSecurityEndpoints.Execute(() => issues.Get(id, issueId) is { } issue
                ? Results.Ok(issue) : Results.NotFound())).RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapGet("/issues/{issueId}/export", (string id, string issueId, HttpContext context,
            WeeklyIssueService issues, MagazineStore magazine, ProjectRegistry projects, WorkspaceRegistry workspaces) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                if (issues.Get(id, issueId) is not { } issue) return Results.NotFound();
                MagazineArticle? article = null;
                if (issue.DailyLead is { } lead)
                {
                    var access = MagazineAccess.Resolve(context, lead.Scope, IamPermissions.MagazineRead, projects, workspaces);
                    if (access.Scope is { } scope) article = magazine.Get(scope, lead.Slug, lead.Revision);
                }
                return Results.Text(WeeklyIssueHtml.Render(issue, article), "text/html; charset=utf-8");
            })).RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapGet("/decks", (string id, PresenterDeckService decks) =>
            Results.Ok(decks.List(id))).RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapGet("/decks/{deckId}", (string id, string deckId, PresenterDeckService decks) =>
            AccessSecurityEndpoints.Execute(() => decks.Get(id, deckId) is { } deck
                ? Results.Ok(deck) : Results.NotFound())).RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapGet("/decks/{deckId}/export", (string id, string deckId, string? audience,
            string? format, PresenterDeckService decks) => AccessSecurityEndpoints.Execute(() =>
        {
            if (decks.Get(id, deckId) is not { } deck) return Results.NotFound();
            if (audience is not null and not ("owner" or "stakeholder") ||
                format is not null and not ("html" or "pdf"))
                return Results.BadRequest(new { error = "deck-export-invalid", message = "Choose a known audience and format." });
            if (audience == "stakeholder") deck = PresenterDeckAudience.Stakeholder(deck);
            return format == "pdf" ? Results.File(PresenterDeckExport.Pdf(deck), "application/pdf", deck.Id + ".pdf")
                : Results.Text(PresenterDeckExport.Html(deck), "text/html; charset=utf-8");
        })).RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapPost("/issues/compose", async (string id, bool? daily, HttpContext context,
            AccessSecurityStore security, WeeklyIssueService issues, TimeProvider time, CancellationToken ct) =>
        {
            try
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequireTeamMemberOwner(owner);
            }
            catch (SecurityOperationException ex)
            { return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.Status); }
            var issue = await issues.ComposeDueAsync(id, time.GetUtcNow().UtcDateTime, daily == true, ct);
            return issue is null ? Results.Conflict(new { error = "issue-not-due" }) : Results.Ok(issue);
        }).RequirePermission(IamPermissions.WorkspaceAdminister);

        app.MapPost("/api/runner/team-members/claim", async (HttpContext context,
            TeamMemberLeaseClaimRequest request, TeamMemberOccurrenceService occurrences, TimeProvider time,
            ModelInvocationPublisher modelCalls, TeamMemberSweepCoordinator sweeps, StudioDecisionStore decisions, CancellationToken ct) =>
        {
            if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal principal
                && principal.RunnerId != request.RunnerId) return Results.Unauthorized();
            var lease = await occurrences.ClaimAsync(request, time.GetUtcNow().UtcDateTime, ct, sweeps);
            if (lease is null) return Results.NoContent();
            var decisionId = decisions.Open(StudioDecisionWriter.Source("team-member-run", lease.WorkspaceId, lease.Key),
                lease.Project, "What should the team member recommend?", time.GetUtcNow().UtcDateTime,
                teamMember: lease.TeamMemberId);
            var usageGrant = context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal
                ? modelCalls.Grant(request.RunnerId, lease.Host ?? request.RunnerId, lease.CliType!, lease.Model,
                    lease.Thinking, new("team-member", lease.WorkspaceId, lease.Project, null, lease.Key,
                        ManifestId: lease.RoleId, ManifestRevision: lease.DescriptorRevision,
                        TeamMember: lease.TeamMemberId, Mode: lease.ModelMode, DecisionId: decisionId,
                        Decider: lease.TeamMemberId), lease.Prompt)
                : null;
            return Results.Ok(lease with { UsageGrant = usageGrant });
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim);
        app.MapPost(TeamMemberHistoryOperation.RunnerPath, (HttpContext context, TeamMemberLeaseHistoryRequest request,
            TeamMemberOccurrenceService occurrences, TimeProvider time) =>
        {
            if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal principal
                && principal.RunnerId != request.RunnerId) return Results.Unauthorized();
            var (page, error) = occurrences.ReadHistory(request, time.GetUtcNow().UtcDateTime);
            return error switch
            {
                null => Results.Ok(page),
                "stale-team-member-lease" => Results.Conflict(new { error }),
                "history-not-granted" => Results.Json(new { error }, statusCode: StatusCodes.Status403Forbidden),
                "history-source-unavailable" => Results.NotFound(new { error }),
                _ => Results.BadRequest(new { error }),
            };
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        app.MapPost(TeamMemberToolUseOperation.RunnerPath, (HttpContext context, TeamMemberLeaseToolUseRequest request,
            TeamMemberOccurrenceService occurrences, TimeProvider time) =>
        {
            if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is not RunnerPrincipal principal
                || principal.RunnerId != request.RunnerId) return Results.Unauthorized();
            var (page, error) = occurrences.ReadToolUse(request, time.GetUtcNow().UtcDateTime);
            return error switch
            {
                null => Results.Ok(page),
                "stale-team-member-lease" => Results.Conflict(new { error }),
                "tool-use-not-granted" => Results.Json(new { error }, statusCode: StatusCodes.Status403Forbidden),
                "tool-use-source-unavailable" => Results.NotFound(new { error }),
                "team-member-tool-use-turn-limit" => Results.Conflict(new { error }),
                _ => Results.BadRequest(new { error }),
            };
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        app.MapPost("/api/runner/team-members/complete", async (HttpContext context,
            TeamMemberLeaseCompletion completion, TeamMemberOccurrenceService occurrences, StudioDecisionStore decisions,
            TimeProvider time, CancellationToken ct) =>
        {
            if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal principal
                && principal.RunnerId != completion.RunnerId) return Results.Unauthorized();
            var (accepted, error) = await occurrences.CompleteAsync(completion, time.GetUtcNow().UtcDateTime, ct);
            if (error == TeamMemberAnswerFormat.Refused && occurrences.RetryDetail(completion) is { } detail)
                return Results.Json(new TeamMemberLeaseRefusal(false, error, true, detail),
                    statusCode: StatusCodes.Status422UnprocessableEntity);
            if (accepted && decisions.FindId(StudioDecisionWriter.Source("team-member-run", completion.WorkspaceId,
                    completion.Key)) is { } decisionId)
            {
                var choice = completion.Success ? "completed" : "failed";
                var step = StudioDecisionWriter.Step("team-member-run", DateTime.UtcNow,
                    choice, null, decisions.Read(decisionId)?.Places.TeamMemberIds.FirstOrDefault() ?? "Team member", "team-member");
                var run = StudioRunIds.TeamMember(completion.WorkspaceId, completion.Key);
                decisions.Append(decisionId, "completed", step with
                {
                    Deciders = [step.Deciders[0].WithRun(run) with { Model = completion.Model }],
                });
            }
            await occurrences.PublishCompletionLifecycleAsync(completion, error, ct);
            return accepted ? Results.Ok(new { accepted = true })
                : Results.Json(new { accepted = false, error }, statusCode:
                    error == "stale-team-member-lease" ? StatusCodes.Status409Conflict :
                        StatusCodes.Status422UnprocessableEntity);
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        teamMembers.MapGet("", (string id, HttpContext context, AccessSecurityStore security, TeamMemberActivationStore store,
            ITeamMemberPresentations presentations, TeamStandstillReader standstills) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var team = store.List(id);
                var grants = security.TeamGrants(team.WorkspaceId, TeamGrantReview.ServingMembers(team.Instances));
                return Results.Ok(team with
                {
                    Instances = TeamMemberPresentations.Attach(presentations, team.WorkspaceId, team.Instances),
                    PermissionEndsAtUtc = grants.EndsAtUtc, PermissionDuration = grants.Duration,
                    PermissionUntilEnded = grants.UntilEnded, PausedPermissions = grants.Paused,
                    Standstill = standstills.Read(context, team.WorkspaceId),
                });
            }));

        teamMembers.MapGet("/budget", (string id, TeamMemberActivationStore store,
            TeamMemberSchedulingService scheduling, WorkspaceQuotaService quota, TimeProvider time) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var activations = store.Instances(id);
                var snapshot = quota.Snapshot(id);
                var budget = scheduling.Budget(id, time.GetUtcNow().UtcDateTime, snapshot.Limits?.ModelTokensPerWeek, activations);
                return Results.Ok(new
                {
                    budget.StartUtc, budget.EndUtc, budget.PoolTokens, budget.UsedTokens, budget.UsedSessions,
                    TeamMembers = activations.ToDictionary(instance => instance.TeamMemberId,
                        instance => budget.TeamMembers[instance.InstanceId ?? instance.TeamMemberId], StringComparer.Ordinal),
                    Instances = budget.TeamMembers,
                    budget.Goals,
                });
            })).RequirePermission(IamPermissions.WorkspaceRead);

        // AGT-4984: the team page line per member: its last People partner monthly review and proposals.
        teamMembers.MapGet("/reviews", (string id, HttpContext context, AccessSecurityStore security,
            TeamMemberActivationStore store, PeoplePartnerReviews reviews) => AccessSecurityEndpoints.Execute(() =>
            {
                security.RequireTeamMemberOwner(AccessSecurityEndpoints.RequireHuman(context, security));
                return Results.Ok(reviews.Lines(store.List(id).WorkspaceId));
            })).RequirePermission(IamPermissions.WorkspaceAdminister);
        teamMembers.MapPut("/budget", (string id, TeamMemberBudgetSettings request, HttpContext context,
            AccessSecurityStore security, TeamMemberActivationStore store,
            TeamMemberSchedulingService scheduling, WorkspaceQuotaService quota, TimeProvider time) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequireTeamMemberOwner(owner);
                var activations = store.Instances(id)
                    .Where(a => a.State is TeamMemberStates.Active or TeamMemberStates.Shadow).ToArray();
                var snapshot = quota.Snapshot(id);
                var defaultPool = TeamMemberSchedulingService.DefaultPool(snapshot.Limits?.ModelTokensPerWeek);
                try
                {
                    if (request.PoolTokensPerWeek is null && activations.Sum(a => (long)a.Allowance.TokensPerWeek) > defaultPool)
                        throw new ArgumentException("Active team member allowances exceed the default pool.");
                    scheduling.SetBudget(id, request.PoolTokensPerWeek, request.MaxOpenPerWorkspace,
                        activations.Sum(a => (long)a.Allowance.TokensPerWeek));
                }
                catch (ArgumentException ex)
                {
                    throw new SecurityOperationException(400, "invalid-team-member-budget", ex.Message);
                }
                security.AppendTeamMemberAudit(owner.User.Id, "team-member.budget.set", id, "pool", request);
                var budget = scheduling.Budget(id, time.GetUtcNow().UtcDateTime, snapshot.Limits?.ModelTokensPerWeek, activations);
                return Results.Ok(new
                {
                    budget.StartUtc, budget.EndUtc, budget.PoolTokens, budget.UsedTokens, budget.UsedSessions,
                    TeamMembers = activations.ToDictionary(instance => instance.TeamMemberId,
                        instance => budget.TeamMembers[instance.InstanceId ?? instance.TeamMemberId], StringComparer.Ordinal),
                    Instances = budget.TeamMembers,
                    budget.Goals,
                });
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        teamMembers.MapGet("/research-card-projects", TeamMemberResearchCard.Projects)
            .RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapPost("/{teamMemberId}/research-card", TeamMemberResearchCard.Create)
            .WithMetadata(new RequiredPermissionMetadata(IamPermissions.ProjectCardsWrite, ProjectBindingsSuffice: true))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        teamMembers.MapGet("/steering/activation-preview", (string id, HttpContext context,
            AccessSecurityStore security, TeamMemberActivationStore store) => AccessSecurityEndpoints.Execute(() =>
                Results.Ok(store.PreviewSteering(id, AccessSecurityEndpoints.RequireHuman(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        // GP-D8 B: the case-to-card linkage, held decisions with their unknowns, and steering updates.
        teamMembers.MapGet("/steering/cases", (string id, HttpContext context, AccessSecurityStore security,
            WorkspaceRegistry workspaces, SteeringCaseLedger ledger) => AccessSecurityEndpoints.Execute(() =>
            {
                security.RequireTeamMemberOwner(AccessSecurityEndpoints.RequireHuman(context, security));
                return workspaces.Find(id) is null
                    ? Results.NotFound(new { error = "workspace-not-found" })
                    : Results.Ok(ledger.Read(id));
            }))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        // GP-D9 B: the Owner reconciles a newer human edit that holds a Steering revert.
        teamMembers.MapPost("/steering/experiments/{experimentId}/reconcile", async (string id, string experimentId,
            SteeringReconcileRequest? request, HttpContext context, AccessSecurityStore security, WorkspaceRegistry workspaces,
            SteeringCaseCards cards, CancellationToken ct) =>
        {
            try
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequireTeamMemberOwner(owner);
                if (workspaces.Find(id) is null) return Results.NotFound(new { error = "workspace-not-found" });
                var experiment = await cards.ReconcileInterveningEditAsync(id, experimentId, request?.Resolution, request?.Head, ct);
                security.AppendTeamMemberAudit(owner.User.Id, "team-member.steering.reconcile", id, SteeringPolicy.Id,
                    new { experimentId, request?.Resolution, request?.Head });
                return Results.Ok(experiment);
            }
            catch (SecurityOperationException ex)
            {
                return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.Status);
            }
        })
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        teamMembers.MapPost("/{teamMemberId}/activate", (string id, string teamMemberId, TeamMemberActivateRequest? request,
            HttpContext context, AccessSecurityStore security, TeamMemberActivationStore store) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(store.Activate(id, teamMemberId, request ?? new TeamMemberActivateRequest(),
                AccessSecurityEndpoints.RequireHuman(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);
        teamMembers.MapPut("/{teamMemberId}/attributes", (string id, string teamMemberId,
            TeamMemberAttributeChangeRequest request, HttpContext context, AccessSecurityStore security,
            TeamMemberActivationStore store) => AccessSecurityEndpoints.Execute(() => Results.Ok(
                store.ChangeAttributes(id, teamMemberId, request, AccessSecurityEndpoints.RequireHuman(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        teamMembers.MapPost("/{teamMemberId}/run-now", (string id, string teamMemberId, HttpContext context,
            AccessSecurityStore security, TeamMemberSweepCoordinator sweeps, TimeProvider time) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequireTeamMemberOwner(owner);
                var (refusal, request) = sweeps.RequestRun(id, teamMemberId, time.GetUtcNow().UtcDateTime);
                return refusal is not null
                    ? Results.Conflict(TeamMemberRunRefusalResponse.For(refusal))
                    : Results.Accepted(value: new TeamMemberRunAcceptedResponse(TeamMemberLatestRun.Planned, request!.At));
            })).RequirePermission(IamPermissions.WorkspaceAdminister);
        teamMembers.MapGet("/{teamMemberId}/latest-run", (string id, string teamMemberId, TeamMemberActivationStore activations,
            TeamMemberSchedulingService scheduling, TeamMemberSweepCoordinator sweeps, TeamMemberReportStore reports,
            ClientIdentityStore clients, TimeProvider time) => AccessSecurityEndpoints.Execute(() =>
                Results.Ok(TeamMemberLatestRun.Read(id, teamMemberId, time.GetUtcNow().UtcDateTime, activations,
                    scheduling, sweeps, reports, clients))))
            .RequirePermission(IamPermissions.WorkspaceRead);

        MapChange(teamMembers, "pause", (store, id, teamMemberId, request, owner) => store.Pause(id, teamMemberId, request, owner));
        MapChange(teamMembers, "resume", (store, id, teamMemberId, request, owner) => store.Resume(id, teamMemberId, request, owner));
        MapChange(teamMembers, "deactivate", (store, id, teamMemberId, request, owner) => store.Deactivate(id, teamMemberId, request, owner));
        teamMembers.MapPost("/{teamMemberId}/retire", (string id, string teamMemberId, TeamMemberRetireRequest? request,
            HttpContext context, AccessSecurityStore security, TeamRetirements retirements) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(retirements.Retire(id, teamMemberId, request ?? new(),
                AccessSecurityEndpoints.RequireHuman(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);
        MapChange(teamMembers, "adopt", (store, id, teamMemberId, request, owner) => store.Adopt(id, teamMemberId, request, owner));

        teamMembers.MapPost("/{teamMemberId}/fork", (string id, string teamMemberId, TeamMemberForkRequest request,
            HttpContext context, AccessSecurityStore security, TeamMemberActivationStore store) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(store.Fork(id, teamMemberId, request,
                AccessSecurityEndpoints.RequireHuman(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        teamMembers.MapPost("/{teamMemberId}/operations/{operationId}", async (string id, string teamMemberId, string operationId,
            TeamMemberManagerRequest? request, HttpContext context, TeamMemberManagerService managers) =>
        {
            operationId = TeamMemberDataNames.CurrentToken(operationId);
            if (!OperatorOperationIds.TeamMemberRoute.Contains(operationId, StringComparer.Ordinal))
                return Results.NotFound(new { error = "team-member-operation-not-found" });
            if (OperatorOperationIds.TeamMemberManagerRoute.Contains(operationId, StringComparer.Ordinal))
            {
                if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem]
                    is not ServiceAccountPrincipal principal)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var receipt = await managers.ApplyAsync(id, teamMemberId, operationId,
                    request ?? new TeamMemberManagerRequest(), principal, context.RequestAborted);
                return receipt.Outcome == "applied" ? Results.Ok(receipt)
                    : Results.Json(receipt, statusCode: StatusCodes.Status409Conflict);
            }
            return Results.Json(new { error = "team-member-operation-not-implemented",
                message = "The team member operation is catalogued and authorized; its handler belongs to a later slice." },
                statusCode: StatusCodes.Status501NotImplemented);
        }).RequirePermission(IamPermissions.WorkspaceOperate);

        teamMembers.MapPost("/stop-all", (string id, HttpContext context, AccessSecurityStore security,
            TeamMemberActivationStore store) => AccessSecurityEndpoints.Execute(() =>
        {
            var owner = AccessSecurityEndpoints.RequireHuman(context, security);
            return Results.Ok(new { principalIds = store.StopAll(id, owner) });
        })).RequirePermission(IamPermissions.WorkspaceAdminister);

        teamMembers.MapPost("/renew-grants", (string id, HttpContext context, AccessSecurityStore security,
            TeamMemberActivationStore store) => AccessSecurityEndpoints.Execute(() =>
        {
            var owner = AccessSecurityEndpoints.RequireHuman(context, security);
            var workspace = store.List(id);
            var (renewed, skippedIds) = security.RenewTeamMemberTeamGrants(workspace.WorkspaceId,
                TeamGrantReview.ServingMembers(workspace.Instances), owner);
            return Results.Ok(new TeamMemberGrantRenewalResponse(
                renewed.Select(security.ToStandingGrantResponse).ToList(), SkippedMembers(workspace, skippedIds)));
        })).RequirePermission(IamPermissions.WorkspaceAdminister);

        // AGT-5466: the Owner's duration of the team grants; a change renews every serving member at once.
        teamMembers.MapPut("/grant-duration", (string id, TeamGrantDurationRequest request, HttpContext context,
            AccessSecurityStore security, TeamMemberActivationStore store) => AccessSecurityEndpoints.Execute(() =>
        {
            var owner = AccessSecurityEndpoints.RequireHuman(context, security);
            var workspace = store.List(id);
            var (renewed, skippedIds) = security.SetTeamGrantDuration(workspace.WorkspaceId, request.Duration,
                TeamGrantReview.ServingMembers(workspace.Instances), owner);
            return Results.Ok(new { request.Duration, grants = renewed.Select(security.ToStandingGrantResponse).ToList(),
                skipped = SkippedMembers(workspace, skippedIds) });
        })).RequirePermission(IamPermissions.WorkspaceAdminister);
    }

    /// <summary>The members a renewal left out because they have no active access identity.</summary>
    private static List<TeamMemberGrantSkipResponse> SkippedMembers(TeamMemberListResponse team, IReadOnlyList<string> skippedIds)
        => skippedIds.Select(instanceId =>
        {
            var member = team.Instances.First(instance => instance.InstanceId == instanceId);
            return new TeamMemberGrantSkipResponse(instanceId, member.DisplayName, member.Descriptor.Title,
                AccessSecurityStore.TeamMemberPrincipalNotFoundCode);
        }).ToList();

    private static void MapInstances(RouteGroupBuilder group, bool installation)
    {
        string Team(HttpContext context) => installation ? InstallationModelWatch.ScopeId
            : (string)context.Request.RouteValues["id"]!;

        HumanPrincipal Owner(HttpContext context, AccessSecurityStore security)
        {
            var owner = AccessSecurityEndpoints.RequireHuman(context, security);
            security.RequireTeamMemberOwner(owner);
            return owner;
        }

        group.MapGet("", (string? q, string? projectId, HttpContext context, AccessSecurityStore security,
            TeamMemberActivationStore store, ITeamMemberPresentations presentations) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                if (installation) Owner(context, security);
                var instances = store.Instances(Team(context));
                if (!string.IsNullOrWhiteSpace(q))
                    instances = instances.Where(member => TeamMemberActivationStore.MatchesName(member, q.Trim())).ToArray();
                return Results.Ok(installation ? instances : TeamMemberPresentations.Attach(presentations, Team(context), instances,
                    string.IsNullOrWhiteSpace(projectId) ? null : projectId));
            })).RequirePermission(installation ? IamPermissions.WorkspaceAdminister : IamPermissions.WorkspaceRead);

        group.MapGet("/{instanceId}", (string instanceId, HttpContext context, AccessSecurityStore security,
            TeamMemberActivationStore store) => AccessSecurityEndpoints.Execute(() =>
            {
                if (installation) Owner(context, security);
                return Results.Ok(store.RequireInstance(Team(context), instanceId));
            })).RequirePermission(installation ? IamPermissions.WorkspaceAdminister : IamPermissions.WorkspaceRead);

        if (!installation)
            group.MapGet("/{instanceId}/series", (string instanceId, string? figure, DateTimeOffset? from,
                DateTimeOffset? to, string? granularity, HttpContext context, TeamMemberActivationStore store,
                TeamMemberReportStore reports, TimeProvider time) => AccessSecurityEndpoints.Execute(() =>
            {
                var workspace = Team(context);
                var instance = store.RequireInstance(workspace, instanceId);
                var end = (to ?? time.GetUtcNow()).ToUniversalTime();
                var start = from ?? end.AddTicks(-Math.Min(end.UtcTicks, TimeSpan.FromDays(7).Ticks));
                var query = new TeamMemberHistoryQuery(figure, null, start, end, granularity);
                if (!TeamMemberHistoryPage.ValidRange(query) || figure is not null && !TeamMemberHistoryPage.ValidFigure(figure))
                    return Results.BadRequest(new { error = "history-query-invalid" });
                return Results.Ok(reports.ReadSeries(workspace, instance.InstanceId ?? instance.TeamMemberId, query));
            })).RequirePermission(IamPermissions.WorkspaceRead);

        TeamMemberMemoryEndpoints.Map(group, Team, Owner, projectNotes: !installation);

        group.MapPost("", (TeamMemberCreateRequest request, HttpContext context, AccessSecurityStore security,
            TeamMemberActivationStore store, InstallationModelWatch modelWatch) => AccessSecurityEndpoints.Execute(() =>
            {
                var owner = Owner(context, security);
                if (installation) modelWatch.RequireInstallationStore();
                var instance = store.Create(Team(context), request, owner);
                return Results.Created($"{context.Request.Path.Value!.TrimEnd('/')}/{instance.InstanceId}", instance);
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapPost("/{instanceId}/activate", (string instanceId, TeamMemberActivateRequest? request,
            HttpContext context, AccessSecurityStore security, TeamMemberActivationStore store) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(store.Reactivate(Team(context), instanceId,
                request ?? new(), Owner(context, security))))).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapPut("/{instanceId}/identity", (string instanceId, TeamMemberRenameRequest request,
            HttpContext context, AccessSecurityStore security, TeamMemberActivationStore store) =>
            AccessSecurityEndpoints.Execute(() =>
                Results.Ok(store.Rename(Team(context), instanceId, request, Owner(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        void Change(string action, Func<TeamMemberActivationStore, string, string, TeamMemberChangeRequest, HumanPrincipal,
            TeamMemberActivationV1> change)
        {
            group.MapPost("/{instanceId}/" + action, (string instanceId, TeamMemberChangeRequest? request,
                HttpContext context, AccessSecurityStore security, TeamMemberActivationStore store) => AccessSecurityEndpoints.Execute(() =>
                {
                    var owner = Owner(context, security);
                    var team = Team(context);
                    var member = store.RequireInstance(team, instanceId);
                    return Results.Ok(change(store, team, member.InstanceId!, request ?? new(), owner));
                })).RequirePermission(IamPermissions.WorkspaceAdminister);
        }

        Change("pause", (store, team, instance, request, owner) => store.Pause(team, instance, request, owner));
        Change("resume", (store, team, instance, request, owner) => store.Resume(team, instance, request, owner));
        Change("deactivate", (store, team, instance, request, owner) => store.Deactivate(team, instance, request, owner));
        group.MapPost("/{instanceId}/retire", (string instanceId, TeamMemberRetireRequest? request, HttpContext context,
            AccessSecurityStore security, TeamMemberActivationStore store, TeamRetirements retirements) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var owner = Owner(context, security);
                var team = Team(context);
                var member = store.RequireInstance(team, instanceId);
                return Results.Ok(retirements.Retire(team, member.InstanceId!, request ?? new(), owner));
            })).RequirePermission(IamPermissions.WorkspaceAdminister);
    }

    private static void MapChange(RouteGroupBuilder teamMembers, string action,
        Func<TeamMemberActivationStore, string, string, TeamMemberChangeRequest, HumanPrincipal, object> change)
        => teamMembers.MapPost("/{teamMemberId}/" + action, (string id, string teamMemberId, TeamMemberChangeRequest? request,
                HttpContext context, AccessSecurityStore security, TeamMemberActivationStore store) =>
                AccessSecurityEndpoints.Execute(() => Results.Ok(change(store, id, teamMemberId, request ?? new TeamMemberChangeRequest(),
                    AccessSecurityEndpoints.RequireHuman(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);
}

public sealed record TeamMemberBudgetSettings(long? PoolTokensPerWeek, int MaxOpenPerWorkspace = 2);
