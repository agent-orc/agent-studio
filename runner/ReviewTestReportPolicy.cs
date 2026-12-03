using AgentStudio.TaskServer.Contracts;

using System.Text.RegularExpressions;

namespace AgentRunner;

/// <summary>Requires a completed test run or an explicitly empty VSTest filter.</summary>
internal static partial class ReviewTestReportPolicy
{
    internal const string MissingReportClassification = "TestReportUnavailable";

    internal static bool Missing(ReviewCommandDto command, ProcessResult result, bool setupChanged = false)
    {
        if (!command.CompareToBaseline || ReviewBaselineModes.IsExitStatus(command.BaselineMode)) return false;
        if (command.RequiredTests is { } required)
            return ReviewRequiredTestPolicy.Missing(required, result.ReviewTestRun, result.ExitCode, signal: null) is not null;
        if (EmptySelectionFilter(command, result) is not null) return false;
        // A successful custom command can prove its exit status without using
        // one of the test reporters we parse. Keep incomplete known runners
        // visible as infrastructure failures rather than treating them as green.
        if (result.Success && !HasExplicitMissingReport(result)
            && !LooksLikeIncompleteRunner(result)
            && !RecognizedRunner(command, result)
            && !setupChanged) return false;
        var failures = RemoteReviewWorkspace.ParsedTestFailures(result);
        return (result.ExitCode != 0 && failures.Count == 0)
               || !ReviewBaselineTestResultPolicy.HasResult(failures, result.StdOut, result.StdErr);
    }

    internal static bool NeedsSetupCheck(ReviewCommandDto command, ProcessResult result)
        => command.CompareToBaseline
           && !ReviewBaselineModes.IsExitStatus(command.BaselineMode)
           && result.Success
           && EmptySelectionFilter(command, result) is null
           && !Missing(command, result)
           && !ReviewBaselineTestResultPolicy.HasResult(
               RemoteReviewWorkspace.ParsedTestFailures(result), result.StdOut, result.StdErr);

    internal static string? EmptySelectionFilter(ReviewCommandDto command, ProcessResult result)
    {
        if (command.RequiredTests is not null || ReviewCommandKinds.IsAgent(command.ExecutionKind)
            || !result.Success || HasExplicitMissingReport(result)) return null;
        var invocation = Path.GetFileNameWithoutExtension(command.FileName) + " "
                         + string.Join(' ', command.Arguments);
        if (!DotNetTestInvocation().IsMatch(invocation)) return null;
        var filter = ReadFilter(command, invocation);
        if (string.IsNullOrWhiteSpace(filter)) return null;
        var output = result.StdOut + "\n" + result.StdErr;
        return NoMatchingTests().Matches(output).Any(match => MatchesReportedFilter(match.Groups["filter"].Value, filter))
            && !ReviewTestFailureAttribution.TestHostAborted(output)
            && !ReviewBaselineTestResultPolicy.HasResult(RemoteReviewWorkspace.ParsedTestFailures(result), result.StdOut, result.StdErr)
            ? filter : null;
    }

    private static bool MatchesReportedFilter(string reported, string filter)
    {
        // VSTest displays the first 256 characters and an ellipsis for longer
        // filters. The verdict still cites the complete command argument.
        const int displayLimit = 256;
        return reported == filter || filter.Length > displayLimit && reported == filter[..displayLimit] + "...";
    }

