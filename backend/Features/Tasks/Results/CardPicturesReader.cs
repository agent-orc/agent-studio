using AgentStudio.Review;
using AgentStudio.TestRuns;

namespace AgentStudio.Tasks;

/// <summary>
/// Reads the pictures of a card with the attempt that took them and the visual reviews that judged them
/// (AGT-5869). It starts no Git process and no model call.
/// </summary>
public sealed class CardPicturesReader(PicturePairService pairs, TaskReader tasks)
{
    private const string VisualReview = "visual-review";
    private const int MaximumVerdictBytes = 2 * 1024 * 1024;

    internal CardPicturesResponse Read(TaskInfo card)
    {
        var (pictures, paired) = pairs.Delivered(card);
        if (pictures.Count == 0) return new([]);
        var attempts = tasks.Read(card.Id, card.WatchPath)?.BuildRunTimeline().Runs
            .Select(run => (run.Index, run.StartedAt)).ToArray() ?? [];
        return new(CardPictureScenes.Group(pictures, paired, Reviews(card), attempts));
    }

    /// <summary>The grade file of every remote round and the verdict of the last round, which also covers a local review.</summary>
    private static List<PictureReview> Reviews(TaskInfo card)
    {
        var reviews = new List<PictureReview>();
        foreach (var attempt in TaskScopedTestEvidenceReader.ReadRemoteReviewAttempts(card))
        {
            // A carried verdict judged the pictures of its own, earlier round.
            var row = attempt.VerdictRows.FirstOrDefault(row => row.Aspect.Equals(VisualReview, StringComparison.OrdinalIgnoreCase)
                && !row.Status.Contains("carried over", StringComparison.OrdinalIgnoreCase));
            if (row is not null || attempt.ReviewedPictures is not null)
                reviews.Add(new(attempt.ObservedAt, attempt.ReviewedPictures, row?.EvidenceChecked));
        }
        var verdict = Path.Combine(card.FolderPath, $"aspect-{VisualReview}.json");
        try
        {
            if (AspectVerdictParsing.TryParseJson(BoundedFileRead.ReadAllTextOrNull(verdict, MaximumVerdictBytes)) is { } last)
                reviews.Add(new(last.CreatedAt, last.Pictures, last.EvidenceChecked));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "CardPicturesReader: the last visual verdict could not be read; its pictures count as not judged");
        }
        return reviews;
    }
}
