namespace AgentStudio.CodeQualityMetrics;

/// <summary>Item 9: one state every five days over the last 40 days (8 buckets). Each run keeps the
/// previous trend it was handed, fills the current bucket from this measurement, and backfills at
/// most two still-missing older buckets by re-measuring (lines/branches/files only, no links or
/// history) the commit nearest each missing bucket's date. Excluded from the three-minute budget.</summary>
public static class Trend
{
    private const int BucketDays = 5;
    private const int BucketCount = 8; // 40 days / 5.
    private const int MaxBackfillPerRun = 2;

    public static IReadOnlyList<DateOnly> BucketStarts(DateOnly today)
    {
        var current = BucketStartFor(today);
        return Enumerable.Range(0, BucketCount).Select(i => current.AddDays(-BucketDays * i)).Reverse().ToList();
    }

    private static DateOnly BucketStartFor(DateOnly date)
    {
        var epoch = new DateOnly(2020, 1, 6); // An arbitrary Monday; only the 5-day phase matters.
        var days = date.DayNumber - epoch.DayNumber;
        var bucketIndex = (int)Math.Floor(days / (double)BucketDays);
        return epoch.AddDays(bucketIndex * BucketDays);
    }

    public sealed record QuickTotals(long ProductLines, long TestLines, int ProductFiles, int Branches,
        int FilesTooComplex, int FilesTooLong, string? Commit = null);

    public static QuickTotals Summarize(IReadOnlyList<FileAnalysis> files)
    {
        var product = files.Where(f => !f.IsTestFile && !f.LineCountOnly).ToList();
        var test = files.Where(f => f.IsTestFile).ToList();
        return new QuickTotals(
            ProductLines: product.Sum(f => (long)f.Lines),
            TestLines: test.Sum(f => (long)f.Lines),
            ProductFiles: product.Count,
            Branches: product.Sum(f => f.Branches),
            FilesTooComplex: product.Count(f => f.Branches > 80),
            FilesTooLong: product.Count(f => f.Lines > 500));
    }

    public static IReadOnlyList<TrendPoint> Build(DateOnly measuredAt, QuickTotals current,
        IReadOnlyList<TrendPoint>? previous, Func<DateOnly, QuickTotals?> backfill)
    {
        var slots = BucketStarts(measuredAt);
        var byBucket = new Dictionary<DateOnly, TrendPoint>();
        foreach (var point in previous ?? []) byBucket[point.BucketStart] = point;
        byBucket[BucketStartFor(measuredAt)] = ToPoint(BucketStartFor(measuredAt), current);

        var filled = 0;
        foreach (var slot in slots)
        {
            if (filled >= MaxBackfillPerRun) break;
            if (byBucket.ContainsKey(slot)) continue;
            var totals = backfill(slot);
            if (totals is null) continue;
            byBucket[slot] = ToPoint(slot, totals);
            filled++;
        }
        return slots.Where(byBucket.ContainsKey).Select(slot => byBucket[slot]).ToList();
    }

    private static TrendPoint ToPoint(DateOnly bucket, QuickTotals totals)
        => new(bucket, totals.ProductLines, totals.TestLines, totals.ProductFiles, totals.Branches,
            totals.FilesTooComplex, totals.FilesTooLong, totals.Commit);
}
