using AgentStudio.Operator;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

internal sealed class InstallationWardenHandoffs(InstallationModelWatch installation, AccessSecurityStore security,
    TeamMemberSchedulingService scheduling) : IOperatorDecisionFactSource
{
    public IReadOnlyList<string> Types { get; } = [OperatorDecisionTypes.WardenHandoff];

    public IReadOnlyList<OperatorDecisionFact> Collect(DateTime nowUtc)
    {
        const string role = InstallationMeasurements.OperationsRole;
        var active = installation.CurrentActivation(role);
        var principal = security.InstallationTeamMemberPrincipal(role);
        if (active is null || principal is null) return [];
        return installation.WithActiveDuty(role, active.ActivationRevision, principal, _ =>
            scheduling.Receipts(InstallationModelWatch.ScopeId)
                .Where(row => active.OwnsRecord(row.TeamMemberId, row.InstanceId) && row.ActivationRevision == active.ActivationRevision
                    && row.InstallationDuty?.Trigger is not (null or "daily"))
                .GroupBy(row => row.InstallationDuty!.Duty)
                .SelectMany(group => group.OrderBy(row => row.CreatedAtUtc).Last().InstallationDuty!.Handoffs)
                .Select(Project).ToArray()) ?? [];
    }

    internal static OperatorDecisionFact Project(WardenHandoff handoff)
    {
        var link = handoff.Owner switch
        {
            "Fleet operator" => new OperatorEvidenceLink("Execution hosts", "/workspace/settings/environment"),
            "Security officer" => new OperatorEvidenceLink("Security posture", "/workspace/settings/operations"),
            _ => new OperatorEvidenceLink("Operations backups", "/workspace/settings/operations"),
        };
        const string type = OperatorDecisionTypes.WardenHandoff;
        var episode = InstallationResearchCards.Hash($"{handoff.Condition}/{handoff.OpenedAtUtc:O}");
        return new(type, $"{type}|{episode}", null, null, handoff.Summary, handoff.OpenedAtUtc, [link],
            Title: $"{handoff.Owner} handoff");
    }
}
