using System.Text.RegularExpressions;
using Xunit;

namespace AgentStudio.Tests.Architecture;

// clock-independent: the guard's own samples carry fixed dates as scanner input.

/// <summary>
/// Time-bomb guard for every test project (AGT-3003). A test that dates its
/// data (a lease from 2026-09-27) while the code under test reads the real
/// clock turns red on a calendar day, on every host, without any product
/// change: <c>DurableLeaseAuthorityTests</c> did exactly that and held the
/// Windows merge gate red. Three rules keep test timestamps deterministic:
/// <list type="number">
///   <item><b>Wall clock.</b> <c>DateTime.UtcNow</c>, <c>DateTime.Now</c>,
///   <c>DateTimeOffset.UtcNow</c>/<c>Now</c>, <c>DateTime.Today</c> and
///   <c>TimeProvider.System</c> may not appear in a test file. Inject a clock
///   instead (<c>FakeTimeProvider</c>, the product's <c>TimeProvider</c> or
///   <c>utcNow</c> parameter) and read it.</item>
///   <item><b>Fixed date without a clock.</b> A test file with a literal date
///   (<c>"2026-09-27T08:00:00Z"</c>, <c>new DateTime(2026, ...)</c>) must also
///   control the clock, or say in a <c>// clock-independent: reason</c>
///   comment why its dates never meet "now" (parsers, formatters, pure policy
///   inputs).</item>
///   <item><b>Time-only CLI log with a wall clock.</b> A fixture in a file
///   that reads the wall clock must use fully dated UTC log timestamps.
///   Legacy parser tests can use time-only rows with a fixed fallback date.</item>
/// </list>
/// Files that predate the guard are listed with their exact use count in
/// <c>Fixtures/test-clock-baseline.txt</c>. That list only shrinks: a file
/// that grows its wall-clock uses fails, and so does a baseline entry that no
/// longer matches the file (lower or remove it). The whole suite was run with
/// the clock shifted to 2031, a de-DE culture and a +12:45 time zone when the
/// baseline was taken, so the grandfathered files are proven not to be time
/// bombs up to that horizon.
/// </summary>
public sealed partial class TestClockGuardTests
{
    private const string BaselinePath = "backend.Tests/Architecture/Fixtures/test-clock-baseline.txt";
    // Repository sources are fixed for a test process; both checks inspect the same complete scan.
    private static readonly Lazy<IReadOnlyList<ClockFinding>> ProjectFindings = new(() =>
        ScanTestProjects(CSharpSourceScanner.RepoRoot()));

    [Fact]
    [Trait("Category", "Guard")]
    public void Test_files_do_not_read_the_wall_clock_or_date_data_without_a_clock()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var baseline = ReadBaseline(root);
        var findings = ProjectFindings.Value;
        var violations = new List<string>();

        foreach (var finding in findings)
        {
            var allowedWallClock = baseline.WallClock.GetValueOrDefault(finding.File);
            if (finding.WallClockLines.Count > allowedWallClock)
            {
                violations.Add(
                    $"{finding.File}: reads the wall clock {finding.WallClockLines.Count} time(s) "
                    + $"(baseline {allowedWallClock}) at line(s) {string.Join(", ", finding.WallClockLines)}. "
                    + "Inject a clock (FakeTimeProvider, TimeProvider or a utcNow parameter) instead.");
            }
            if (finding.FixedDateWithoutClock && !baseline.FixedDate.Contains(finding.File))
            {
                violations.Add(
                    $"{finding.File}: literal date at line {finding.FirstFixedDateLine} and no controlled clock. "
                    + "Inject a clock, or add '// clock-independent: <reason>' when the dates never meet \"now\".");
            }
            var allowedTimeOnlyCliLog = baseline.WallClockCliLog.GetValueOrDefault(finding.File);
            if (finding.WallClockCliLogLines.Count > allowedTimeOnlyCliLog)
            {
                violations.Add(
                    $"{finding.File}: mixes wall-clock reads with time-only CLI log fixtures "
                    + $"at line(s) {string.Join(", ", finding.WallClockCliLogLines)} "
                    + $"(baseline {allowedTimeOnlyCliLog}). Use a fixed UTC instant and fully dated CLI log rows.");
            }
        }

