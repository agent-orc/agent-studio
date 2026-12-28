using AgentStudio.Security;
using AgentStudio.Shared;

namespace AgentStudio.TeamMembers;

public sealed partial class TeamMemberActivationStore
{
    /// <summary>The actor of a change Studio makes by itself.</summary>
    internal const string StudioActor = "studio";

    /// <summary>
    /// AGT-5654: moves every live catalogue activation of the workspace whose newer role revision
    /// changes only knowledge to that revision. State, shadow period, grants and the values the
    /// member runs with stay. Repeating it writes nothing. Returns the members it moved.
    /// </summary>
    internal IReadOnlyList<TeamMemberActivationV1> TakeOverKnowledge(string workspaceId)
    {
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspaceId));
            var now = Now;
            var moved = new List<(TeamMemberActivationV1 Before, TeamMemberActivationV1 After, string[] Fields)>();
            foreach (var activation in state.Activations)
            {
                if (NewerRole(state, activation) is not { } role || activation.Steering is not null) continue;
                var change = RoleChange(activation, role.Descriptor);
                if (change.Kind != TeamMemberRoleChanges.Knowledge) continue;
                var fields = change.Fields.Select(field => field.Field).ToArray();
                // A rebalanced allowance is not part of the settings, so the running values stay as they are.
                var next = RunRole(activation, role.Descriptor, role.Digest, now,
                    StudioActor, TeamMemberActivationEventV1.Adopted, null) with
                {
                    Attributes = activation.Attributes, Allowance = activation.Allowance, Scope = activation.Scope,
                    Operations = activation.Operations,
                };
                next = next with { History = [.. activation.History, next.History[^1] with
                    { PreviousRevision = activation.DescriptorRevision, ChangedFields = fields }] };
                moved.Add((activation, next, fields));
            }
            if (moved.Count == 0) return [];

            // The principal copy of the text is written first: a stop before the save repeats both.
            foreach (var (_, after, _) in moved) _security.DescribeTeamMemberPrincipal(state.WorkspaceId, after);
            SaveLocked(state with { Activations = moved.Aggregate(state.Activations, (rows, move) => Replace(rows, move.After)) });
            foreach (var (before, after, fields) in moved)
            {
                try
                {
                    _security.AppendTeamMemberAudit(StudioActor, "team-member.adopt", state.WorkspaceId, after.InstanceId ?? after.TeamMemberId, new
                    {
                        source = after.Source, previousRevision = before.DescriptorRevision, descriptorRevision = after.DescriptorRevision,
                        descriptorDigest = after.DescriptorDigest, activationUpdated = true, changedFields = fields,
                    }, timelineActor: StudioActor);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    SilentCatch.Warn(ex, "Could not mirror the committed role revision to the IAM audit.");
                }
            }
            return moved.Select(move => move.After).ToArray();
        }
    }

    /// <summary>The fields of the newer catalogue revision that wait for the Owner; null when none do.</summary>
    private IReadOnlyList<TeamMemberRoleFieldChange>? OwnerFields(TeamMemberWorkspaceStateV1 state, TeamMemberActivationV1 activation)
        => NewerRole(state, activation) is { } role
            && RoleChange(activation, role.Descriptor) is { Kind: TeamMemberRoleChanges.NeedsOwner } change ? change.Fields : null;

    /// <summary>The catalogue role as this live activation would run it, when that differs from what it runs.</summary>
    private (TeamMemberDescriptorV1 Descriptor, string Digest)? NewerRole(TeamMemberWorkspaceStateV1 state, TeamMemberActivationV1 activation)
    {
        if (activation.Source != TeamMemberSources.Catalogue || !IsLive(activation)
            || Catalogue(state).Find(activation.RoleId ?? activation.Descriptor.Id) is not { } entry) return null;
        var role = RoleOf(activation, entry.Descriptor, entry.Digest);
        return role.Digest == activation.DescriptorDigest ? null : role;
    }

    private static bool IsLive(TeamMemberActivationV1 activation)
        => activation.State is not (TeamMemberStates.Inactive or TeamMemberStates.Retired);

    /// <summary>A hire keeps the rhythm and thinking level it was hired with.</summary>
    private static (TeamMemberDescriptorV1 Descriptor, string Digest) RoleOf(TeamMemberActivationV1 activation,
        TeamMemberDescriptorV1 descriptor, string digest)
    {
        if (activation.Hiring is not { } hire) return (descriptor, digest);
        var hired = hire.Apply(descriptor);
        return (hired, TeamMemberDescriptorDigest.Compute(hired));
    }

    private TeamMemberRoleChange RoleChange(TeamMemberActivationV1 activation, TeamMemberDescriptorV1 next)
    {
        try { return TeamMemberRoleChanges.Compare(WithSettings(activation, activation.Descriptor), WithSettings(activation, next)); }
        catch (SecurityOperationException)
        {
            // The Owner's settings do not fit one of the revisions, so an adoption is the Owner's to resolve.
            var change = TeamMemberRoleChanges.Compare(activation.Descriptor, next);
            return change.Kind == TeamMemberRoleChanges.NeedsOwner ? change
                : new(TeamMemberRoleChanges.NeedsOwner, [new(TeamMemberRoleChanges.SettingsField, null, null)]);
        }
    }

    private TeamMemberDescriptorV1 WithSettings(TeamMemberActivationV1 activation, TeamMemberDescriptorV1 descriptor)
    {
        var (settings, attributes, allowance, scope) = SettingsFor(activation, descriptor);
        return descriptor with
        {
            Attributes = attributes, Budget = allowance, Scope = scope,
            Model = descriptor.Model with { CapabilityClass = settings.Attributes?.ModelCategory ?? descriptor.Model.CapabilityClass },
        };
    }

    /// <summary>The Owner's settings of an activation, applied to a role revision.</summary>
    private (TeamMemberActivationSettingsV1 Settings, TeamMemberAttributesV1 Attributes, TeamMemberBudgetV1 Allowance, TeamMemberScopeV1 Scope)
        SettingsFor(TeamMemberActivationV1 activation, TeamMemberDescriptorV1 descriptor)
    {
        var settings = activation.Settings;
        if (activation.Place is not { Kind: TeamMemberPlaces.Project } place)
        {
            var (attributes, allowance, scope) = Effective(descriptor, settings, "adopt-conflict");
            return (settings, attributes, allowance, scope);
        }
        settings = settings with { Scope = BindProject(descriptor, settings.Scope is { } saved
            ? saved with { Projects = null } : null, place.Id, _findProject(place.Id)?.DisplayName) };
        var bound = Effective(descriptor, settings, "adopt-conflict", place.Id);
        return (settings, bound.Item1, bound.Item2, bound.Item3 with { Projects = [place.Id] });
    }

    /// <summary>The activation on a role revision, with snapshot, digest, the Owner's settings and one history event.</summary>
    private TeamMemberActivationV1 RunRole(TeamMemberActivationV1 activation, TeamMemberDescriptorV1 descriptor, string digest,
        DateTime now, string actor, string action, string? reason)
    {
        var (settings, attributes, allowance, scope) = SettingsFor(activation, descriptor);
        var activationRevision = activation.ActivationRevision + 1;
        return activation with
        {
            ActivationRevision = activationRevision, DescriptorRevision = descriptor.Revision, DescriptorDigest = digest,
            Descriptor = descriptor, Settings = settings, Attributes = attributes, Allowance = allowance, Scope = scope,
            Operations = TeamMemberAutonomy.Grantable(descriptor, attributes.Autonomy),
            History = [.. activation.History, new TeamMemberActivationEventV1(now, actor, action,
                Project(activation, now).State, activationRevision, descriptor.Revision, digest, reason)],
        };
    }
}
