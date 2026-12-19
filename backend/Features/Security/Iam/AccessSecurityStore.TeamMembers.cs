using AgentStudio.TaskServer.Contracts;
namespace AgentStudio.Security;

/// <summary>
/// The identity side of team member activation (team member team PT-1, decision
/// PT-D1). The team member store owns activations and forks; this store decides
/// who may change them and keeps the record. Activating a team member issues
/// a PT-2 standing grant, so it needs an active Owner with a fresh,
/// single-use step-up like <see cref="CreateStandingGrant"/>; pausing,
/// resuming, deactivating, and forking need the Owner only, because taking
/// authority away never waits for a second factor. Every change is written to
/// the IAM audit with target kind <c>team member</c>. PT-2 now issues the
/// principal and grant after activation consumes that step-up.
/// </summary>
public sealed partial class AccessSecurityStore
{
    public const string TeamMemberAuditTargetKind = TeamMemberDataNames.Kind;

    /// <summary>Refuses anyone but an active Owner with <c>403 owner-required</c>.</summary>
    public void RequireTeamMemberOwner(HumanPrincipal principal) => RequireTeamMemberOwner(principal.User.Id);

    internal void RequireTeamMemberOwner(string ownerId)
    {
        lock (_gate)
            RequireActiveTeamMemberOwnerLocked(StateLocked(), ownerId);
    }

    /// <summary>
    /// Admits an active Owner whose session verified a second factor within the
    /// last five minutes and consumes that step-up; otherwise refuses with
    /// <c>403 owner-required</c> or <c>403 step-up-required</c>.
    /// </summary>
    public void ConsumeTeamMemberActivationStepUp(HumanPrincipal owner) =>
        ConsumeOwnerStepUp(owner, "Verify a second factor before activating a team member.");

    internal void ConsumeOwnerStepUp(HumanPrincipal owner, string message)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveTeamMemberOwnerLocked(next, owner.User.Id);
            ConsumeStepUpLocked(next, owner, message);
            SaveLocked(next);
        }
    }

    // A benchmark placement grants roles only inside its newly provisioned project.
    internal void RequireBenchmarkOperator(string actorId)
    {
        lock (_gate) RequireBenchmarkOperatorLocked(StateLocked(), actorId);
    }

    private static void RequireBenchmarkOperatorLocked(SecurityState state, string actorId)
    {
        if (!state.Users.Any(user => user.Id == actorId && !user.Disabled)
            || !EffectiveBindings(actorId, state.RoleBindings, state.Groups).Any(binding =>
                binding.Scope.Kind == IamScopeKind.Workspace && binding.Role is IamRoles.Owner or IamRoles.Admin))
            throw new SecurityOperationException(403, "bench-operator-required", "A workspace Owner or Operator is required.");
    }

    internal void RequireActiveRouteApprover(string ownerId)
    {
        lock (_gate)
            RequireActiveTeamMemberOwnerLocked(StateLocked(), ownerId);
    }

    internal void ConsumeRouteConfirmationStepUp(HumanPrincipal owner)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveTeamMemberOwnerLocked(next, owner.User.Id);
            ConsumeStepUpLocked(next, owner, "Verify a second factor to confirm the scoped route change.");
            SaveLocked(next);
        }
    }

    /// <summary>Appends one team member change to the IAM audit and the control plane audit chain.</summary>
    public void AppendTeamMemberAudit(string actingUserId, string action, string workspaceId, string teamMemberId, object details)
    {
        lock (_gate)
            AppendIamAudit(actingUserId, action, TeamMemberAuditTargetKind, $"{workspaceId}/{teamMemberId}", details);
    }

    private static void RequireActiveTeamMemberOwnerLocked(SecurityState state, string? userId)
    {
        if (userId is null || !ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(userId))
            throw new SecurityOperationException(403, "owner-required", "Only the Owner activates and manages team members.");
    }
}
