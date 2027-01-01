using System.Text.RegularExpressions;
using Xunit;

namespace AgentStudio.Tests.Architecture;

public sealed class GitIndexRunSelectionGuardTests
{
    // An unconditional completion source binds the waiter to whichever run
    // happens to finish first. A guarded callback or a queue with a qualified
    // lookup can distinguish background work from the run under test.
    private static readonly Regex UnqualifiedCallback = new(
        @"\.RunCompleted\s*\+=\s*(?:\(\s*)?\w+(?:\s*\))?\s*=>\s*(?:\{\s*)?\w+\s*\.\s*(?:TrySetResult|SetResult)\s*\(",
        RegexOptions.CultureInvariant);

    private static readonly Regex QueueSubscription = new(
        @"\.RunCompleted\s*\+=\s*(?:(?:\(\s*)?\w+(?:\s*\))?\s*=>\s*\{?\s*)?"
        + @"(?<queue>\w+(?:\s*\.\s*\w+)*)\s*\.\s*Enqueue\b",
        RegexOptions.CultureInvariant);

    private const string UnqualifiedFirst =
        @"(?:\s*\.\s*(?:ToArray|ToList|AsEnumerable)\s*\(\s*\)|\s*\.\s*(?:Skip|Take)\s*\([^;()]*\))*"
        + @"\s*\.\s*First(?:OrDefault)?\s*\(\s*\)";

    [Fact]
    [Trait("Category", "Guard")]
    public void RunCompleted_waiters_must_select_a_qualified_completion()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var violations = CSharpSourceScanner.SourceFiles(root, "backend.Tests")
            .SelectMany(path =>
            {
                var source = CSharpSourceScanner.Read(path);
                if (!source.Contains("RunCompleted", StringComparison.Ordinal)) return Array.Empty<string>();
                var code = CSharpSourceScanner.MaskCommentsAndLiterals(source);
                return UnqualifiedSelections(code).Select(index =>
                    $"{CSharpSourceScanner.Relative(root, path)}:{CSharpSourceScanner.LineAt(code, index)}");
            });
        Assert.Empty(violations);
    }

    private static IEnumerable<int> UnqualifiedSelections(string code)
    {
        foreach (Match match in UnqualifiedCallback.Matches(code))
            yield return match.Index;

        var queues = QueueSubscription.Matches(code)
            .Select(match => string.Join(@"\s*\.\s*", match.Groups["queue"].Value.Split('.')
                .Select(segment => Regex.Escape(segment.Trim()))))
            .Distinct(StringComparer.Ordinal);
        foreach (var queue in queues)
        {
            foreach (Match match in Regex.Matches(code, $@"(?<![\w.]){queue}{UnqualifiedFirst}",
                RegexOptions.CultureInvariant))
                yield return match.Index;
        }
    }

    [Theory]
    [InlineData("index.RunCompleted += run => complete.TrySetResult(run);", true)]
    [InlineData("index.RunCompleted += (run) => { complete.SetResult(run); };", true)]
    [InlineData("index.RunCompleted += run => { if (Matches(run)) complete.TrySetResult(run); };", false)]
    [InlineData("index.RunCompleted += reports.Enqueue;", false)]
    [InlineData("index.RunCompleted += reports.Enqueue; Assert.Equal(0, reports.First().Spawns);", true)]
    [InlineData("index.RunCompleted += run => { harness.Reports.Enqueue(run); }; var result = harness.Reports.ToArray().Skip(mark).FirstOrDefault();", true)]
    [InlineData("index.RunCompleted += reports.Enqueue; var result = reports.First(Matches);", false)]
    [InlineData("index.RunCompleted += reports.Enqueue; var result = reports.Where(Matches).First();", false)]
    [InlineData("index.RunCompleted += reports.Enqueue; var result = other.Reports.First();", false)]
    public void Guard_detects_unconditional_first_completions(string source, bool rejected)
        => Assert.Equal(rejected, UnqualifiedSelections(source).Any());
}
