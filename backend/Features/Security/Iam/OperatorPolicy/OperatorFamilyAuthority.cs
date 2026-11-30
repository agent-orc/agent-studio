using AgentStudio.Operator;
using AgentStudio.Personas;

namespace AgentStudio.Security;

internal sealed class OperatorFamilyAuthority(AccessSecurityStore security, PersonaActivationStore personas)
{
    internal void RequireOwner(HumanPrincipal owner) => security.RequirePersonaOwner(owner);

    internal void ConfirmIssue(HumanPrincipal owner) => security.ConsumePersonaActivationStepUp(owner);

    internal StandingGrant? CurrentGrant(OperatorFamilyScope scope, OperatorFamilyDefinition family, string? host, string? pinnedGrant = null,
        string? issuer = null)
    {
        var activation = FleetActivation(scope);
        if (activation is not { State: PersonaStates.Active } ||
            !PersonaGroundsPolicy.AllowsProject(activation, scope.Project, scope.Project) ||
            !PersonaGroundsPolicy.AllowsArea(activation, family.CaseFamily) ||
            host is not null && !PersonaGroundsPolicy.AllowsHost(activation, host)) return null;
        return security.CurrentFleetFamilyGrant(scope, pinnedGrant, issuer);
    }

    internal bool CanRequestHost(OperatorFamilyScope scope, string host)
        => FleetActivation(scope) is { } activation && PersonaGroundsPolicy.AllowsHost(activation, host);

    private PersonaActivationV1? FleetActivation(OperatorFamilyScope scope) =>
        personas.List(scope.Workspace).Personas.SingleOrDefault(row => row.Id == FleetOperatorPolicy.RoleId)?.Activation;

    internal bool CanRequest(OperatorFamilyScope scope, string familyId, ServiceAccountPrincipal actor)
    {
        if (actor is not { Origin: ServiceAccountOrigins.Persona, PersonaId: FleetOperatorPolicy.RoleId }
            || actor.PersonaWorkspaceId != scope.Workspace || actor.OccurrenceId is null
            || !security.PersonaProjectsCover(actor.AccountId, [scope.Project], StringComparer.Ordinal.Equals)) return false;
        var activation = FleetActivation(scope);
        return activation is not null && FleetOperatorPolicy.Observes(activation)
            && (OperatorFamilyCatalog.Find(familyId) is not { } family
                || PersonaGroundsPolicy.AllowsArea(activation, family.CaseFamily));
    }
}

public sealed partial class AccessSecurityStore
{
    // The existing publication grant is an activation/revocation fence. It
    // confers no effect authority. Only a separately issued family can do so.
    internal StandingGrant? CurrentFleetFamilyGrant(OperatorFamilyScope scope, string? pinnedGrant, string? issuer)
    {
        if (OperatorKillRequested) return null;
        lock (_gate)
        {
            var state = StateLocked();
            var account = state.ServiceAccounts.SingleOrDefault(candidate =>
                candidate.Origin == ServiceAccountOrigins.Persona && candidate.DisabledAt is null
                && candidate.PersonaWorkspaceId == scope.Workspace && candidate.PersonaId == FleetOperatorPolicy.RoleId);
            if (account is null || account.PersonaProjects is not { } projects
                || !(projects.Contains("*") || projects.Contains(scope.Project))) return null;
            var owners = ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups);
            if (!owners.Contains(account.CreatedBy!) || issuer is not null && !owners.Contains(issuer)) return null;

            var now = Now;
            var target = new OperatorGrantTarget(Project: scope.Project);
            return state.StandingGrants.FirstOrDefault(grant =>
                grant.PrincipalId == account.Id && (pinnedGrant is null || grant.Id == pinnedGrant)
                && grant.Tier == OperatorTier.T1 && OperatorPolicy.IsLive(grant, now) && OperatorPolicy.InWindow(grant.Window, now)
                && grant.Operations.Contains(OperatorOperationIds.PersonaReportPublish)
                && OperatorPolicy.Covers(grant.Scope, target, StringComparer.Ordinal.Equals));
        }
    }
}
