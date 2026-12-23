using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

/// <summary>
/// The four classes a failed merge gate can be assigned (AGT-3009). Each one
/// owns exactly one next action; only <see cref="Undecidable"/> asks a person.
/// </summary>
public static class GateFailureClasses
{
    /// <summary>The host, the run budget, or the network failed; the delivery was never judged.</summary>
    public const string Environment = "environment";

    /// <summary>The delivery made named items fail on an otherwise green tree.</summary>
    public const string Product = "product";

    /// <summary>The same items fail on the integration merge base without this delivery.</summary>
    public const string IntegrationBranch = "integration-branch";

    /// <summary>No gate log, or its markers contradict each other.</summary>
    public const string Undecidable = "undecidable";
}

/// <summary>Which environment fault an <see cref="GateFailureClasses.Environment"/> verdict names.</summary>
public static class GateEnvironmentKinds
{
    public const string WorkerCrash = "worker-crash";
    public const string RunBudget = "run-budget";
    public const string Transport = "transport";
    public const string OomKilled = GateEnvironmentRetryPolicy.OomKilled;
    internal const string OomReasonPrefix = OomKilled + ": the cgroup recorded an out of memory kill during ";

    internal static bool NamesOomKill(string? reason)
        => reason?.Contains(OomReasonPrefix, StringComparison.Ordinal) == true;

    /// <summary>A gate stage made no output or CPU progress and was stopped (AGT-4696).</summary>
    public const string StageStalled = "stage-stalled";

    /// <summary>The gate itself typed the failure as a toolchain crash before test discovery (CAC-18).</summary>
    public const string Toolchain = "toolchain";

    /// <summary>The gate process died before it reached a verdict (AGT-2849).</summary>
    public const string Interrupted = "interrupted";

    /// <summary>Origin refused the integration fetch for a missing or refused credential (2 November 2026).</summary>
    public const string Credential = "credential";

    /// <summary>A clean repeat of the same item on the same tree passed (AGT-2916 <c>intermittent</c>).</summary>
    public const string ProvenIntermittent = "proven-intermittent";
}

/// <summary>Which delivery fault a <see cref="GateFailureClasses.Product"/> verdict names, when it is not a failing item.</summary>
public static class GateProductKinds
{
    /// <summary>
    /// The delivery's own <c>.agent-studio/project.yml</c> is invalid, so the
    /// gate stopped before it ran a command. The issues belong to this delivery
    /// alone: the same issue code on another card is not a shared cause.
    /// </summary>
    public const string Definition = "definition";
}

public static class GateUndecidableKinds
{
    public const string GreenLog = "green-log";
    public const string MissingItems = "missing-items";
}

/// <param name="Class">One <see cref="GateFailureClasses"/> value.</param>
/// <param name="Kind">
/// The <see cref="GateEnvironmentKinds"/> value for an environment class, the
/// <see cref="GateProductKinds"/> value for a product class that has one, otherwise null.
/// </param>
/// <param name="Fingerprint">
/// Identity of the cause. For a class with failing items it depends on the
/// sorted item names only, so the same failing test on two cards is one
/// fingerprint whatever else their logs contain.
/// </param>
/// <param name="FailingItems">Exact failing test or build-error names read from the log, sorted.</param>
/// <param name="ReasonLine">One sentence for the card, the fix-round prompt, and the park reason.</param>
/// <param name="MissingEvidence">For <see cref="GateFailureClasses.Undecidable"/>: what would have decided it.</param>
/// <param name="Markers">The markers that matched, in the order they were checked.</param>
public sealed record GateFailureTriage(
    string Class,
    string? Kind,
    string Fingerprint,
    IReadOnlyList<string> FailingItems,
    string ReasonLine,
    string? MissingEvidence,
    IReadOnlyList<string> Markers)
{
    public bool IsEnvironment => Class == GateFailureClasses.Environment;
    public bool AfterEvidenceReplay { get; init; }

    /// <summary>For a <see cref="GateEnvironmentKinds.RunBudget"/> verdict: the limit and the suites it covered.</summary>
    public GateRunBudgetEvidence? RunBudget { get; init; }

    public bool CanReplayEvidence => Class == GateFailureClasses.Undecidable
        && (AfterEvidenceReplay || Kind is GateUndecidableKinds.GreenLog or GateUndecidableKinds.MissingItems);
}

