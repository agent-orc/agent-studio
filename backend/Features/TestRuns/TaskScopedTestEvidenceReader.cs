using System.Collections.Immutable;
using System.Globalization;
using AgentStudio.Review;

namespace AgentStudio.TestRuns;

/// <summary>
/// Reads deterministic test evidence that is already attached to a task
/// folder. Remote Review build-tests grades and build/test gate logs predate
/// the project-wide TestRunStore, so card projection must include both sources
/// instead of treating the absence of a project run as the absence of evidence.
/// </summary>
internal static class TaskScopedTestEvidenceReader
{
    private static readonly (string Pattern, string Kind, string Label)[] GatePatterns =
    [
        ("build-test-gate-*.log", "build-test-gate", "Build/test gate"),
        ("pre-develop-build-gate-*.log", "pre-develop-build-gate", "Pre-develop build gate"),
        ("pre-main-test-gate-*.log", "pre-main-test-gate", "Pre-main test gate"),
    ];

    /// <summary>Parsed files of this server process, shared by every caller.</summary>
    private static readonly TaskEvidenceFileStore Files = new();

    public static TaskScopedTestEvidenceSnapshot Read(TaskInfo task) => Read(task, Files);

    internal static TaskScopedTestEvidenceSnapshot Read(TaskInfo task, TaskEvidenceFileStore files)
    {
        if (!FolderExists(task, files)) return new([], "missing");

        var sources = new List<TaskTestEvidenceSource>();
        var signature = new List<string>();
        try
        {
            var reports = files.Open(task.FolderPath);
            foreach (var path in Directory.EnumerateFiles(
                         task.FolderPath,
                         "remote-review-grade-*.md",
                         SearchOption.TopDirectoryOnly))
            {
                var stamp = EvidenceFileStamp.Read(path);
                signature.Add(stamp.Signature);
                if (reports.Read(path, stamp, ParseReportFile)?.Attempt is { } fact)
                    sources.AddRange(BuildEvidenceSources(fact));
            }
            reports.KeepOnlyRead();

            var postSteps = PostStepsFolder(task);
            if (!Directory.Exists(postSteps))
            {
                files.Forget(postSteps);
            }
            else
            {
                var gates = files.Open(postSteps);
                foreach (var (pattern, kind, label) in GatePatterns)
                {
                    foreach (var path in Directory.EnumerateFiles(postSteps, pattern, SearchOption.TopDirectoryOnly))
                    {
                        var stamp = EvidenceFileStamp.Read(path);
                        signature.Add(stamp.Signature);
                        if (gates.Read(path, stamp, ParseGateFile)?.Gate is { } gate)
                            sources.Add(BuildGateSource(gate, kind, label));
                    }
                }
                gates.KeepOnlyRead();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            signature.Add(ex.GetType().Name);
        }

        return new(
            sources.OrderByDescending(source => source.ObservedAt ?? DateTime.MinValue).ToList(),
            string.Join('|', signature.OrderBy(value => value, StringComparer.Ordinal)));
    }

    private static bool FolderExists(TaskInfo task, TaskEvidenceFileStore files)
    {
        if (string.IsNullOrWhiteSpace(task.FolderPath)) return false;
        if (Directory.Exists(task.FolderPath)) return true;
        files.Forget(task.FolderPath);
        files.Forget(PostStepsFolder(task));
        return false;
    }

    private static string PostStepsFolder(TaskInfo task) => Path.Combine(task.FolderPath, "post-steps");

    /// <summary>
    /// Every <c>remote-review-grade-*.md</c> report in the task folder, parsed
    /// once into plain facts (frontmatter + aspect verdict rows + the derived
    /// build-tests result). <see cref="ReviewProjectionReader"/> (AGT-2717)
    /// reuses this instead of re-parsing the report Markdown, so the
    /// build-tests reading rule has exactly one implementation.
    /// </summary>
    internal static IReadOnlyList<RemoteReviewAttemptFacts> ReadRemoteReviewAttempts(TaskInfo task) =>
        ReadRemoteReviewAttempts(task, Files);

    internal static IReadOnlyList<RemoteReviewAttemptFacts> ReadRemoteReviewAttempts(
        TaskInfo task, TaskEvidenceFileStore files)
    {
        if (!FolderExists(task, files)) return [];

        var facts = new List<RemoteReviewAttemptFacts>();
        try
        {
            var reports = files.Open(task.FolderPath);
            foreach (var path in Directory.EnumerateFiles(
                         task.FolderPath,
                         "remote-review-grade-*.md",
                         SearchOption.TopDirectoryOnly))
            {
                if (TryReadStamp(path) is { } stamp
                    && reports.Read(path, stamp, ParseReportFile)?.Attempt is { } fact)
                    facts.Add(fact);
            }
            reports.KeepOnlyRead();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "TaskScopedTestEvidenceReader: folder enumeration failure reading remote-review-grade attempts");
        }

        return facts.OrderByDescending(fact => fact.ObservedAt).ToList();
    }

