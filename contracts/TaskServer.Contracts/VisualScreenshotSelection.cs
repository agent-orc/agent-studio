namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// Review one round per view. Call Attach only after validating and delivering
/// a candidate, so a failed read leaves the same view first in line for a retry.
/// </summary>
public sealed class VisualScreenshotSelection<T>
{
    private enum Stage { LatestAfter, EarlierAfter, Baseline }
    private sealed record Candidate(T Item, string Name, ScreenshotName Picture, Stage Stage);

    private readonly Candidate[] _pictures;
    private readonly HashSet<string> _attached = new(StringComparer.Ordinal);

    public VisualScreenshotSelection(IEnumerable<T> items, Func<T, string> name, Func<T, bool> latest)
    {
        _pictures = items.Select(item =>
        {
            var path = name(item);
            var picture = ScreenshotName.Parse(path);
            var stage = !picture.IsAfter ? Stage.Baseline : latest(item) ? Stage.LatestAfter : Stage.EarlierAfter;
            return new Candidate(item, path, picture, stage);
        }).OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
    }

    public IReadOnlyList<string> Omitted => _pictures.Where(item => !_attached.Contains(item.Name))
        .Select(item => item.Name).ToArray();

    public IEnumerable<T> Candidates()
    {
        var deliveredViews = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in _pictures.GroupBy(item => item.Stage).OrderBy(group => group.Key))
        {
            var views = group.Where(item => item.Picture.IsAfter || deliveredViews.Contains(item.Picture.View))
                .GroupBy(item => item.Picture.View)
                .Select(view => new Queue<Candidate>(view)).ToArray();
            while (views.Any(view => view.Count > 0))
            {
                foreach (var view in views)
                {
                    while (view.TryDequeue(out var candidate))
                    {
                        yield return candidate.Item;
                        if (!_attached.Contains(candidate.Name)) continue;
                        if (candidate.Picture.IsAfter) deliveredViews.Add(candidate.Picture.View);
                        PreferContrast(view, candidate.Picture);
                        break;
                    }
                }
            }
        }
    }

    public void Attach(string name) => _attached.Add(name);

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
