using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tokens;

public sealed record ProjectPhaseUsageRow(string PhaseTag, string TeamMember, long InputTokens,
    long OutputTokens, long CacheReadTokens, long CacheWriteTokens, decimal CostUsd, bool CostComplete);

public static class ProjectPhaseUsageFold
{
    public static IReadOnlyList<ProjectPhaseUsageRow> Build(IEnumerable<PricedTokenEntry> entries,
        IReadOnlyDictionary<string, TaskInfo> cards)
        => entries.Where(entry => entry.Usage is not null)
            .GroupBy(entry => (Phase: Phase(entry.Entry, cards), Member: Member(entry.Entry.ParticipantId)))
            .OrderBy(group => group.Key.Phase, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Member, StringComparer.Ordinal)
            .Select(group => new ProjectPhaseUsageRow(group.Key.Phase, group.Key.Member,
                group.Sum(row => (long)row.Usage!.InputTokens),
                group.Sum(row => (long)row.Usage!.OutputTokens),
                group.Sum(row => (long)row.Usage!.CacheReadTokens),
                group.Sum(row => (long)row.Usage!.CacheCreationTokens),
                group.Sum(row => row.Cost is { ModelKnown: true } cost ? cost.Total : 0m),
                group.All(row => row.Cost is { ModelKnown: true }))).ToArray();

    private static string Phase(OrchestratorLogEntry entry, IReadOnlyDictionary<string, TaskInfo> cards)
        => entry.JobId is { } id && cards.TryGetValue(id, out var card)
            ? card.Tags.Where(tag => tag.StartsWith("phase:", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal).FirstOrDefault() ?? "untagged"
            : "untagged";

    private static string Member(string? participant)
    {
        if (participant?.StartsWith(TeamMemberDataNames.LegacyIdPrefix, StringComparison.OrdinalIgnoreCase) == true)
            return participant[TeamMemberDataNames.LegacyIdPrefix.Length..];
        const string memberPrefix = TeamMemberDataNames.Kind + ":";
        if (participant?.StartsWith(memberPrefix, StringComparison.OrdinalIgnoreCase) == true)
            return participant[memberPrefix.Length..];
        if (TokenParticipants.IsAgent(participant)) return "coding";
        if (TokenParticipants.IsSupporting(participant)) return "supporting";
        if (TokenParticipants.IsOrchestrator(participant)) return "orchestrator";
        return "unattributed";
    }
}
