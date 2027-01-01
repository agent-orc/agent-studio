using AgentStudio.TaskServer.Contracts;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace AgentStudio.Gates;

public sealed record GateSlowTest(string Name, double DurationMs, string Source);

/// <summary>
/// What a test process's TRX report says about the run (AGT-3232): counts,
/// failed test names, the classes that ran, the summed test duration per
/// namespace-qualified class name, and whether the test run was aborted.
/// </summary>
public sealed record GateTestReport(GateTestCounts Counts, IReadOnlyList<string> FailedTests)
{
    public IReadOnlyDictionary<string, string> FailureMessages { get; init; } = new Dictionary<string, string>();

    /// <summary>Feeds the next shard plan; kept off the serialized process evidence.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, double> ClassDurationsMs { get; init; } =
        new Dictionary<string, double>(StringComparer.Ordinal);

    /// <summary>Every class key with a test result in the report; proves which classes a shard ran.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyCollection<string> Classes { get; init; } = [];

    /// <summary>
    /// The first <c>ResultSummary</c> outcome that is not a normal completion
    /// (<c>Aborted</c>, <c>Error</c>, <c>Timeout</c>), or null when every
    /// report completed. A test host crash aborts the run.
    /// </summary>
    public string? AbortedOutcome { get; init; }

    /// <summary>
    /// The class key of a TRX <c>className</c>: the namespace-qualified name
    /// exactly as the test framework reports it, so a nested class
    /// (<c>Ns.Outer+Inner</c>) keeps its own key.
    /// </summary>
    internal static string ClassKey(string className) => className.Trim();
}

/// <summary>Retains red signals and the top ten timings independently of the output tail.</summary>
internal sealed class GateTestTiming
{
    private readonly object _sync = new();
    private readonly List<GateSlowTest> _slowest = [];
    private readonly Dictionary<string, double> _classDurations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _failureMessages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _failureDetails = new(StringComparer.Ordinal);
    internal IReadOnlyDictionary<string, string> FailureDetails
    {
        get { lock (_sync) return new Dictionary<string, string>(_failureDetails, StringComparer.Ordinal); }
    }
    private readonly SortedSet<string> _failedTests = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _classes = new(StringComparer.Ordinal);
    private GateTestCounts? _counts;
    private string? _abortedOutcome;
    private bool _failed;
    internal bool Failed { get { lock (_sync) return _failed; } }
    internal IReadOnlyList<GateSlowTest> Slowest { get { lock (_sync) return _slowest.ToArray(); } }

    /// <summary>The TRX summary, or null when no report was read.</summary>
    internal GateTestReport? Report
    {
        get
        {
            lock (_sync)
            {
                return _counts is null
                    ? null
                    : new GateTestReport(_counts, _failedTests.ToArray())
                    {
                        ClassDurationsMs = new Dictionary<string, double>(_classDurations, StringComparer.Ordinal),
                        Classes = _classes.ToArray(),
                        AbortedOutcome = _abortedOutcome,
                        FailureMessages = new Dictionary<string, string>(_failureMessages, StringComparer.Ordinal),
                    };
            }
        }
    }

