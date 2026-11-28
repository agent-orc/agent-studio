using AgentStudio.Pipeline;

namespace AgentStudio.Tasks;

/// <summary>UTC counts from fenced worker starts and their terminal receipts.</summary>
internal sealed record IntegrationConflictRoundCounts(DateOnly Day, int Started, int Resolved, int TimedOut)
{
    internal static IntegrationConflictRoundCounts Read(
        DateOnly day, IEnumerable<IReadOnlyList<TimelineEvent>> cards)
    {
        var started = new HashSet<string>(StringComparer.Ordinal);
        var resolved = new HashSet<string>(StringComparer.Ordinal);
        var timedOut = new HashSet<string>(StringComparer.Ordinal);
        foreach (var history in cards)
        {
            var handoffs = history.Where(IsConflictHandoff)
                .Select(row => (Hash: row.Details!.GetValueOrDefault(IntegrationRecoveryBudget.HandoffPromptKey),
                    SavedAt: row.Details.GetValueOrDefault(IntegrationRecoveryBudget.HandoffSavedAtKey)))
                .Where(key => !string.IsNullOrEmpty(key.Hash) && !string.IsNullOrEmpty(key.SavedAt))
                .ToHashSet();
            if (handoffs.Count == 0)
                continue;

            var conflictAttempts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in history.Where(row => row.Kind == TimelineEventKinds.FollowUpConsumed))
            {
                if (row.RunId is not { Length: > 0 } attempt || row.Details is not { } details
                    || !handoffs.Contains((details.GetValueOrDefault("promptSha256"), details.GetValueOrDefault("savedAt"))))
                    continue;
                conflictAttempts.Add(attempt);
                if (DateOnly.FromDateTime(row.Ts) == day)
                    started.Add(attempt);
            }

            foreach (var row in history.Where(row => row.Kind == TimelineEventKinds.AgentRunFinished
                         && DateOnly.FromDateTime(row.Ts) == day))
            {
                if (row.RunId is not { } attempt || row.Details is not { } details
                    || !conflictAttempts.Contains(attempt))
                    continue;
                if (details.GetValueOrDefault("integrationConflictResolved") == "true"
                    || (details.GetValueOrDefault("status") == "done"
                        && !details.ContainsKey("deliveryStatus")
                        && !string.IsNullOrEmpty(details.GetValueOrDefault("resultSha"))))
                    resolved.Add(attempt);
                if (details.GetValueOrDefault("timedOut") == "true"
                    || (details.GetValueOrDefault("status") == "mechanicalfallback"
                        && details.GetValueOrDefault("reason")?.Contains("(resume-duration-ceiling)", StringComparison.Ordinal) == true))
                    timedOut.Add(attempt);
            }
        }
        return new(day, started.Count, resolved.Count, timedOut.Count);
    }

    private static bool IsConflictHandoff(TimelineEvent row)
        => row.Kind == TimelineEventKinds.IntegrationRecoveryQueued
            && row.Details is { } details
            && (!string.IsNullOrWhiteSpace(details.GetValueOrDefault("conflictedFiles"))
                || details.GetValueOrDefault("reason") == AcceptedIntegrationFailureCodes.MergeConflict);
}