    /// <summary>The stamp of a listed file, or null when the file is gone or cannot be examined.</summary>
    private static EvidenceFileStamp? TryReadStamp(string path)
    {
        try { return EvidenceFileStamp.Read(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static ParsedEvidenceFile ParseReportFile(string text, EvidenceFileStamp stamp) =>
        new(stamp, Attempt: ParseAttempt(text, stamp));

    private static ParsedEvidenceFile ParseGateFile(string text, EvidenceFileStamp stamp) =>
        new(stamp, Gate: ParseGate(text, stamp));

    private static RemoteReviewAttemptFacts? ParseAttempt(string text, EvidenceFileStamp stamp)
    {
        var frontmatter = ReadFrontmatter(text);
        if (!string.Equals(frontmatter.GetValueOrDefault("type"), "remote-review-grade", StringComparison.OrdinalIgnoreCase))
            return null;

        var commit = frontmatter.GetValueOrDefault("actualHead")
                     ?? frontmatter.GetValueOrDefault("expectedResultSha")
                     ?? "";
        if (string.IsNullOrWhiteSpace(commit)) return null;

        var observedAt = ParseDate(frontmatter.GetValueOrDefault("receivedAt"))
                         ?? stamp.LastWriteTimeUtc;
        var attemptId = frontmatter.GetValueOrDefault("attemptId") ?? Path.GetFileNameWithoutExtension(stamp.Name);
        var outcome = frontmatter.GetValueOrDefault("outcome");
        var reportRef = stamp.Name;
        // The report links each aspect to its file and carries six columns
        // (Aspect | Status | Classification | Evidence checked | Missing |
        // Summary); older reports carry the plain four-column form (AGT-3812).
        var verdictRows = ReadTable(text, "## Aspect verdicts")
            .Where(columns => columns.Count >= 4 && !IsTableHeader(columns))
            .Select(columns => columns.Count >= 6
                ? new ReviewVerdictRow(MarkdownLinkLabel(columns[0]), columns[1], columns[2], columns[5], columns[3], columns.Count >= 7 ? columns[6] : null)
                : new ReviewVerdictRow(MarkdownLinkLabel(columns[0]), columns[1], columns[2], columns[3]))
            .ToImmutableArray();
        var commandRows = ReadTable(text, "## Command evidence")
            .Where(columns => columns.Count >= 3 && !IsTableHeader(columns))
            .ToList();
        // A baseline or clean-repeat run of the same step is not a separate
        // candidate verdict the report owes.
        var commandSteps = commandRows
            .Where(columns => columns[1].Equals("candidate", StringComparison.OrdinalIgnoreCase))
            .Select(columns => columns[2])
            .Where(IsBuildVerifyStep)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var buildRows = verdictRows
            .Where(row => row.Aspect.Equals("build-tests", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var buildStepByRow = buildRows
            .Select((row, index) => StepId(row.Summary)
                                    ?? CitedStep(row.EvidenceChecked)
                                    ?? (index < commandSteps.Count ? commandSteps[index] : null))
            .ToList();
        var buildSteps = buildStepByRow
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToImmutableArray();
        var integrationRef = ReadBulletValue(text, "Integration ref");
        var integrationRed = buildRows
            .Select((row, index) => (Row: row, Step: buildStepByRow[index]))
            .Where(item => IntegrationBranchRedFinding.IsIntegrationBranchDefect(item.Row.Classification))
            .Select(item => IntegrationBranchRedFinding.FromVerdict(
                item.Step,
                item.Row.Summary,
                item.Row.EvidenceChecked,
                step => CommandCell(commandRows, step, baseline: false),
                integrationRef,
                step => OutputLink(commandRows, step)))
            .Select(finding => finding with { FailingTests = finding.FailingTests.ToImmutableArray() })
            .ToImmutableArray();
        // AGT-4808: a test command whose filter selected no tests ran green but
        // proves nothing. It neither fails the build-tests evidence nor proves
        // it; the other build-tests verdicts decide.
        var emptySelectionSteps = buildRows
            .Select((row, index) => (Row: row, Step: buildStepByRow[index]))
            .Where(item => IsEmptyTestSelection(item.Row))
            .Select(item => item.Step ?? "build-tests")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var provingRows = buildRows.Where(row => !IsEmptyTestSelection(row)).ToList();
        var buildResult = provingRows.Count == 0
            ? "not-proven"
            : provingRows.Any(row => !row.Status.Equals("pass", StringComparison.OrdinalIgnoreCase)
                                     && !IntegrationBranchRedFinding.IsIntegrationBranchDefect(row.Classification))
                ? "failed"
                : integrationRed.Length > 0
                    ? IntegrationRedResult
                    : "passed";
        var passedSteps = buildSteps
            .Where(step => !emptySelectionSteps.Contains(step, StringComparer.OrdinalIgnoreCase))
            .ToList();
        var emptySelectionNote = emptySelectionSteps.Count > 0
            ? " " + Sentence($"{NaturalList(emptySelectionSteps)} selected no tests")
            : "";
        var buildResultLabel = buildResult switch
        {
            "passed" => "Pass",
            "failed" => "Failed",
            IntegrationRedResult => "Integration branch red",
            _ => "Not proven",
        };
        var buildReason = buildResult switch
        {
            IntegrationRedResult => string.Join(" ", integrationRed.Select(finding => finding.Sentence)),
            "passed" when passedSteps.Count > 0 => Sentence($"{NaturalList(passedSteps)} passed") + emptySelectionNote,
            "passed" => "All build-tests verdicts passed." + emptySelectionNote,
            "failed" => FailedBuildReason(buildRows, buildStepByRow) + emptySelectionNote,
            _ when buildRows.Count > 0 => Sentence($"No build-tests verdict ran tests: {NaturalList(emptySelectionSteps)} selected no tests"),
            _ when commandSteps.Count > 0 => Sentence(
                $"Build-tests verdict is missing for {NaturalList(commandSteps)}"),
            _ => "Build-tests command is missing from the Remote Review report.",
        };

        if (frontmatter.GetValueOrDefault("suiteCoverage") is { Length: > 0 } coverage)
            buildReason += " " + coverage;
        var baselineReuse = frontmatter.GetValueOrDefault("baselineReuse");
        var verifyReuse = frontmatter.GetValueOrDefault("verifyReuse");
        var workerRelease = frontmatter.GetValueOrDefault("workerReleaseId");
        var daemonRelease = frontmatter.GetValueOrDefault("daemonReleaseId");
        var stableNotice = frontmatter.GetValueOrDefault("workerReleaseStable");
        return new RemoteReviewAttemptFacts(
            AttemptId: attemptId,
            ReportRef: reportRef,
            Commit: commit,
            ObservedAt: observedAt,
            Outcome: string.IsNullOrWhiteSpace(outcome) ? null : outcome,
            FailureClassification: frontmatter.GetValueOrDefault("failureClassification"),
            Summary: frontmatter.GetValueOrDefault("summary"),
            VerdictRows: verdictRows,
            FindingRechecks: ReadTable(text, "## Code quality findings")
                .Where(row => row.Count >= 3 && TaskServer.Contracts.ReviewFindingIdentity.IsId(row[0])
                    && row[1] is "addressed" or "still-present" or "withdrawn" or "not-rechecked")
                .Select(row => new ReviewRecheckView(row[0], row[1], row.ElementAtOrDefault(3), row.ElementAtOrDefault(4)))
                .ToArray(),
            BuildResult: buildResult,
            BuildResultLabel: buildResultLabel,
            BuildReason: buildReason,
            BuildSteps: buildSteps,
            BaselineReuse: string.IsNullOrWhiteSpace(baselineReuse) ? null : baselineReuse,
            WorkerReleaseId: string.IsNullOrWhiteSpace(workerRelease) ? null : workerRelease,
            DaemonReleaseId: string.IsNullOrWhiteSpace(daemonRelease) ? null : daemonRelease,
            VerifyReuse: string.IsNullOrWhiteSpace(verifyReuse) ? null : verifyReuse,
            WorkerReleaseStable: string.IsNullOrWhiteSpace(stableNotice) ? null : stableNotice,
            IntegrationBranchRed: integrationRed,
            ReviewedPictures: frontmatter.GetValueOrDefault(RemoteReviewReportEvidence.ReviewedPicturesField)?
                .Split(RemoteReviewReportEvidence.PictureSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    /// <summary>
    /// Source result of a review build-tests verdict whose command is already
    /// red on the integration branch without the change (AGT-3812). It is not
    /// a pass: the change's own tests were never seen green.
    /// </summary>
    internal const string IntegrationRedResult = "integration-red";

    private static IReadOnlyList<TaskTestEvidenceSource> BuildEvidenceSources(RemoteReviewAttemptFacts fact)
    {
        var stepSuffix = fact.BuildSteps.Count > 0 ? $" ({string.Join(", ", fact.BuildSteps)})" : "";
        var sources = new List<TaskTestEvidenceSource>
        {
            new()
            {
                Kind = "review-build-tests",
                Id = fact.AttemptId,
                Commit = fact.Commit,
                Result = fact.BuildResult,
                ObservedAt = fact.ObservedAt,
                Summary = $"Review build-tests {fact.BuildResultLabel} at {Short(fact.Commit)}{stepSuffix}",
                Reason = fact.BuildReason,
                ReportRef = fact.ReportRef,
                OutputRef = fact.IntegrationBranchRed?.Select(finding => finding.OutputRef)
                    .FirstOrDefault(output => !string.IsNullOrWhiteSpace(output)),
            },
        };

        var blockedAspects = fact.VerdictRows
            .Where(row => !row.Aspect.Equals("build-tests", StringComparison.OrdinalIgnoreCase)
                          && IsBlocking(row.Status))
            .ToList();
        if (blockedAspects.Count > 0)
        {
            var aspectNames = blockedAspects.Select(row => row.Aspect).ToList();
            sources.Add(new TaskTestEvidenceSource
            {
                Kind = "review-aspects",
                Id = fact.AttemptId,
                Commit = fact.Commit,
                Result = "blocked",
                ObservedAt = fact.ObservedAt,
                Summary = $"Review blocked by {NaturalList(aspectNames)}",
                Reason = Sentence(string.Join("; ", blockedAspects.Select(row =>
                    $"{row.Aspect} blocked: {TrimSentence(row.Summary)}"))),
                ReportRef = fact.ReportRef,
            });
        }

        return sources;
    }

    internal static TaskTestEvidenceSource? ReadGate(string path, string kind, string label) =>
        ReadGate(path, kind, label, Files);

    internal static TaskTestEvidenceSource? ReadGate(
        string path, string kind, string label, TaskEvidenceFileStore files)
    {
        if (Path.GetDirectoryName(path) is not { Length: > 0 } folder || TryReadStamp(path) is not { } stamp)
            return null;
        var gates = files.Open(folder);
        var gate = gates.Read(path, stamp, ParseGateFile)?.Gate;
        gates.KeepAlsoRead();
        return gate is null ? null : BuildGateSource(gate, kind, label);
    }

    private static GateLogFacts? ParseGate(string text, EvidenceFileStamp stamp)
    {
        var verdict = ReadToken(text, "verdict");
        var reason = ReadLineValue(text, "reason");
        var commit = ReadToken(text, "testedSha");
        if (string.IsNullOrWhiteSpace(commit) || commit.Equals("n/a", StringComparison.OrdinalIgnoreCase))
            commit = ReadToken(text, "expectedSha");
        if (string.IsNullOrWhiteSpace(verdict)
            || string.IsNullOrWhiteSpace(commit)
            || commit.Equals("n/a", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var normalizedVerdict = verdict.ToLowerInvariant();
        var legacyNotApplicable = normalizedVerdict == "skipped"
                                  && string.Equals(
                                      reason,
                                      "no verify commands derivable",
                                      StringComparison.OrdinalIgnoreCase);
        var result = normalizedVerdict switch
        {
            "ok" or "warn" => "passed",
            "fail" => "failed",
            "notapplicable" or "not-applicable" => "not-applicable",
            "skipped" when legacyNotApplicable => "not-applicable",
            _ => "not-proven",
        };
        var observedAt = ParseDate(ReadToken(text, "completedAtUtc"))
                         ?? stamp.LastWriteTimeUtc;
        var id = ReadToken(text, "gateRunId");
        if (string.IsNullOrWhiteSpace(id) || id.Equals("n/a", StringComparison.OrdinalIgnoreCase))
            id = Path.GetFileNameWithoutExtension(stamp.Name);

        return new GateLogFacts(
            FileName: stamp.Name,
            Id: id,
            Commit: commit,
            Verdict: verdict,
            Result: result,
            ObservedAt: observedAt,
            Reason: reason,
            GuardFailures: ReadToken(text, "guardViolation") == "true"
                && string.Equals(ReadToken(text, "expectedSha"), ReadToken(text, "testedSha"),
                    StringComparison.OrdinalIgnoreCase)
                ? AgentStudio.Gates.GateFlakyRerunPolicy.ParseFailedTests(text).ToImmutableArray() : null);
    }

    private static TaskTestEvidenceSource BuildGateSource(GateLogFacts gate, string kind, string label)
    {
        var resultLabel = gate.Result switch
        {
            "passed" => "green",
            "failed" => "failed",
            "not-applicable" => "not applicable",
            _ => "skipped",
        };
        return new TaskTestEvidenceSource
        {
            Kind = kind,
            Id = gate.Id,
            Commit = gate.Commit,
            Result = gate.Result,
            ObservedAt = gate.ObservedAt,
            Summary = gate.Result == "not-applicable" && kind == "build-test-gate"
                ? "No build/test defined"
                : $"{label} {resultLabel} at {Short(gate.Commit)}",
            Reason = Sentence(string.IsNullOrWhiteSpace(gate.Reason)
                ? $"{label} reported verdict {gate.Verdict}"
                : gate.Reason),
            ReportRef = $"post-steps/{gate.FileName}",
            GuardFailures = gate.GuardFailures,
        };
    }

    private static Dictionary<string, string> ReadFrontmatter(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(text);
        if (!string.Equals(reader.ReadLine()?.Trim(), "---", StringComparison.Ordinal)) return values;
        while (reader.ReadLine() is { } line)
        {
            if (string.Equals(line.Trim(), "---", StringComparison.Ordinal)) break;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            values[line[..colon].Trim()] = Unquote(line[(colon + 1)..].Trim());
        }
        return values;
    }

    private static IReadOnlyList<string> ParseTableRow(string line) =>
        System.Text.RegularExpressions.Regex.Split(line.Trim('|'), @"(?<!\\)\|")
            .Select(value => value.Trim().Replace(@"\|", "|", StringComparison.Ordinal)).ToList();

    private static IEnumerable<IReadOnlyList<string>> ReadTable(string text, string heading)
    {
        var inSection = false;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!inSection)
            {
                inSection = line.Equals(heading, StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (line.StartsWith("## ", StringComparison.Ordinal)) yield break;
            if (!line.StartsWith('|')) continue;
            yield return ParseTableRow(line);
        }
    }

    private static bool IsTableHeader(IReadOnlyList<string> columns) =>
        columns.Count == 0
        || columns[0].Equals("Aspect", StringComparison.OrdinalIgnoreCase)
        || columns[0].Equals("Phase", StringComparison.OrdinalIgnoreCase)
        || columns.All(column => column.Length > 0 && column.All(ch => ch is '-' or ':'));

    internal static bool IsBlocking(string status) =>
        status.Equals("block", StringComparison.OrdinalIgnoreCase)
        || status.Equals("blocked", StringComparison.OrdinalIgnoreCase)
        || status.Equals("fail", StringComparison.OrdinalIgnoreCase)
        || status.Equals("failed", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The runner's verdict for a successful test command whose filter matched
    /// no tests (RemoteReviewWorkspace, docs/system/domains/review.md).
    /// </summary>
    private static bool IsEmptyTestSelection(ReviewVerdictRow row) =>
        row.Status.Equals("not-applicable", StringComparison.OrdinalIgnoreCase)
        && row.Classification.Equals("EmptyTestSelection", StringComparison.OrdinalIgnoreCase);

    private static bool IsBuildVerifyStep(string step) =>
        step.Length > "verify-".Length
        && step.StartsWith("verify-", StringComparison.OrdinalIgnoreCase)
        && step["verify-".Length..].All(char.IsDigit);

    private static string? StepId(string summary)
    {
        const string marker = "Review command '";
        var start = summary.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += marker.Length;
        var end = summary.IndexOf('\'', start);
        return end > start ? summary[start..end] : null;
    }

    private static string? CitedStep(string? evidenceChecked)
    {
        if (string.IsNullOrWhiteSpace(evidenceChecked)) return null;
        return evidenceChecked.Split(';')
            .Select(part => part.Trim())
            .Where(part => part.StartsWith("command:", StringComparison.OrdinalIgnoreCase))
            .Select(part => part["command:".Length..].Trim())
            .FirstOrDefault(step => step.Length > 0);
    }

    private static string MarkdownLinkLabel(string value)
    {
        if (!value.StartsWith('[') || !value.EndsWith(')')) return value;
        var separator = value.IndexOf("](", StringComparison.Ordinal);
        return separator > 1 ? value[1..separator] : value;
    }

    /// <summary>The file a <c>[label](file)</c> cell links to, or null for an unlinked cell.</summary>
    private static string? MarkdownLinkTarget(string value)
    {
        if (!value.StartsWith('[') || !value.EndsWith(')')) return null;
        var separator = value.IndexOf("](", StringComparison.Ordinal);
        if (separator <= 0) return null;
        var target = value[(separator + 2)..^1].Trim();
        return target.Length == 0 || target.Contains('/') || target.Contains('\\') ? null : target;
    }

    private static string? CommandCell(IReadOnlyList<IReadOnlyList<string>> rows, string step, bool baseline) =>
        rows.Where(columns => columns.Count >= 6
                              && columns[2].Equals(step, StringComparison.OrdinalIgnoreCase)
                              && IsBaselineWorkspace(columns[1]) == baseline)
            .Select(columns => columns[5].Trim('`'))
            .FirstOrDefault();

    /// <summary>
    /// The stdout of the step's integration-branch run, the output that shows
    /// the branch is red; the candidate's stdout when no baseline row links one.
    /// </summary>
    private static string? OutputLink(IReadOnlyList<IReadOnlyList<string>> rows, string step)
    {
        string? Link(bool baseline) => rows
            .Where(columns => columns.Count >= 9
                              && columns[2].Equals(step, StringComparison.OrdinalIgnoreCase)
                              && IsBaselineWorkspace(columns[1]) == baseline
                              && (baseline || columns[1].Equals("candidate", StringComparison.OrdinalIgnoreCase)))
            .Select(columns => MarkdownLinkTarget(columns[8]))
            .FirstOrDefault(target => target is not null);
        return Link(baseline: true) ?? Link(baseline: false);
    }

    private static bool IsBaselineWorkspace(string workspace) =>
        workspace.StartsWith("baseline", StringComparison.OrdinalIgnoreCase);

    private static string? ReadBulletValue(string text, string label)
    {
        var marker = $"- {label}:";
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith(marker, StringComparison.OrdinalIgnoreCase))
                return line[marker.Length..].Trim().Trim('`');
        }
        return null;
    }

    private static string FailedBuildReason(
        IReadOnlyList<ReviewVerdictRow> rows,
        IReadOnlyList<string?> steps)
    {
        var failures = rows
            .Select((row, index) => (Row: row, Step: index < steps.Count ? steps[index] : null))
            .Where(item => !item.Row.Status.Equals("pass", StringComparison.OrdinalIgnoreCase)
                           && !IsEmptyTestSelection(item.Row))
            .Select(item => $"{item.Step ?? "build-tests"} failed: {TrimSentence(item.Row.Summary)}")
            .ToList();
        return Sentence(failures.Count > 0
            ? string.Join("; ", failures)
            : "A build-tests verdict failed");
    }

    private static string NaturalList(IReadOnlyList<string> values) => values.Count switch
    {
        0 => "",
        1 => values[0],
        2 => $"{values[0]} and {values[1]}",
        _ => string.Join(", ", values.Take(values.Count - 1)) + $", and {values[^1]}",
    };

    private static string Sentence(string value) => TrimSentence(value) + ".";

    private static string TrimSentence(string value) => value.Trim().TrimEnd('.', ';', ':');

    private static string? ReadToken(string text, string key)
    {
        var marker = key + "=";
        foreach (var line in text.Split('\n'))
        {
            var index = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index < 0) continue;
            var value = line[(index + marker.Length)..];
            var end = value.IndexOfAny([' ', '\r', '\n']);
            return (end >= 0 ? value[..end] : value).Trim();
        }
        return null;
    }

    private static string? ReadLineValue(string text, string key)
    {
        var marker = key + "=";
        foreach (var line in text.Split('\n'))
        {
            if (!line.StartsWith(marker, StringComparison.OrdinalIgnoreCase)) continue;
            return line[marker.Length..].Trim();
        }
        return null;
    }

    private static DateTime? ParseDate(string? value) =>
        DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;

    private static string Unquote(string value) =>
        value.Length >= 2 && value[0] == '"' && value[^1] == '"'
            ? value[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal)
                .Replace("\\\\", "\\", StringComparison.Ordinal)
            : value;

    private static string Short(string sha) => sha.Length > 8 ? sha[..8] : sha;
}

internal sealed record TaskScopedTestEvidenceSnapshot(
    IReadOnlyList<TaskTestEvidenceSource> Sources,
    string Signature);

/// <summary>
/// Plain facts parsed from one gate log. The evidence kind and its label belong
/// to the caller, because two callers present the same log differently.
/// </summary>
internal sealed record GateLogFacts(
    string FileName,
    string Id,
    string Commit,
    string Verdict,
    string Result,
    DateTime ObservedAt,
    string? Reason,
    IReadOnlyList<string>? GuardFailures);

/// <summary>One row of the report's <c>## Aspect verdicts</c> table.</summary>
internal sealed record ReviewVerdictRow(
    string Aspect,
    string Status,
    string Classification,
    string Summary,
    string? EvidenceChecked = null,
    string? Reviewer = null);

/// <summary>
/// Plain facts parsed from one <c>remote-review-grade-*.md</c> report:
/// frontmatter plus every aspect verdict row and the derived build-tests
/// result. The single source both <see cref="TaskScopedTestEvidenceReader"/>
/// (Evidence tab) and <see cref="AgentStudio.Review.ReviewProjectionReader"/>
/// (AGT-2717) build their view off, so the two review surfaces cannot
/// disagree about what one report says.
/// </summary>
internal sealed record RemoteReviewAttemptFacts(
    string AttemptId,
    string ReportRef,
    string Commit,
    DateTime ObservedAt,
    string? Outcome,
    string? FailureClassification,
    string? Summary,
    IReadOnlyList<ReviewVerdictRow> VerdictRows,
    IReadOnlyList<ReviewRecheckView> FindingRechecks,
    string BuildResult,
    string BuildResultLabel,
    string BuildReason,
    IReadOnlyList<string> BuildSteps,
    /// <summary>
    /// The report's <c>baselineReuse</c> citation when this attempt classified
    /// a candidate failure against a baseline result an earlier attempt had
    /// already produced; null when every baseline ran in this attempt
    /// (AGT-2843).
    /// </summary>
    string? BaselineReuse = null,
    /// <summary>
    /// The agent-host release of the detached worker that produced this verdict
    /// and the release of the daemon that reported it. A review-daemon restart
    /// adopts running workers instead of discarding their gate work, so the two
    /// can differ (AGT-2863). Null for a report written before this provenance.
    /// </summary>
    string? WorkerReleaseId = null,
    string? DaemonReleaseId = null,
    /// <summary>
    /// The report's <c>verifyReuse</c> citation when this ReviewInfra successor
    /// carried passed verify results over from the failed attempt instead of
    /// executing them; null when every command ran in this attempt (AGT-2841).
    /// </summary>
    string? VerifyReuse = null,
    /// <summary>
    /// The report's <c>workerReleaseStable</c> sentence when the grading release
    /// was not the Stable build at the time the report arrived (AGT-3689).
    /// </summary>
    string? WorkerReleaseStable = null,
    /// <summary>
    /// Build-tests verdicts whose command is already red on the integration
    /// branch without the change (AGT-3812); empty when none is.
    /// </summary>
    IReadOnlyList<AgentStudio.Review.IntegrationBranchRedFinding>? IntegrationBranchRed = null,
    /// <summary>The pictures the visual review judged in this attempt (AGT-5869); null for a report without that record.</summary>
    IReadOnlyList<string>? ReviewedPictures = null);
