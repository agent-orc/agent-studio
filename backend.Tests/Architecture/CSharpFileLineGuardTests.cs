using System.Globalization;
using Xunit;

namespace AgentStudio.Tests.Architecture;

[Trait("Category", "Guard")]
public sealed class CSharpFileLineGuardTests
{
    private const int LineCeiling = 2000;
    private const string BaselinePath = "backend.Tests/Architecture/Fixtures/csharp-file-line-baseline.tsv";

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "bin-test", "obj-test", "artifacts", "node_modules", "coverage", "TestResults",
        "test-results", "results", "agent-taskboard-workspace",
    };

    [Fact]
    public void CSharp_files_stay_within_their_line_limits()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var baseline = File.ReadLines(Path.Combine(root, BaselinePath))
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split('\t'))
            .ToDictionary(fields => fields[0], fields => int.Parse(fields[1], CultureInfo.InvariantCulture),
                StringComparer.Ordinal);
        var violations = new List<string>();
        var oversizedFiles = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in SourceFiles(root))
        {
            var lines = File.ReadLines(file).Count();
            if (lines <= LineCeiling)
                continue;

            var path = CSharpSourceScanner.Relative(root, file);
            oversizedFiles.Add(path);
            var limit = baseline.GetValueOrDefault(path, LineCeiling);
            if (lines > limit)
                violations.Add($"{path} has {lines} lines (limit {limit}). Move code into a smaller source file.");
            else if (lines < limit)
                violations.Add($"{path} has shrunk to {lines} lines. Lower its baseline from {limit} to {lines}.");
        }

        foreach (var path in baseline.Keys.Except(oversizedFiles, StringComparer.Ordinal))
            violations.Add($"{path} is absent or at most {LineCeiling} lines. Remove its baseline entry.");

        Assert.True(violations.Count == 0,
            $"C# line limits may only shrink. Baseline: {BaselinePath}\n" +
            string.Join("\n", violations.Order(StringComparer.Ordinal)));
    }

    private static IEnumerable<string> SourceFiles(string directory)
    {
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs", options))
            yield return file;

        foreach (var child in Directory.EnumerateDirectories(directory, "*", options))
        {
            var name = Path.GetFileName(child);
            var gitMarker = Path.Combine(child, ".git");
            if (name.StartsWith('.') || ExcludedDirectories.Contains(name) || Path.Exists(gitMarker))
                continue;

            foreach (var file in SourceFiles(child))
                yield return file;
        }
    }
}
