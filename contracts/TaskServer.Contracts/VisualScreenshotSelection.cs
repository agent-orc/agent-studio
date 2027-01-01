using AgentStudio.Tasks;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// Call RecordPair after checking a matching screenshot and its mockup.
/// Call Attach for standalone screenshots only after successful delivery.
/// </summary>
public sealed class VisualScreenshotSelection<T>
{
    private enum Stage { LatestAfter, EarlierAfter, Baseline }
    private sealed record Candidate(T Item, string Name, ScreenshotName Picture, Stage Stage);

    private readonly Candidate[] _pictures;
    private readonly HashSet<string> _attached = new(StringComparer.Ordinal);

    private readonly Candidate[] _listed;
    private readonly Dictionary<string, string> _partners = new(StringComparer.Ordinal);
    public bool SecondPass { get; private set; }

    public VisualScreenshotSelection(IEnumerable<T> items, Func<T, string> name, Func<T, bool> latest,
        string? pairFile = null)
    {
        _pictures = items.Select(item => (Item: item, Path: name(item)))
            .Where(item => !IsFailureCapture(item.Path))
            .Select(item =>
            {
                var picture = ScreenshotName.Parse(item.Path);
                var stage = !picture.IsAfter ? Stage.Baseline : latest(item.Item) ? Stage.LatestAfter : Stage.EarlierAfter;
                return new Candidate(item.Item, item.Path, picture, stage);
            })
            .OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        _listed = ListedPictures(pairFile);
    }

    private static bool IsFailureCapture(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path.Replace('\\', '/'));
        return stem.StartsWith("test-failed-", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("test-failed", StringComparison.OrdinalIgnoreCase);
    }

    private Candidate[] ListedPictures(string? json)
    {
        if (json is null) return [];
        var delivered = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        foreach (var item in _pictures.OrderBy(item => item.Stage))
        {
            var path = item.Name.StartsWith("results/", StringComparison.Ordinal) ? item.Name : "results/" + item.Name;
            delivered.TryAdd(path, item);
        }
        var pairs = PicturePairFile.Parse(json, delivered.Keys).Pairs;
        if (pairs.Any(pair => delivered[pair.After].Stage != Stage.LatestAfter)) return [];
        foreach (var pair in pairs)
            _partners[delivered[pair.Before].Name] = delivered[pair.After].Name;
        return pairs.Select(pair => delivered[pair.After]).Concat(pairs.Select(pair => delivered[pair.Before]))
            .DistinctBy(item => item.Name).ToArray();
    }

    public IReadOnlyList<string> Omitted => _pictures.Where(item => !_attached.Contains(item.Name))
        .Select(item => item.Name).ToArray();

    public DesignComparison? Comparison { get; private set; }

    private int _delivered;
    private bool _matchedScreenshot;
    public int Remaining => (SecondPass ? 2 : 1) * VisualReviewEvidence.MaximumImages - _delivered - (Comparison?.Pairs.Count ?? 0);

    public IEnumerable<(T Item, DesignPicture? Reference)> Candidates(CardDesignReference? design)
    {
        if (design is not null)
        {
            Comparison = new(design.Source, [], [], []);
            if (design.Problem is not null) Comparison.Concerns.Add(design.Problem);
            var views = design.Images.Select(image => image.View).Distinct().ToArray();
            var matches = _pictures.Where(candidate => candidate.Picture.IsAfter)
                .OrderBy(candidate => candidate.Stage)
                .ToLookup(candidate => (DesignReviewReferences.MatchCardView(candidate.Name, views),
                    candidate.Picture.Width, candidate.Picture.Theme));
            foreach (var image in design.Images)
            {
                var group = matches[(image.View, image.Width, image.Theme)];
                if (Remaining < 2 && group.Any())
                {
                    Comparison.Omitted.Add($"{image.Label} ({image.Image}, {group.First().Name})");
                    continue;
                }
                _matchedScreenshot = false;
                foreach (var candidate in group)
                {
                    yield return (candidate.Item, image);
                    if (_matchedScreenshot) break;
                }
                if (!_matchedScreenshot)
                    Comparison.Concerns.Add($"{image.Label}: no readable matching after screenshot for {image.Image}");
            }
        }
        foreach (var candidate in _listed)
        {
            if (_attached.Contains(candidate.Name)) continue;
            if (candidate.Stage == Stage.Baseline && !_attached.Contains(_partners[candidate.Name])) continue;
            if (Remaining == 0 && !StartSecondPass()) yield break;
            yield return (candidate.Item, null);
        }
        foreach (var candidate in Standalone())
        {
            if (Remaining == 0 && (candidate.Stage != Stage.LatestAfter || !StartSecondPass())) yield break;
            yield return (candidate.Item, null);
        }
    }

    public void RecordPair(DesignPicture picture, string screenshot, bool readable)
    {
        // Another screenshot cannot repair a failed mockup. Leave this one
        // eligible for the standalone pass after all complete pairs.
        _matchedScreenshot = true;
        if (!readable)
        {
            Comparison!.Concerns.Add($"{picture.Label}: {picture.Image} unavailable, oversized or invalid image header");
            return;
        }
        Attach(screenshot);
        Comparison!.Pairs.Add(new(picture, screenshot));
    }

    private bool StartSecondPass()
    {
        if (SecondPass) return false;
        SecondPass = true;
        return true;
    }

    public IEnumerable<T> Candidates() => Candidates(null).Select(candidate => candidate.Item);

    private IEnumerable<Candidate> Standalone()
    {
        var deliveredViews = _pictures.Where(item => _attached.Contains(item.Name))
            .Select(item => item.Picture.View).ToHashSet(StringComparer.Ordinal);
        foreach (var group in _pictures.GroupBy(item => item.Stage).OrderBy(group => group.Key))
        {
            var views = group.Where(item => !_attached.Contains(item.Name)
                    && (item.Picture.IsAfter || deliveredViews.Contains(item.Picture.View)))
                .GroupBy(item => item.Picture.View)
                .Select(view => new Queue<Candidate>(view)).ToArray();
            while (views.Any(view => view.Count > 0))
            {
                foreach (var view in views)
                {
                    while (view.TryDequeue(out var candidate))
                    {
                        yield return candidate;
                        if (!_attached.Contains(candidate.Name)) continue;
                        if (candidate.Picture.IsAfter) deliveredViews.Add(candidate.Picture.View);
                        PreferContrast(view, candidate.Picture);
                        break;
                    }
                }
            }
        }
    }

    public void Attach(string name)
    {
        _attached.Add(name);
        _delivered++;
    }

    private static void PreferContrast(Queue<Candidate> view, ScreenshotName selected)
    {
        if (view.Count < 2) return;
        var alternatives = view.OrderByDescending(other => Contrast(selected, other.Picture))
            .ThenBy(other => other.Name, StringComparer.Ordinal).ToArray();
        view.Clear();
        foreach (var other in alternatives) view.Enqueue(other);
    }

    private static int Contrast(ScreenshotName first, ScreenshotName next)
    {
        var theme = first.Theme != null && next.Theme != null && first.Theme != next.Theme;
        var width = first.Width != null && next.Width != null && first.Width != next.Width;
        return (theme ? 1 : 0) + (width ? 1 : 0);
    }
}
