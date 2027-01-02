using AgentStudio.Dispatch;
using AgentStudio.Integration;

namespace AgentStudio.Tasks;

/// <summary>A card that changed the same files. Null files: no record holds the files of that card.</summary>
internal sealed record SharedFiles(string Key, int? Files);

/// <summary>AGT-5868: the rules of the connection read. Pure: no files, Git or clock.</summary>
internal static class CardConnectionsPolicy
{
    /// <summary>A file that more cards changed within <see cref="BusyWindow"/> says nothing about a connection.</summary>
    internal const int BusyCards = 40;
    internal static readonly TimeSpan BusyWindow = TimeSpan.FromDays(60);

    /// <summary>
    /// The cards that changed the same files. A card that stopped at the merge is compared with the files
    /// of its stops. Any other card is compared through its source files, with the cards that reached the
    /// integration branch between its start and its merge.
    /// </summary>
    /// <param name="skip">The card itself and the cards that repair it or that it repairs.</param>
    /// <param name="until">The merge; the present time while the card is not merged; null when the record has no time.</param>
    internal static (string Rule, IReadOnlyList<SharedFiles> Cards, int BusyFiles, string? Gap) SameFiles(
        IReadOnlyList<MergeStop> stops, IReadOnlySet<string> own, DateTimeOffset? started, DateTimeOffset? until,
        CardFileChanges changes, IReadOnlySet<string> skip, DateTimeOffset now)
    {
        bool Busy(string file) => changes.Merged(file).Count(change => change.At >= now - BusyWindow) > BusyCards;
        IEnumerable<CardFileChange> Between(IEnumerable<string> files, DateTimeOffset from, DateTimeOffset to)
            => files.SelectMany(changes.Merged).Where(change => change.At >= from && change.At <= to);

        if (stops.Count > 0)
        {
            var stopped = stops.SelectMany(stop => stop.Files ?? []).ToHashSet(StringComparer.Ordinal);
            var kept = stopped.Where(file => !Busy(file)).ToHashSet(StringComparer.Ordinal);
            // A stop without a list of cards is answered by the cards that merged its files until then.
            var keys = stops.SelectMany(stop => stop.ChangedBy
                ?? (started is { } from ? Between(stop.Files ?? [], from, stop.At).Select(change => change.Key) : []));
            return (CardSameFilesRules.Stops, Order(keys.Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(key => !skip.Contains(key)).Select(key =>
                {
                    var files = changes.Of(key)?.Files;
                    var shared = files?.Count(kept.Contains) ?? 0;
                    // Zero with a known busy file, or with busy files only, is no connection. Any other zero is a gap in the record.
                    return shared > 0 ? new SharedFiles(key, shared)
                        : stopped.Count > 0 && (kept.Count == 0 || files?.Overlaps(stopped) == true) ? null : new SharedFiles(key, null);
                }).OfType<SharedFiles>(), changes), stopped.Count - kept.Count, stopped.Count == 0 ? CardSameFilesGaps.NoFiles : null);
        }

        var source = own.Where(TouchForecast.IsCode).ToArray();
        var quiet = source.Where(file => !Busy(file)).ToArray();
        var gap = started is null ? CardSameFilesGaps.NotStarted
            : source.Length == 0 ? CardSameFilesGaps.NoFiles
            : until is null ? CardSameFilesGaps.NoMergeTime : null;
        if (gap is not null) return (CardSameFilesRules.Time, [], 0, gap);
        return (CardSameFilesRules.Time, Order(Between(quiet, started!.Value, until!.Value)
            .Where(change => !skip.Contains(change.Key))
            .GroupBy(change => change.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new SharedFiles(group.Key, group.Count())), changes), source.Length - quiet.Length, null);
    }

    private static IReadOnlyList<SharedFiles> Order(IEnumerable<SharedFiles> cards, CardFileChanges changes)
        => cards.OrderByDescending(card => card.Files ?? 0).ThenByDescending(card => changes.Of(card.Key)?.At)
            .ThenBy(card => card.Key, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>
    /// Every relation besides <c>dependsOn</c>, the ones of the card first. A plain "related" comes last, so
    /// a card with two relations is listed with the one that says more.
    /// </summary>
    internal static IEnumerable<(string Key, string Relation)> Others(TaskReferences own, IEnumerable<TaskReferenceLink> incoming)
        => own.Enumerate().Select(item => (item.Target, Relation: item.Kind switch
            {
                TaskReferenceKinds.BlockedBy => CardRelations.BlockedBy,
                TaskReferenceKinds.RelatedTo => CardRelations.Related,
                TaskReferenceKinds.Supersedes => CardRelations.Supersedes,
                TaskReferenceKinds.FollowUpOf => CardRelations.FollowUpOf,
                TaskReferenceKinds.RaisedFollowUps => CardRelations.FollowUp,
                _ => null,
            }))
            .Concat(incoming.Select(link => (Target: link.SourceKey ?? link.SourceJobId, Relation: link.Kind switch
            {
                TaskReferenceKinds.BlockedBy => CardRelations.Blocks,
                TaskReferenceKinds.RelatedTo => CardRelations.Related,
                TaskReferenceKinds.Supersedes => CardRelations.SupersededBy,
                TaskReferenceKinds.FollowUpOf => CardRelations.FollowUp,
                TaskReferenceKinds.RaisedFollowUps => CardRelations.FollowUpOf,
                _ => null,
            })))
            .Where(item => item.Relation is not null).Select(item => (item.Target, item.Relation!))
            .OrderBy(item => item.Item2 == CardRelations.Related);
}
