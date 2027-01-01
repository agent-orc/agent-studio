using System.Diagnostics;

namespace AgentStudio.CodeQualityMetrics;

/// <summary>Builds every per-file fact for one commit (item 1): reads each measured file through git,
/// strips comments and string content once, and runs the line, branch, method, link and content-signal
/// passes over that single stripped representation.</summary>
public static class SnapshotBuilder
{
    public sealed record Snapshot(IReadOnlyList<FileAnalysis> Files, LinkGraph.Edges Edges, bool HasSupportedCode,
        IReadOnlyDictionary<string, List<string>> TestFilesByTarget);

    public static Snapshot Analyze(GitReader git, string commit, TsConfigResolver tsConfig)
    {
        var clock = Stopwatch.StartNew();
        var tree = git.ListTree(commit);
        var measuredEntries = tree.Where(e => RepositoryFiles.IsMeasuredCode(e.Path)).ToList();
        var markupEntries = tree.Where(e => RepositoryFiles.IsLineCountOnly(e.Path)).ToList();
        if (measuredEntries.Count == 0 && markupEntries.Count == 0)
            return new Snapshot([], new LinkGraph.Edges(new Dictionary<string, List<string>>(), new Dictionary<string, List<string>>()), false,
                new Dictionary<string, List<string>>());

        // One `git cat-file --batch` process for every file instead of one `git show` process per
        // file: the difference between a few seconds and minutes of pure process-spawn overhead at
        // repository scale (AGT-5781 acceptance: under three minutes at 6,300+ files).
        var blobs = git.ReadBlobsBatch(measuredEntries.Select(e => e.BlobSha).Concat(markupEntries.Select(e => e.BlobSha)));
        Trace(clock, $"batch read {measuredEntries.Count + markupEntries.Count} blobs");

        var sources = new List<LinkGraph.FileSource>();
        var codeFiles = new Dictionary<string, (string Raw, LineCounter.Stripped Stripped, string StrippedJoined, string CommentText)>(StringComparer.Ordinal);
        foreach (var (path, blobSha) in measuredEntries)
        {
            if (!blobs.TryGetValue(blobSha, out var raw)) continue;
            var language = RepositoryFiles.LanguageOf(path);
            var stripped = LineCounter.Strip(raw, language);
            var strippedJoined = string.Join('\n', stripped.Lines);
            var rawLines = raw.Split('\n');
            var commentText = string.Join('\n', rawLines.Where((line, i) => stripped.IsCommentOnly[i]));
            codeFiles[path] = (raw, stripped, strippedJoined, commentText);
            sources.Add(new LinkGraph.FileSource(path, raw, strippedJoined, language));
        }
        Trace(clock, "strip");
        var edges = LinkGraph.Build(sources, tsConfig);
        Trace(clock, "link graph");

        var testFilesByTarget = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var files = new List<FileAnalysis>();
        foreach (var (path, (raw, stripped, strippedJoined, commentText)) in codeFiles)
        {
            var isTestFile = RepositoryFiles.IsTestFile(path);
            var language = RepositoryFiles.LanguageOf(path);
            var lines = LineCounter.CountNonBlankLines(stripped.Lines);
            var branches = LineCounter.CountBranches(strippedJoined);
            var commentLines = stripped.IsCommentOnly.Count(x => x);
            var duplicateLines = LineCounter.CountDuplicateLines(stripped.Lines);
            var methods = MethodAnalyzer.Analyze(strippedJoined);
            var signals = ContentSignals.Analyze(raw, strippedJoined, commentText, isTestFile, language);
            files.Add(new FileAnalysis(path, RepositoryFiles.TopLevelPartKey(path), RepositoryFiles.FeatureOf(path),
                isTestFile, language, LineCountOnly: false, lines, branches, commentLines, duplicateLines, methods, signals));
            if (isTestFile)
            {
                foreach (var named in edges.Uses[path])
                {
                    if (!testFilesByTarget.TryGetValue(named, out var list)) testFilesByTarget[named] = list = [];
                    list.Add(path);
                }
            }
        }
        Trace(clock, $"per-file analysis ({files.Count} files)");
        foreach (var (path, blobSha) in markupEntries)
        {
            if (!blobs.TryGetValue(blobSha, out var raw)) continue;
            var lines = raw.Split('\n').Count(line => line.Trim().Length > 0);
            var signals = ContentSignals.Analyze(raw, raw, "", isTestFile: false, SourceLanguage.Markup);
            files.Add(new FileAnalysis(path, RepositoryFiles.TopLevelPartKey(path), RepositoryFiles.FeatureOf(path),
                false, SourceLanguage.Markup, LineCountOnly: true, lines, 0, 0, 0,
                new MethodAnalyzer.Summary(0, 0, 0, 0, 0, 0, 0, 0, 0), signals));
        }
        return new Snapshot(files, edges, true, testFilesByTarget);
    }

    private static void Trace(Stopwatch clock, string phase)
    {
        if (Environment.GetEnvironmentVariable("CODE_QUALITY_METRICS_TRACE") != "1") return;
        Console.Error.WriteLine($"code-quality-metrics:   {clock.ElapsedMilliseconds,8} ms  {phase}");
        Console.Error.Flush();
    }
}
