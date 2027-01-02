using System.Text.Json;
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

    internal bool IsActiveOwner(string userId)
    {
        lock (_gate)
        {
            var state = StateLocked();
            return ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(userId);
        }
    }

    internal void RequireTeamMemberOwner(string ownerId)
    {
        lock (_gate)
            RequireActiveTeamMemberOwnerLocked(StateLocked(), ownerId);
    }

    /// <summary>
    /// Admits an active Owner whose session verified a second factor within the
    /// last five minutes for this exact request and consumes that step-up;
    /// otherwise refuses with <c>403 owner-required</c>,
    /// <c>403 step-up-required</c>, or <c>403 step-up-other-action</c>.
    /// </summary>
    public void ConsumeTeamMemberActivationStepUp(HumanPrincipal owner) =>
        ConsumeOwnerStepUp(owner, StepUpActions.TeamMemberChange, "Verify a second factor before activating a team member.");

    internal void ConsumeOwnerStepUp(HumanPrincipal owner, string action, string message)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveTeamMemberOwnerLocked(next, owner.User.Id);
            ConsumeStepUpLocked(next, owner, action, message);
            SaveLocked(next);
        }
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
            ConsumeStepUpLocked(next, owner, StepUpActions.RouteChangeConfirm, "Verify a second factor to confirm the scoped route change.");
            SaveLocked(next);
        }
    }

    /// <summary>Appends one team member change to the IAM audit and the control plane audit chain.</summary>
    public void AppendTeamMemberAudit(string actingUserId, string action, string workspaceId, string teamMemberId, object details,
        string? timelineActor = null)
    {
        lock (_gate)
            AppendIamAudit(actingUserId, action, TeamMemberAuditTargetKind, $"{workspaceId}/{teamMemberId}", details,
                timelineActor: timelineActor);
    }

    /// <summary>Appends a team member audit row unless the same action already has a row with this target and these details.</summary>
    internal void AppendTeamMemberAuditOnce(string actingUserId, string action, string workspaceId, string teamMemberId, object details,
        string? timelineActor = null)
    {
        lock (_gate)
        {
            var target = $"{TeamMemberAuditTargetKind}:{workspaceId}/{teamMemberId}";
            var digest = ControlPlaneAuditLog.Sha256Hex(JsonSerializer.Serialize(details));
            if (ControlPlaneAudit.ReadNewest(entry => entry.Stream == ControlPlaneAuditStreams.Iam && entry.Operation == action
                    && entry.Target == target && entry.ParameterDigest == digest, 1).Count != 0) return;
            AppendTeamMemberAudit(actingUserId, action, workspaceId, teamMemberId, details, timelineActor);
        }
    }

    /// <summary>Appends one change of a card's decision record to the IAM audit and the control plane audit chain.</summary>
    /// <param name="actor">The timeline actor, for example <c>human:first.owner</c>.</param>
    internal void AppendCardAudit(string actor, string action, string cardKey, object details)
    {
        lock (_gate)
            AppendIamAudit(actor, action, "card", cardKey, details, timelineActor: actor);
    }

    private static void RequireActiveTeamMemberOwnerLocked(SecurityState state, string? userId)
    {
        if (userId is null || !ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(userId))
            throw new SecurityOperationException(403, "owner-required", "Only the Owner activates and manages team members.");
    }
}