/// <summary>
/// Pure classification of one failed merge gate from its evidence log
/// (<c>post-steps/&lt;gate&gt;-N.log</c>, written by
/// <see cref="IntegrationGateReceipts.Record"/>).
/// <para>
/// Until AGT-3009 every red merge gate parked its card for an operator, and
/// the operator ran an out-of-product script that read the same log and
/// matched the same markers. On 2026-10-04, 13 of the 14 cards in human review
/// were such parks. The marker list here is the one that script used, so the
/// product now makes the call the script made, and it records which marker
/// decided it.
/// </para>
/// <para>
/// Crash signatures take precedence. Otherwise the AGT-2916 diagnosis suffix
/// on the <c>reason=</c> line wins when present, because it records a merge base
/// and clean repeat experiment. Without it, environment markers and
/// failing item names decide. When both appear, the log contradicts itself,
/// and the verdict is <see cref="GateFailureClasses.Undecidable"/> rather
/// than a guess.
/// </para>
/// </summary>
public static partial class GateFailureTriagePolicy
{
    private static readonly (string Marker, string Kind)[] EnvironmentMarkers =
    [
        ("ECONNRESET", GateEnvironmentKinds.Transport),
        ("ETIMEDOUT", GateEnvironmentKinds.Transport),
        ("unable to access", GateEnvironmentKinds.Transport),
        ("Could not resolve host", GateEnvironmentKinds.Transport),
        ("Remote gate transport failure", GateEnvironmentKinds.Transport),
        ("Worker exited unexpectedly", GateEnvironmentKinds.WorkerCrash),
        ("JavaScript heap out of memory", GateEnvironmentKinds.WorkerCrash),
        (RunBudgetMarker, GateEnvironmentKinds.RunBudget),
        ("violated stage-stalled budget", GateEnvironmentKinds.StageStalled),
    ];

    /// <summary>The text the gate writes when its own gate-run budget stopped it.</summary>
    public const string RunBudgetMarker = "violated gate-run budget";

    /// <summary>The triage sentence of a run-budget stop without a red test (<see cref="GateRunBudgetEvidence.Describe"/>).</summary>
    internal const string RunBudgetStopSentence = "used up its gate-run budget";

    /// <summary>
    /// The failure reason records a stop by the gate-run budget (AGT-5316): the
    /// gate's own text, or the triage line the router puts in front of it. The
    /// gate types such a stop as an environment failure only when no test went red.
    /// </summary>
    public static bool NamesRunBudgetStop(string? reason)
        => reason?.Contains(RunBudgetMarker, StringComparison.OrdinalIgnoreCase) == true
           || reason?.Contains(RunBudgetStopSentence, StringComparison.Ordinal) == true;

    /// <summary>Network evidence that can be retried against the same exact gate subject.</summary>
    public static bool ContainsTransportMarker(string? evidence)
        => !string.IsNullOrEmpty(evidence) && EnvironmentMarkers.Any(entry =>
            entry.Kind == GateEnvironmentKinds.Transport
            && evidence.Contains(entry.Marker, StringComparison.OrdinalIgnoreCase));

    internal static bool HasFailedTests(string output)
        => GateTestTiming.HasFailedTests(string.Join('\n', output.Split('\n').Select(CleanOutputLine)));

    private static bool RecordedOomKill(string reason)
    {
        const string guardPrefix = "guard step failed without a failing guard test (";
        const string guardSeparator = "), full suite not run: ";
        if (reason.StartsWith(guardPrefix, StringComparison.Ordinal))
        {
            var start = reason.IndexOf(guardSeparator, StringComparison.Ordinal);
            if (start >= 0) reason = reason[(start + guardSeparator.Length)..];
        }
        return reason.StartsWith(GateEnvironmentKinds.OomReasonPrefix, StringComparison.Ordinal);
    }

