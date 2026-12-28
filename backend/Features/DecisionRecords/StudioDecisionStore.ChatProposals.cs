using AgentStudio.TeamMembers;

namespace AgentStudio.DecisionRecords;

public sealed partial class StudioDecisionStore
{
    /// <summary>The records of one kind of chat proposal, latest activity first; of one member when it is named.</summary>
    internal IReadOnlyList<StudioDecisionRecord> ChatProposals(string kind, string? member = null) =>
        ReadWhere($"""
            d.source LIKE '{TeamDecisionCoordinator.ChatProposal}:%' AND EXISTS (SELECT 1 FROM decision_steps s
                WHERE s.id = d.id AND json_extract(s.body, '$.chatProposal.kind') = $key)
            """, kind).Where(record => member is null || record.Timeline[0].TeamDecision?.MemberId == member).ToArray();
}
