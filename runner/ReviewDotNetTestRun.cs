using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal static class ReviewDotNetTestRun
{
    internal const string FileName = "review.trx";

    internal static ReviewTestRunEvidenceDto Read(string path, string filter, string head, string tree,
        ProcessResult process, string? signal)
    {
        var receipt = new ReviewTestRunEvidenceDto(filter, head, tree, null, [], null);
        if (signal is not null || ReviewTestFailureAttribution.TestHostAborted(process.StdOut + "\n" + process.StdErr))
            return receipt with { IncompleteReason = "The test host did not complete." };
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 8 * 1024 * 1024)
                return receipt with { IncompleteReason = "The VSTest report exceeded 8 MB." };
            var sha = Convert.ToHexStringLower(SHA256.HashData(stream));
            stream.Position = 0;
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var root = XDocument.Load(reader).Root;
            if (root is null || root.Name.LocalName != "TestRun")
                return receipt with { IncompleteReason = "Invalid VSTest report." };
            var ns = root.Name.Namespace;
            var definitions = root.Element(ns + "TestDefinitions")?.Elements(ns + "UnitTest") ?? [];
            var methods = definitions.ToLookup(test => (string?)test.Attribute("id"),
                test => test.Element(ns + "TestMethod"));
            var cases = (root.Element(ns + "Results")?.Elements(ns + "UnitTestResult") ?? [])
                .Select(result =>
                {
                    var method = methods[(string?)result.Attribute("testId")].SingleOrDefault();
                    var className = (string?)method?.Attribute("className") ?? "";
                    return new ReviewTestCaseEvidenceDto(className,
                        (string?)result.Attribute("testName") ?? "", (string?)result.Attribute("outcome") ?? "")
                    {
                        FilterFullyQualifiedName = FilterFullyQualifiedName(method, className),
                    };
                }).ToArray();
            var summary = root.Element(ns + "ResultSummary");
            var counters = summary?.Element(ns + "Counters");
            var failures = cases.Where(test => test.Outcome == "Failed").Select(test => test.Name)
                .ToHashSet(StringComparer.Ordinal);
            var completed = (string?)summary?.Attribute("outcome") is "Completed" or "Passed" or "Failed"
                && (int?)counters?.Attribute("total") == cases.Length
                && (int?)counters?.Attribute("passed") == cases.Count(test => test.Outcome == "Passed")
                && (int?)counters?.Attribute("failed") == cases.Count(test => test.Outcome == "Failed")
                && new[] { "aborted", "error", "timeout", "passedButRunAborted" }
                    .All(name => (int?)counters?.Attribute(name) is null or 0)
                // The xUnit adapter mirrors failed case notifications into RunInfos as Error.
                && summary?.Element(ns + "RunInfos")?.Elements(ns + "RunInfo")
                    .Any(info => (string?)info.Attribute("outcome") == "Error"
                        && !ReviewTestFailureAttribution.IsXunitFailureNotice(
                            (string?)info.Element(ns + "Text"), failures)) != true;
            return receipt with { TrxSha256 = sha, Cases = cases,
                IncompleteReason = completed ? null : "The VSTest report did not account for a completed run." };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or XmlException or InvalidOperationException or FormatException or OverflowException)
        {
            return receipt with { IncompleteReason = $"VSTest report unavailable ({exception.GetType().Name})." };
        }
    }

    private static string? FilterFullyQualifiedName(XElement? method, string className)
    {
        if ((string?)method?.Attribute("name") is not { Length: > 0 } methodName
            || className.Length == 0 || className == "DefaultClassName"
            || methodName.Contains("::", StringComparison.Ordinal))
            return null;

        // The TRX logger can supply a synthetic class from the source assembly.
        var codeBase = ((string?)method?.Attribute("codeBase"))?.Replace('\\', '/');
        return className == Path.GetFileNameWithoutExtension(codeBase) ? null : className + "." + methodName;
    }
}
