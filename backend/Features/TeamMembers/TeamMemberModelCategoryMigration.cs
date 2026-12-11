using TokenEconomy;

namespace AgentStudio.TeamMembers;

/// <summary>Upgrades stored descriptor snapshots once, preserving historical event fingerprints.</summary>
internal static class TeamMemberModelCategoryMigration
{
    internal static TeamMemberWorkspaceStateV1 Apply(TeamMemberWorkspaceStateV1 state)
    {
        var changed = false;
        TeamMemberDescriptorV1 Upgrade(TeamMemberDescriptorV1 descriptor)
        {
            var category = descriptor.Model.CapabilityClass switch
            {
                "balanced" => nameof(CapabilityTier.Balanced),
                "frontier" => nameof(CapabilityTier.Frontier),
                _ => null,
            };
            if (category is null) return descriptor;
            changed = true;
            return descriptor with { Model = descriptor.Model with { CapabilityClass = category } };
        }

        var activations = state.Activations.Select(activation =>
        {
            var descriptor = Upgrade(activation.Descriptor);
            return descriptor == activation.Descriptor ? activation : activation with
            {
                Descriptor = descriptor, DescriptorDigest = TeamMemberDescriptorDigest.Compute(descriptor),
            };
        }).ToArray();
        var forks = state.Forks.Select(fork => fork with
        {
            Revisions = fork.Revisions.Select(revision =>
            {
                var descriptor = Upgrade(revision.Descriptor);
                return descriptor == revision.Descriptor ? revision : revision with
                {
                    Descriptor = descriptor, Digest = TeamMemberDescriptorDigest.Compute(descriptor),
                };
            }).ToArray(),
        }).ToArray();
        return changed ? state with { Activations = activations, Forks = forks } : state;
    }
}