    private static readonly Regex Ansi = new(@"\x1b\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled);
    // Keep this deliberately format-based rather than test-framework-specific.
    // A gate may be killed before its final summary or TRX is flushed, so every
    // definitive per-test and summary form emitted by our xUnit and vitest
    // commands must win over the environmental timeout classification.
    private static readonly Regex Red = new(
        @"^\s*(?:" +
        @"FAIL\s+\S" +                                      // vitest failure header
        @"|[×✕]\s+\S" +                                    // vitest failed test
        @"|❯\s+.*\([^)]*\b[1-9]\d*\s+failed\b" +         // vitest failed collection
        @"|.*\s\[FAIL\]\s*$" +                            // xUnit console suffix
        @"|Failed\s+.+\[[^\]]+\]\s*$" +                  // dotnet console prefix
        @"|Failed!.*\bFailed:\s*[1-9]\d*\b" +             // dotnet summary
        @"|(?:Tests|Test Files)\s+[1-9]\d*\s+failed\b" +  // vitest summary
        @")",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex DotNetTiming = new(
        @"^\s*(?:Passed|Failed|Skipped)\s+(?<name>.+?)\s+\[(?:(?<value>[\d.,]+)\s*(?<unit>ms|s|m|h)\s*)+\]\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> FailedOutcomes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Failed", "Error", "Timeout", "Aborted",
    };
    private static readonly HashSet<string> AbortedRunOutcomes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Aborted", "Error", "Timeout",
    };
    private static readonly Regex VitestTiming = new(
        @"^\s*[✓✔√×❯]\s+(?<name>.+?)\s+(?<value>[\d.,]+)\s*(?<unit>ms|s)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static string StripAnsi(string output) => Ansi.Replace(output, string.Empty);

    internal static bool HasFailedTests(string output)
        => output.Split('\n').Any(line => Red.IsMatch(StripAnsi(line.TrimEnd('\r'))));

    internal void Observe(string line)
    {
        line = StripAnsi(line);
        lock (_sync)
        {
            _failed |= Red.IsMatch(line);
            var match = DotNetTiming.Match(line);
            var source = "dotnet-console";
            if (!match.Success) { match = VitestTiming.Match(line); source = "vitest-console"; }
            if (!match.Success) return;
            var duration = 0d;
            for (var i = 0; i < match.Groups["value"].Captures.Count; i++)
            {
                if (!double.TryParse(match.Groups["value"].Captures[i].Value.Replace(",", ""),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return;
                duration += value * (match.Groups["unit"].Captures[i].Value switch
                {
                    "h" => 3600000, "m" => 60000, "s" => 1000, _ => 1,
                });
            }
            Add(new(match.Groups["name"].Value, duration, source));
        }
    }

    internal FullCheckReport? CollectReports(string directory, string prefix, string? suite)
    {
        var cases = new List<FullCheckCase>();
        var missing = true;
        var incomplete = false;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, prefix + "*.trx", SearchOption.TopDirectoryOnly))
            {
                missing = false;
                try
                {
                    var document = ReadTrx(path);
                    if (suite is null) continue;
                    if (document is null) incomplete = true;
                    else cases.AddRange(FullCheckReport.Trx(document));
                }
                catch (Exception ex) when (FullCheckReport.Unreadable(ex))
                {
                    incomplete = true;
                    SilentCatch.Note(ex, "GateTestTiming: unavailable test observations");
                }
                finally
                {
                    try { File.Delete(path); }
                    catch (Exception ex) { SilentCatch.Note(ex, "GateTestTiming: test report cleanup"); }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "GateTestTiming: report enumeration");
            incomplete = true;
        }
        if (suite is null) return null;
        return missing || incomplete ? new(suite, null) : FullCheckReport.Pack(suite, cases);
    }

    internal XDocument? ReadTrx(string path)
    {
        try
        {
            using var reader = XmlReader.Create(path, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 64 * 1024 * 1024,
            });
            var document = XDocument.Load(reader);
            var classes = document.Descendants()
                .Where(e => e.Name.LocalName == "UnitTest")
                .Select(test => (
                    Id: (string?)test.Attribute("id"),
                    Class: (string?)test.Elements().FirstOrDefault(e => e.Name.LocalName == "TestMethod")?.Attribute("className")))
                .Where(test => test.Id is not null && !string.IsNullOrWhiteSpace(test.Class))
                .GroupBy(test => test.Id!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => GateTestReport.ClassKey(group.First().Class!), StringComparer.Ordinal);
            var runOutcome = (string?)document.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "ResultSummary")?.Attribute("outcome");
            lock (_sync)
            {
                if (runOutcome is not null && AbortedRunOutcomes.Contains(runOutcome)) _abortedOutcome ??= runOutcome;
                var counts = _counts ?? GateTestCounts.None;
                foreach (var result in document.Descendants().Where(e => e.Name.LocalName == "UnitTestResult"))
                {
                    var outcome = (string?)result.Attribute("outcome");
                    var name = (string?)result.Attribute("testName") ?? "unnamed test";
                    var failed = outcome is not null && FailedOutcomes.Contains(outcome);
                    _failed |= string.Equals(outcome, "Failed", StringComparison.OrdinalIgnoreCase);
                    if (failed)
                    {
                        _failedTests.Add(name);
                        var error = result.Descendants().FirstOrDefault(element => element.Name.LocalName == "ErrorInfo");
                        var message = error?.Elements().FirstOrDefault(element => element.Name.LocalName == "Message")?.Value
                            ?? result.Descendants().FirstOrDefault(element => element.Name.LocalName == "Message")?.Value;
                        var stack = error?.Elements().FirstOrDefault(element => element.Name.LocalName == "StackTrace")?.Value;
                        if (!string.IsNullOrWhiteSpace(message)) _failureMessages.TryAdd(name, message.Split('\n')[0].Trim());
                        if (!string.IsNullOrWhiteSpace(message) || !string.IsNullOrWhiteSpace(stack))
                        {
                            var detail = LimitDiagnostic(message?.Trim() ?? "", 2048);
                            if (!string.IsNullOrWhiteSpace(stack))
                                detail += "\nStack trace:\n" + LimitDiagnostic(string.Join('\n', stack.Trim().Split('\n').Take(5)), 2048);
                            _failureDetails.TryAdd(name, detail);
                        }
                    }
                    counts = counts.Add(failed ? new(1, 0, 1, 0)
                        : string.Equals(outcome, "Passed", StringComparison.OrdinalIgnoreCase) ? new(1, 1, 0, 0)
                        : new(1, 0, 0, 1));
                    var key = (string?)result.Attribute("testId") is { } testId
                              && classes.TryGetValue(testId, out var className) ? className : null;
                    if (key is not null) _classes.Add(key);
                    if (TimeSpan.TryParse((string?)result.Attribute("duration"), CultureInfo.InvariantCulture, out var duration))
                    {
                        Add(new(name, duration.TotalMilliseconds, "trx"));
                        if (key is not null)
                            _classDurations[key] = _classDurations.GetValueOrDefault(key) + duration.TotalMilliseconds;
                    }
                }
                _counts = counts;
            }
            return document;
        }
        catch (Exception ex) when (ex is IOException or XmlException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "GateTestTiming: incomplete test report; console timings retained");
            return null;
        }
    }

    private static string LimitDiagnostic(string text, int limit)
        => text.Length <= limit ? text : text[..limit] + " [truncated]";

    private void Add(GateSlowTest test)
    {
        if (!double.IsFinite(test.DurationMs) || test.DurationMs < 0) return;
        var existing = _slowest.FindIndex(item => item.Name == test.Name);
        if (existing >= 0)
        {
            if (_slowest[existing].DurationMs > test.DurationMs) return;
            _slowest.RemoveAt(existing);
        }
        _slowest.Add(test);
        _slowest.Sort((a, b) => b.DurationMs.CompareTo(a.DurationMs));
        if (_slowest.Count > 10) _slowest.RemoveAt(10);
    }
}
