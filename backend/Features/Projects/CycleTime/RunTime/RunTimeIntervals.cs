namespace AgentStudio.Projects.CycleTime.RunTime;

/// <summary>A half-open time span <c>[Start, End)</c> tagged with its run-time category.</summary>
public readonly record struct RunTimeSpan(DateTime Start, DateTime End, string Category)
{
    public double Seconds => Math.Max(0, (End - Start).TotalSeconds);
}

/// <summary>
/// Interval arithmetic of the run-time report. Overlapping commands are never
/// counted twice: <see cref="UnionSeconds"/> measures covered time, and
/// <see cref="Attribute"/> gives every covered instant to exactly one category
/// (the first active one in <see cref="RunTimeCategories.All"/> order) and the
/// uncovered rest of the windows to the fallback category.
/// </summary>
public static class RunTimeIntervals
{
    /// <summary>Merges overlapping or touching spans into disjoint ones, ordered by start.</summary>
    public static List<(DateTime Start, DateTime End)> Union(IEnumerable<(DateTime Start, DateTime End)> spans)
    {
        var merged = new List<(DateTime Start, DateTime End)>();
        foreach (var span in spans.Where(s => s.End > s.Start).OrderBy(s => s.Start))
        {
            if (merged.Count > 0 && span.Start <= merged[^1].End)
            {
                if (span.End > merged[^1].End) merged[^1] = (merged[^1].Start, span.End);
            }
            else
            {
                merged.Add(span);
            }
        }
        return merged;
    }

    public static double UnionSeconds(IEnumerable<(DateTime Start, DateTime End)> spans)
        => Union(spans).Sum(s => (s.End - s.Start).TotalSeconds);

    /// <summary>Clips spans to the windows; a span outside every window disappears.</summary>
    public static List<RunTimeSpan> Clip(IEnumerable<RunTimeSpan> spans, IReadOnlyList<(DateTime Start, DateTime End)> windows)
    {
        var clipped = new List<RunTimeSpan>();
        foreach (var span in spans)
        foreach (var window in windows)
        {
            var start = span.Start > window.Start ? span.Start : window.Start;
            var end = span.End < window.End ? span.End : window.End;
            if (end > start) clipped.Add(span with { Start = start, End = end });
        }
        return clipped;
    }

    /// <summary>
    /// Exclusive attribution of the window time: seconds per category, summing
    /// to the union of the windows. Spans are clipped to the windows first.
    /// </summary>
    public static Dictionary<string, double> Attribute(
        IReadOnlyList<(DateTime Start, DateTime End)> windows,
        IEnumerable<RunTimeSpan> spans,
        string fallback)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        var mergedWindows = Union(windows);
        var clipped = Clip(spans, mergedWindows);
        var points = mergedWindows.SelectMany(w => new[] { w.Start, w.End })
            .Concat(clipped.SelectMany(s => new[] { s.Start, s.End }))
            .Distinct().OrderBy(p => p).ToList();
        for (var i = 0; i + 1 < points.Count; i++)
        {
            var from = points[i];
            var to = points[i + 1];
            if (!mergedWindows.Any(w => w.Start <= from && to <= w.End)) continue;
            var active = clipped.Where(s => s.Start <= from && to <= s.End).Select(s => s.Category).ToHashSet();
            var owner = active.Count == 0
                ? fallback
                : RunTimeCategories.All.FirstOrDefault(active.Contains) ?? active.OrderBy(c => c, StringComparer.Ordinal).First();
            result[owner] = result.GetValueOrDefault(owner) + (to - from).TotalSeconds;
        }
        return result;
    }
}
