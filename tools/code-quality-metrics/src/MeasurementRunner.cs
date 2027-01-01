using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentStudio.CodeQualityMetrics;

public sealed record MeasurementOptions(string Repository, string Commit, string? BaseCommit,
    IReadOnlyList<TrendPoint>? PreviousTrend, bool SkipTrendBackfill = false, string? BaseLabel = null);

public static class MeasurementRunner
{
    public static MeasurementResult Run(MeasurementOptions options)
    {
        var stopwatch = Stopwatch.StartNew();
        var git = new GitReader(options.Repository);
        var commit = git.ResolveCommit(options.Commit);
        var baseCommit = options.BaseCommit is { Length: > 0 } b ? git.ResolveCommit(b) : null;
        var commitDate = git.CommitDate(commit);

        var allPathsAtCommit = git.ListFiles(commit);
        var tsConfig = TsConfigResolver.Load(git, commit, allPathsAtCommit);
        Trace(stopwatch, "tree+tsconfig");
        var commitSnapshot = SnapshotBuilder.Analyze(git, commit, tsConfig);
        Trace(stopwatch, "commit snapshot");

        if (!commitSnapshot.HasSupportedCode)
        {
            return EmptyResult(commit, baseCommit, options.BaseLabel, stopwatch);
        }

        var partKeys = PartsAggregator.ChoosePartKeys(commitSnapshot.Files);
        SnapshotBuilder.Snapshot? baseSnapshot = null;
        if (baseCommit is not null)
        {
            var baseTsConfig = TsConfigResolver.Load(git, baseCommit, git.ListFiles(baseCommit));
            baseSnapshot = SnapshotBuilder.Analyze(git, baseCommit, baseTsConfig);
            Trace(stopwatch, "base snapshot");
        }

        var changedPaths = baseCommit is null ? null : DiffPaths(git, baseCommit, commit);
        var history = git.Log(commit, commitDate, days: 60);
        Trace(stopwatch, $"git log ({history.Count} commits)");
        var productPathsAtCommit = commitSnapshot.Files.Where(f => !f.IsTestFile && !f.LineCountOnly).Select(f => f.Path)
            .ToHashSet(StringComparer.Ordinal);
        var changeHistory = ChangeHistory.Analyze(history,
            productPathsAtCommit,
            path => PartsAggregator.AssignPart(RepositoryFiles.TopLevelPartKey(path), partKeys),
            RepositoryFiles.FeatureOf);
        Trace(stopwatch, "change history");

        var fileByPath = commitSnapshot.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var testFilesByTarget = commitSnapshot.TestFilesByTarget;
        var publicFiles = commitSnapshot.Files.Where(f => !f.LineCountOnly).Select(file => new FileMetrics(
            Path: file.Path,
            Part: PartsAggregator.AssignPart(file.PartKey, partKeys),
            Feature: file.Feature,
            IsTestFile: file.IsTestFile,
            Lines: file.Lines,
            Branches: file.Branches,
            LongestMethodLines: file.Methods.LongestMethodLines,
            MostBranchesInMethod: file.Methods.MostBranchesInMethod,
            DeepestNesting: file.Methods.DeepestNesting,
            DuplicateLines: file.DuplicateLines,
            Uses: commitSnapshot.Edges.Uses.GetValueOrDefault(file.Path, []),
            UsedBy: commitSnapshot.Edges.UsedBy.GetValueOrDefault(file.Path, []),
            TestFilesNamingIt: testFilesByTarget.GetValueOrDefault(file.Path, []),
            Changes: changeHistory.ChangesByFile.GetValueOrDefault(file.Path),
            Repairs: changeHistory.RepairsByFile.GetValueOrDefault(file.Path),
            Status: Classify(file.Path, changedPaths)))
            .ToList();
        Trace(stopwatch, "public file metrics");

        var parts = partKeys.Append(RepositoryFiles.OtherParts).Select(key =>
        {
            var commitFiles = commitSnapshot.Files.Where(f => PartsAggregator.AssignPart(f.PartKey, partKeys) == key).ToList();
            var baseFiles = baseSnapshot?.Files.Where(f => PartsAggregator.AssignPart(f.PartKey, partKeys) == key).ToList();
            return new PartMetrics(key == RepositoryFiles.OtherParts ? key : RepositoryFiles.PartLabel(key),
                PartsAggregator.Aggregate(commitFiles), baseFiles is null ? null : PartsAggregator.Aggregate(baseFiles));
        }).ToList();
        Trace(stopwatch, "parts");

        var commitFindings = RuleFindings.Evaluate(commitSnapshot.Files, testFilesByTarget);
        // Without a deployment, retain the current findings with both difference flags clear.
        var baseFindings = baseSnapshot is null
            ? commitFindings
            : RuleFindings.Evaluate(baseSnapshot.Files, baseSnapshot.TestFilesByTarget);
        var findings = RuleFindings.Diff(commitFindings, baseFindings,
            path => fileByPath.TryGetValue(path, out var f) ? PartsAggregator.AssignPart(f.PartKey, partKeys) : RepositoryFiles.OtherParts);
        Trace(stopwatch, "findings");

        var repairedPaths = changeHistory.RepairsByFile.Keys.ToHashSet(StringComparer.Ordinal);
        var pointsToTrouble = PointsToTrouble.Compute(publicFiles.Where(file => !file.IsTestFile).ToList(), repairedPaths);
        Trace(stopwatch, "points to trouble");

        var rings = BuildRings(commitSnapshot, partKeys);
        var baseRings = baseSnapshot is null ? [] : BuildRings(baseSnapshot, partKeys);
        Trace(stopwatch, "rings");

        // The acceptance budget names the measurement itself "without the older states of the
        // trend" (AGT-5781): stop the clock here, before any trend backfill, so RunInfo reports
        // only the primary pass. Backfill of up to two older buckets runs after, uncounted.
        stopwatch.Stop();
        var process = Process.GetCurrentProcess();
        var run = new RunInfo(
            Command: $"code-quality-metrics --repo {options.Repository} --commit {options.Commit}" +
                (options.BaseCommit is null ? "" : $" --base {options.BaseCommit}"),
            Processor: RuntimeInformation.ProcessArchitecture.ToString(),
            Cores: Environment.ProcessorCount,
            ElapsedMs: stopwatch.ElapsedMilliseconds,
            PeakMemoryBytes: process.PeakWorkingSet64);

        var totals = Trend.Summarize(commitSnapshot.Files) with { Commit = commit };
        // Anchored to the measured commit's own date, not wall-clock "now": measuring an older
        // commit (a backfill, or a historical replay) must bucket it by when it was made.
        var measuredDate = DateOnly.FromDateTime(commitDate.UtcDateTime);
        var trend = Trend.Build(measuredDate, totals, options.PreviousTrend,
            options.SkipTrendBackfill ? _ => null : slot => BackfillTrendBucket(git, commit, slot));

        return new MeasurementResult(SchemaVersions.Measurement, commit, baseCommit, options.BaseLabel,
            RepositoryState.Measured, run, parts, publicFiles, findings, rings, baseRings,
            changeHistory.ChangedTogetherPairs, pointsToTrouble, changeHistory.Summary, trend);
    }

