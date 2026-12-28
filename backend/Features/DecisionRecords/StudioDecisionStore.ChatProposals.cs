using System.Collections.Concurrent;
using AgentStudio.TeamMembers;

namespace AgentStudio.DecisionRecords;

public sealed partial class StudioDecisionStore
{
    // The team editor writes its own decisions, so a database transaction cannot span publication.
    // Keep only live requests here. After a restart the chat's stale approval can resume as usual.
    private readonly ConcurrentDictionary<string, PresentationClaim> _presentationClaims = new(StringComparer.OrdinalIgnoreCase);

    internal IDisposable? TryClaimPresentation(string id)
    {
        var claim = new PresentationClaim(this, id);
        return _presentationClaims.TryAdd(id, claim) ? claim : null;
    }

    private sealed class PresentationClaim(StudioDecisionStore store, string id) : IDisposable
    {
        public void Dispose() => store._presentationClaims.TryRemove(new KeyValuePair<string, PresentationClaim>(id, this));
    }

    /// <summary>The records of one kind of chat proposal, latest activity first; of one member when it is named.</summary>
    internal IReadOnlyList<StudioDecisionRecord> ChatProposals(string kind, string? member = null) =>
        ReadWhere($"""
            d.source LIKE '{TeamDecisionCoordinator.ChatProposal}:%' AND EXISTS (SELECT 1 FROM decision_steps s
                WHERE s.id = d.id AND json_extract(s.body, '$.chatProposal.kind') = $key)
            """, kind).Where(record => member is null || record.Timeline[0].TeamDecision?.MemberId == member).ToArray();
}
