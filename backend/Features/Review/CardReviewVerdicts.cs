using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>The verdicts of one review round of a card, whichever record still holds them.</summary>
/// <param name="Commit">The reviewed commit; null for a local review, which records none.</param>
internal sealed record CardReviewVerdicts(int Number, string AttemptId, DateTimeOffset FinishedAt, string? Commit, string? Outcome,
    string? Machine, string? Summary, IReadOnlyList<ReviewVerdictDto> Verdicts)
{
    /// <summary>The attempt id of a review that ran on this host and wrote only its aspect files.</summary>
    internal const string LocalAttempt = "local-review";

    internal ReviewVerdictDto? Of(string aspect)
        => Verdicts.LastOrDefault(verdict => string.Equals(verdict.Aspect, aspect, StringComparison.OrdinalIgnoreCase));

    /// <summary>All rounds, oldest first. A card without a remote review has the one round of its aspect files.</summary>
    internal static IReadOnlyList<CardReviewVerdicts> Read(TaskInfo card)
    {
        var attempts = CardReviewAttempts.Read(card);
        return attempts.Count > 0 ? attempts.Select(From).ToArray() : Local(card.FolderPath) is { } local ? [local] : [];
    }

    private static CardReviewVerdicts From(CardReviewAttempt attempt)
        => attempt.Report is { } report
            ? new(attempt.Number, attempt.AttemptId, attempt.FinishedAt, report.Workspace.ExpectedResultSha, report.Outcome,
                Text(report.Commands.Select(command => command.HostId).FirstOrDefault(host => Text(host) is not null))
                    ?? Text(report.Environment.HostId),
                Text(report.Summary), report.Verdicts)
            : new(attempt.Number, attempt.AttemptId, attempt.FinishedAt, attempt.Grade!.Commit, attempt.Grade.Outcome, null,
                Text(attempt.Grade.Summary), attempt.Grade.VerdictRows
                    .Select(row => new ReviewVerdictDto(row.Aspect, row.Status, row.Classification, row.Summary, row.EvidenceChecked)).ToArray());

    private static CardReviewVerdicts? Local(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;
        var documents = Directory.EnumerateFiles(folder, "aspect-*.json")
            .Select(path => AspectVerdictParsing.TryParseJson(BoundedFileRead.ReadAllTextOrNull(path, 1024 * 1024)))
            .OfType<AspectDocument>().ToArray();
        return documents.Length == 0 ? null : new(1, LocalAttempt + ":" + documents.Max(item => item.CreatedAt).ToUniversalTime().ToString("O"),
            new DateTimeOffset(documents.Max(item => item.CreatedAt).ToUniversalTime()), null, null, null, null, documents
                .Select(item => new ReviewVerdictDto(item.Aspect, item.Status, item.ReviewClassification ?? "", item.Summary, item.EvidenceChecked)
                    { Conditions = item.Conditions }).ToArray());
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