    // Shared by the runner's experiment and the durable log reader. A crash
    // remains an environment fault even when it repeats on a fresh checkout.
    internal static string? CrashKind(
        int? exitCode, string reason, string output, bool environmentFailure, bool failedTestsObserved)
    {
        // The gate's own termination reason and exit status are evidence even
        // when some tests failed before the process was stopped.
        if (environmentFailure && RecordedOomKill(reason))
            return GateEnvironmentKinds.OomKilled;
        if (environmentFailure && reason.StartsWith(GateEnvironmentKinds.StageStalled + ":", StringComparison.Ordinal))
            return GateEnvironmentKinds.StageStalled;

        // Test names and assertion messages can quote every textual crash
        // signature below. A reported test failure is evidence that the
        // toolchain reached test execution, so text alone cannot establish
        // a toolchain crash in that command.
        if (failedTestsObserved)
            return exitCode is 139 or 137 ? GateEnvironmentKinds.Toolchain : null;

        var evidence = reason + "\n" + output;
        if (GateEnvironmentKinds.NamesOomKill(evidence)) return GateEnvironmentKinds.OomKilled;
        if (evidence.Contains("stage-stalled:", StringComparison.OrdinalIgnoreCase)
            || evidence.Contains("violated stage-stalled budget", StringComparison.OrdinalIgnoreCase))
            return GateEnvironmentKinds.StageStalled;
        if (evidence.Contains("Worker exited unexpectedly", StringComparison.OrdinalIgnoreCase)
            || evidence.Contains("JavaScript heap out of memory", StringComparison.OrdinalIgnoreCase))
            return GateEnvironmentKinds.WorkerCrash;
        if (exitCode is 139 or 137 || CrashExit().IsMatch(evidence)
            || evidence.Contains("System.ExecutionEngineException", StringComparison.OrdinalIgnoreCase)
            || evidence.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
            || BuildTestGateRunner.IsGenuineToolchainStartupCrash(evidence)
            || BuildTestGateRunner.IsPreparationCacheNuGetFailure(evidence))
            return GateEnvironmentKinds.Toolchain;
        return null;
    }

    /// <summary>The verdict for a card whose gate process died before it wrote a verdict.</summary>
    public static GateFailureTriage Interrupted() => Environment(
        GateEnvironmentKinds.Interrupted,
        "The merge gate was interrupted before it reached a verdict.",
        ["gate-interrupted"]);

    /// <summary>The verdict for a card whose integration fetch had no usable Git credential.</summary>
    public static GateFailureTriage CredentialUnavailable() => Environment(
        GateEnvironmentKinds.Credential,
        "The integration branch could not be fetched because the Git credential for origin was missing or refused.",
        [AcceptedIntegrationFailureCodes.GitCredentialUnavailable]);

    /// <summary>The verdict when no gate evidence log exists.</summary>
    public static GateFailureTriage NoLog() => Undecidable(
        [],
        "no merge-gate evidence log exists for the current delivery under post-steps",
        [], GateUndecidableKinds.MissingItems);

