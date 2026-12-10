using AgentStudio.Cli;
using AgentStudio.Registry;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Security;
using AgentStudio.TaskServer;

namespace AgentStudio.Operator;

internal static class OperatorAdmissionEndpoints
{
    internal static IServiceCollection AddOperatorAdmission(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton<OperatorAdmissionJournal>();
        services.AddSingleton<OperatorAdmissionCases>();
        services.AddSingleton<OperatorFamilyAuthority>();
        services.AddSingleton<OperatorFamilyEffects>();
        if (ArtifactRetryEffect.ConfiguredDirectory(config) is not null)
            services.AddSingleton<IOperatorFamilyEffect, ArtifactRetryEffect>();
        services.AddSingleton<OperatorFamilyReviewService>();
        services.AddSingleton<OperatorAdmissionService>();
        services.AddSingleton<ActiveBatchMemberGuard>();
        services.AddSingleton<FailureRecoveryJournal>();
        services.AddSingleton<FailureRecoveryHandoff>();
        services.AddSingleton<IOperatorFamilyEffect>(provider => provider.GetRequiredService<FailureRecoveryHandoff>());
        services.AddSingleton<ConfirmedRouteRequests>();
        services.AddSingleton<IQuotaChangePolicyStore>(sp => sp.GetRequiredService<ModelSelectionPolicyStore>());
        services.AddSingleton<IQuotaChangeEvidence>(sp => sp.GetRequiredService<QuotaService>());
        services.AddSingleton<QuotaChangeAdapter>();
        services.AddSingleton<CapacityTrialAdapter>();
        services.AddSingleton<CapacityTrialEvidence>();
        services.AddHostedService<CapacityTrialMonitor>();
        return services;
    }

    internal static void MapOperatorAdmission(this WebApplication app)
    {
        var routes = app.MapGroup("/api/projects/{project}/operator-admission/{family}")
            .WithMetadata(new OperatorAdmissionRoute());

        routes.MapPost("/preview", (HttpContext ctx, string project, string family, OperatorPreviewRequest request,
            OperatorAdmissionService service, OperatorFamilyAuthority authority) =>
            Scoped(ctx, project, IamPermissions.ProjectCardsWrite, async scope =>
            {
                var principal = ctx.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] as ServiceAccountPrincipal;
                if (principal is not null && !authority.CanRequest(scope, family, principal)) return Results.StatusCode(403);
                if (principal is null && ctx.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal)
                    return Results.Unauthorized();
                return Results.Ok(await service.PreviewAsync(scope, family, request,
                    new(OperatorEndpoints.Actor(ctx), principal?.AccountId), ctx.RequestAborted));
            })).RequirePermission(IamPermissions.ProjectCardsWrite);

        routes.MapGet("/review", (HttpContext ctx, string project, string family, string? host, OperatorFamilyReviewService service) =>
            Scoped(ctx, project, IamPermissions.ProjectCardsReview, async scope =>
                Results.Ok(await service.ReviewAsync(scope, Family(family), host, ctx.RequestAborted))))
            .RequirePermission(IamPermissions.ProjectCardsReview);

        routes.MapGet("/state", (HttpContext ctx, string project, string family, OperatorFamilyReviewService service) =>
            Scoped(ctx, project, IamPermissions.ProjectCardsReview, scope =>
                Task.FromResult(Results.Ok(new { family = Family(family).Id, status = service.Current(scope, Family(family)) }))))
            .RequirePermission(IamPermissions.ProjectCardsReview);

        routes.MapPost("/rating", (HttpContext ctx, string project, string family, OperatorCaseRatingRequest request,
            OperatorFamilyReviewService service) => Owner(ctx, project, IamPermissions.ProjectCardsReview,
            async (scope, owner) => Results.Ok(await service.RateAsync(scope, Family(family), request, owner, ctx.RequestAborted))))
            .RequirePermission(IamPermissions.ProjectCardsReview);

        routes.MapPost("/enable", (HttpContext ctx, string project, string family, OperatorFamilyIssueRequest request,
            OperatorFamilyReviewService service) => Owner(ctx, project, IamPermissions.ProjectSettingsWrite,
            async (scope, owner) => Results.Ok(await service.IssueAsync(scope, Family(family), request, owner, ctx.RequestAborted))))
            .RequirePermission(IamPermissions.ProjectSettingsWrite);