        Assert.True(
            violations.Count == 0,
            "Tests must not depend on the day they run on:\n  " + string.Join("\n  ", violations));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Baseline_only_lists_files_that_still_need_it()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var baseline = ReadBaseline(root);
        var findings = ProjectFindings.Value.ToDictionary(finding => finding.File, StringComparer.Ordinal);
        var stale = new List<string>();

        foreach (var (file, count) in baseline.WallClock)
        {
            var actual = findings.TryGetValue(file, out var finding) ? finding.WallClockLines.Count : 0;
            if (actual < count)
                stale.Add(actual == 0
                    ? $"remove 'wall-clock {file}'"
                    : $"lower 'wall-clock {file} {count}' to {actual}");
        }
        foreach (var file in baseline.FixedDate)
        {
            if (!findings.TryGetValue(file, out var finding) || !finding.FixedDateWithoutClock)
                stale.Add($"remove 'fixed-date {file}'");
        }
        foreach (var (file, count) in baseline.WallClockCliLog)
        {
            var actual = findings.TryGetValue(file, out var finding) ? finding.WallClockCliLogLines.Count : 0;
            if (actual < count)
                stale.Add(actual == 0
                    ? $"remove 'wall-clock-cli-log {file}'"
                    : $"lower 'wall-clock-cli-log {file} {count}' to {actual}");
        }