    public static GateFailureTriage Classify(string? gateLog)
    {
        if (string.IsNullOrWhiteSpace(gateLog)) return NoLog();

        var log = GateLog.Parse(gateLog);
        if (string.Equals(log.Verdict, nameof(BuildTestGateVerdict.Ok), StringComparison.OrdinalIgnoreCase))
            return Undecidable([], "the newest merge-gate log records verdict Ok", [], GateUndecidableKinds.GreenLog);
        if (!string.Equals(log.Verdict, nameof(BuildTestGateVerdict.Fail), StringComparison.OrdinalIgnoreCase))
            return Undecidable([],
                $"the newest merge-gate log records verdict {log.Verdict ?? "none"}, not a failure",
                []);

        // AOW-15: an invalid definition is read from the delivery's own tree. It
        // outranks every experiment and marker, because no command ever ran.
        if (ProjectDefinitionIssueText.IsInvalidReason(log.Reason))
            return Definition(log.Reason);

        var environmentFailure = string.Equals(log.FailureKind, nameof(BuildTestGateFailureKind.Environment), StringComparison.Ordinal);
        var reason = log.Reason.StartsWith("reason=", StringComparison.Ordinal) ? log.Reason["reason=".Length..] : log.Reason;
        var commandOutput = LastCommandOutput(log.Output);
        var compilerError = FirstFrontendCompilerError(commandOutput);
        IReadOnlyList<string> items = compilerError is null ? FailingItems(log.Output) : [compilerError];
        var diagnosedTests = DiagnosedFailedTests().Match(log.Reason);
        var failedTestsObserved = diagnosedTests.Success
            || HasFailedTests(commandOutput)
            || IntegrationGateReceipts.LastProcessObservedFailedTests(gateLog);
        if (environmentFailure && (RecordedOomKill(reason)
            || !failedTestsObserved && GateEnvironmentKinds.NamesOomKill(reason)))
            return Environment(GateEnvironmentKinds.OomKilled, log.Reason, [GateEnvironmentKinds.OomKilled]);

        // AGT-5316: the gate's own run budget stopped it before any test or
        // build step went red. The termination is the gate's decision, so it
        // outranks crash text in the killed output and a diagnosis whose
        // baseline ran into the same budget. Without a named item it is no
        // integration-branch cause and no inconclusive evidence either.
        var budgetStop = log.Budget.StartsWith("gate-run", StringComparison.Ordinal) || NamesRunBudgetStop(log.Reason);
        if (budgetStop && items.Count == 0 && !failedTestsObserved)
            return RunBudgetStop(log);

        var diagnosis = Diagnosis(log.Reason);
        var diagnosisStart = log.Reason.LastIndexOf("; diagnosis=", StringComparison.Ordinal);
        var diagnosisSuffix = diagnosisStart < 0 ? "" : log.Reason[diagnosisStart..];
        var baselineFields = diagnosisSuffix.Split("; ", StringSplitOptions.RemoveEmptyEntries);
        var baselineProven = baselineFields.Contains("baseline-same-failure=true", StringComparer.Ordinal)
            && baselineFields.Any(field => field.StartsWith("baseline-sha=", StringComparison.Ordinal)
                && ReviewSubjectStore.IsValidResultSha(field["baseline-sha=".Length..]));
        // The gate itself can kill a process at its budget. Its resulting
        // SIGKILL exit does not establish an independent memory crash.
        var crashExit = log.ExitCode == 137 && log.Budget is not ("" or "none") ? null : log.ExitCode;
        var crash = log.Budget == GateEnvironmentKinds.StageStalled ? GateEnvironmentKinds.StageStalled
            : CrashKind(crashExit, reason, commandOutput, environmentFailure, failedTestsObserved);
        // A diagnostic repeat can discover a crash even if the original
        // command's output did not contain its signature.
        var diagnosticCrash = DiagnosticCrash().Match(diagnosisSuffix);
        // A crash marker from an older receipt can itself have been derived
        // from test text. Keep a marker with independent termination evidence
        // or a crash recorded by the diagnostic repeat.
        if (environmentFailure && diagnosis.Classification == DeliveryFailureDiagnosis.Environment && diagnosticCrash.Success
            && (!failedTestsObserved || crash is not null
                || diagnosisSuffix.Contains("; clean-repeat-crash-reason=", StringComparison.Ordinal)))
            crash = diagnosticCrash.Groups["value"].Value;
        if (crash is not null)
        {
            var crashMarkers = EnvironmentMarkers.Where(entry => entry.Kind == crash
                && (log.Reason.Contains(entry.Marker, StringComparison.OrdinalIgnoreCase)
                    || commandOutput.Contains(entry.Marker, StringComparison.OrdinalIgnoreCase)))
                .Select(entry => entry.Marker).ToArray();
            if (crashMarkers.Length == 0) crashMarkers = [crash];
            return Environment(crash, EnvironmentSentence(crash, crashMarkers[0]), crashMarkers);
        }

        var flakeClaim = GateFlakeLabelPolicy.Check(log.RetryPerformed, log.FlakyClassification, log.FlakyQuarantined);
        if (!flakeClaim.Allowed)
            return Undecidable(items, flakeClaim.Reason, ["flake-label-without-rerun"]);

        // AGT-2916: an experiment beats a text match.
        // A targeted comparison records the tests assigned to its verdict.
        // Old receipts continue to get their failing items from the output tail.
        if (diagnosedTests.Success)
        {
            var names = diagnosedTests.Groups["value"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (names.Length > 0 && names.All(GateFlakyRerunPolicy.IsFilterable))
                items = names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        }
        if (!baselineProven && items.Count > 0 && baselineFields.Contains("delivery-file-error=true", StringComparer.Ordinal))
            return Product(items, ["delivery-file-error=true"]);
        if (diagnosis.CleanRepeat == "red")
        {
            var markers = new[] { "clean-repeat=red", $"baseline={diagnosis.Baseline ?? "unavailable"}" };
            // Non-test commands need not print a compiler error or a test name.
            // Their original failure reason is sufficient to identify the red command.
            if (items.Count == 0)
                items = [log.Reason.Split("; diagnosis=", 2, StringSplitOptions.None)[0].TrimEnd('.')];
            if (diagnosis.Baseline == "green") return Product(items, markers);
            if (diagnosis.Baseline == "red" && baselineProven)
                return IntegrationBranch(items, markers);
            if (diagnosis.Baseline == "red") return Product(items, markers);
            return Undecidable(items, "the product failure repeated on the same tree and a develop baseline for the command is unavailable", markers);
        }
        if (diagnosis.Baseline == "red" && baselineProven)
        {
            var markers = new[] { "baseline=red" };
            return items.Count == 0
                ? Undecidable([], "the integration merge base is red, but the gate log names no failing item to attach a cause to", markers, GateUndecidableKinds.MissingItems)
                : IntegrationBranch(items, markers);
        }
        if (diagnosis.Classification == DeliveryFailureDiagnosis.Intermittent && diagnosis.CleanRepeat == "green")
        {
            return Environment(
                GateEnvironmentKinds.ProvenIntermittent,
                "A clean repeat of the same gate on the same tree passed, so the failure is intermittent.",
                ["diagnosis=intermittent", "clean-repeat=green"]);
        }
        if (diagnosis.Classification == DeliveryFailureDiagnosis.Product && items.Count > 0)
            return Product(items, ["diagnosis=product"]);

        var environment = EnvironmentMarkers
            .Where(entry => !failedTestsObserved || entry.Kind is not (GateEnvironmentKinds.WorkerCrash or GateEnvironmentKinds.StageStalled))
            .Where(entry => log.Reason.Contains(entry.Marker, StringComparison.OrdinalIgnoreCase)
                || log.Output.Contains(entry.Marker, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (environment.Count == 0 && log.Budget.StartsWith("gate-run", StringComparison.Ordinal))
            environment.Add(("budget=gate-run", GateEnvironmentKinds.RunBudget));

        if (environment.Count > 0)
        {
            var markers = environment.Select(entry => entry.Marker).ToArray();
            if (items.Count > 0)
            {
                return Undecidable(items,
                    $"the log shows both an environment marker ({markers[0]}) and failing items, " +
                    "and no clean repeat on the same tree says which one caused the red",
                    markers);
            }
            var first = environment[0];
            return Environment(first.Kind, EnvironmentSentence(first.Kind, first.Marker), markers);
        }

        if (environmentFailure && items.Count == 0 && !failedTestsObserved)
        {
            return Environment(
                GateEnvironmentKinds.Toolchain,
                "The gate toolchain failed before it reached test discovery.",
                ["failureKind=Environment"]);
        }

        if (items.Count > 0) return Product(items, ["failing-items"]);

        return Undecidable([],
            "the gate log names no failing item and no environment marker",
            [], GateUndecidableKinds.MissingItems);
    }

    private static string LastCommandOutput(string output)
    {
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        // The runner echoes each invocation without a stream prefix. Earlier
        // commands may have printed diagnostics before completing successfully.
        var start = Array.FindLastIndex(lines, line => line.StartsWith("> ", StringComparison.Ordinal)) + 1;
        return string.Join('\n', lines.AsSpan(start));
    }

    private static string? FirstFrontendCompilerError(string commandOutput)
    {
        foreach (var raw in commandOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = CleanOutputLine(raw).Trim();
            var error = FrontendCompilerError().Match(line);
            if (!error.Success) continue;

            var diagnostic = error.Groups["diagnostic"].Value;
            // Angular prints esbuild service failures with the same error prefix.
            if (diagnostic.StartsWith("The service was stopped", StringComparison.OrdinalIgnoreCase))
                continue;
            return diagnostic;
        }
        return null;
    }

    /// <summary>
    /// Exact failing names in the output tail: xUnit/VSTest test names, vitest
    /// file-and-test paths, and MSBuild compiler errors. Deduplicated and
    /// ordered so two logs of the same cause compare equal.
    /// </summary>
    public static IReadOnlyList<string> FailingItems(string output)
    {
        // The evidence log prefixes every output line with its stream; the
        // test-name parsers expect the line as the test runner printed it.
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(CleanOutputLine)
            .ToArray();
        var items = new SortedSet<string>(
            GateFlakyRerunPolicy.ParseFailedTests(string.Join('\n', lines)), StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var vitest = VitestFailure().Match(line);
            if (vitest.Success) items.Add(WhiteSpace().Replace(vitest.Groups["name"].Value.Trim(), " "));
            var build = BuildError().Match(line);
            if (build.Success) items.Add($"{build.Groups["file"].Value}: {build.Groups["code"].Value}");
        }
        return items.ToArray();
    }

    internal static bool HasChangedFileError(string output, IReadOnlyList<string>? changedFiles)
    {
        if (changedFiles is null) return false;
        foreach (var raw in output.Split('\n'))
        {
            var line = CleanOutputLine(raw).Replace('\\', '/').Trim();
            var error = BuildError().Match(line);
            if (!error.Success) continue;
            var path = line[..(error.Groups["file"].Index + error.Groups["file"].Length)];
            if (changedFiles.Any(changed => path.Equals(changed.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/" + changed.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static string CleanOutputLine(string line) =>
        StreamPrefix().Replace(AnsiEscape().Replace(line, string.Empty), string.Empty);

    /// <summary>Identity of a set of failing items, independent of class, card, host, and timing.</summary>
    public static string ItemFingerprint(IReadOnlyList<string> items)
        => FailureItemFingerprint.Compute(items);

    private static GateFailureTriage Product(IReadOnlyList<string> items, IReadOnlyList<string> markers)
        => new(
            GateFailureClasses.Product,
            null,
            ItemFingerprint(items),
            items,
            $"The merge gate failed on {Describe(items).TrimEnd('.')}.",
            null,
            markers);

    private static GateFailureTriage IntegrationBranch(IReadOnlyList<string> items, IReadOnlyList<string> markers)
        => new(GateFailureClasses.IntegrationBranch, null, ItemFingerprint(items), items,
            $"The integration branch already fails without this delivery: {Describe(items)}.", null, markers);

    /// <summary>
    /// Fallback for old gate logs that carry no structured issue codes.
    /// </summary>
    public const string DefinitionRule =
        "Fix .agent-studio/project.yml in the delivery: commands.prepare is required and names a " +
        "repository-relative script that exists in the delivery and is committed executable " +
        "(see docs/system/domains/pipeline.md).";

    private static GateFailureTriage Definition(string reason)
    {
        var start = reason.IndexOf(ProjectDefinitionIssueText.InvalidPrefix, StringComparison.Ordinal);
        var text = reason[start..];
        // A log written before AOW-15 carries the diagnosis suffix; it is not part of the issues.
        var diagnosis = text.IndexOf("; diagnosis=", StringComparison.Ordinal);
        if (diagnosis >= 0) text = text[..diagnosis];
        var items = ProjectDefinitionIssueText.IssueKeys(text);
        return new GateFailureTriage(
            GateFailureClasses.Product,
            GateProductKinds.Definition,
            "gate-definition:" + (items.Count == 0 ? "unspecified" : ItemFingerprint(items)),
            items,
            text.Trim().TrimEnd('.') + "." + (items.Count == 0 ? " " + DefinitionRule : string.Empty),
            null,
            ["definition-invalid"]);
    }

    private static GateFailureTriage RunBudgetStop(GateLog log)
    {
        var marker = log.Reason.Contains(RunBudgetMarker, StringComparison.OrdinalIgnoreCase)
            || log.Output.Contains(RunBudgetMarker, StringComparison.OrdinalIgnoreCase)
            ? RunBudgetMarker : "budget=gate-run";
        var evidence = GateRunBudgetEvidence.Read(log.Text, log.Reason);
        return Environment(GateEnvironmentKinds.RunBudget, evidence.Describe(), [marker]) with { RunBudget = evidence };
    }

    private static GateFailureTriage Environment(string kind, string reason, IReadOnlyList<string> markers)
        => new(GateFailureClasses.Environment, kind, "gate-environment:" + kind, [], reason, null, markers);

    private static GateFailureTriage Undecidable(
        IReadOnlyList<string> items, string missing, IReadOnlyList<string> markers, string? kind = null)
        => new(
            GateFailureClasses.Undecidable,
            kind,
            items.Count > 0 ? ItemFingerprint(items) : "gate-undecidable:no-items",
            items,
            $"The merge-gate failure could not be classified: {missing}.",
            missing,
            markers);

    private static string EnvironmentSentence(string kind, string marker) => kind switch
    {
        GateEnvironmentKinds.Transport => $"The merge gate lost its network transport ({marker}).",
        GateEnvironmentKinds.WorkerCrash => $"A test worker crashed under the gate host ({marker}).",
        GateEnvironmentKinds.RunBudget => "The merge gate ran out of its gate-run budget before it reached a verdict.",
        GateEnvironmentKinds.StageStalled => "A merge gate stage made no progress and was stopped before it reached a verdict.",
        GateEnvironmentKinds.Toolchain => "The gate toolchain failed before it reached test discovery.",
        _ => $"The merge gate hit an environment fault ({marker}).",
    };

    private static string Describe(IReadOnlyList<string> items)
    {
        const int shown = 5;
        var head = string.Join(", ", items.Take(shown));
        return items.Count <= shown ? head : $"{head} and {items.Count - shown} more";
    }

    private static (string? Classification, string? Baseline, string? CleanRepeat) Diagnosis(string reason)
    {
        var classification = DiagnosisClass().Match(reason);
        if (!classification.Success) return (null, null, null);
        var baseline = DiagnosisBaseline().Match(reason);
        var clean = DiagnosisCleanRepeat().Match(reason);
        return (
            classification.Groups["value"].Value,
            baseline.Success ? baseline.Groups["value"].Value : null,
            clean.Success ? clean.Groups["value"].Value : null);
    }

    /// <summary>The header fields and the output tail of one gate evidence log.</summary>
    private sealed record GateLog(
        string? Verdict,
        int? ExitCode,
        string? FailureKind,
        string Reason,
        string Budget,
        bool RetryPerformed,
        string? FlakyClassification,
        IReadOnlyList<string> FlakyQuarantined,
        string Output,
        string Text)
    {
        private const string OutputMarker = "--- last-300-lines ---";

        public static GateLog Parse(string text)
        {
            var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var first = lines.FirstOrDefault() ?? string.Empty;
            string Line(string prefix) => lines.FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal)) ?? string.Empty;
            var flaky = Line("retryPerformed=");
            var outputStart = text.IndexOf(OutputMarker, StringComparison.Ordinal);
            // Logs older than the output marker carry the tail after the three header lines.
            var output = outputStart >= 0
                ? text[(outputStart + OutputMarker.Length)..]
                : string.Join("\n", lines.Skip(3));
            var quarantined = Header(flaky, "flakyQuarantined=", toEnd: true);
            return new GateLog(
                Header(first, "verdict="),
                int.TryParse(Header(first, "exit="), out var exitCode) ? exitCode : null,
                Header(first, "failureKind="),
                Line("reason="),
                Header(Line("budget="), "budget=") ?? string.Empty,
                string.Equals(Header(flaky, "retryPerformed="), "true", StringComparison.OrdinalIgnoreCase),
                Header(flaky, "classification="),
                string.IsNullOrWhiteSpace(quarantined) || quarantined == "none"
                    ? []
                    : quarantined.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                output,
                text);
        }

        private static string? Header(string line, string key, bool toEnd = false)
        {
            var start = line.IndexOf(key, StringComparison.Ordinal);
            if (start < 0) return null;
            start += key.Length;
            if (toEnd) return line[start..].Trim();
            var end = line.IndexOf(' ', start);
            return end < 0 ? line[start..] : line[start..end];
        }
    }

    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07]*(?:\x07|\x1B\\))")]
    private static partial Regex AnsiEscape();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();

    [GeneratedRegex(@"^\[std(?:out|err)\]\s?")]
    private static partial Regex StreamPrefix();

    /// <summary>
    /// vitest's failure line: <c>FAIL  |frontend| src/x.spec.ts &gt; Suite &gt; test</c>.
    /// The <c>|project|</c> label is dropped so a renamed workspace project does not
    /// change the fingerprint.
    /// </summary>
    [GeneratedRegex(@"^\s*FAIL\s+(?:\|[^|]+\|\s+)?(?<name>\S+\.(?:spec|test)\.[cm]?[jt]sx?(?:\s+>\s+.+)?)\s*$")]
    private static partial Regex VitestFailure();

    [GeneratedRegex(@"(?<file>[^\s\\/:]+\.(?:cs|csproj|ts|razor))\(\d+,\d+\):\s+error\s+(?<code>[A-Z]+\d+)\b")]
    private static partial Regex BuildError();

    [GeneratedRegex(@"^(?:✘\s+\[ERROR\]\s+(?<diagnostic>\S.*)|(?<diagnostic>(?:.+(?:\(\d+,\d+\):|:\d+:\d+\s+-)\s+)?error TS\d+:\s+\S.*))$")]
    private static partial Regex FrontendCompilerError();

    [GeneratedRegex(@"diagnosis=(?<value>[a-z-]+)")]
    private static partial Regex DiagnosisClass();

    [GeneratedRegex(@"(?:^|[;\s])baseline=(?<value>red|green|unavailable)")]
    private static partial Regex DiagnosisBaseline();

    [GeneratedRegex(@"(?:^|[;\s])diagnosed-failed-tests=(?<value>[^;\s]+)")]
    private static partial Regex DiagnosedFailedTests();

    [GeneratedRegex(@"clean-repeat=(?<value>red|green|unavailable)")]
    private static partial Regex DiagnosisCleanRepeat();

    [GeneratedRegex(@"\bexit(?:ed)?(?: with)?(?: code)?\s+['"" ]?139\b", RegexOptions.IgnoreCase)]
    private static partial Regex CrashExit();

    [GeneratedRegex(@"(?:^|[;\s])diagnostic-crash=(?<value>toolchain|worker-crash|oom-killed|stage-stalled)\b")]
    private static partial Regex DiagnosticCrash();
}

/// <summary>
/// The rule that ended the silent flake label (AGT-3009). One red baseline
/// test was called a flake in more than 20 grades before anyone opened a
/// cause card, because a flake label cost nothing to write. A failure may be
/// called a flake only when the product holds a passing re-run of the same
/// item on the same tree; otherwise it stays a counted failure.
/// </summary>
public static class GateFlakeLabelPolicy
{
    public sealed record FlakeClaim(bool Allowed, string Reason);

    /// <param name="retryPerformed">The gate re-ran its red items in the same workspace and build.</param>
    /// <param name="classification">The flake classification the gate wrote, or null / <c>none</c>.</param>
    /// <param name="quarantined">The names the gate called flaky.</param>
    public static FlakeClaim Check(bool retryPerformed, string? classification, IReadOnlyList<string> quarantined)
    {
        var claimsFlake = quarantined.Count > 0
            || string.Equals(classification, ReviewFlakyQuarantine.Classification, StringComparison.Ordinal);
        if (!claimsFlake) return new(true, "no flake label");
        return retryPerformed
            ? new(true, "a re-run of the same items on the same tree passed")
            : new(false, "the gate calls a failure flaky without a passing re-run of the same item on the same tree");
    }
}
