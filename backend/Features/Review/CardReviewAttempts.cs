using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestRuns;

namespace AgentStudio.Review;

/// <summary>One settled review attempt of a card.</summary>
/// <param name="Number">1-based, oldest first. The Tests and the Team tab count the same attempts.</param>
/// <param name="Report">The full report; null when only its grade report is stored.</param>
/// <param name="Grade">The grade report, for an attempt without <paramref name="Report"/>.</param>
internal sealed record CardReviewAttempt(int Number, string AttemptId, DateTimeOffset FinishedAt,
    ReviewReportRequest? Report, RemoteReviewAttemptFacts? Grade);

/// <summary>Every settled review attempt of a card. The journal has the full report; the grade report outlives it.</summary>
internal static class CardReviewAttempts
{
    internal static IReadOnlyList<CardReviewAttempt> Read(TaskInfo card)
    {
        if (string.IsNullOrWhiteSpace(card.FolderPath)) return [];
        var attempts = RemoteReviewSettlementJournal.AttemptIds(card.FolderPath)
            .Select(id => RemoteReviewSettlementJournal.Read(card.FolderPath, id).Entry)
            .OfType<RemoteReviewSettlementEntry>()
            .Select(entry => new CardReviewAttempt(0, entry.AttemptId, Utc(entry.ReceivedAtUtc), entry.Report, null))
            .ToList();
        var known = attempts.Select(attempt => attempt.AttemptId).ToHashSet(StringComparer.Ordinal);
        attempts.AddRange(TaskScopedTestEvidenceReader.ReadRemoteReviewAttempts(card)
            .Where(fact => known.Add(fact.AttemptId))
            .Select(fact => new CardReviewAttempt(0, fact.AttemptId, Utc(fact.ObservedAt), null, fact)));
        return attempts.OrderBy(attempt => attempt.FinishedAt)
            .Select((attempt, index) => attempt with { Number = index + 1 }).ToArray();
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
