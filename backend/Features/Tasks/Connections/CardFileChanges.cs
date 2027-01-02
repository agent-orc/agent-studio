namespace AgentStudio.Tasks;

/// <summary>The files one card changed.</summary>
/// <param name="At">When its first merge reached the integration branch; null when no record holds it.</param>
internal sealed record CardFileChange(string Key, DateTimeOffset? At, IReadOnlySet<string> Files);

/// <summary>
/// AGT-5868: which card of a project changed which files, and which cards belong to a Dossier. Built
/// once per generation of the task index from the commits recorded on the cards, so no reader needs Git.
/// </summary>
internal sealed class CardFileChanges
{
    private static readonly CardFileChanges Empty = new([], []);
    private readonly Dictionary<string, CardFileChange> _byKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<CardFileChange>> _byFile = new(StringComparer.Ordinal);
    private readonly ILookup<string, TaskInfo> _slices;

    private CardFileChanges(IEnumerable<CardFileChange> changes, IEnumerable<TaskInfo> slices)
    {
        foreach (var change in changes)
        {
            if (!_byKey.TryAdd(change.Key, change) || change.At is null) continue;
            foreach (var file in change.Files)
            {
                if (!_byFile.TryGetValue(file, out var cards)) _byFile[file] = cards = [];
                cards.Add(change);
            }
        }
        _slices = slices.OrderBy(card => card.Dossier!.ImplementationIndex).ToLookup(card => card.Dossier!.Path, StringComparer.Ordinal);
    }

    internal static CardFileChanges Read(TaskScannerService scanner, string project)
        => scanner.ReadPerGeneration("card-file-changes", 1, publication => BuildAll(publication.Live.Concat(publication.Archive)))
            .GetValueOrDefault(project) ?? Empty;

    private static Dictionary<string, CardFileChanges> BuildAll(IEnumerable<TaskInfo> cards)
        => cards.Where(card => !card.Fixture).GroupBy(card => card.ProjectName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, Build, StringComparer.OrdinalIgnoreCase);

    internal static CardFileChanges Build(IEnumerable<TaskInfo> cards)
    {
        var all = cards as IReadOnlyCollection<TaskInfo> ?? cards.ToArray();
        return new(all.Select(card => new CardFileChange(card.Key ?? card.Id, MergedAt(card), FilesOf(card))).Where(change => change.Files.Count > 0),
            all.Where(card => card.Dossier is { Path.Length: > 0, ImplementationIndex: not null }));
    }

    internal static DateTimeOffset? MergedAt(TaskInfo card)
        => card.Provenance?.Merge is { } merge && merge.AtUtc != default
            ? new(DateTime.SpecifyKind(merge.AtUtc, DateTimeKind.Utc)) : null;

    /// <summary>The files of the present delivery. A commit that a later attempt replaced does not count.</summary>
    internal static IReadOnlySet<string> FilesOf(TaskInfo card)
        => card.Commits.Where(commit => !TaskCommitSupersession.IsReplacedByLaterDelivery(commit))
            .SelectMany(commit => commit.Files).ToHashSet(StringComparer.Ordinal);

    internal CardFileChange? Of(string key) => _byKey.GetValueOrDefault(key);

    /// <summary>The cards that brought a change of the file to the integration branch.</summary>
    internal IReadOnlyList<CardFileChange> Merged(string file) => _byFile.GetValueOrDefault(file) ?? [];

    /// <summary>The cards created from a Dossier, in its order.</summary>
    internal IEnumerable<TaskInfo> Slices(string dossier) => _slices[dossier];
}
