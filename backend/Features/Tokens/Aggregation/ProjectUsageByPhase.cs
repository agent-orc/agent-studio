namespace AgentStudio.Tokens;

public sealed record PhaseUsageRow(string PhaseTag, string TeamMember, long InputTokens, long OutputTokens,
    long CacheReadTokens, long CacheWriteTokens, decimal CostUsd, int UnpricedCalls);

public static class ProjectUsageByPhase
{
    public static IReadOnlyList<PhaseUsageRow> Fold(IReadOnlyList<PricedTokenEntry> entries,
        IReadOnlyDictionary<string, TaskInfo> jobs)
    {
        return entries.Where(item => item.Entry.TokenUsage is not null)
            .GroupBy(item =>
            {
                var entry = item.Entry;
                var task = entry.JobId is { } id ? jobs.GetValueOrDefault(id) : null;
                var phase = task?.Tags.FirstOrDefault(tag => tag.StartsWith("phase-", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("phase:", StringComparison.OrdinalIgnoreCase))
                    ?? "untagged";
                var member = Member(entry, task);
                return (phase, member);
            })
            .OrderBy(group => group.Key.phase, StringComparer.Ordinal)
            .ThenBy(group => group.Key.member, StringComparer.Ordinal)
            .Select(group =>
            {
                var prices = group.Select(item => item.Cost!).ToArray();
                return new PhaseUsageRow(group.Key.phase, group.Key.member,
                    group.Sum(item => (long)item.Entry.TokenUsage!.InputTokens),
                    group.Sum(item => (long)item.Entry.TokenUsage!.OutputTokens),
                    group.Sum(item => (long)item.Entry.TokenUsage!.CacheReadTokens),
                    group.Sum(item => (long)item.Entry.TokenUsage!.CacheCreationTokens),
                    prices.Where(price => price.ModelKnown).Sum(price => price.Total),
                    prices.Count(price => !price.ModelKnown));
            }).ToArray();
    }

    private static string Member(OrchestratorLogEntry entry, TaskInfo? task)
    {
        if (TokenParticipants.IsAgent(entry.ParticipantId))
            return "coding-agent";
        if (ReviewStatisticsFold.StepId(entry.ParticipantId) is { } step)
            return step;
        if (TokenParticipants.IsOrchestrator(entry.ParticipantId))
            return "orchestrator";
        return entry.ParticipantId ?? (task is null ? "unattributed" : "coding-agent");
    }
}
