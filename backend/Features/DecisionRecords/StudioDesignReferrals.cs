using System.Diagnostics.CodeAnalysis;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.DecisionRecords;

internal sealed class StudioDesignReferrals(ProjectRegistry projects, TaskScannerService scanner,
    DesignReviewDecisions decisions, AttemptAuthorityService authority)
{
    internal IEnumerable<StudioDecisionRecord> Current(IEnumerable<StudioDecisionRecord> visible)
    {
        var referrals = visible.Where(DesignReferralPolicy.IsCandidate)
            .GroupBy(record => (record.Project, CardKey: record.Places.CardKeys[0]));

        // Several deliveries can have open records. Read the indexed card and its acceptance blockers once.
        foreach (var group in referrals)
        {
            if (projects.FindByIdOrDisplayName(group.Key.Project) is not { } project) continue;
            var card = scanner.FindPublishedJob(group.Key.CardKey, project.StorageLocation);
            if (!DesignReferralPolicy.CanAwaitAcceptance(card)) continue;

            var blockers = decisions.ForDelivery(card, authority);
            foreach (var record in group)
                if (DesignReferralPolicy.IsCurrentBlocker(record.Id, blockers))
                    yield return record;
        }
    }
}

internal static class DesignReferralPolicy
{
    internal static bool IsCandidate(StudioDecisionRecord record) =>
        record.Places.CardKeys is [var key] && !string.IsNullOrWhiteSpace(key)
        && record.Timeline.Count > 0 && record.EscalatedToOwner() && record.Status == StudioDecisionStatuses.Open
        && DesignReviewDecisions.Blocks(record);

    internal static bool CanAwaitAcceptance([NotNullWhen(true)] TaskInfo? card) =>
        card is { State: not (TaskStates.Completed or TaskStates.Archive) };

    internal static bool IsCurrentBlocker(string id, IReadOnlyList<TaskDesignDecision> blockers) =>
        blockers.Any(item => item.BlocksAcceptance && item.Id == id);
}