    private static IReadOnlyList<FeatureRing> BuildRings(SnapshotBuilder.Snapshot snapshot, IReadOnlyList<string> partKeys)
    {
        // Product files only: a ring describes production architecture (item 5 "Ring"), and a flat
        // test project (one file per class, no Features/ nesting) would otherwise turn every test
        // file's own name into a one-off "feature" and swamp the graph.
        var productFiles = snapshot.Files.Where(f => !f.LineCountOnly && !f.IsTestFile).ToList();
        var byPart = productFiles.GroupBy(f => PartsAggregator.AssignPart(f.PartKey, partKeys), StringComparer.Ordinal);

        var rings = new List<FeatureRing>();
        foreach (var partGroup in byPart)
        {
            var featureOfPath = partGroup.ToDictionary(f => f.Path, f => f.Feature, StringComparer.Ordinal);
            var graph = new Dictionary<string, List<(string To, int Weight)>>(StringComparer.Ordinal);
            var weights = new Dictionary<(string, string), int>();
            foreach (var file in partGroup)
            {
                var fromFeature = file.Feature;
                var linkedFeatures = new HashSet<string>(StringComparer.Ordinal);
                foreach (var usedPath in snapshot.Edges.Uses[file.Path])
                {
                    if (!featureOfPath.TryGetValue(usedPath, out var toFeature) || toFeature == fromFeature
                        || !linkedFeatures.Add(toFeature)) continue;
                    weights[(fromFeature, toFeature)] = weights.GetValueOrDefault((fromFeature, toFeature)) + 1;
                }
            }
            foreach (var ((from, to), weight) in weights)
            {
                if (!graph.TryGetValue(from, out var list)) graph[from] = list = [];
                list.Add((to, weight));
                if (!graph.ContainsKey(to)) graph[to] = [];
            }
            var partClock = Stopwatch.StartNew();
            var ring = Rings.Compute(partGroup.Key, graph);
            Trace(partClock, $"ring for {partGroup.Key} ({graph.Count} features, {weights.Count} edges, " +
                $"ring size {ring?.Features.Count ?? 0})");
            if (ring is not null) rings.Add(ring);
        }
        return rings;
    }

