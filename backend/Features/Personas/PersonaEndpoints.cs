using AgentStudio.Security;
using AgentStudio.Quota;
using AgentStudio.Magazine;
using AgentStudio.Registry;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;

namespace AgentStudio.Personas;

public sealed record PersonaRatingRequest(string Rating);

/// <summary>GP-D9 B: <c>revert</c> or <c>keep</c>, confirmed against the current integration revision.</summary>
public sealed record SteeringReconcileRequest(string? Resolution, string? Head);

/// <summary>
/// Workspace persona catalogue and activation (persona team PT-1). The list
/// shows the Agent roles and their compatibility activation, plus the full set of Personas.
/// Writes need a human Owner session; the store asks for a fresh step-up on
/// activation and on adopting into a live activation, and for nothing more on
/// pause, resume, deactivate and fork. Refusals answer
/// <c>{ error, message }</c> with the store's status, for example
/// <c>403 step-up-required</c>.
/// </summary>
public static class PersonaEndpoints
{
    public static void MapPersonaEndpoints(this WebApplication app)
    {
        var personas = app.MapGroup("/api/workspaces/{id}/personas");
        personas.AddEndpointFilter((context, next) =>
            string.Equals(context.HttpContext.Request.RouteValues["id"] as string,
                InstallationModelWatch.ScopeId, StringComparison.OrdinalIgnoreCase)
                ? ValueTask.FromResult<object?>(Results.NotFound(new { error = "workspace-not-found" }))
                : next(context));
        MapInstances(personas.MapGroup("/instances"), installation: false);
        MapInstances(app.MapGroup("/api/personas/installation/instances"), installation: true);
        PersonaManagerEndpoints.Map(personas);
        OperatorBriefEndpoints.Map(personas);
        PersonaOperatorEndpoints.Map(personas);

        personas.MapGet("/items", (string id, PersonaItemStore items) => Results.Ok(items.List(id)))
            .RequirePermission(IamPermissions.WorkspaceRead);
        personas.MapGet("/items/{itemId}", (string id, string itemId, PersonaItemStore items) =>
            items.Find(id, itemId) is { } item
                ? Results.Ok(item) : Results.NotFound()).RequirePermission(IamPermissions.WorkspaceRead);
        personas.MapPost("/items/{itemId}/decision", (string id, string itemId, PersonaItemDecision request,
            HttpContext context, AccessSecurityStore security, PersonaActivationStore activations,
            PersonaItemStore items, PersonaProposalLifecycle lifecycle) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequirePersonaOwner(owner);
                var source = items.Find(id, itemId);
                if (source is not null && activations.FindByRecordKey(id, source.PersonaId)?.State == PersonaStates.Retired)
                    return Results.Conflict(new { error = "persona-retired", message = "A retired persona is read-only." });
                try
                {
                    var item = lifecycle.Decide(id, itemId, request, DateTime.UtcNow, owner.User.Id);
                    security.AppendPersonaAudit(owner.User.Id, "persona.item.decide", id, itemId, request);
                    return Results.Ok(item);
                }
                catch (KeyNotFoundException) { return Results.NotFound(); }
                catch (ArgumentException ex) { return Results.BadRequest(new { error = "invalid-persona-item-decision", message = ex.Message }); }
                catch (PersonaDecisionConflictException ex) { return Results.Conflict(new { error = ex.Code, message = ex.Message }); }
            })).RequirePermission(IamPermissions.WorkspaceAdminister);
        personas.MapGet("/departments", (string id, PersonaActivationStore activations, PersonaReportStore reports,
            PersonaSchedulingService scheduling, WorkspaceSettingsService settings, TimeProvider time) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(
                DepartmentOverview.Read(id, activations, reports, scheduling, settings, time.GetUtcNow().UtcDateTime))))
            .RequirePermission(IamPermissions.WorkspaceRead);
        personas.MapGet("/reports", (string id, PersonaReportStore reports) => Results.Ok(reports.List(id)))
            .RequirePermission(IamPermissions.WorkspaceRead);
        personas.MapGet("/reports/ratings", (string id, PersonaReportRatingStore ratings) =>
            Results.Ok(ratings.List(id))).RequirePermission(IamPermissions.WorkspaceRead);
        personas.MapPost("/reports/{reportId}/rating", (string id, string reportId,
            PersonaRatingRequest request, HttpContext context, AccessSecurityStore security,
            PersonaReportStore reports, PersonaReportRatingStore ratings, PersonaActivationStore activations) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequirePersonaOwner(owner);
                var report = reports.List(id).FirstOrDefault(row => row.Id == reportId);
                if (report is null) return Results.NotFound();
                if (activations.FindByRecordKey(id, report.PersonaId)?.State == PersonaStates.Retired)
                    return Results.Conflict(new { error = "persona-retired", message = "A retired persona is read-only." });
                if (request.Rating is not ("useful" or "not-useful"))
                    return Results.BadRequest(new { error = "invalid-report-rating" });
                var rating = ratings.Rate(id, report, request.Rating, DateTime.UtcNow);
                security.AppendPersonaAudit(owner.User.Id, "persona.report.rate", id, reportId, rating);
                return Results.Ok(rating);
            })).RequirePermission(IamPermissions.WorkspaceAdminister);
        personas.MapGet("/{personaId}/sheet", (string id, string personaId,
            PersonaActivationStore activations, PersonaItemStore items,
            PersonaSchedulingService scheduling, PersonaReportStore reports, TaskScannerService scanner,
            PersonaReportRatingStore ratings, ITokenPricing pricing, WorkspaceSettingsService settings, TimeProvider time) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var team = activations.Instances(id);
                var activation = activations.FindInstance(id, personaId);
                if (activation is null) return Results.NotFound();
                var allItems = items.List(id);
                var receipts = scheduling.Receipts(id);
                var cards = scanner.GetResidentIdentityFacts();
                var now = time.GetUtcNow().UtcDateTime;
                var projectName = activations.ProjectName(activation);
                return Results.Ok(PersonaStatsProjection.Build(activation, allItems, receipts, reports.List(id),
                    now, cards, pricing, projectName) with
                {
                    Value = PersonaValueProjection.Build(id, activation, team, allItems, receipts,
                        ratings.List(id), cards, now, pricing: pricing, projectName: projectName),
                    NextWake = PersonaSchedulingService.NextWake(id, activation, receipts, now,
                        PersonaSchedulingService.WorkspaceZone(settings, id)),
                });
            })).RequirePermission(IamPermissions.WorkspaceRead);

        personas.MapGet("/issues", (string id, WeeklyIssueService issues) =>
            Results.Ok(issues.List(id))).RequirePermission(IamPermissions.WorkspaceRead);
        personas.MapGet("/issues/{issueId}", (string id, string issueId, WeeklyIssueService issues) =>
            AccessSecurityEndpoints.Execute(() => issues.Get(id, issueId) is { } issue
                ? Results.Ok(issue) : Results.NotFound())).RequirePermission(IamPermissions.WorkspaceRead);
        personas.MapGet("/issues/{issueId}/export", (string id, string issueId, HttpContext context,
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
        personas.MapGet("/decks", (string id, PresenterDeckService decks) =>
            Results.Ok(decks.List(id))).RequirePermission(IamPermissions.WorkspaceRead);
        personas.MapGet("/decks/{deckId}", (string id, string deckId, PresenterDeckService decks) =>
            AccessSecurityEndpoints.Execute(() => decks.Get(id, deckId) is { } deck
                ? Results.Ok(deck) : Results.NotFound())).RequirePermission(IamPermissions.WorkspaceRead);
        personas.MapGet("/decks/{deckId}/export", (string id, string deckId, string? audience,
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
        personas.MapPost("/issues/compose", async (string id, bool? daily, HttpContext context,
            AccessSecurityStore security, WeeklyIssueService issues, TimeProvider time, CancellationToken ct) =>
        {
            try
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequirePersonaOwner(owner);
            }
            catch (SecurityOperationException ex)
            { return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.Status); }
            var issue = await issues.ComposeDueAsync(id, time.GetUtcNow().UtcDateTime, daily == true, ct);
            return issue is null ? Results.Conflict(new { error = "issue-not-due" }) : Results.Ok(issue);
        }).RequirePermission(IamPermissions.WorkspaceAdminister);

        app.MapPost("/api/runner/personas/claim", async (HttpContext context,
            PersonaLeaseClaimRequest request, PersonaOccurrenceService occurrences, TimeProvider time,
            ModelInvocationPublisher modelCalls, PersonaSweepCoordinator sweeps, CancellationToken ct) =>
        {
            if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal principal
                && principal.RunnerId != request.RunnerId) return Results.Unauthorized();
            var lease = await occurrences.ClaimAsync(request, time.GetUtcNow().UtcDateTime, ct, sweeps);
            if (lease is null) return Results.NoContent();
            var usageGrant = context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal
                ? modelCalls.Grant(request.RunnerId, lease.Host ?? request.RunnerId, lease.CliType!, lease.Model,
                    lease.Thinking, new("persona", lease.WorkspaceId, lease.Project, null, lease.Key,
                        ManifestId: lease.RoleId, ManifestRevision: lease.DescriptorRevision,
                        Persona: lease.PersonaId, Mode: lease.ModelMode), lease.Prompt)
                : null;
            return Results.Ok(lease with { UsageGrant = usageGrant });
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim);
        app.MapPost(PersonaHistoryOperation.RunnerPath, (HttpContext context, PersonaLeaseHistoryRequest request,
            PersonaOccurrenceService occurrences, TimeProvider time) =>
        {
            if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal principal
                && principal.RunnerId != request.RunnerId) return Results.Unauthorized();
            var (page, error) = occurrences.ReadHistory(request, time.GetUtcNow().UtcDateTime);
            return error switch
            {
                null => Results.Ok(page),
                "stale-persona-lease" => Results.Conflict(new { error }),
                "history-not-granted" => Results.Json(new { error }, statusCode: StatusCodes.Status403Forbidden),
                "history-source-unavailable" => Results.NotFound(new { error }),
                _ => Results.BadRequest(new { error }),
            };
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        app.MapPost("/api/runner/personas/complete", async (HttpContext context,
            PersonaLeaseCompletion completion, PersonaOccurrenceService occurrences, CancellationToken ct) =>
        {
            if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal principal
                && principal.RunnerId != completion.RunnerId) return Results.Unauthorized();
            var (accepted, error) = await occurrences.CompleteAsync(completion, DateTime.UtcNow, ct);
            await occurrences.PublishCompletionLifecycleAsync(completion, error, ct);
            return accepted ? Results.Ok(new { accepted = true })
                : Results.Json(new { accepted = false, error }, statusCode:
                    error == "stale-persona-lease" ? StatusCodes.Status409Conflict :
                        StatusCodes.Status422UnprocessableEntity);
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        personas.MapGet("", (string id, PersonaActivationStore store) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(store.List(id))));

        personas.MapGet("/budget", (string id, PersonaActivationStore store,
            PersonaSchedulingService scheduling, WorkspaceQuotaService quota) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var activations = store.Instances(id);
                var snapshot = quota.Snapshot(id);
                var budget = scheduling.Budget(id, DateTime.UtcNow, snapshot.Limits?.ModelTokensPerWeek, activations);
                return Results.Ok(new
                {
                    budget.StartUtc, budget.EndUtc, budget.PoolTokens, budget.UsedTokens, budget.UsedSessions,
                    Personas = activations.ToDictionary(instance => instance.PersonaId,
                        instance => budget.Personas[instance.InstanceId ?? instance.PersonaId], StringComparer.Ordinal),
                    Instances = budget.Personas,
                });
            })).RequirePermission(IamPermissions.WorkspaceRead);

        personas.MapPut("/budget", (string id, PersonaBudgetSettings request, HttpContext context,
            AccessSecurityStore security, PersonaActivationStore store,
            PersonaSchedulingService scheduling, WorkspaceQuotaService quota) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequirePersonaOwner(owner);
                var activations = store.Instances(id)
                    .Where(a => a.State is PersonaStates.Active or PersonaStates.Shadow).ToArray();
                var snapshot = quota.Snapshot(id);
                var defaultPool = snapshot.Limits?.ModelTokensPerWeek is { } limit ? limit / 10 : 1_200_000;
                try
                {
                    if (request.PoolTokensPerWeek is null && activations.Sum(a => (long)a.Allowance.TokensPerWeek) > defaultPool)
                        throw new ArgumentException("Active persona allowances exceed the default pool.");
                    scheduling.SetBudget(id, request.PoolTokensPerWeek, request.MaxOpenPerWorkspace,
                        activations.Sum(a => (long)a.Allowance.TokensPerWeek));
                }
                catch (ArgumentException ex)
                {
                    throw new SecurityOperationException(400, "invalid-persona-budget", ex.Message);
                }
                security.AppendPersonaAudit(owner.User.Id, "persona.budget.set", id, "pool", request);
                var budget = scheduling.Budget(id, DateTime.UtcNow, snapshot.Limits?.ModelTokensPerWeek, activations);
                return Results.Ok(new
                {
                    budget.StartUtc, budget.EndUtc, budget.PoolTokens, budget.UsedTokens, budget.UsedSessions,
                    Personas = activations.ToDictionary(instance => instance.PersonaId,
                        instance => budget.Personas[instance.InstanceId ?? instance.PersonaId], StringComparer.Ordinal),
                    Instances = budget.Personas,
                });
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        personas.MapGet("/research-card-projects", PersonaResearchCard.Projects)
            .RequirePermission(IamPermissions.WorkspaceRead);
        personas.MapPost("/{personaId}/research-card", PersonaResearchCard.Create)
            .WithMetadata(new RequiredPermissionMetadata(IamPermissions.ProjectCardsWrite, ProjectBindingsSuffice: true))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        personas.MapGet("/steering/activation-preview", (string id, HttpContext context,
            AccessSecurityStore security, PersonaActivationStore store) => AccessSecurityEndpoints.Execute(() =>
                Results.Ok(store.PreviewSteering(id, AccessSecurityEndpoints.RequireHuman(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        // GP-D8 B: the case-to-card linkage, held decisions with their unknowns, and steering updates.
        personas.MapGet("/steering/cases", (string id, HttpContext context, AccessSecurityStore security,
            WorkspaceRegistry workspaces, SteeringCaseLedger ledger) => AccessSecurityEndpoints.Execute(() =>
            {
                security.RequirePersonaOwner(AccessSecurityEndpoints.RequireHuman(context, security));
                return workspaces.Find(id) is null
                    ? Results.NotFound(new { error = "workspace-not-found" })
                    : Results.Ok(ledger.Read(id));
            }))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        // GP-D9 B: the Owner reconciles a newer human edit that holds a Steering revert.
        personas.MapPost("/steering/experiments/{experimentId}/reconcile", async (string id, string experimentId,
            SteeringReconcileRequest? request, HttpContext context, AccessSecurityStore security, WorkspaceRegistry workspaces,
            SteeringCaseCards cards, CancellationToken ct) =>
        {
            try
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequirePersonaOwner(owner);
                if (workspaces.Find(id) is null) return Results.NotFound(new { error = "workspace-not-found" });
                var experiment = await cards.ReconcileInterveningEditAsync(id, experimentId, request?.Resolution, request?.Head, ct);
                security.AppendPersonaAudit(owner.User.Id, "persona.steering.reconcile", id, SteeringPolicy.Id,
                    new { experimentId, request?.Resolution, request?.Head });
                return Results.Ok(experiment);
            }
            catch (SecurityOperationException ex)
            {
                return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.Status);
            }
        })
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        personas.MapPost("/{personaId}/activate", (string id, string personaId, PersonaActivateRequest? request,
            HttpContext context, AccessSecurityStore security, PersonaActivationStore store) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(store.Activate(id, personaId, request ?? new PersonaActivateRequest(),
                AccessSecurityEndpoints.RequireHuman(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);
        personas.MapPut("/{personaId}/attributes", (string id, string personaId,
            PersonaAttributeChangeRequest request, HttpContext context, AccessSecurityStore security,
            PersonaActivationStore store) => AccessSecurityEndpoints.Execute(() => Results.Ok(
                store.ChangeAttributes(id, personaId, request, AccessSecurityEndpoints.RequireHuman(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        personas.MapPost("/{personaId}/run-now", (string id, string personaId, HttpContext context,
            AccessSecurityStore security, PersonaSweepCoordinator sweeps) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequirePersonaOwner(owner);
                return sweeps.RequestRun(id, personaId, DateTime.UtcNow)
                    ? Results.Accepted() : Results.Conflict(new { error = "persona-not-running" });
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        MapChange(personas, "pause", (store, id, personaId, request, owner) => store.Pause(id, personaId, request, owner));
        MapChange(personas, "resume", (store, id, personaId, request, owner) => store.Resume(id, personaId, request, owner));
        MapChange(personas, "deactivate", (store, id, personaId, request, owner) => store.Deactivate(id, personaId, request, owner));
        MapChange(personas, "retire", (store, id, personaId, request, owner) => store.Retire(id, personaId, request, owner));
        MapChange(personas, "adopt", (store, id, personaId, request, owner) => store.Adopt(id, personaId, request, owner));

        personas.MapPost("/{personaId}/fork", (string id, string personaId, PersonaForkRequest request,
            HttpContext context, AccessSecurityStore security, PersonaActivationStore store) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(store.Fork(id, personaId, request,
                AccessSecurityEndpoints.RequireHuman(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        personas.MapPost("/{personaId}/operations/{operationId}", async (string id, string personaId, string operationId,
            PersonaManagerRequest? request, HttpContext context, PersonaManagerService managers) =>
        {
            if (!OperatorOperationIds.PersonaRoute.Contains(operationId, StringComparer.Ordinal))
                return Results.NotFound(new { error = "persona-operation-not-found" });
            if (OperatorOperationIds.PersonaManagerRoute.Contains(operationId, StringComparer.Ordinal))
            {
                if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem]
                    is not ServiceAccountPrincipal principal)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var receipt = await managers.ApplyAsync(id, personaId, operationId,
                    request ?? new PersonaManagerRequest(), principal, context.RequestAborted);
                return receipt.Outcome == "applied" ? Results.Ok(receipt)
                    : Results.Json(receipt, statusCode: StatusCodes.Status409Conflict);
            }
            return Results.Json(new { error = "persona-operation-not-implemented",
                message = "The persona operation is catalogued and authorized; its handler belongs to a later slice." },
                statusCode: StatusCodes.Status501NotImplemented);
        }).RequirePermission(IamPermissions.WorkspaceOperate);

        personas.MapPost("/stop-all", (string id, HttpContext context, AccessSecurityStore security,
            PersonaActivationStore store) => AccessSecurityEndpoints.Execute(() =>
        {
            var owner = AccessSecurityEndpoints.RequireHuman(context, security);
            return Results.Ok(new { principalIds = store.StopAll(id, owner) });
        })).RequirePermission(IamPermissions.WorkspaceAdminister);

        personas.MapPost("/renew-grants", (string id, HttpContext context, AccessSecurityStore security,
            PersonaActivationStore store) => AccessSecurityEndpoints.Execute(() =>
        {
            var owner = AccessSecurityEndpoints.RequireHuman(context, security);
            var workspace = store.List(id);
            var active = workspace.Instances.Where(instance => instance.State is not (PersonaStates.Inactive or PersonaStates.Retired))
                .Select(instance => instance.InstanceId!).ToList();
            var grants = security.RenewPersonaTeamGrants(workspace.WorkspaceId, active, owner);
            return Results.Ok(new { grants = grants.Select(security.ToStandingGrantResponse).ToList() });
        })).RequirePermission(IamPermissions.WorkspaceAdminister);
    }

    private static void MapInstances(RouteGroupBuilder group, bool installation)
    {
        string Team(HttpContext context) => installation ? InstallationModelWatch.ScopeId
            : (string)context.Request.RouteValues["id"]!;

        HumanPrincipal Owner(HttpContext context, AccessSecurityStore security)
        {
            var owner = AccessSecurityEndpoints.RequireHuman(context, security);
            security.RequirePersonaOwner(owner);
            return owner;
        }

        group.MapGet("", (HttpContext context, AccessSecurityStore security, PersonaActivationStore store) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                if (installation) Owner(context, security);
                return Results.Ok(store.Instances(Team(context)));
            })).RequirePermission(installation ? IamPermissions.WorkspaceAdminister : IamPermissions.WorkspaceRead);

        group.MapGet("/{instanceId}", (string instanceId, HttpContext context, AccessSecurityStore security,
            PersonaActivationStore store) => AccessSecurityEndpoints.Execute(() =>
            {
                if (installation) Owner(context, security);
                return Results.Ok(store.RequireInstance(Team(context), instanceId));
            })).RequirePermission(installation ? IamPermissions.WorkspaceAdminister : IamPermissions.WorkspaceRead);

        if (!installation)
            group.MapGet("/{instanceId}/series", (string instanceId, string? figure, DateTimeOffset? from,
                DateTimeOffset? to, string? granularity, HttpContext context, PersonaActivationStore store,
                PersonaReportStore reports, TimeProvider time) => AccessSecurityEndpoints.Execute(() =>
            {
                var workspace = Team(context);
                var instance = store.RequireInstance(workspace, instanceId);
                var end = (to ?? time.GetUtcNow()).ToUniversalTime();
                var start = from ?? end.AddTicks(-Math.Min(end.UtcTicks, TimeSpan.FromDays(7).Ticks));
                var query = new PersonaHistoryQuery(figure, null, start, end, granularity);
                if (!PersonaHistoryPage.ValidRange(query) || figure is not null && !PersonaHistoryPage.ValidFigure(figure))
                    return Results.BadRequest(new { error = "history-query-invalid" });
                return Results.Ok(reports.ReadSeries(workspace, instance.InstanceId ?? instance.PersonaId, query));
            })).RequirePermission(IamPermissions.WorkspaceRead);

        PersonaMemoryEndpoints.Map(group, Team, Owner, projectNotes: !installation);

        group.MapPost("", (PersonaCreateRequest request, HttpContext context, AccessSecurityStore security,
            PersonaActivationStore store, InstallationModelWatch modelWatch) => AccessSecurityEndpoints.Execute(() =>
            {
                var owner = Owner(context, security);
                if (installation) modelWatch.RequireInstallationStore();
                var instance = store.Create(Team(context), request, owner);
                return Results.Created($"{context.Request.Path.Value!.TrimEnd('/')}/{instance.InstanceId}", instance);
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapPost("/{instanceId}/activate", (string instanceId, PersonaActivateRequest? request,
            HttpContext context, AccessSecurityStore security, PersonaActivationStore store) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(store.Reactivate(Team(context), instanceId,
                request ?? new(), Owner(context, security))))).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapPut("/{instanceId}/identity", (string instanceId, PersonaRenameRequest request,
            HttpContext context, AccessSecurityStore security, PersonaActivationStore store) =>
            AccessSecurityEndpoints.Execute(() =>
                Results.Ok(store.Rename(Team(context), instanceId, request, Owner(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        void Change(string action, Func<PersonaActivationStore, string, string, PersonaChangeRequest, HumanPrincipal,
            PersonaActivationV1> change)
        {
            group.MapPost("/{instanceId}/" + action, (string instanceId, PersonaChangeRequest? request,
                HttpContext context, AccessSecurityStore security, PersonaActivationStore store) => AccessSecurityEndpoints.Execute(() =>
                {
                    var owner = Owner(context, security);
                    var team = Team(context);
                    store.RequireInstance(team, instanceId);
                    return Results.Ok(change(store, team, instanceId, request ?? new(), owner));
                })).RequirePermission(IamPermissions.WorkspaceAdminister);
        }

        Change("pause", (store, team, instance, request, owner) => store.Pause(team, instance, request, owner));
        Change("resume", (store, team, instance, request, owner) => store.Resume(team, instance, request, owner));
        Change("deactivate", (store, team, instance, request, owner) => store.Deactivate(team, instance, request, owner));
        Change("retire", (store, team, instance, request, owner) => store.Retire(team, instance, request, owner));
    }

    private static void MapChange(RouteGroupBuilder personas, string action,
        Func<PersonaActivationStore, string, string, PersonaChangeRequest, HumanPrincipal, object> change)
        => personas.MapPost("/{personaId}/" + action, (string id, string personaId, PersonaChangeRequest? request,
                HttpContext context, AccessSecurityStore security, PersonaActivationStore store) =>
                AccessSecurityEndpoints.Execute(() => Results.Ok(change(store, id, personaId, request ?? new PersonaChangeRequest(),
                    AccessSecurityEndpoints.RequireHuman(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);
}

public sealed record PersonaBudgetSettings(long? PoolTokensPerWeek, int MaxOpenPerWorkspace = 2);