    private static string ReadFilter(ReviewCommandDto command, string invocation)
    {
        if (string.Equals(Path.GetFileNameWithoutExtension(command.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            for (var index = 0; index < command.Arguments.Count; index++)
            {
                var argument = command.Arguments[index];
                if (argument == "--filter" && index + 1 < command.Arguments.Count) return command.Arguments[index + 1];
                if (argument.StartsWith("--filter=", StringComparison.Ordinal)) return argument["--filter=".Length..];
            }
            return "";
        }
        return FilterArgument().Match(invocation).Groups["filter"].Value;
    }

    [GeneratedRegex(@"\bdotnet\s+test(?:\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex DotNetTestInvocation();

    [GeneratedRegex(@"(?m)^[ \t]*No test matches the given (?:testcase )?filter `(?<filter>[^`\r\n]+)`(?: in |[ \t\r]*$)",
        RegexOptions.CultureInvariant)]
    private static partial Regex NoMatchingTests();

    [GeneratedRegex(@"(?:^|\s)--filter(?:\s+|=)(?:""(?<filter>[^""]+)""|'(?<filter>[^']+)'|(?<filter>\S+))",
        RegexOptions.CultureInvariant)]
    private static partial Regex FilterArgument();

    private static bool RecognizedRunner(ReviewCommandDto command, ProcessResult result)
    {
        var invocation = Path.GetFileNameWithoutExtension(command.FileName) + " "
                         + string.Join(' ', command.Arguments);
        var output = result.StdOut + "\n" + result.StdErr;
        return RunnerInvocation().IsMatch(invocation) || EmptyRunnerOutput().IsMatch(output);
    }

    [GeneratedRegex(@"\b(?:dotnet\s+test|node\s+--test|(?:jest|vitest)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RunnerInvocation();

    [GeneratedRegex(@"(?im)\b(?:No test is available|No tests? found|No test files found|Total(?: tests)?:\s*0\b|Passed:\s*0\b|Tests:?\s+0\b|Test Files\s+0\b)|^\s*#\s*tests\s+0\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex EmptyRunnerOutput();

    private static bool LooksLikeIncompleteRunner(ProcessResult result)
    {
        var output = result.StdOut + "\n" + result.StdErr;
        return output.Contains("Application bundle generation complete", StringComparison.Ordinal)
               && !ReviewBaselineTestResultPolicy.HasResult([], result.StdOut, result.StdErr);
    }

    internal static string MissingPhase(ProcessResult result)
    {
        var output = result.StdOut + "\n" + result.StdErr;
        if (!output.Contains("Application bundle generation complete", StringComparison.Ordinal))
            return "test runner did not report a completed test";
        return output.Contains(" RUN  v", StringComparison.Ordinal)
            ? "Vitest started but did not report a completed test"
            : "Angular bundle completed but Vitest did not report a run";
    }

    internal static string MissingReportPath(ProcessResult result, string consoleArtifactPath)
    {
        var match = VitestReportPath().Match(result.StdOut + "\n" + result.StdErr);
        return match.Success ? match.Groups["path"].Value.TrimEnd(':') : consoleArtifactPath;
    }

    internal static bool HasExplicitMissingReport(ProcessResult result)
        => VitestReportPath().IsMatch(result.StdOut + "\n" + result.StdErr);

    [GeneratedRegex(@"Vitest completed without (?:a readable report at|test results in) (?<path>\S+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex VitestReportPath();

    internal static string? SetupChangeReason(IReadOnlyList<string> nameStatusLines)
    {
        foreach (var line in nameStatusLines)
        {
            var fields = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2) continue;
            var status = fields[0];
            // Git lists both paths for renames and copies. Either end can be
            // the test setup or a spec, even when the other end is not.
            foreach (var field in fields.Skip(1))
            {
                var path = field.Replace('\\', '/');
                if (path is "frontend/angular.json" or "frontend/vitest.config.ts" or "frontend/vitest.release.config.ts"
                    or "frontend/package.json" or "frontend/package-lock.json" or "global.json"
                    || path.EndsWith(".runsettings", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("frontend/scripts/", StringComparison.Ordinal)
                       && (path.Contains("test", StringComparison.OrdinalIgnoreCase)
                           || path.Contains("report", StringComparison.OrdinalIgnoreCase)))
                    return $"test configuration or runner changed: {path}";
                if (status[0] is 'A' or 'D' or 'R' or 'C'
                    && (path.EndsWith(".spec.ts", StringComparison.OrdinalIgnoreCase)
                        || path.EndsWith(".test.ts", StringComparison.OrdinalIgnoreCase)
                        || path.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase)))
                    return $"spec file list changed: {path}";
            }
        }
        return null;
    }
}
