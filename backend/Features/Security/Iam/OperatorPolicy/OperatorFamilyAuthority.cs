using AgentStudio.Operator;
using AgentStudio.TeamMembers;

namespace AgentStudio.Security;

internal sealed class OperatorFamilyAuthority(AccessSecurityStore security, TeamMemberActivationStore teamMembers)
{
    internal void RequireOwner(HumanPrincipal owner) => security.RequireTeamMemberOwner(owner);

    internal void ConfirmIssue(HumanPrincipal owner) =>
        security.ConsumeOwnerStepUp(owner, StepUpActions.OperatorFamilyEnable, "Verify a second factor before enabling an operation family.");

    internal void ConfirmCapacityTrial(HumanPrincipal owner) =>
        security.ConsumeOwnerStepUp(owner, StepUpActions.RunnerCapacityChange, "Verify a second factor before changing runner capacity.");

    internal StandingGrant? CurrentGrant(OperatorFamilyScope scope, OperatorFamilyDefinition family, string? host, string? pinnedGrant = null,
        string? issuer = null)
    {
        var activation = FleetActivation(scope);
        if (activation is not { State: TeamMemberStates.Active } ||
            !TeamMemberGroundsPolicy.AllowsProject(activation, scope.Project, scope.Project) ||
            !TeamMemberGroundsPolicy.AllowsArea(activation, family.CaseFamily) ||
            host is not null && !TeamMemberGroundsPolicy.AllowsHost(activation, host)) return null;
        return security.CurrentFleetFamilyGrant(scope, pinnedGrant, issuer);
    }

    internal Task<T> CommitAsync<T>(Func<T?> refusal, Func<Task<T>> commit, T changed, CancellationToken ct)
        where T : class => security.CommitUnderAuthorityAsync(refusal, commit, changed, ct);

    internal bool CanRequestHost(OperatorFamilyScope scope, string host)
        => FleetActivation(scope) is { } activation && TeamMemberGroundsPolicy.AllowsHost(activation, host);

    private TeamMemberActivationV1? FleetActivation(OperatorFamilyScope scope) =>
        teamMembers.List(scope.Workspace).TeamMembers.SingleOrDefault(row => row.Id == FleetOperatorPolicy.RoleId)?.Activation;

    internal bool CanRequest(OperatorFamilyScope scope, string familyId, ServiceAccountPrincipal actor)
    {
        if (actor.Origin != ServiceAccountOrigins.TeamMember
            || actor.TeamMemberWorkspaceId != scope.Workspace || actor.OccurrenceId is null
            || !security.TeamMemberProjectsCover(actor.AccountId, [scope.Project], StringComparer.Ordinal.Equals)) return false;
        var activation = FleetActivation(scope);
        return activation is not null && actor.TeamMemberId == activation.TeamMemberId && FleetOperatorPolicy.Observes(activation)
            && (OperatorFamilyCatalog.Find(familyId) is not { } family
                || TeamMemberGroundsPolicy.AllowsArea(activation, family.CaseFamily));
    }
}

public sealed partial class AccessSecurityStore
{
    // Every saved IAM or team member change, revocation included, passes this
    // fence. An admitted operator effect holds it from its final authority
    // check until the keyed receiver has committed, so a revocation either
    // lands before that check or waits until the effect is settled.
    private readonly SemaphoreSlim _authorityFence = new(1, 1);
    private long _authorityEpoch;

    internal IDisposable BeginAuthorityChange()
    {
        _authorityFence.Wait();
        return new AuthorityChange(this);
    }

    private sealed class AuthorityChange(AccessSecurityStore store) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            Interlocked.Increment(ref store._authorityEpoch);
            store._authorityFence.Release();
        }
    }

    /// <summary>
    /// Runs <paramref name="refusal"/> (the authority check, which may take
    /// the IAM and team member locks) and then <paramref name="commit"/> while no
    /// authority change can be saved. The check runs outside the fence so a
    /// change waiting on the fence while holding a store lock cannot deadlock;
    /// an epoch change between check and fence repeats the check.
    /// </summary>
    internal async Task<T> CommitUnderAuthorityAsync<T>(Func<T?> refusal, Func<Task<T>> commit, T changed,
        CancellationToken ct) where T : class
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var epoch = Interlocked.Read(ref _authorityEpoch);
            if (refusal() is { } refused) return refused;
            await _authorityFence.WaitAsync(ct);
            try
            {
                if (Interlocked.Read(ref _authorityEpoch) == epoch && !OperatorKillRequested) return await commit();
            }
            finally { _authorityFence.Release(); }
        }
        return changed;
    }

    // The existing publication grant is an activation/revocation fence. It
    // confers no effect authority. Only a separately issued family can do so.
    internal StandingGrant? CurrentFleetFamilyGrant(OperatorFamilyScope scope, string? pinnedGrant, string? issuer)
    {
        if (OperatorKillRequested) return null;
        lock (_gate)
        {
            var state = StateLocked();
            var account = state.ServiceAccounts.SingleOrDefault(candidate =>
                candidate.Origin == ServiceAccountOrigins.TeamMember && candidate.DisabledAt is null
                && candidate.TeamMemberWorkspaceId == scope.Workspace && candidate.TeamMemberRoleId == FleetOperatorPolicy.RoleId);
            if (account is null || account.TeamMemberProjects is not { } projects
                || !(projects.Contains("*") || projects.Contains(scope.Project))) return null;
            var owners = ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups);
            if (!owners.Contains(account.CreatedBy!) || issuer is not null && !owners.Contains(issuer)) return null;

            var now = Now;
            var target = new OperatorGrantTarget(Project: scope.Project);
            return state.StandingGrants.FirstOrDefault(grant =>
                grant.PrincipalId == account.Id && (pinnedGrant is null || grant.Id == pinnedGrant)
                && grant.Tier == OperatorTier.T1 && OperatorPolicy.IsLive(grant, now) && OperatorPolicy.InWindow(grant.Window, now)
                && grant.Operations.Contains(OperatorOperationIds.TeamMemberReportPublish)
                && OperatorPolicy.Covers(grant.Scope, target, StringComparer.Ordinal.Equals));
        }
    }
}
