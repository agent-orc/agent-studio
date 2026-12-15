using AgentStudio.DecisionRecords;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

public sealed partial class TeamMemberActivationStore
{
    /// <summary>
    /// AGT-4984 (owner decision E59): saves an accepted People partner proposal as a settings
    /// change of the member. The save appends a history event with the deciding actor, so the
    /// settings revision it records becomes one change record of that actor. A proposal whose
    /// change is already in effect saves nothing.
    /// </summary>
    internal TeamMemberActivationV1 ApplyProposal(string workspaceId, string id, StudioMemberProposal proposal,
        string ownerId, string actor, string reason)
    {
        _security.RequireTeamMemberOwner(ownerId);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var current = ActivationOf(state, id) ?? throw NotActive();
            RequireNormalLifecycle(current);
            if (current.Steering is not null) throw SteeringReactivationRequired();
            if (current.State is TeamMemberStates.Inactive or TeamMemberStates.Retired) throw NotActive();
            var settings = Proposed(current.Settings, proposal);
            if (settings == current.Settings) return current;
            var (attributes, allowance, scope) = Effective(current.Descriptor, settings, "invalid-member-proposal", ProjectId(current.Place));
            var now = Now;
            var revision = current.ActivationRevision + 1;
            var changed = current with
            {
                ActivationRevision = revision, Settings = settings, Attributes = attributes, Allowance = allowance, Scope = scope,
                Operations = TeamMemberAutonomy.Grantable(current.Descriptor, attributes.Autonomy),
                History = [.. current.History, new TeamMemberActivationEventV1(now, actor, "proposal", current.State,
                    revision, current.DescriptorRevision, current.DescriptorDigest, Reason(reason))],
            };
            _security.ActivateTeamMemberPrincipal(state.WorkspaceId, changed, ownerId);
            SaveLocked(state with { Activations = Replace(state.Activations, changed) });
            _security.AppendTeamMemberAudit(ownerId, "team-member.proposal.apply", state.WorkspaceId, id,
                new { revision, proposal.Kind, proposal.ModelCategory, proposal.SessionsPerWeek, proposal.ExcludedSources, actor });
            return changed;
        }
    }

    private static TeamMemberActivationSettingsV1 Proposed(TeamMemberActivationSettingsV1 settings, StudioMemberProposal proposal)
    {
        switch (proposal.Kind)
        {
            case "model" when proposal.ModelCategory is { } category:
                var attributes = settings.Attributes ?? new TeamMemberAttributesOverrideV1();
                return attributes.ModelCategory == category ? settings
                    : settings with { Attributes = attributes with { ModelCategory = category } };
            case "cadence" when proposal.SessionsPerWeek is { } sessions:
                var allowance = settings.Allowance ?? new TeamMemberAllowanceOverrideV1();
                return allowance.SessionsPerWeek == sessions ? settings
                    : settings with { Allowance = allowance with { SessionsPerWeek = sessions } };
            case "trim-sources" when proposal.ExcludedSources is { Count: > 0 } kinds:
                var scope = settings.Scope ?? new TeamMemberScopeNarrowingV1();
                var excluded = (scope.ExcludedSources ?? []).Union(kinds, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                return scope.ExcludedSources?.SequenceEqual(excluded) == true ? settings
                    : settings with { Scope = scope with { ExcludedSources = excluded } };
            default:
                throw new SecurityOperationException(400, "invalid-member-proposal", "This proposal names no settings change.");
        }
    }
}