    /// <summary>Item 9: fills a still-missing older trend bucket by re-measuring the commit nearest its
    /// date. Lines, branches and file counts only; excluded from the three-minute measurement budget.</summary>
    private static Trend.QuickTotals? BackfillTrendBucket(GitReader git, string tip, DateOnly bucketStart)
    {
        var sha = git.CommitBeforeOrAt(tip, bucketStart.AddDays(4));
        if (sha is null) return null;
        var tsConfig = TsConfigResolver.Load(git, sha, git.ListFiles(sha));
        var snapshot = SnapshotBuilder.Analyze(git, sha, tsConfig);
        return snapshot.HasSupportedCode ? Trend.Summarize(snapshot.Files) with { Commit = sha } : null;
    }

    private static void Trace(Stopwatch stopwatch, string phase)
    {
        if (Environment.GetEnvironmentVariable("CODE_QUALITY_METRICS_TRACE") != "1") return;
        Console.Error.WriteLine($"code-quality-metrics: {stopwatch.ElapsedMilliseconds,8} ms  {phase}");
        Console.Error.Flush();
    }

    private static FileStatus Classify(string path, IReadOnlyDictionary<string, char>? changedPaths)
    {
        if (changedPaths is null) return FileStatus.Unchanged;
        if (!changedPaths.TryGetValue(path, out var status)) return FileStatus.Unchanged;
        return status == 'A' ? FileStatus.New : FileStatus.Changed;
    }

    internal static Dictionary<string, char> DiffPaths(GitReader git, string baseCommit, string commit)
    {
        // A/M/D name-status between base and commit, read through git plumbing like everything else.
        // --no-renames: the result's Status is only New, Changed or Unchanged (item 6), so a rename
        // must land on one deterministic side of that line rather than on git's similarity heuristic
        // or local `diff.renames` configuration (AGT-5781 fixture: "a renamed file").
        var start = new ProcessStartInfo("git") { WorkingDirectory = git.RepositoryRoot, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in new[] { "diff", "--no-renames", "--name-status", baseCommit, commit }) start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        process.Start();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git diff failed for {baseCommit} and {commit} (exit {process.ExitCode}).");
        var result = new Dictionary<string, char>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 2) continue;
            result[parts[^1]] = parts[0][0];
        }
        return result;
    }

    private static MeasurementResult EmptyResult(string commit, string? baseCommit, string? baseLabel, Stopwatch stopwatch)
    {
        var process = Process.GetCurrentProcess();
        var run = new RunInfo("code-quality-metrics (no supported code)", RuntimeInformation.ProcessArchitecture.ToString(),
            Environment.ProcessorCount, stopwatch.ElapsedMilliseconds, process.PeakWorkingSet64);
        return new MeasurementResult(SchemaVersions.Measurement, commit, baseCommit, baseLabel, RepositoryState.NoSupportedCode,
            run, [], [], [], [], [], [], [], new CommitHistorySummary(0, 0, 0), []);
    }
}