        Assert.True(
            stale.Count == 0,
            $"The test-clock baseline only shrinks; update {BaselinePath}:\n  " + string.Join("\n  ", stale));
    }

    [Fact]
    public void Guard_flags_wall_clock_reads_and_dates_without_a_clock()
    {
        const string source = """
            public sealed class LeaseTests
            {
                [Fact]
                public void Renewal_keeps_authority()
                {
                    var lease = new Lease("job", new DateTimeOffset(2026, 9, 27, 8, 0, 0, TimeSpan.Zero));
                    var heartbeat = new LeaseHeartbeat(lease);
                    Assert.True(heartbeat.Renew(DateTime.UtcNow).Granted);
                }
            }
            """;

        var finding = ScanSource("runner.Tests/LeaseTests.cs", source);

        Assert.Equal([8], finding.WallClockLines);
        Assert.True(finding.FixedDateWithoutClock);
        Assert.Equal(6, finding.FirstFixedDateLine);
    }

    [Fact]
    public void Guard_accepts_an_injected_clock_an_explained_opt_out_and_mentions_in_text()
    {
        const string injected = """
            public sealed class LeaseTests
            {
                private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-09-27T08:00:00Z"));
                // DateTime.UtcNow would make this a time bomb.
                private const string Hint = "never use DateTime.UtcNow here";
            }
            """;
        const string parameter = """
            var heartbeat = new LeaseHeartbeat(lease, utcNow: () => new DateTimeOffset(2026, 9, 27, 8, 0, 0, TimeSpan.Zero));
            """;
        const string optOut = """
            // clock-independent: parses recorded CLI output; the timestamps are data.
            var line = Parse("{\"ts\":\"2026-09-27T08:00:00Z\"}");
            """;

        Assert.All(
            new[] { injected, parameter, optOut }.Select(source => ScanSource("backend.Tests/Sample.cs", source)),
            finding =>
            {
                Assert.Empty(finding.WallClockLines);
                Assert.False(finding.FixedDateWithoutClock);
            });
    }

    [Theory]
    [InlineData("var row = \"[23:59:31.000] [system] Started\";", 2)]
    [InlineData("var row = \"[23:59:31] [stdout] Started\";", 2)]
    [InlineData("var stamp = \"[23:59:31.000]\";\nvar row = $\"{stamp} [system] Started\";", 3)]
    [InlineData("var stamp = start.ToString(\"HH:mm:ss.fff\");\nvar row = $\"[{stamp}] [system] Started\";", 3)]
    [InlineData("var stamp = $\"{start:HH:mm:ss.fff}\";\nvar row = $\"[{stamp}] [system] Started\";", 3)]
    [InlineData("var stamp = $\"[{start.ToString(\"HH:mm:ss.fff\", CultureInfo.InvariantCulture)}]\";\nvar row = $\"{stamp} [system] Started\";", 3)]
    [InlineData("var stamp = $@\"[{start.ToString(\"HH:mm:ss.fff\")}]\";\nvar row = $\"{stamp} [system] Started\";", 3)]
    [InlineData("var stamp = @$\"[{start.ToString(\"HH:mm:ss\")}]\";\nvar row = $\"{stamp} [system] Started\";", 3)]
    [InlineData("var stamp = $\"{start:HH:mm:ss}\";\nvar row = $\"{stamp} [system] Started\";", null)]
    [InlineData("var row = $\"[{start.ToString(\"HH:mm:ss.fff\")}] [system] Started\";", 2)]
    [InlineData("var row = $\"[{start:HH:mm:ss.fff}] [system] Started\";", 2)]
    [InlineData("sb.Append('[').Append(start.ToString(\"HH:mm:ss.fff\")).Append(']').Append(' ');\nsb.Append(\"[system] Started\");", 2)]
    [InlineData("var display = start.ToString(\"HH:mm:ss.fff\");", null)]
    [InlineData("var display = $\"[{start:HH:mm:ss.fff}]\";", null)]
    [InlineData("var display = start.ToString(\"HH:mm:ss\");\nvar row = $\"[{start:O}] [system] Started. Display: {display}\";", null)]
    [InlineData("var stamp = \"[2026-11-29T23:59:31.000Z]\";\nvar row = $\"{stamp} [system] Started\";", null)]
    [InlineData("var stamp = \"[23:59:31.000]\";\nstamp = \"[2026-11-29T23:59:31.000Z]\";\nvar row = $\"{stamp} [system] Started\";", null)]
    [InlineData("var stamp = \"[23:59:31.000]\";\nvar text = \"{stamp} [system] Started\";", null)]
    [InlineData("var row = $\"[{start:yyyy-MM-ddTHH:mm:ss.fffZ}] [system] Started\";", null)]
    [InlineData("var row = \"[2026-11-29T23:59:31.000Z] [system] Started\";", null)]
    [InlineData("""var row = $"[{start:O}] [system] Quoted: \"[23:59:31.000] [stdout] Started\"";""", null)]
    [InlineData("""var row = "[2026-11-29T23:59:31.000Z] [system] Quoted: \"[23:59:31.000] [stdout] Started\"";""", null)]
    [InlineData("""var row = "[2026-11-29T23:59:31.000Z] [system] Dated\n[23:59:31.000] [stdout] Started";""", 2)]
    [InlineData("""var row = $"[{start:O}] [system] Dated{Environment.NewLine}[23:59:31.000] [stdout] Started";""", 2)]
    [InlineData("""var row = $"[{start:O}] [system] Quoted: {"{Environment.NewLine}[23:59:31.000] [stdout] Started"}";""", null)]
    [InlineData(""""var row = $$"""[{{start:O}}] [system] Quoted: "{Environment.NewLine}[23:59:31.000] [stdout] Started" in the message.""";"""", null)]
    [InlineData("""var row = "[2026-11-29T23:59:31.000Z] [system] Display: \\n[23:59:31.000] [stdout] Started";""", null)]
    [InlineData("// [23:59:31.000] [system] Started", null)]
    public void Guard_flags_time_only_cli_log_fixtures_mixed_with_wall_clock_reads(string fixture, int? rowLine)
    {
        const string file = "backend.Tests/Sample.cs";
        var withWallClock = ScanSource(file, "var start = DateTime.UtcNow;\n" + fixture);
        Assert.Equal(rowLine is { } line ? new[] { line } : Array.Empty<int>(), withWallClock.WallClockCliLogLines);
        Assert.Empty(ScanSource(file, fixture).WallClockCliLogLines);
    }

    private sealed record ClockFinding(
        string File,
        IReadOnlyList<int> WallClockLines,
        IReadOnlyList<int> WallClockCliLogLines,
        bool FixedDateWithoutClock,
        int FirstFixedDateLine);

    private sealed record Baseline(
        IReadOnlyDictionary<string, int> WallClock,
        IReadOnlySet<string> FixedDate,
        IReadOnlyDictionary<string, int> WallClockCliLog);

    private static IReadOnlyList<ClockFinding> ScanTestProjects(string root)
    {
        var projects = Directory.EnumerateDirectories(root)
            .Select(Path.GetFileName)
            .Where(name => name is not null && (name.EndsWith(".Tests", StringComparison.Ordinal) || name == "testsupport"))
            .Order(StringComparer.Ordinal);
        return projects
            .SelectMany(project => CSharpSourceScanner.SourceFiles(root, project!))
            .Select(file => ScanSource(CSharpSourceScanner.Relative(root, file), CSharpSourceScanner.Read(file)))
            .Where(finding => finding.WallClockLines.Count > 0 || finding.FixedDateWithoutClock)
            .ToList();
    }

    private static ClockFinding ScanSource(string relativePath, string source)
    {
        source = source.Replace("\r\n", "\n", StringComparison.Ordinal);
        var code = CSharpSourceScanner.MaskCommentsAndLiterals(source);
        var codeAndLiterals = CSharpSourceScanner.MaskComments(source);

        var wallClock = WallClock().Matches(code)
            .Select(match => CSharpSourceScanner.LineAt(code, match.Index))
            .ToList();
        var wallClockCliLog = wallClock.Count == 0
            ? []
            : FindTimeOnlyCliLogLines(codeAndLiterals, code);
        var fixedDate = FixedDate().Match(codeAndLiterals);
        var controlsClock = ClockControl().IsMatch(code) || ClockIndependent().IsMatch(source);

        return new ClockFinding(
            relativePath,
            wallClock,
            wallClockCliLog,
            fixedDate.Success && !controlsClock,
            fixedDate.Success ? CSharpSourceScanner.LineAt(codeAndLiterals, fixedDate.Index) : 0);
    }

    private static List<int> FindTimeOnlyCliLogLines(string source, string code)
    {
        var lines = new List<int>();
        foreach (var (start, end) in CSharpSourceScanner.StringLiteralSpans(source))
        {
            var literal = source[start..end];
            var prefixStart = start;
            while (prefixStart > 0 && source[prefixStart - 1] is '$' or '@') prefixStart--;
            var prefix = source.AsSpan(prefixStart, start - prefixStart);
            var usesEscapes = !prefix.Contains('@') && !literal.StartsWith("\"\"\"", StringComparison.Ordinal);
            foreach (Match row in TimeOnlyCliLogRow().Matches(literal))
            {
                var newline = row.Groups["newline"];
                // A newline expression inside quoted message text is masked in code.
                if ((row.Groups["escape"].Success && !usesEscapes)
                    || (newline.Success && !code.AsSpan(start + newline.Index, newline.Length).SequenceEqual(newline.ValueSpan)))
                    continue;

                var rowStart = start + row.Groups["row"].Index;
                var local = row.Groups["local"];
                if (local.Success && !HasTimeOnlyLocalTimestamp(source, code, start, rowStart, row))
                    continue;

                lines.Add(CSharpSourceScanner.LineAt(source, rowStart));
            }
        }

        foreach (Match row in TimeOnlyCliLogBuilderRow().Matches(source))
        {
            var builder = row.Groups["builder"];
            if (code.AsSpan(builder.Index, builder.Length).SequenceEqual(builder.Value))
                lines.Add(CSharpSourceScanner.LineAt(source, row.Index));
        }
        lines.Sort();
        return lines;
    }

    private static bool HasTimeOnlyLocalTimestamp(string source, string code, int literalStart, int rowStart, Match row)
    {
        var local = row.Groups["local"];
        if (!code.AsSpan(literalStart + local.Index, local.Length).SequenceEqual(local.Value))
            return false;

        // Resolve simple local assignments in the method that builds the row.
        var method = CSharpSourceScanner.Methods(code)
            .LastOrDefault(method => method.Start < rowStart && rowStart < method.End);
        var assignment = LocalAssignment().Matches(code, method?.Start ?? 0)
            .TakeWhile(match => match.Index < rowStart)
            .LastOrDefault(match => match.Groups["name"].Value == local.Value);
        if (assignment is null) return false;

        var value = TimeOnlyTimestampValue().Match(source, assignment.Index + assignment.Length);
        var requiresBracketedValue = !row.Groups["bracketed"].Success;
        return value.Success && value.Groups["bracketed"].Success == requiresBracketedValue;
    }

    private static Baseline ReadBaseline(string root)
    {
        var wallClock = new Dictionary<string, int>(StringComparer.Ordinal);
        var fixedDate = new HashSet<string>(StringComparer.Ordinal);
        var wallClockCliLog = new Dictionary<string, int>(StringComparer.Ordinal);
        var path = Path.Combine(root, BaselinePath.Replace('/', Path.DirectorySeparatorChar));
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            switch (parts)
            {
                case ["wall-clock", var file, var count]:
                    wallClock[file] = int.Parse(count, System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case ["fixed-date", var file]:
                    fixedDate.Add(file);
                    break;
                case ["wall-clock-cli-log", var file, var count]:
                    wallClockCliLog[file] = int.Parse(count, System.Globalization.CultureInfo.InvariantCulture);
                    break;
                default:
                    throw new InvalidDataException($"{BaselinePath}: unreadable line '{raw}'.");
            }
        }
        return new Baseline(wallClock, fixedDate, wallClockCliLog);
    }

    [GeneratedRegex(@"\bDateTime(?:Offset)?\s*\.\s*(?:UtcNow|Now|Today)\b|\bTimeProvider\s*\.\s*System\b")]
    private static partial Regex WallClock();

    private const string LegacyTime = @"\d{2}:\d{2}:\d{2}(?:\.\d{3})?[Zz]?";
    private const string LegacyFormat = @"HH:mm:ss(?:\.fff)?";
    private const string Channel = @"\[(?i:stdout|stderr|user|system|orchestrator)\]";
    private const string FormattedTime = @"\b[\w.]+\.ToString\(\s*"""
        + LegacyFormat + @"""(?:\s*,\s*[\w.]+)?\s*\)";
    private const string InterpolatedTime = @"\{\s*(?:[\w.]+\s*:" + LegacyFormat
        + "|" + FormattedTime + @"\s*)\}";
    private const string InterpolatedStringStart = @"(?:\$@?|@\$)""";

    [GeneratedRegex(
        @"(?:\A""+|(?<=\n)[ \t]*|(?<escape>(?<!\\)(?:\\\\)*\\n)"
        + @"|(?<!\{)\{\s*(?<newline>(?:System\.)?Environment\.NewLine)\s*\})"
        + @"(?<row>\[(?:" + LegacyTime + "|" + InterpolatedTime
        + @"|(?<bracketed>)\{\s*(?<local>[A-Za-z_]\w*)\s*\})\]|\{\s*(?<local>[A-Za-z_]\w*)\s*\})[ \t]+"
        + Channel)]
    private static partial Regex TimeOnlyCliLogRow();

    [GeneratedRegex(
        @"(?<builder>\b\w+)\.Append\('\['\)\.Append\(" + FormattedTime
        + @"\)\.Append\('\]'\)\.Append\(' '\);\s*\k<builder>\.Append\(\s*""" + Channel)]
    private static partial Regex TimeOnlyCliLogBuilderRow();

    [GeneratedRegex(@"\b(?<name>[A-Za-z_]\w*)\s*=(?!=|>)")]
    private static partial Regex LocalAssignment();

    [GeneratedRegex(
        @"\G\s*(?:(?<bracketed>""\[" + LegacyTime + @"\]""|" + InterpolatedStringStart + @"\[" + InterpolatedTime
        + @"\]"")|""" + LegacyTime + @"""|" + InterpolatedStringStart + InterpolatedTime + @"""|" + FormattedTime + @")\s*;")]
    private static partial Regex TimeOnlyTimestampValue();

    [GeneratedRegex(@"\b20\d\d-[01]\d-[0-3]\d|\bnew\s+(?:System\.)?Date(?:Time(?:Offset)?|Only)\s*\(\s*20\d\d\s*,")]
    private static partial Regex FixedDate();

    [GeneratedRegex(@"\b(?:\w+TimeProvider|TimeProvider)\b(?!\s*\.\s*System\b)|\b(?:utcNow|nowUtc|now|clock|asOf)\s*:|\bFunc<\s*DateTime(?:Offset)?\s*>")]
    private static partial Regex ClockControl();

    [GeneratedRegex(@"//\s*clock-independent:\s*\S")]
    private static partial Regex ClockIndependent();
}
