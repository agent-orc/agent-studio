using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5247, QD-D7 option A: the Quota steward in the Operations aspect chooses within the moves a
/// distribution round allows. From A1 on it holds <see cref="Apply"/> for the round's allowed moves only;
/// <see cref="Escalate"/> is a T2 referral to the Owner and is never granted to the member.
/// </summary>
internal static class QuotaStewardRole
{
    internal const string Id = "quota-steward";
    internal const string Apply = OperatorOperationIds.DistributionApply;
    internal const string Escalate = OperatorOperationIds.DistributionEscalate;
    /// <summary>The typed proposal kind the team decision coordinator accepts from the steward.</summary>
    internal const string ProposalKind = "distribution.plan";
    /// <summary>Reference prefix of the run trigger a waiting team round raises for the steward.</summary>
    internal const string TriggerPrefix = "distribution.round:";
    internal const string Area = "quota.distribution";
    internal const string SourceKind = "distribution-round";
    internal const string ReportTemplate = "quota-steward-v1";

    internal static readonly IReadOnlyList<string> Operations = [Apply, Escalate];

    internal static bool Is(TeamMemberActivationV1 activation) => (activation.RoleId ?? activation.Descriptor.Id) == Id;
}
