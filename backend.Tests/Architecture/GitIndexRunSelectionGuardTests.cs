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

    [Fact]
    public void RunCompleted_callbacks_must_qualify_single_completion_waiters()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var violations = CSharpSourceScanner.SourceFiles(root, "backend.Tests")
            .SelectMany(path =>
            {
                var source = CSharpSourceScanner.Read(path);
                if (!source.Contains("RunCompleted", StringComparison.Ordinal)) return Array.Empty<string>();
                var code = CSharpSourceScanner.MaskCommentsAndLiterals(source);
                return UnqualifiedCallback.Matches(code).Select(match =>
                    $"{CSharpSourceScanner.Relative(root, path)}:{CSharpSourceScanner.LineAt(code, match.Index)}");
            });
        Assert.Empty(violations);
    }

    [Theory]
    [InlineData("index.RunCompleted += run => complete.TrySetResult(run);", true)]
    [InlineData("index.RunCompleted += (run) => { complete.SetResult(run); };", true)]
    [InlineData("index.RunCompleted += run => { if (Matches(run)) complete.TrySetResult(run); };", false)]
    [InlineData("index.RunCompleted += reports.Enqueue;", false)]
    public void Guard_detects_unconditional_first_completions(string source, bool rejected)
        => Assert.Equal(rejected, UnqualifiedCallback.IsMatch(source));
}
