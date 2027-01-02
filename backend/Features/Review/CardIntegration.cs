using System.Text.Json;
using AgentStudio.Integration;

namespace AgentStudio.Review;

/// <summary>Where the integration branch has the change of a card.</summary>
/// <param name="Commit">Null while the commit is not stored yet, and for a card that is not integrated.</param>
/// <param name="RepairCard">The card that published the change when a repair carried it.</param>
internal sealed record CardIntegration(string Branch, bool Merged, GitCommitFact? Commit, string? RepairCard);

/// <summary>
/// Answers from stored facts where a card was integrated and whether a commit
/// contains its change. A missing fact is added to the given list. No Git.
/// </summary>
public sealed class CardIntegrationReader(
    TaskListGitProjectionCache projections, IntegrationConflictOwnership conflicts, TaskScannerService scanner)
{
    /// <summary>The integration branch, the commit that carries the card on it, and the repair card that published it.</summary>
    internal CardIntegration Read(TaskInfo card, GitPublishedFacts facts, string? head, List<GitFactWork> misses)
    {
        var status = projections.ReadCacheOnly([card]).Integration.GetValueOrDefault(card.TaskKey);
        var branch = status?.IntegrationBranch ?? facts.IntegrationBranch;
        LinkedIntegrationConflict? conflict = null;
        try { conflict = conflicts.ForDelivery(card, branch); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Note(ex, "CardIntegrationReader: the repair card of a delivery could not be read");
        }
        var published = conflict is { Publication: { } publication, RepairCardId: not null }
            && conflict.OriginalCardId == card.Id ? publication.Sha : null;
        var sha = published ?? (IntegrationStatuses.IsMerged(status?.Status) ? status!.Sha : null)
            ?? (head is not null && facts.IsContainedIn(head, branch) ? head : null);
        if (sha is null) return new(branch, false, null, null);
        return new(branch, true, GitCardFactJoins.Facts([sha], facts, misses).FirstOrDefault(),
            published is null ? null : scanner.FindJob(conflict!.RepairCardId!, card.WatchPath)?.Key ?? conflict.RepairCardId);
    }

    /// <summary>
    /// Whether a measurement of <paramref name="commit"/> was made without the change. For a card that is
    /// not integrated only a measurement of its own <paramref name="head"/> contains the change.
    /// </summary>
    internal static bool IsOlder(GitPublishedFacts facts, string commit, CardIntegration integration, string? head,
        List<GitFactWork> misses)
        => integration.Commit is { } integrated ? Contains(facts, commit, integrated.Sha, misses) == false
            : !string.Equals(commit, head, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="tip"/> contains <paramref name="sha"/>: no commit
    /// of <c>sha</c> is missing from it. Null while the facts are not stored yet.
    /// A tip the repository does not have contains nothing.
    /// </summary>
    internal static bool? Contains(GitPublishedFacts facts, string tip, string sha, List<GitFactWork> misses)
    {
        if (string.Equals(tip, sha, StringComparison.OrdinalIgnoreCase)) return true;
        if (facts.Catalog.IsMissing(tip)) return false;
        if (facts.Catalog.Commit(tip) is null)
        {
            misses.Add(new GitCommitWork(tip));
            return null;
        }
        if (facts.Catalog.Range(GitCommitRangeKeys.Sha(tip, sha)) is { } range) return range.Count == 0;
        misses.Add(new GitRangeWork(tip, sha));
        return null;
    }
}