        routes.MapPost("/disable", (HttpContext ctx, string project, string family, OperatorFamilyStopRequest request,
            OperatorFamilyReviewService service) => Owner(ctx, project, IamPermissions.ProjectSettingsWrite,
            (scope, owner) => Task.FromResult(Results.Ok(service.Disable(scope, Family(family), request, owner)))))
            .RequirePermission(IamPermissions.ProjectSettingsWrite);

        var recovery = app.MapGroup("/api/projects/{project}/operator-recovery");
        var observe = recovery.MapPost("/observe", (HttpContext ctx, string project, FailureRecoveryRequest request,
            FailureRecoveryHandoff handoff) => Owner(ctx, project, IamPermissions.ProjectRunsOperate,
            async (scope, _) => RecoveryResult(await handoff.ObserveAsync(scope, request,
                OperatorEndpoints.Actor(ctx), ctx.RequestAborted))))
            .RequirePermission(IamPermissions.ProjectRunsOperate);
        AgentStudio.Security.PublicDemo.PublicDemoExecutionEndpointExtensions.WithPublicDemoExecutionDenied(observe, ExecutionAdmissionPath.PostStep);
        recovery.MapPost("/{key}/withdraw", (HttpContext ctx, string project, string key, FailureRecoveryHandoff handoff)
            => Owner(ctx, project, IamPermissions.ProjectRunsOperate,
                (scope, _) => Task.FromResult(RecoveryResult(handoff.Withdraw(scope, key)))))
            .RequirePermission(IamPermissions.ProjectRunsOperate);
        var routeChanges = app.MapGroup("/api/projects/{project}/operator-admission/route-change/requests")
            .WithMetadata(new OperatorAdmissionRoute());
        routeChanges.MapPost("/", (HttpContext ctx, string project, ScopedRoutePreview request, ConfirmedRouteRequests service) =>
            Scoped(ctx, project, IamPermissions.ProjectRunsOperate, scope =>
            {
                if (ctx.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal
                    && ctx.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not
                        (ServiceAccountPrincipal { Operator: not null } or ServiceAccountPrincipal { Origin: ServiceAccountOrigins.ApiToken }))
                    return Task.FromResult(Results.StatusCode(403));
                return Task.FromResult(Results.Ok(service.Describe(service.Preview(scope, request,
                    OperatorEndpoints.Actor(ctx), ctx.RequestAborted))));
            })).RequirePermission(IamPermissions.ProjectRunsOperate);
        routeChanges.MapGet("/{id:guid}", (HttpContext ctx, string project, Guid id, string? reviewAttemptId,
            ConfirmedRouteRequests service) => Scoped(ctx, project, IamPermissions.ProjectRunsOperate,
                scope => Task.FromResult(Results.Ok(service.Get(scope, id, reviewAttemptId)))))
            .RequirePermission(IamPermissions.ProjectRunsOperate);
        routeChanges.MapPost("/{id:guid}/{operation}", (HttpContext ctx, string project, Guid id, string operation,
            RouteConfirmation confirmation, ConfirmedRouteRequests service) =>
            Scoped(ctx, project, IamPermissions.ProjectRunsOperate, scope =>
            {
                var policy = ctx.Items[AccessSecurityMiddleware.OperatorPolicyItem] as OperatorPolicyDecision;
                var owner = ctx.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is null
                    ? ctx.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal : null;
                string? approval = null;
                string? approver = owner?.User.Id;
                if (owner is null && policy is { Admitted: true, ApprovedBy: { } by, ApprovalId: { } redeemed,
                    Operation.Id: OperatorOperationIds.RouteRequestApply }
                    && ctx.Items[AccessSecurityMiddleware.OperatorApprovalItem] as string == redeemed)
                {
                    approval = redeemed;
                    approver = by;
                }
                // AGT-4747: at level free the Owner's level stands in for a per-request
                // approval; the route change names the Owner who delegated the token or session.
                else if (owner is null && policy is { Admitted: true, ApprovalId: null, Level: OperatorConfirmationLevels.Free,
                    Operation.Id: OperatorOperationIds.RouteRequestApply }
                    && ctx.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal delegated)
                    approver = delegated.Operator?.OwnerId ?? delegated.CreatedBy;
                if (approver is null) return Task.FromResult(Results.StatusCode(403));
                var result = service.Apply(scope, id, operation, confirmation, approver, approval, owner, ctx.RequestAborted);
                return Task.FromResult(Results.Json(result, statusCode: result.Status == "applied" ? 200 : 409));
            })).RequirePermission(IamPermissions.ProjectRunsOperate);
        routes.MapGet("/permits/{permit:guid}/capacity-trial", (HttpContext ctx, string project, string family, Guid permit,
            CapacityTrialAdapter capacity) => CapacityOwner(ctx, project, family, (_, scope) =>
            Task.FromResult(Results.Ok(capacity.Receipt(capacity.Find(scope, permit))))))
            .RequirePermission(IamPermissions.ProjectSettingsWrite);
        MapCapacityConfirmation(routes, "confirm-capacity-trial", restore: false);
        MapCapacityConfirmation(routes, "restore-capacity-trial", restore: true);

