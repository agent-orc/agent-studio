namespace AgentStudio.CodeQualityMetrics;

public static class PartsAggregator
{
    /// <summary>Item 5 "Part": the four top-level folders with the most product lines; chooses the
    /// axis from the measured commit so the base snapshot can be aggregated onto the same parts.</summary>
    public static IReadOnlyList<string> ChoosePartKeys(IReadOnlyList<FileAnalysis> commitFiles)
        => commitFiles.Where(f => !f.IsTestFile)
            .GroupBy(f => f.PartKey, StringComparer.Ordinal)
            .OrderByDescending(g => g.Sum(f => f.Lines)).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(4).Select(g => g.Key).ToList();

    public static string AssignPart(string partKey, IReadOnlyList<string> chosenPartKeys)
        => chosenPartKeys.Contains(partKey, StringComparer.Ordinal) ? partKey : RepositoryFiles.OtherParts;

    public static PartSnapshot Aggregate(IReadOnlyList<FileAnalysis> files)
    {
        var product = files.Where(f => !f.IsTestFile).ToList();
        var test = files.Where(f => f.IsTestFile).ToList();
        var productCode = product.Where(f => !f.LineCountOnly).ToList();
        var markup = product.Where(f => f.LineCountOnly).ToList();
        var lineCounts = productCode.Select(f => f.Lines).OrderBy(x => x).ToArray();
        var methodSummaries = productCode.Select(f => f.Methods).ToList();
        var totalMethods = methodSummaries.Sum(m => m.MethodCount);
        var medianMethodLines = MedianWeighted(methodSummaries);

        return new PartSnapshot(
            ProductFiles: productCode.Count,
            ProductLines: productCode.Sum(f => f.Lines),
            TemplateAndStyleLines: markup.Sum(f => f.Lines),
            MedianLinesPerFile: Median(lineCounts),
            MaxLinesPerFile: lineCounts.Length == 0 ? 0 : lineCounts.Max(),
            Methods: totalMethods,
            MedianLinesPerMethod: medianMethodLines,
            CommentLines: productCode.Sum(f => f.CommentLines),
            DuplicateLines: productCode.Sum(f => f.DuplicateLines),
            FilesOver500Lines: productCode.Count(f => f.Lines > 500),
            MethodsOver60Lines: methodSummaries.Sum(m => m.MethodsOver60Lines),
            Branches: productCode.Sum(f => f.Branches),
            FilesOver80Branches: productCode.Count(f => f.Branches > 80),
            MethodsOver15Branches: methodSummaries.Sum(m => m.MethodsOver15Branches),
            MethodsNestedDeeperThan4: methodSummaries.Sum(m => m.MethodsNestedOver4),
            MethodsWithMoreThan7Parameters: methodSummaries.Sum(m => m.MethodsOver7Parameters),
            TestMethods: test.Sum(f => f.Signals.TestMethods),
            TestFiles: test.Count,
            TestLines: test.Sum(f => f.Lines),
            SkippedTests: test.Sum(f => f.Signals.SkippedTests),
            FixedWaits: test.Sum(f => f.Signals.FixedWaits),
            TestFilesStartingAServer: test.Count(f => f.Signals.StartsAServer),
            TestFilesWithoutVisibleCheck: test.Count(f => f.Signals.WithoutVisibleCheck),
            EmptyCatchBlocks: product.Sum(f => f.Signals.EmptyCatchBlocks),
            CatchesOfAnyError: product.Sum(f => f.Signals.CatchesOfAnyError),
            BlockingWaits: product.Sum(f => f.Signals.BlockingWaits),
            SharedStaticState: product.Sum(f => f.Signals.SharedStaticState),
            SuppressedWarnings: files.Sum(f => f.Signals.SuppressedWarnings),
            BangOperator: files.Sum(f => f.Signals.BangOperator),
            AnyType: files.Sum(f => f.Signals.AnyType),
            ImportantDeclarations: files.Sum(f => f.Signals.ImportantDeclarations),
            TodoFixmeHack: files.Sum(f => f.Signals.TodoFixmeHack));
    }

    private static int Median(int[] sorted)
    {
        if (sorted.Length == 0) return 0;
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2]
            : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static int MedianWeighted(IReadOnlyList<MethodAnalyzer.Summary> summaries)
    {
        // Each file contributes its own median once; a simple, stable proxy for a part-wide median
        // of lines-per-method without re-deriving every method's exact line span across files.
        var values = summaries.Where(s => s.MethodCount > 0).Select(s => s.MedianLinesPerMethod).OrderBy(x => x).ToArray();
        return Median(values);
    }
}
