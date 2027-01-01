using AgentStudio.Deploy;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>
/// The Release manager (AGT-5140, owner decisions E1, E4 and E5): one per
/// project, it deploys. Its deploy knowledge comes from the project's
/// <see cref="ReleaseKnowledgeFile.Path"/>. It is the only team member that
/// may hold a deploy-start operation; Deployment and hosting operates.
/// </summary>
internal static class ReleaseManagerRole
{
    internal const string Id = "release-manager";
    internal const string PromoteProd = ProdPromotionPolicy.Kind;
    internal const string ReleaseBeta = BetaReleasePolicy.Kind;

    /// <summary>The release decisions; only the Release manager may hold one, through a grant of the Owner.</summary>
    internal static readonly IReadOnlyList<string> ReleaseDecisions = [PromoteProd, ReleaseBeta];

    internal const string KnowledgeArea = "deploy.knowledge";
    internal const string KnowledgeSourceKind = "deploy-knowledge";

    /// <summary>The operation that starts a deploy run through Studio.</summary>
    internal const string StartDeploy = OperatorOperationIds.StageDeploy;

    /// <summary>Operations that start or promote a deploy run; only the Release manager may hold one.</summary>
    internal static readonly IReadOnlyList<string> DeployStartOperations =
        [OperatorOperationIds.StageDeploy, OperatorOperationIds.ProductionPromote];

    internal static bool Is(TeamMemberActivationV1 activation) => (activation.RoleId ?? activation.Descriptor.Id) == Id;

    /// <summary>
    /// The responsible member of a new deploy run in <paramref name="projectId"/>:
    /// the acting team member when it is a Release manager serving that
    /// project, else the Release manager placed in the project, else one placed
    /// at the workspace whose scope covers the project. Inactive and retired
    /// members are never responsible.
    /// </summary>
    internal static TeamMemberActivationV1? Responsible(IEnumerable<TeamMemberActivationV1> instances, string projectId,
        string? actingMemberId)
    {
        var candidates = instances.Where(member => Is(member)
                && member.State is not (TeamMemberStates.Inactive or TeamMemberStates.Retired)
                && Serves(member, projectId))
            .OrderBy(member => member.Place?.Kind == TeamMemberPlaces.Project ? 0 : 1)
            .ThenBy(member => member.ActivatedAt)
            .ToArray();
        if (actingMemberId is not null && candidates.FirstOrDefault(member =>
                member.InstanceId == actingMemberId || member.TeamMemberId == actingMemberId) is { } acting)
            return acting;
        return candidates.FirstOrDefault();
    }

    private static bool Serves(TeamMemberActivationV1 member, string projectId) => member.Place switch
    {
        { Kind: TeamMemberPlaces.Project } place => string.Equals(place.Id, projectId, StringComparison.OrdinalIgnoreCase),
        { Kind: TeamMemberPlaces.Workspace } => member.Scope.Projects.Contains("*", StringComparer.Ordinal)
            || member.Scope.Projects.Contains(projectId, StringComparer.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>
    /// The member's context source for the knowledge file of one project, or
    /// null when the file is absent. The file's text is in <paramref name="knowledge"/>.
    /// </summary>
    internal static TeamMemberGroundsSourceV1? KnowledgeSource(ReleaseKnowledge knowledge, string projectName)
        => !knowledge.Exists || knowledge.Content is null ? null
            : new("deploy-knowledge:" + knowledge.ProjectId, KnowledgeSourceKind, projectName, 100,
                "Deploy knowledge of " + projectName + " (" + ReleaseKnowledgeFile.Path + ")"
                + (knowledge.MissingSections.Count == 0 ? "" : "; missing sections: " + string.Join(", ", knowledge.MissingSections)),
                false, Fingerprint: knowledge.Digest)
            {
                Area = KnowledgeArea, DocumentPath = ReleaseKnowledgeFile.Path,
            };
}

/// <summary>
/// Resolves the responsible member of a deploy run from the team member
/// activations (<see cref="IDeployResponsibleMembers"/>). The stores are
/// resolved on first use, so the Deploy feature takes no construction
/// dependency on the team member stores.
/// </summary>
internal sealed class ReleaseManagerResponsibility(IServiceProvider services) : IDeployResponsibleMembers
{
    public DeployResponsibleMember? Resolve(string project, DeployActor actor)
    {
        var projects = services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>();
        if (projects.FindByIdOrDisplayName(project) is not { } record || string.IsNullOrWhiteSpace(record.WorkspaceId))
            return null;
        var store = services.GetRequiredService<TeamMemberActivationStore>();
        var acting = actor.TeamMemberWorkspaceId == record.WorkspaceId ? actor.TeamMemberId : null;
        IReadOnlyList<TeamMemberActivationV1> instances;
        try { instances = store.Instances(record.WorkspaceId); }
        catch (SecurityOperationException ex) when (ex.Code == "workspace-not-found") { return null; }
        return ReleaseManagerRole.Responsible(instances, record.Id, acting) is { } member
            ? new(member.InstanceId ?? member.TeamMemberId, member.DisplayName ?? member.Name ?? member.Descriptor.Title)
            : null;
    }
}
