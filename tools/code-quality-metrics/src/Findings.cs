namespace AgentStudio.CodeQualityMetrics;

/// <summary>Item 8: too-complex (over 80 branches), file-too-long (over 500 lines), no-direct-test
/// (over 80 lines, over 10 branches, no test file names it).</summary>
public static class RuleFindings
{
    public const string TooComplex = "too-complex";
    public const string FileTooLong = "file-too-long";
    public const string NoDirectTest = "no-direct-test";

    public static IReadOnlyList<string> Rules { get; } = [TooComplex, FileTooLong, NoDirectTest];

    public static IReadOnlyDictionary<string, HashSet<string>> Evaluate(IReadOnlyList<FileAnalysis> files,
        IReadOnlyDictionary<string, List<string>> testFilesByPath)
    {
        var result = Rules.ToDictionary(rule => rule, _ => new HashSet<string>(StringComparer.Ordinal));
        foreach (var file in files.Where(f => !f.IsTestFile && !f.LineCountOnly))
        {
            if (file.Branches > 80) result[TooComplex].Add(file.Path);
            if (file.Lines > 500) result[FileTooLong].Add(file.Path);
            var hasDirectTest = testFilesByPath.TryGetValue(file.Path, out var testers) && testers.Count > 0;
            if (file.Lines > 80 && file.Branches > 10 && !hasDirectTest) result[NoDirectTest].Add(file.Path);
        }
        return result;
    }

    public static IReadOnlyList<RuleFinding> Diff(
        IReadOnlyDictionary<string, HashSet<string>> commitFindings,
        IReadOnlyDictionary<string, HashSet<string>> baseFindings,
        Func<string, string> partOf)
    {
        var findings = new List<RuleFinding>();
        foreach (var rule in Rules)
        {
            var current = commitFindings.GetValueOrDefault(rule, []);
            var before = baseFindings.GetValueOrDefault(rule, []);
            foreach (var path in current)
                findings.Add(new RuleFinding(rule, path, partOf(path), IsNew: !before.Contains(path), IsFixed: false));
            foreach (var path in before.Except(current))
                findings.Add(new RuleFinding(rule, path, partOf(path), IsNew: false, IsFixed: true));
        }
        return findings;
    }
}
