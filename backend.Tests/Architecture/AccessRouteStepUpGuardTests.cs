using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// AGT-5465: the inventory of every route that changes access. Each one is
/// marked: it widens access and needs a second factor, it takes access away
/// and needs none, or it grants nothing by itself. A new route without a mark
/// fails here. <c>AccessWideningStepUpTests</c> sends every widening route of
/// this inventory that names an action of its own.
/// </summary>
[Trait("Category", "Guard")]
public sealed class AccessRouteStepUpGuardTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "access-routes-" + Guid.NewGuid().ToString("N"));

    internal enum Effect { Widens, TakesAway, GrantsNothing }

    /// <param name="Action">The confirmed action of a widening route.</param>
    /// <param name="Why">When only part of the requests widen access, or why the route grants nothing.</param>
    internal sealed record Mark(Effect Effect, string? Action = null, string? Why = null);

    private static Mark Widens(string action, string? why = null) => new(Effect.Widens, action, why);
    private static readonly Mark TakesAway = new(Effect.TakesAway);
    /// <summary>Takes access away, yet asked for a second factor before this rule and still does.</summary>
    private static Mark TakesAwayAndAsks(string action, string why) => new(Effect.TakesAway, action, why);
    private static Mark GrantsNothing(string why) => new(Effect.GrantsNothing, Why: why);

    /// <summary>Routes outside the access area that issue a credential through the same store.</summary>
    private static readonly string[] Outside = ["POST /api/v1/management/commands"];

    internal static readonly IReadOnlyDictionary<string, Mark> Inventory = new Dictionary<string, Mark>(StringComparer.Ordinal)
    {
        // Access an Owner creates or widens.
        ["POST /api/auth/confirming-devices/requests"] = GrantsNothing("Reads waiting requests after a security key assertion."),
        ["POST /api/auth/confirming-devices"] = Widens(StepUpActions.DeviceMark),
        ["DELETE /api/auth/factors/{id}"] = TakesAwayAndAsks(StepUpActions.FactorRemove, "Removing a factor changes sign-in protection."),
        ["DELETE /api/auth/confirming-devices/{id}"] = TakesAwayAndAsks(StepUpActions.DeviceRemove, "Device removal can disable the device requirement."),
        ["POST /api/auth/api-tokens"] = Widens(StepUpActions.ApiTokenCreate),
        ["POST /api/auth/users"] = Widens(StepUpActions.UserCreate),
        ["POST /api/auth/invitations"] = Widens(StepUpActions.UserInvite),
        ["PUT /api/auth/users/{id}"] = Widens(StepUpActions.UserAccessWiden, "More access or enabling; a rename, less access or disabling needs none."),
        ["POST /api/auth/users/{id}/reset-password"] = Widens(StepUpActions.UserPasswordReset),
        ["POST /api/auth/runner-enrollments"] = Widens(StepUpActions.RunnerEnrollmentCreate),
        ["POST /api/auth/runner-enrollment-requests/{id}/approve"] = Widens(StepUpActions.HostEnrollmentApprove),
        ["POST /api/auth/runners/{id}/credentials"] = Widens(StepUpActions.RunnerCredentialIssue),
        ["PUT /api/auth/runners/{id}/projects"] = Widens(StepUpActions.RunnerProjectsAdd, "More projects; fewer need none."),
        ["PUT /api/auth/runners/{id}/renewal"] = Widens(StepUpActions.RunnerRenewalEnable, "Turning renewal on; off needs none."),
        ["POST /api/v1/management/commands"] = Widens(StepUpActions.RunnerCredentialIssue, "The commands that issue an enrollment code or a runner credential."),
        ["PUT /api/auth/iam/groups/{id}"] = Widens(StepUpActions.GroupMembersAdd, "New members of a group that carries a role."),
        ["POST /api/auth/iam/bindings"] = Widens(StepUpActions.RoleBindingAdd),
        ["POST /api/auth/iam/service-accounts"] = Widens(StepUpActions.ServiceAccountCreate, "With a role; an account without one holds nothing."),
        ["POST /api/auth/iam/service-accounts/{id}/tokens"] = Widens(StepUpActions.ServiceAccountTokenCreate),
        ["POST /api/auth/iam/operator-agents"] = Widens(StepUpActions.OperatorAgentCreate, "With a role; an agent without one holds nothing."),
        ["POST /api/auth/iam/operator-agents/{id}/sessions"] = Widens(StepUpActions.OperatorSessionStart),
        ["POST /api/auth/iam/operator-agents/{id}/sessions/{sessionId}/renew"] = Widens(StepUpActions.OperatorSessionRenew),
        ["POST /api/auth/iam/operator-sign-ins/confirm"] = Widens(StepUpActions.OperatorSignInConfirm),
        ["POST /api/auth/iam/operator-agents/{id}/sessions/{sessionId}/rearm"] = Widens(StepUpActions.OperatorClassRearm),
        ["PUT /api/auth/iam/operator-agents/{id}/lifetime-limit"] = Widens(StepUpActions.AgentLifetimeLimitChange),
        ["PUT /api/auth/iam/session-limits"] = Widens(StepUpActions.SessionLimitsChange),
        ["POST /api/auth/iam/standing-grants"] = Widens(StepUpActions.StandingGrantIssue),
        ["POST /api/auth/iam/standing-grants/{id}/renew"] = Widens(StepUpActions.StandingGrantRenew),
        ["PUT /api/auth/iam/operator-confirmation-levels"] = Widens(StepUpActions.ConfirmationLevelChange),
        ["PUT /api/auth/iam/operator-confirmation-levels/{operation}"] = Widens(StepUpActions.ConfirmationLevelChange),
        ["POST /api/auth/iam/operator-approvals/decide"] = Widens(StepUpActions.OperatorApprovalDecide, "Requests at the second-factor level; a click decides the others."),
        ["POST /api/auth/iam/operator-approvals/{id}/approve"] = Widens(StepUpActions.OperatorApprovalDecide, "Requests at the second-factor level; a click decides the others."),
        ["POST /api/auth/iam/operator-batches/{id}/decide"] = Widens(StepUpActions.OperatorBatchDecide, "Batches at the second-factor level."),
        ["POST /api/auth/iam/break-glass/credential"] = Widens(StepUpActions.BreakGlassCredentialIssue),
        ["POST /api/auth/iam/break-glass/windows"] = Widens(StepUpActions.BreakGlassWindowOpen),
        ["POST /api/auth/totp/start"] = Widens(StepUpActions.AuthenticatorAdd, "On an account that has a factor; the first one has nothing to confirm with."),
        ["POST /api/auth/totp/confirm"] = Widens(StepUpActions.AuthenticatorAdd, "On an account that has a factor; the first one has nothing to confirm with."),
        ["POST /api/auth/passkeys/register-options"] = Widens(StepUpActions.PasskeyAdd, "On an account that has a factor; the first one has nothing to confirm with."),
        ["POST /api/auth/passkeys/register"] = Widens(StepUpActions.PasskeyAdd, "On an account that has a factor; the first one has nothing to confirm with."),

        // Access taken away: an emergency never waits for a code.
        ["DELETE /api/auth/api-tokens/{id}"] = TakesAway,
        ["DELETE /api/auth/iam/bindings/{id}"] = TakesAwayAndAsks(StepUpActions.RoleBindingRemove, "Protected Owners confirm binding removal."),
        ["DELETE /api/auth/iam/groups/{id}"] = TakesAway,
        ["DELETE /api/auth/iam/operator-agents/{id}"] = TakesAway,
        ["DELETE /api/auth/iam/operator-agents/{id}/devices/{deviceId}"] = TakesAway,
        ["DELETE /api/auth/iam/operator-agents/{id}/sessions/{sessionId}"] = TakesAway,
        ["DELETE /api/auth/iam/service-accounts/{id}"] = TakesAway,
        ["DELETE /api/auth/iam/service-accounts/{id}/tokens/{tokenId}"] = TakesAway,
        ["DELETE /api/auth/runner-enrollments/{id}"] = TakesAway,
        ["DELETE /api/auth/runners/{id}"] = TakesAway,
        ["DELETE /api/auth/runners/{id}/credentials/{credentialId}"] = TakesAway,
        ["DELETE /api/auth/sessions/{id}"] = TakesAway,
        ["POST /api/auth/sessions/revoke-others"] = TakesAway,
        ["POST /api/auth/logout"] = TakesAway,
        ["POST /api/auth/runner-enrollment-requests/{id}/reject"] = TakesAway,
        ["POST /api/auth/iam/standing-grants/{id}/revoke"] = TakesAway,
        ["POST /api/auth/iam/operator-sign-ins/deny"] = TakesAway,
        ["POST /api/auth/iam/elevated-sessions/end-all"] = TakesAway,
        ["POST /api/auth/iam/operator-kill-switch/end-all"] = TakesAway,
        ["POST /api/auth/iam/operator-agents/{id}/sessions/{sessionId}/kill"] = TakesAway,
        ["POST /api/auth/iam/break-glass/windows/{id}/close"] = TakesAway,
        ["DELETE /api/auth/users/{id}/sessions/{sessionId}"] = TakesAwayAndAsks(StepUpActions.SessionRevoke, "In an emergency, disabling the user ends every session without one."),
        ["POST /api/auth/users/{id}/sessions/revoke-others"] = TakesAwayAndAsks(StepUpActions.SessionRevoke, "In an emergency, disabling the user ends every session without one."),
        ["POST /api/auth/iam/operator-approvals/{id}/reject"] = TakesAwayAndAsks(StepUpActions.OperatorApprovalDecide, "Requests at the second-factor level; an undecided request lapses by itself."),

        // No access beyond what was confirmed before, or none at all.
        ["POST /api/auth/iam/groups"] = GrantsNothing("A new group carries no role; binding one is confirmed."),
        ["POST /api/auth/bootstrap"] = GrantsNothing("The first run creates its first Owner, who has no factor yet; it is closed once a user exists."),
        ["POST /api/auth/login"] = GrantsNothing("Opens a person's own access with their password and factor."),
        ["POST /api/auth/change-password"] = GrantsNothing("Replaces a person's own password against the current one."),
        ["POST /api/auth/step-up"] = GrantsNothing("Verifies the second factor itself."),
        ["POST /api/auth/passkeys/step-up-options"] = GrantsNothing("Starts the second factor itself."),
        ["POST /api/auth/passkeys/assertion-options"] = GrantsNothing("Starts a sign-in."),
        ["POST /api/auth/invite/accept"] = GrantsNothing("Redeems an invitation whose creation was confirmed."),
        ["POST /api/auth/runner-enroll"] = GrantsNothing("Redeems an enrollment code whose creation was confirmed."),
        ["POST /api/auth/runner-enrollment-request"] = GrantsNothing("Asks for access; the Owner's approval is confirmed."),
        ["POST /api/auth/runner-enrollment-request/status"] = GrantsNothing("Reads the state of a request."),
        ["POST /api/auth/runner-enrollment-request/redeem"] = GrantsNothing("Redeems a request whose approval was confirmed."),
        ["POST /api/auth/runner/renewal"] = GrantsNothing("A runner replaces its own credential with the same scopes."),
        ["POST /api/auth/operator-sign-in"] = GrantsNothing("Asks for a session; the Owner's confirmation is confirmed."),
        ["POST /api/auth/operator-sign-in/poll"] = GrantsNothing("Collects a session that was confirmed."),
        ["POST /api/auth/iam/operator-sign-ins/lookup"] = GrantsNothing("Reads a sign-in request."),
        ["POST /api/auth/operator-session/renew"] = GrantsNothing("Rotates the key of a bound session within its confirmed end."),
        ["POST /api/auth/operator-session/batches"] = GrantsNothing("Asks for a decision; the decision is confirmed."),
        ["POST /api/auth/iam/operator-kill-switch/drills"] = GrantsNothing("Proves the switch on a principal of its own that ends with the drill."),
        ["POST /api/auth/audit/verify"] = GrantsNothing("Reads the audit chain."),
        ["POST /api/auth/restore-notice/acknowledge"] = GrantsNothing("Hides a notice."),
        ["POST /api/auth/iam/operator-agents/{id}/sessions/{sessionId}/actions/{action}"] = TakesAway,
    };

    [Fact]
    public void Every_route_that_changes_access_is_marked()
    {
        var routes = AccessRoutes();
        // A scan that finds nothing would pass as well.
        Assert.True(routes.Count >= 60, $"Expected the known access routes, found {routes.Count}.");
        Assert.True(routes.All(Inventory.ContainsKey),
            "Mark each new route in Inventory: Widens (its handler spends a step-up), TakesAway, or GrantsNothing with the reason.\n  "
            + string.Join("\n  ", routes.Where(route => !Inventory.ContainsKey(route))));
        Assert.Empty(Inventory.Keys.Except(routes));
    }

    [Fact]
    public void Every_mark_is_complete()
    {
        Assert.All(Inventory.Values.Where(mark => mark.Effect == Effect.Widens), mark => Assert.Contains(mark.Action!, StepUpActions.All));
        Assert.All(Inventory.Values.Where(mark => mark.Effect == Effect.GrantsNothing), mark => Assert.False(string.IsNullOrWhiteSpace(mark.Why)));
        // Nothing is deleted into existence.
        Assert.All(Inventory.Where(entry => entry.Key.StartsWith("DELETE ", StringComparison.Ordinal)),
            entry => Assert.Equal(Effect.TakesAway, entry.Value.Effect));
    }

    private List<string> AccessRoutes()
    {
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace, ["Secrets:KeyFile"] = _workspace + ".kek",
                ["Security:Profile"] = SecurityProfiles.Networked, ["AllowedHosts"] = "studio.test",
            }));
        });
        return factory.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(route => RoutePermissionCatalog.Methods(route)
                .Where(method => method is not ("GET" or "HEAD" or "OPTIONS"))
                .Where(method => route.RoutePattern.RawText!.StartsWith("/api/auth/", StringComparison.Ordinal)
                    || RoutePermissionCatalog.Resolve(route, method)?.Permission == IamPermissions.AccessManage
                    || Outside.Contains($"{method} {route.RoutePattern.RawText}"))
                .Select(method => $"{method} {route.RoutePattern.RawText!.TrimEnd('/')}"))
            .Distinct().Order(StringComparer.Ordinal).ToList();
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true);
        File.Delete(_workspace + ".kek");
    }
}