        MapEffect(routes, "apply", undo: false);
        MapEffect(routes, "undo", undo: true);
    }

    private static IResult RecoveryResult(FailureRecoveryReceipt receipt) =>
        Results.Json(receipt, statusCode: receipt.Status == "conflict" ? 409 : 200);

    private static void MapCapacityConfirmation(RouteGroupBuilder routes, string action, bool restore) =>
        routes.MapPost("/permits/{permit:guid}/" + action, (HttpContext ctx, string project, string family, Guid permit,
            CapacityTrialConfirmation confirmation, CapacityTrialAdapter capacity) => CapacityOwner(ctx, project, family,
            async (owner, scope) =>
            {
                var trial = restore
                    ? await capacity.RestoreAsync(scope, permit, confirmation, owner, ctx.RequestAborted)
                    : await capacity.ApplyAsync(scope, permit, confirmation, owner, ctx.RequestAborted);
                return Results.Ok(capacity.Receipt(trial));
            })).RequirePermission(IamPermissions.ProjectSettingsWrite);

    private static Task<IResult> CapacityOwner(HttpContext ctx, string project, string family,
        Func<HumanPrincipal, OperatorFamilyScope, Task<IResult>> action) =>
        Owner(ctx, project, IamPermissions.ProjectSettingsWrite, (scope, owner) =>
        {
            if (family != OperatorFamilyCatalog.Capacity) return Task.FromResult(Results.NotFound());
            if (ctx.Items[AccessSecurityMiddleware.RequestAccessItem] is not RequestAccess access ||
                !access.Allows(IamPermissions.WorkspaceSettingsWrite, PermissionTarget.WorkspaceWide))
                return Task.FromResult(Results.StatusCode(403));
            return action(owner, scope);
        });

    private static void MapEffect(RouteGroupBuilder routes, string action, bool undo)
        => routes.MapPost("/permits/{permit:guid}/" + action, (HttpContext ctx, string project, string family, Guid permit,
            OperatorAdmissionService service) => Owner(ctx, project, IamPermissions.ProjectRunsOperate, async (scope, owner) =>
        {
            var receipt = await service.ApplyAsync(scope, family, permit, undo, owner.User.Id, ctx.RequestAborted);
            return Results.Json(receipt, statusCode: receipt.Status switch
            {
                "applied" => 200,
                "pending" => 202,
                _ => 409,
            });
        })).RequirePermission(IamPermissions.ProjectRunsOperate);

    private static OperatorFamilyDefinition Family(string family) => OperatorFamilyCatalog.Find(family)
        ?? throw new OperatorAdmissionException(404, "operation-not-catalogued");

    private static Task<IResult> Owner(HttpContext ctx, string project, string permission,
        Func<OperatorFamilyScope, HumanPrincipal, Task<IResult>> action) =>
        Scoped(ctx, project, permission, scope =>
        {
            if (ctx.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not null ||
                ctx.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal owner)
                throw new OperatorAdmissionException(403, "owner-required");
            ctx.RequestServices.GetRequiredService<OperatorFamilyAuthority>().RequireOwner(owner);
            return action(scope, owner);
        });

    private static async Task<IResult> Scoped(HttpContext ctx, string project, string permission,
        Func<OperatorFamilyScope, Task<IResult>> action)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var registry = ctx.RequestServices.GetRequiredService<ProjectRegistry>();
        var record = registry.FindByIdOrDisplayName(project) ?? registry.FindByShortCode(project);
        if (record is null || record.Archived) return Results.NotFound();
        if (!ProjectAccessAuthorization.AllowsTasks(ctx, [record.Id], permission, registry))
            return Results.StatusCode(403);
        try { return await action(new(record.WorkspaceId, record.Id)); }
        catch (OperatorAdmissionException error) { return Error(error.Status, error.Code); }
        catch (OperatorCaseException error) { return Error(error.Status, error.Code); }
        catch (SecurityOperationException error) { return Error(error.Status, error.Code); }
    }

    private static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);
}

internal sealed class OperatorAdmissionRoute;
