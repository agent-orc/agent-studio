using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Runner;

/// <summary>Owner rows of all card timelines, newest first. Not filtered by reader.</summary>
internal sealed record OwnerTimeline(long Revision, IReadOnlyList<OwnerActivityProjection.Entry> Rows);

/// <summary>
/// Keeps the owner rows of every card (AGT-5413). A rebuild compares the
/// timeline file and the card fields the rows show, and parses only the
/// timelines that changed. Most timeline writes come from runs and add no owner
/// row; they keep the previous result and its revision.
/// </summary>
internal sealed class OwnerTimelineIndex(TimelineLog timeline)
{
    private sealed record CardSource(long Length, long WriteTicks, string? Key, string Id, string Title,
        string Project, string WatchPath);
    private sealed record Card(CardSource Source, OwnerActivityProjection.Entry[] Rows);

    private readonly object _gate = new();
    private Dictionary<string, Card> _cards = new(FileSystemPathComparer.Instance);
    private OwnerTimeline _published = new(0, []);

    public OwnerTimeline Rebuild(TaskIndexPublication index)
    {
        lock (_gate)
        {
            var cards = new Dictionary<string, Card>(_cards.Count, FileSystemPathComparer.Instance);
            var changed = _published.Revision == 0;
            foreach (var task in index.Live.Concat(index.Archive))
            {
                if (task.Fixture || string.IsNullOrWhiteSpace(task.FolderPath)) continue;
                // Stamped before the read: an append in between is parsed again next time.
                var source = Source(task);
                var known = _cards.GetValueOrDefault(task.FolderPath);
                var card = known is not null && known.Source == source
                    ? known
                    : new Card(source, source.Length < 0 ? []
                        : OwnerActivityProjection.FromTimeline(task, timeline.ReadAll(task.FolderPath)).ToArray());
                changed |= !ReferenceEquals(card, known) && !card.Rows.SequenceEqual(known?.Rows ?? []);
                cards[task.FolderPath] = card;
            }
            changed |= _cards.Any(pair => pair.Value.Rows.Length > 0 && !cards.ContainsKey(pair.Key));
            _cards = cards;
            if (changed)
                _published = new OwnerTimeline(_published.Revision + 1,
                    cards.Values.SelectMany(card => card.Rows).OrderByDescending(row => row.Ts).ToArray());
            return _published;
        }
    }

    private static CardSource Source(TaskInfo task)
    {
        var file = new FileInfo(TaskPaths.TimelineLog(task.FolderPath));
        return new(file.Exists ? file.Length : -1, file.Exists ? file.LastWriteTimeUtc.Ticks : 0,
            task.Key, task.Id, task.Title, task.ProjectName, task.WatchPath);
    }
}
