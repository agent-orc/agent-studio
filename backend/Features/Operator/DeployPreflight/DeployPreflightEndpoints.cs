using AgentStudio.Integration;
using AgentStudio.Security;

namespace AgentStudio.Operator;

public sealed record DeployPlanRequest(string TargetVersion, int WindowMinutes = 30,
    bool OverrideBlocker = false, DeployOperatorRequest? OperatorRequest = null);

/// <summary>Closes admission until <c>UntilUtc</c>, or opens it again before that time.</summary>
public sealed record DeployIntegrationSwitchRequest(DateTimeOffset? UntilUtc = null, bool Open = false);

/// <summary>Preflight and switch admission for server-first updates.</summary>
public static class DeployPreflightEndpoints
{
    public static void MapDeployPreflightEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/operator");
        group.MapGet("/preflight/restart", (HttpContext context, DeployPreflightService service,
            bool? overrideBlocker) => Preflight(context, service, "restart", overrideBlocker == true))
            .RequirePermission(IamPermissions.WorkspaceRead);
        group.MapGet("/preflight/deploy", (HttpContext context, DeployPreflightService service,
            bool? overrideBlocker) => Preflight(context, service, "deploy", overrideBlocker == true))
            .RequirePermission(IamPermissions.WorkspaceRead);
        group.MapPost("/deploy/plan", async (HttpContext context, DeployPreflightService service,
            DeployPlanRequest request, CancellationToken ct) =>
        {
            if (ScopeRefusal(context) is { } scope) return scope;
            if (request.OverrideBlocker) return OverrideRequiresApproval();
            if (string.IsNullOrWhiteSpace(request.TargetVersion)
                || request.TargetVersion.Length > 64
                || request.TargetVersion.Any(char.IsControl))
                return Results.BadRequest(new { error = "invalid-target-version" });
            if (request.WindowMinutes is < 5 or > 120)
                return Results.BadRequest(new { error = "invalid-plan-window", minMinutes = 5, maxMinutes = 120 });
            var preflight = service.Check("deploy");
            if (!preflight.Allowed) return Results.Conflict(preflight);
            try
            {
                var plan = await service.PlanAsync(request.TargetVersion, request.WindowMinutes, ct);
                if (request.OperatorRequest is { } proposed)
                    plan = plan with
                    {
                        OperatorRequest = proposed,
                        EvidenceGaps = proposed.EvidenceGaps(plan.TargetVersion, plan.CreatedAtUtc),
                    };
                return Results.Ok(plan);
            }
            catch (HttpRequestException)
            {
                return Results.Json(new { error = "task-server-version-unavailable" }, statusCode: 503);
            }
        }).RequirePermission(IamPermissions.WorkspaceRead);
        group.MapPost("/deploy/integration-switch-window", (HttpContext context,
            MergeIntoDevelopRunner integration, TimeProvider time, DeployIntegrationSwitchRequest request) =>
        {
            if (ScopeRefusal(context) is { } scope) return scope;
            switch (DeploySwitchWindowPolicy.Decide(request.UntilUtc, request.Open, time.GetUtcNow()))
            {
                case DeploySwitchWindowAction.Open:
                    integration.OpenSpeculativeAdmission();
                    break;
                case DeploySwitchWindowAction.Hold:
                    integration.HoldSpeculativeAdmissionUntil(request.UntilUtc!.Value);
                    break;
                default:
                    return Results.BadRequest(new { error = "invalid-integration-switch-window" });
            }
            return Results.Ok(new { gateBusy = integration.IsMergeGateBusy });
        }).RequirePermission(IamPermissions.WorkspaceOperate);

        // SM-5 admits this T2 request only after the Owner approves the exact
        // operator-session request with a fresh step-up. An API token or a
        // direct human call has no redeemed approval and cannot override.
        group.MapPost("/preflight/{operation}/override", (HttpContext context,
            DeployPreflightService service, string operation) =>
        {
            if (operation is not ("restart" or "deploy"))
                return Results.NotFound(new { error = "unknown-preflight" });
            if (ScopeRefusal(context) is { } scope) return scope;
            if (context.Items[AccessSecurityMiddleware.OperatorApprovalItem] is not string approvalId)
                return OverrideRequiresApproval();
            var snapshot = service.Check(operation);
            return Results.Ok(new
            {
                snapshot.Operation,
                Allowed = true,
                snapshot.CheckedAtUtc,
                snapshot.Blockers,
                OverrideApprovalId = approvalId,
            });
        })
            .RequirePermission(IamPermissions.WorkspaceOperate);
    }

    private static IResult Preflight(HttpContext context, DeployPreflightService service,
        string operation, bool overrideBlocker)
    {
        if (ScopeRefusal(context) is { } scope) return scope;
        if (overrideBlocker) return OverrideRequiresApproval();
        var snapshot = service.Check(operation);
        return snapshot.Allowed ? Results.Ok(snapshot) : Results.Conflict(snapshot);
    }

    private static IResult? ScopeRefusal(HttpContext context)
        => context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
            && !ProjectAccessAuthorization.HasUnrestrictedProjectAccess(human.User)
            ? Results.Json(new { error = "installation-scope-required" }, statusCode: 403)
            : null;

    private static IResult OverrideRequiresApproval()
        => Results.Json(new { error = "override-requires-t2-request", tier = "T2",
            message = "Use the preflight override operation with an Owner approval made after step-up." }, statusCode: 403);
}
