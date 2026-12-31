using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Evidence required to charge a backend test failure to a delivery.</summary>
internal static partial class ReviewTestFailureAttribution
{
    internal const string HostCrashEvidence = "test-host crash: ";

    internal static bool IsTestCommand(ReviewCommandDto command)
    {
        var invocation = (command.FileName + " " + string.Join(' ', command.Arguments))
            .Replace('\\', '/');
        return invocation.Contains("dotnet test", StringComparison.OrdinalIgnoreCase)
               || invocation.Contains("node --test", StringComparison.OrdinalIgnoreCase)
               || invocation.Contains("npm test", StringComparison.OrdinalIgnoreCase)
               || invocation.Contains("ng test", StringComparison.OrdinalIgnoreCase)
               || invocation.Contains("run test", StringComparison.OrdinalIgnoreCase)
               || invocation.Contains("jest", StringComparison.OrdinalIgnoreCase)
               || invocation.Contains("vitest", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsBackendTestCommand(ReviewCommandDto command)
        => (command.FileName + " " + string.Join(' ', command.Arguments))
            .Replace('\\', '/')
            .Contains("backend.Tests/", StringComparison.OrdinalIgnoreCase);

    internal static bool BackendChanged(IReadOnlyList<string> changedPaths)
        => changedPaths.Any(path => path.Replace('\\', '/')
            .StartsWith("backend/", StringComparison.Ordinal));

    internal static DeliveryFailureDiagnosisResult? Diagnose(
        IReadOnlyList<string> candidate,
        IReadOnlyList<string>? cleanRepeat,
        IReadOnlyList<string> baseline,
        int baselineExitCode,
        bool backendTest,
        bool? backendChanged,
        IReadOnlyList<string>? runOutputs = null)
    {
        // AGT-3755: an aborted test host fails whatever was running when it
        // died; those names say nothing about the delivery.
        if (runOutputs?.FirstOrDefault(TestHostAborted) is { } crashed)
            return Environment(HostCrashEvidence
                + "the test host process aborted; "
                + (CrashCause(crashed) is { } cause ? $"cause: {cause}. " : "no unobserved exception in the output. ")
                + "The tests running at the abort are not new failures of this delivery.");
        if (backendTest && backendChanged is null)
            return new DeliveryFailureDiagnosisResult(
                DeliveryFailureDiagnosis.FirstOccurrence, 0.2,
                ["The backend diff could not be read; a backend test failure cannot be attributed without it."]);
        if (backendTest && backendChanged == false)
            return Environment("The delivery changes no file under backend/; a backend test failure cannot be attributed to this delivery by test output alone.");

        if (cleanRepeat is not null && AssertionsNeedingControl(candidate, cleanRepeat, baseline) is { Count: > 0 } assertions)
            return new(DeliveryFailureDiagnosis.FirstOccurrence, 0.2,
                [$"Incomplete exact-test evidence for {string.Join(", ", assertions)}: matching candidate repeats and passing same-filter base controls are unavailable."]);

        if (cleanRepeat is { Count: > 0 } && !Same(candidate, cleanRepeat))
            return Environment("Candidate and clean repeat failed different tests; the failing set varies on the review host.");

        if (backendTest && baselineExitCode != 0 && !Same(candidate, baseline))
            return Environment("The integration baseline also failed, and its failing set differs from the candidate; the review host failure set varies.");

        return null;
    }

    internal static IReadOnlyList<string> AssertionsNeedingControl(
        IReadOnlyList<string> candidate, IReadOnlyList<string> repeat, IReadOnlyList<string> baseline)
        => Same(candidate, repeat) && (baseline.Count == 0 || Same(candidate, baseline))
            ? []
            : candidate.Intersect(repeat, StringComparer.Ordinal).Except(baseline, StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();

    internal static bool TryObserveExactCandidateRepeat(
        CommandExecution execution, bool blockedByBuild, [NotNullWhen(true)] ReviewCommandEvidenceDto? repeat,
        bool required, string test, string fingerprint, string? repeatFingerprint, out string? refusalReason)
    {
        var process = execution.Process;
        if (TestHostAborted(process.StdOut + process.StdErr))
            refusalReason = "candidate exact-test repeat aborted its test host";
        else if (blockedByBuild || repeat is null || execution.Signal is not null
            || process.ExitCode is not (> 0 and < 124)
            || (required ? !ReviewRequiredTestPolicy.ObservedExactCase(repeat, test, "Failed")
                : !ReviewRepeatFilterPolicy.ObservedSelectedFailure(test, RemoteReviewWorkspace.ParsedTestFailures(process))))
            refusalReason = "candidate exact-test repeat did not establish the selected failure under the method filter";
        else if (repeatFingerprint is null)
            refusalReason = "candidate exact-test repeat has no unambiguous assertion fingerprint";
        else if (fingerprint != repeatFingerprint)
            refusalReason = "candidate exact-test repeat has a different assertion fingerprint";
        else
        {
            refusalReason = null;
            return true;
        }

        return false;
    }

    internal static bool ObservedExactPass(string output, string test)
        => UncapturedConsoleLines(output.Split('\n'), 0)
            .Count(item => ReviewTargetedRerunPolicy.PassedTestName(item.Heading) == test) == 1;

    internal static string? AssertionFingerprint(
        string attemptRoot, string stepId, string test, ProcessResult process)
    {
        // Prefer the detailed VSTest block to xUnit's earlier, potentially
        // interleaved report. Never combine the streams into one assertion.
        var streams = new[] { process.StdOut, process.StdErr }.Select(stream => stream.Split('\n')).ToArray();
        foreach (var vstest in new[] { true, false })
        {
            var matches = streams.SelectMany(lines => UncapturedConsoleLines(lines, 0)
                .Where(item => IsAssertionHeading(item.Heading, test, vstest))
                .Select(item => (lines, item.Index))).ToArray();
            if (matches.Length == 0) continue;
            if (matches.Length != 1) return null;
            var (raw, start) = matches[0];
            var leading = LeadingAnsi().Match(raw[start]).Value;
            var trailing = TrailingAnsi().Match(raw[start]).Value;
            // VSTest can colour just the result heading. Use the framing
            // label to distinguish this from colouring the whole block.
            if (vstest && start + 1 < raw.Length && raw[start + 1].Trim() == "Error Message:")
                leading = trailing = "";
            var xunit = XunitPrefix().IsMatch(AnsiEscape().Replace(raw[start], ""));
            var diagnostic = new List<string>();
            var stack = false;
            var source = false;
            var message = false;
            for (var index = start + 1; index < raw.Length; index++)
            {
                var heading = ConsoleHeading(raw[index]);
                if (TestResultHeading().IsMatch(heading) || TestRunSummary().IsMatch(heading)
                    || (process.ReviewTestReportPath is { } reportPath && heading == $"Results File: {reportPath}"))
                {
                    // Without a stack boundary, this could be text asserted by
                    // the test. A partial message cannot prove a reproduction.
                    if (!stack || HasAmbiguousStackAfterBoundary(raw, index, heading))
                        return null;
                    break;
                }
                if (index == raw.Length - 1 && raw[index].Length == 0) break;
                var line = raw[index];
                if (leading.Length > 0 || trailing.Length > 0)
                {
                    if (!line.StartsWith(leading, StringComparison.Ordinal)
                        || !line.EndsWith(trailing, StringComparison.Ordinal)
                        || line.Length < leading.Length + trailing.Length)
                        return null;
                    line = line.Substring(leading.Length, line.Length - leading.Length - trailing.Length);
                }
                if (xunit)
                {
                    var prefix = XunitPrefix().Match(line);
                    if (!prefix.Success) return null;
                    line = line[prefix.Length..];
                }
                // Remove one framing label, never whitespace or message lines
                // that happen to look like console metadata.
                if (vstest && index == start + 1)
                {
                    if (line.Trim() != "Error Message:") return null;
                    continue;
                }
                if (line.Trim() == "Stack Trace:")
                {
                    if (stack || !message) return null;
                    stack = true;
                }
                else if (stack && StackSource().Match(line) is { Success: true } location)
                {
                    source = true;
                    var path = location.Groups["path"];
                    line = line[..path.Index] + ReviewFailureFingerprint.NormalizePaths(attemptRoot, path.Value)
                        + line[(path.Index + path.Length)..];
                }
                if (!stack && !string.IsNullOrWhiteSpace(line)) message = true;
                if (stack && string.IsNullOrWhiteSpace(line)) continue;
                if (stack && XunitPrefix().Match(line) is { Success: true } footer
                    && line[footer.Length..].TrimStart().StartsWith("Finished: ", StringComparison.Ordinal))
                    continue;
                diagnostic.Add(line);
            }
            // Identical messages from different assertions in one method need
            // their source locations. Missing locations are incomplete proof.
            if (!source || diagnostic.All(string.IsNullOrWhiteSpace)) return null;
            var identity = string.Join('\n', diagnostic);
            return ReviewFailureFingerprint.Prefix + Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(stepId + "\n" + test + "\n" + identity))).ToLowerInvariant();
        }
        return null;
    }

    private static bool HasAmbiguousStackAfterBoundary(string[] lines, int start, string boundary)
    {
        var afterSummary = TestRunSummary().IsMatch(boundary);
        if (!afterSummary && !IsNonFailingResult(boundary)) return false;

        // A sibling's output can contain stack text. Keep looking at each
        // boundary so that a later bare stack cannot confirm a partial assertion.
        foreach (var (_, line, heading) in UncapturedConsoleLines(lines, start).Skip(1))
        {
            if (TestRunSummary().IsMatch(heading))
                afterSummary = true;
            else if (!afterSummary && TestResultHeading().IsMatch(heading))
            {
                // A failed sibling has its own stack diagnostic.
                if (!IsNonFailingResult(heading)) break;
            }
            else if (heading == "Stack Trace:" || StackSource().IsMatch(line) || StackFrame().IsMatch(line))
                return true;
        }
        return false;
    }

    private static IEnumerable<(int Index, string Line, string Heading)> UncapturedConsoleLines(string[] lines, int start)
    {
        var afterSummary = false;
        var nonFailingResult = false;
        var inSiblingOutput = false;
        for (var index = start; index < lines.Length; index++)
        {
            var line = AnsiEscape().Replace(lines[index], "");
            // VSTest prefixes each captured line, including blank lines. Its
            // payload can look exactly like another test result or a summary.
            if (inSiblingOutput && line.StartsWith(' ')) continue;
            inSiblingOutput = false;
            line = XunitPrefix().Replace(line, "");
            var heading = line.Trim();
            // A run summary closes sibling framing for the rest of the stream.
            if (TestRunSummary().IsMatch(heading))
                afterSummary = true;
            else if (!afterSummary && TestResultHeading().IsMatch(heading))
                nonFailingResult = IsNonFailingResult(heading);
            else if (!afterSummary && nonFailingResult && (heading is "Standard Output Messages:" or "Standard Error Messages:"
                or "Debug Traces Messages:" or "Additional Information Messages:"))
                inSiblingOutput = true;
            yield return (index, line, heading);
        }
    }

    private static bool IsNonFailingResult(string heading)
        => heading.StartsWith("Passed ", StringComparison.Ordinal)
            || heading.StartsWith("Skipped ", StringComparison.Ordinal);

    private static string StripConsoleFraming(string line)
        => XunitPrefix().Replace(AnsiEscape().Replace(line, ""), "");

    private static string ConsoleHeading(string line)
        => StripConsoleFraming(line).Trim();

    private static bool IsAssertionHeading(string heading, string test, bool vstest)
        => vstest
            ? heading == "Failed " + test || (heading.StartsWith("Failed " + test + " [", StringComparison.Ordinal)
                && TestResultHeading().IsMatch(heading))
            : heading == test + " [FAIL]";

    internal static bool IsXunitFailureNotice(string? text, IReadOnlySet<string> failures)
    {
        const string suffix = " [FAIL]";
        if (text is null) return false;
        var line = AnsiEscape().Replace(text, "").Trim();
        var prefix = XunitPrefix().Match(line);
        return prefix.Success && line.Length > prefix.Length + suffix.Length
            && line.EndsWith(suffix, StringComparison.Ordinal)
            && failures.Contains(line[prefix.Length..^suffix.Length].TrimStart());
    }

    [GeneratedRegex(@"^(?:\x1b\[[0-?]*[ -/]*[@-~])+")]
    private static partial Regex LeadingAnsi();

    [GeneratedRegex(@"(?:\x1b\[[0-?]*[ -/]*[@-~])+$")]
    private static partial Regex TrailingAnsi();

    [GeneratedRegex(@"^(?:(?:Failed|Passed|Skipped) .+ \[[0-9.,<> hms]+\]|[\w.+`]+(?:\(.*\))? \[FAIL\])$")]
    private static partial Regex TestResultHeading();

    [GeneratedRegex(@"^(?:Test Run (?:Failed|Successful|Aborted)\.?|(?:Failed|Passed)!\s+-\s+Failed:.*|Total tests: [0-9]+)$")]
    private static partial Regex TestRunSummary();

    [GeneratedRegex(@"^(?:[ \t]+at .+ in (?<path>.+):line [0-9]+|[ \t]+(?<path>(?:/|[A-Za-z]:[/\\]).+)\([0-9]+(?:,[0-9]+)?\): at .+)\r?$")]
    private static partial Regex StackSource();

    [GeneratedRegex(@"^[ \t]+at .+\(.*\)")]
    private static partial Regex StackFrame();

    internal static DeliveryFailureDiagnosisResult DiagnoseAssertions(IReadOnlyList<ReviewAssertionEvidenceDto> proofs)
    {
        foreach (var proof in proofs.Where(proof => proof.IncompleteReason is null))
        {
            var diagnosis = DeliveryFailureDiagnosis.Classify(new(
                proof.Fingerprint, true, null, false, proof.RepeatFingerprint));
            if (diagnosis.ChargesCard)
                return diagnosis with { Evidence = diagnosis.Evidence.Prepend(
                    $"exact-test assertion: {proof.Test}; filter={proof.Filter}").ToArray() };
        }
        return new(DeliveryFailureDiagnosis.FirstOccurrence, 0.2, proofs.Select(proof =>
            $"Incomplete exact-test evidence for {proof.Test}: {proof.IncompleteReason ?? "assertion fingerprint did not match"}; "
            + $"fingerprint={proof.Fingerprint ?? "unavailable"}; repeat={proof.RepeatFingerprint ?? "unavailable"}").ToArray());
    }

    internal static bool TestHostAborted(string output)
        => AbortedHost().IsMatch(output);

    /// <summary>The first exception line a crash handler wrote, for example <c>[UnobservedTaskException] System.X: message</c>.</summary>
    internal static string? CrashCause(string output)
        => CrashLine().Match(output) is { Success: true } match ? match.Groups["cause"].Value.Trim() : null;

    internal static bool IsHostCrash(DeliveryFailureDiagnosisResult? diagnosis)
        => diagnosis?.Evidence.Any(item => item.StartsWith(
            ReviewUnattributedTestFailurePolicy.EvidencePrefix + HostCrashEvidence, StringComparison.Ordinal)) == true;

    [GeneratedRegex(@"Test Run Aborted|active test run was aborted|test host (?:process )?(?:crashed|terminated)|host process exited unexpectedly", RegexOptions.IgnoreCase)]
    private static partial Regex AbortedHost();

    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex AnsiEscape();

    [GeneratedRegex(@"^[ \t]*\[xUnit\.net [^\]]+\][ \t]?")]
    private static partial Regex XunitPrefix();

    [GeneratedRegex(@"\[(?:UnobservedTaskException|UnhandledException)\](?:\s+terminating=\w+)?\s+(?<cause>[\w.]+(?:Exception|Error)\b[^\r\n]*)")]
    private static partial Regex CrashLine();

    private static bool Same(IReadOnlyList<string> left, IReadOnlyList<string> right)
        => left.ToHashSet(StringComparer.Ordinal).SetEquals(right);

    private static DeliveryFailureDiagnosisResult Environment(string reason)
        => new(DeliveryFailureDiagnosis.Environment, 0.9,
            [ReviewUnattributedTestFailurePolicy.EvidencePrefix + reason]);
}
