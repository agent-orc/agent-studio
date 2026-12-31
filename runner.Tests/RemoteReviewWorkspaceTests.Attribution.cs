using System.Text.Json;
using AgentRunner;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Gates;
using AgentStudio.Git;
using AgentStudio.Prompts;
using AgentStudio.Review;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ProjectSettings = AgentStudio.Shared.ProjectSettings;
using TaskInfo = AgentStudio.Shared.TaskInfo;
using TaskModes = AgentStudio.Shared.TaskModes;
using TaskStates = AgentStudio.Shared.TaskStates;

namespace AgentRunner.Tests;

/// <summary>
/// Failure parsing and assertion fingerprints, baseline comparison, clean repeats,
/// integration-tip proof and integration-branch attribution of a red result.
/// </summary>
public sealed partial class RemoteReviewWorkspaceAttributionTests : RemoteReviewWorkspaceTests
{
    [Theory]
    [MemberData(nameof(NodeFailureFixtures))]
    public void Parsed_test_failures_understands_node_test_runner_output(
        string fixtureName,
        string[] expected)
    {
        var output = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "Fixtures",
            "review-failures",
            fixtureName));
        var result = fixtureName.Contains("stderr", StringComparison.Ordinal)
            ? new ProcessResult(1, string.Empty, output)
            : new ProcessResult(1, output, string.Empty);

        Assert.Equal(expected, RemoteReviewWorkspace.ParsedTestFailures(result));
    }

    [Fact]
    public void Parsed_test_failures_ignores_failure_text_when_process_succeeds()
    {
        var result = new ProcessResult(0, "FAIL src/example.spec.ts > suite > test", string.Empty);

        Assert.Empty(RemoteReviewWorkspace.ParsedTestFailures(result));
    }

    [Fact]
    public async Task Review_command_retains_trx_and_timing_summary_as_artifacts()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "printf 'Results File: %s\\n' \"$PWD/../artifacts/review-timing.trx\"");
        var (workspace, _) = Workspace("attempt-test-timing", subjectSha, [command], 26210,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        await File.WriteAllTextAsync(Path.Combine(workspace.ArtifactPath, "review-timing.trx"), """
            <TestRun>
              <Times start="2026-10-11T10:00:00Z" finish="2026-10-11T10:00:01Z" />
              <TestDefinitions><UnitTest id="one"><TestMethod className="Example.Tests" name="Pass" /></UnitTest></TestDefinitions>
              <Results><UnitTestResult testId="one" testName="Pass" duration="00:00:00.100" outcome="Passed" /></Results>
            </TestRun>
            """);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Contains(evidence.Artifacts, artifact => artifact.Name.EndsWith(".json", StringComparison.Ordinal)
            && !string.IsNullOrEmpty(artifact.ContentBase64));
        // The TRX stays on the runner: the report cites its retained path, hash
        // and size, never its bytes.
        Assert.Contains(evidence.Artifacts, artifact => artifact.Name.EndsWith(".trx", StringComparison.Ordinal)
            && string.IsNullOrEmpty(artifact.ContentBase64) && artifact.SizeBytes > 0);
    }

    [Fact]
    public void Parsed_test_failures_strips_terminal_colours_and_ignores_tap_todo_items()
    {
        var result = new ProcessResult(
            1,
            "\u001b[31m FAIL  src/example.spec.ts > suite > fails\u001b[39m\n" +
            "not ok 2 - planned follow-up # TODO pending implementation",
            string.Empty);

        Assert.Equal(
            ["src/example.spec.ts > suite > fails"],
            RemoteReviewWorkspace.ParsedTestFailures(result));
    }

    [Fact]
    public void Review_flaky_trait_index_reads_xunit_class_and_method_traits()
    {
        // The index reads built test assemblies below a `bin` directory. Root it
        // at the build tree that holds this assembly: `bin/Debug/net10.0` under
        // the project by default, `bin/<project>/debug` under an ArtifactsPath.
        var buildRoot = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        while (buildRoot is not null && !string.Equals(buildRoot.Name, "bin", StringComparison.OrdinalIgnoreCase))
            buildRoot = buildRoot.Parent;
        Assert.NotNull(buildRoot?.Parent);

        var index = ReviewFlakyTestIndex.Discover(buildRoot.Parent!.FullName);

        Assert.True(index.Contains(
            "AgentRunner.Tests.RemoteTaskRunnerRestartTests.Restarted_runner_follows_fake_job_and_delivers_completion_without_a_zombie_lease"));
        Assert.True(index.Contains(
            "AgentRunner.Tests.RemoteReviewWorkspaceTests.ReviewFlakyClassTraitFixture.Any_test_method"));
        Assert.False(index.Contains(
            "AgentRunner.Tests.RemoteTaskRunnerRestartTests.Persisted_slot_state_written_before_the_base_sha_field_still_loads"));
    }

    [Fact]
    public void Review_failure_parser_quarantines_only_a_marked_failure_that_passes_its_retry()
    {
        const string marked = "Product.Tests.ProcessTiming";
        const string ordinary = "Product.Tests.ProductRule";
        var initial = BaselineComparison.Create(
            new string('a', 40),
            [],
            [marked, ordinary],
            cacheHit: false,
            baselineExitCode: 0);
        var index = new ReviewFlakyTestIndex(methods: [marked]);

        var retried = initial.Reclassify([], index, repeatPassed: true);
        var verdict = RemoteReviewWorkspace.BaselineVerdict(
            BaselineCommand("exit 0"),
            retried);

        Assert.Empty(retried.NewFailures);
        Assert.Equal([marked], retried.FlakyQuarantinedFailures);
        Assert.Equal("pass", verdict.Status);
        Assert.Equal("FlakyQuarantine", verdict.Classification);
        Assert.Contains(marked, verdict.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain(ordinary, verdict.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Review_failure_parser_keeps_a_reproduced_marked_failure_blocking()
    {
        const string marked = "Product.Tests.ProcessTiming";
        var initial = BaselineComparison.Create(
            new string('a', 40),
            [],
            [marked],
            cacheHit: false,
            baselineExitCode: 0);

        var retried = initial.Reclassify(
            [marked],
            new ReviewFlakyTestIndex(methods: [marked]), repeatPassed: false);
        var verdict = RemoteReviewWorkspace.BaselineVerdict(
            BaselineCommand("exit 1"),
            retried);

        Assert.Equal([marked], retried.NewFailures);
        Assert.Empty(retried.FlakyQuarantinedFailures);
        Assert.Equal("block", verdict.Status);
        Assert.Equal("NewTestFailures", verdict.Classification);
    }

    [Fact]
    public void Failed_retry_without_test_output_does_not_prove_a_flake()
    {
        const string marked = "Product.Tests.ProcessTiming";
        var initial = BaselineComparison.Create(new string('a', 40), [], [marked],
            cacheHit: false, baselineExitCode: 0);
        var retried = initial.Reclassify([], new ReviewFlakyTestIndex(methods: [marked]),
            repeatPassed: false);
        Assert.Empty(retried.FlakyQuarantinedFailures);
        Assert.Equal([marked], retried.InitialFailures);
    }

    [Fact]
    public void Clean_repeat_preserves_pre_existing_failures_from_the_first_run()
    {
        var initial = BaselineComparison.Create(new string('a', 40),
            ["Product.Tests.OldFailure"], ["Product.Tests.OldFailure"],
            cacheHit: false, baselineExitCode: 1);

        var retried = initial.Reclassify([], new ReviewFlakyTestIndex(methods: []), repeatPassed: true);

        Assert.Empty(retried.NewFailures);
        Assert.Equal(["Product.Tests.OldFailure"], retried.PreExistingFailures);
        Assert.Equal("pass", RemoteReviewWorkspace.BaselineVerdict(
            BaselineCommand("exit 0"), retried).Status);
    }

    [Theory]
    [InlineData("Test Run Aborted")]
    [InlineData("The active test run was aborted. Reason: Test host process crashed")]
    [InlineData("Test host terminated")]
    [InlineData("The host process exited unexpectedly")]
    public void Aborted_host_variants_cannot_supply_completed_assertion_evidence(string output)
        => Assert.True(ReviewTestFailureAttribution.TestHostAborted(output));

    [Theory]
    [InlineData("ordinary", null)]
    [InlineData("required-row", null)]
    [InlineData("host-abort", "candidate exact-test repeat aborted its test host")]
    [InlineData("failed-build", IncompleteCandidateRepeat)]
    [InlineData("missing-command", IncompleteCandidateRepeat)]
    [InlineData("missing-required-receipt", IncompleteCandidateRepeat)]
    [InlineData("signal", IncompleteCandidateRepeat)]
    [InlineData("timeout", IncompleteCandidateRepeat)]
    [InlineData("wrong-test", IncompleteCandidateRepeat)]
    [InlineData("extra-failure", IncompleteCandidateRepeat)]
    [InlineData("wrong-row", IncompleteCandidateRepeat)]
    [InlineData("different-fingerprint", "candidate exact-test repeat has a different assertion fingerprint")]
    [InlineData("missing-fingerprint", "candidate exact-test repeat has no unambiguous assertion fingerprint")]
    public void Exact_candidate_observation_preserves_refusal_precedence(string scenario, string? expectedReason)
    {
        const string testClass = "Product.Tests";
        const string method = testClass + ".A";
        const string row = method + "(value: 1)";
        const string siblingRow = method + "(value: 2)";
        var required = scenario is "required-row" or "wrong-row" or "missing-required-receipt";
        var test = required ? row : method;
        var output = scenario == "wrong-test" ? "  Failed Product.Tests.B [1 ms]\n" : $"  Failed {test} [1 ms]\n";
        if (scenario == "extra-failure") output += "  Failed Product.Tests.B [1 ms]\n";
        var process = new ProcessResult(scenario == "timeout" ? 124 : 1, output,
            scenario == "host-abort" ? "Test Run Aborted" : "");
        var execution = new CommandExecution(process, DateTime.UnixEpoch, DateTime.UnixEpoch,
            scenario == "signal" ? "SIGTERM" : null);
        var repeat = new ReviewCommandEvidenceDto("verify", "build-tests", "dotnet", [],
            "head", "head", "tree", execution.StartedAt, execution.FinishedAt,
            process.ExitCode, execution.Signal, "", "")
        {
            TestRun = required && scenario != "missing-required-receipt"
                ? new($"FullyQualifiedName={method}", "head", "tree", new string('a', 64),
                    scenario == "wrong-row"
                        ? [new(testClass, row, "Passed"), new(testClass, siblingRow, "Failed")]
                        : [new(testClass, row, "Failed"), new(testClass, siblingRow, "Passed")], null)
                : null,
        };
        // A different fingerprint must only be reported after the repeat supplies qualifying evidence.
        var repeatFingerprint = scenario switch
        {
            "ordinary" or "required-row" => "original",
            "missing-fingerprint" => null,
            _ => "different",
        };

        var observed = ReviewTestFailureAttribution.TryObserveExactCandidateRepeat(
            execution, scenario is "failed-build" or "host-abort",
            scenario == "missing-command" ? null : repeat, required, test, "original", repeatFingerprint,
            out var reason);

        Assert.Equal(expectedReason, reason);
        Assert.Equal(expectedReason is null, observed);
    }

    [Fact]
    public void Mixed_result_sets_select_only_original_reproduced_candidate_only_assertions()
    {
        Assert.Equal(["Product.Tests.A"], ReviewTestFailureAttribution.AssertionsNeedingControl(
            ["Product.Tests.A", "Product.Tests.B"], ["Product.Tests.A", "Product.Tests.C"], ["Product.Tests.B"]));
        Assert.Empty(ReviewTestFailureAttribution.AssertionsNeedingControl(
            ["Product.Tests.B"], ["Product.Tests.B", "Product.Tests.C"], ["Product.Tests.B"]));
        Assert.Empty(ReviewTestFailureAttribution.AssertionsNeedingControl(
            ["Product.Tests.A"], ["Product.Tests.A"], []));
        Assert.Empty(ReviewTestFailureAttribution.AssertionsNeedingControl(
            ["Product.Tests.A"], ["Product.Tests.C"], ["Product.Tests.B"]));
        var incomplete = ReviewTestFailureAttribution.Diagnose(
            ["Product.Tests.A", "Product.Tests.B"], ["Product.Tests.A", "Product.Tests.C"], ["Product.Tests.B"],
            baselineExitCode: 1, backendTest: true, backendChanged: true);
        Assert.Equal(DeliveryFailureDiagnosis.FirstOccurrence, incomplete?.Classification);
        Assert.Contains("Product.Tests.A", string.Join(" ", incomplete!.Evidence));
    }

    [Fact]
    public void Assertion_fingerprints_include_multiline_values_and_ignore_other_tests_and_checkout_paths()
    {
        static ProcessResult Output(string actual, string workspace, string other) => new(1, $"""
              Failed Product.Tests.A [1 ms]
              Error Message:
            Assert.Equal() Failure: Strings differ
            Expected: "Value"
            Actual:   "{actual}"
            Source: assertion value
              Stack Trace:
               at Product.Tests.A() in {workspace}/test.cs:line 10
              Failed Product.Tests.B [1 ms]
              Error Message:
            {other}
            """, "");
        static string? Fingerprint(ProcessResult output) => ReviewTestFailureAttribution.AssertionFingerprint(
            "/review", "verify", "Product.Tests.A", output);
        var first = Fingerprint(Output("Value", "/review/repository", "Assert.True() Failure"));
        Assert.NotNull(first);
        var colored = Output("Value", "/review/repository", "Assert.True() Failure");
        Assert.Equal(first, Fingerprint(new(1, string.Join('\n', colored.StdOut.Split('\n')
            .Select(line => "\u001b[31m[xUnit.net 00:00:02] " + line + "\u001b[0m")), "")));
        Assert.Equal(first, Fingerprint(Output("Value", "/review/baseline-clean-abc-123", "Other failure")));
        Assert.NotEqual(first, Fingerprint(Output("value", "/review/repository", "Assert.True() Failure")));
        Assert.Null(Fingerprint(new(1, "  Failed Product.Tests.A [1 ms]", "")));
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("elapsed 1 ms", "elapsed 2 ms", false)]
    [InlineData("2026-11-28T03:50:00Z", "2026-11-28T03:51:00Z", false)]
    [InlineData("03:50:00", "03:51:00", false)]
    [InlineData("12345678-1234-1234-1234-123456789abc", "12345678-1234-1234-1234-123456789abd", false)]
    [InlineData("http://localhost:5030", "http://localhost:5031", false)]
    [InlineData("port 5030", "port 5031", false)]
    [InlineData("a  b", "a b", false)]
    [InlineData("a\tb", "a b", false)]
    [InlineData("a\rb", "ab", false)]
    [InlineData("a\nb", "a b", false)]
    [InlineData("a\n\nb", "a\nb", false)]
    [InlineData(" value ", "value", false)]
    [InlineData("a  b", "a  b", true)]
    [InlineData("Passed Product.Tests.B [1 ms]", "Passed Product.Tests.B [2 ms]", null)]
    public void Assertion_fingerprints_preserve_asserted_values(string firstValue, string repeatValue, bool? reproduced)
    {
        static string? Fingerprint(string value) => ReviewTestFailureAttribution.AssertionFingerprint(
            "/review", "verify", "Product.Tests.A", new(1,
                "  Failed Product.Tests.A [1 ms]\n  Error Message:\nAssert.Equal() Failure\n" + value
                + "\n  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10", ""));

        var first = Fingerprint(firstValue);
        var repeat = Fingerprint(repeatValue);

        if (reproduced is null)
        {
            Assert.Null(first);
            Assert.Null(repeat);
        }
        else
        {
            Assert.NotNull(first);
            Assert.NotNull(repeat);
            Assert.Equal(reproduced.Value, first == repeat);
        }
        var proof = new ReviewAssertionEvidenceDto("Product.Tests.A", "FullyQualifiedName=Product.Tests.A",
            first, repeat, null, null, null);
        Assert.Equal(reproduced == true, ReviewTestFailureAttribution.DiagnoseAssertions([proof]).ChargesCard);
    }

    [Theory]
    [InlineData("at asserted value one", "at asserted value two")]
    [InlineData("Failed assertion one", "Failed assertion two")]
    [InlineData("Passed assertion one", "Passed assertion two")]
    [InlineData("Failed! assertion one", "Failed! assertion two")]
    [InlineData("Test Run assertion one", "Test Run assertion two")]
    [InlineData("Total tests: one", "Total tests: two")]
    [InlineData("value one [FAIL]", "value two [FAIL]")]
    [InlineData("\nvalue\n", "value")]
    [InlineData("value\n", "value")]
    [InlineData("/review/repository/value", "/review/baseline-clean-abc-123/value")]
    [InlineData("\u001b[31mvalue\u001b[0m", "value")]
    [InlineData("[xUnit.net asserted] value", "value")]
    [InlineData("value\r\nnext", "value\nnext")]
    public void Assertion_fingerprints_cannot_discard_message_content(string firstValue, string repeatValue)
    {
        static string? Fingerprint(string value) => ReviewTestFailureAttribution.AssertionFingerprint(
            "/review", "verify", "Product.Tests.A", new(1,
                "  Failed Product.Tests.A [1 ms]\n  Error Message:\nAssert.Equal() Failure\n" + value
                + "\n  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10", ""));
        var first = Fingerprint(firstValue);
        var repeat = Fingerprint(repeatValue);
        Assert.True(first is null || repeat is null || first != repeat,
            "Distinct assertion messages must differ or remain explicitly unavailable.");
    }

    [Theory]
    [InlineData("Assert.True() Failure", 10, "Assert.True() Failure", 11)]
    [InlineData("\nAssert.True() Failure", 10, "Assert.True() Failure", 10)]
    [InlineData("Assert.True() Failure\n", 10, "Assert.True() Failure", 10)]
    [InlineData("Error Message:\nAssert.True() Failure", 10, "Assert.True() Failure", 10)]
    public void Assertion_fingerprints_distinguish_assertion_sites_and_retain_message_whitespace(
        string firstMessage, int firstLine, string repeatMessage, int repeatLine)
    {
        static string? Fingerprint(string message, int line) => ReviewTestFailureAttribution.AssertionFingerprint(
            "/review", "verify", "Product.Tests.A", new(1,
                "  Failed Product.Tests.A [1 ms]\n  Error Message:\n" + message
                + $"\n  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line {line}", ""));
        var first = Fingerprint(firstMessage, firstLine);
        var repeat = Fingerprint(repeatMessage, repeatLine);
        Assert.NotNull(first);
        Assert.NotNull(repeat);
        Assert.NotEqual(first, repeat);
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("Failed Product.Tests.Again [1 ms]")]
    [InlineData("Product.Tests.Again [FAIL]")]
    [InlineData("Failed Product.Tests.A(value: 1) [1 ms]")]
    [InlineData("Product.Tests.A(value: 1) [FAIL]")]
    public void Assertion_fingerprints_require_the_exact_test_heading(string otherHeading)
    {
        static string? Fingerprint(string output) => ReviewTestFailureAttribution.AssertionFingerprint(
            "/review", "verify", "Product.Tests.A", new(1, output, ""));
        var other = otherHeading + "\n  Error Message:\nAssert.True() Failure\n  Stack Trace:\n   at Other()\n";
        const string selected = "  Failed Product.Tests.A [2 ms]\n  Error Message:\nAssert.False() Failure\n"
            + "  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10\n";

        Assert.Null(Fingerprint(other));
        Assert.NotNull(Fingerprint(selected));
        Assert.Equal(Fingerprint(selected), Fingerprint(other + selected));
        Assert.Equal(Fingerprint(selected), Fingerprint(selected.Replace(
            "Failed Product.Tests.A [2 ms]", "Product.Tests.A [FAIL]", StringComparison.Ordinal)
            .Replace("  Error Message:\n", "", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  Stack Trace:\n   at Product.Tests.A()")]
    [InlineData("  Failed Product.Tests.B [1 ms]\nother assertion\n  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10")]
    [InlineData("  Stack Trace:\nasserted content\n  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10")]
    [InlineData("  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10\nTest Run Failed.\nasserted content\n  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 11")]
    [InlineData("  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10\n  Passed Product.Tests.B [1 ms]\nasserted content\n  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 11")]
    [InlineData("  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10\n  Passed Product.Tests.B [1 ms]\nTest Run Failed.\n  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 11")]
    [InlineData("  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10\nTest Run Failed.\n  Passed Product.Tests.B [1 ms]\n  Standard Output Messages:\n   at Product.Tests.A()")]
    [InlineData("  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10\n  Passed Product.Tests.B [1 ms]\nTest Run Failed.\n  Skipped Product.Tests.C [1 ms]\n  Standard Error Messages:\n   at Product.Tests.A() in /review/repository/test.cs:line 11")]
    [InlineData("  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10\n  Passed Product.Tests.B [1 ms]\n  Skipped Product.Tests.C [1 ms]\n   at Product.Tests.A() in /review/repository/test.cs:line 11")]
    [InlineData("  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10\n  Passed Product.Tests.B [1 ms]\n  Standard Output Messages:\n sibling output\nTest Run Failed.\n   at Product.Tests.A()")]
    [InlineData("  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10\n  Passed Product.Tests.B [1 ms]\n  Standard Output Messages:\n   at Product.Tests.B()\n\n   at Product.Tests.A()")]
    [InlineData("  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10\n  Passed Product.Tests.B [1 ms]\n  Standard Output Messages:\n Test Run Failed.\n   at Product.Tests.B()\nTest Run Failed.\n   at Product.Tests.A()")]
    [InlineData("  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10\n  Passed Product.Tests.B [1 ms]\n  Standard Output Messages:\n Test Run Failed.\n   at Product.Tests.B()\n\n  Skipped Product.Tests.C [1 ms]\n   at Product.Tests.A()")]
    [InlineData("  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10\n  Passed Product.Tests.B [1 ms]\n  Standard Output Messages:\n Failed Product.Tests.C [1 ms]\n   at Product.Tests.B()\n\n  Skipped Product.Tests.D [1 ms]\n   at Product.Tests.A()")]
    public void Assertion_fingerprints_require_unambiguous_diagnostics_and_source_location(string suffix)
        => Assert.Null(ReviewTestFailureAttribution.AssertionFingerprint("/review", "verify", "Product.Tests.A",
            new(1, "  Failed Product.Tests.A [1 ms]\n  Error Message:\nAssert.True() Failure\n" + suffix, "")));

    [Fact]
    public void Assertion_fingerprints_prefer_detailed_report_and_reject_duplicate_selected_blocks()
    {
        const string detailed = "  Failed Product.Tests.A [1 ms]\n  Error Message:\nAssert.True() Failure\n"
            + "  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10\n";
        static string? Fingerprint(string output, string error = "") => ReviewTestFailureAttribution.AssertionFingerprint(
            "/review", "verify", "Product.Tests.A", new(1, output, error));
        var expected = Fingerprint(detailed);
        Assert.NotNull(expected);
        Assert.Equal(expected, Fingerprint("[xUnit.net 00:00:01] Product.Tests.A [FAIL]\n"
            + "[xUnit.net 00:00:01] brief assertion summary\n" + detailed));
        Assert.Equal(expected, Fingerprint("", detailed));
        Assert.Null(Fingerprint(detailed + detailed));
        Assert.Null(Fingerprint(detailed, detailed));
    }

    [Theory]
    [InlineData("Passed", "Failed Product.Tests.A [1 ms]\n  Error Message:")]
    [InlineData("Skipped", "Product.Tests.A [FAIL]")]
    public void Assertion_fingerprints_ignore_selected_headings_printed_by_siblings(string result, string header)
    {
        var diagnostic = header + "\nAssert.True() Failure\n  Stack Trace:\n"
            + "   at Product.Tests.A() in /review/repository/test.cs:line 10";
        var sibling = $"  {result} Product.Tests.B [1 ms]\n  Standard Output Messages:\n"
            + " " + diagnostic.Replace("\n", "\n ", StringComparison.Ordinal) + "\n\n";
        static string? Fingerprint(string output) => ReviewTestFailureAttribution.AssertionFingerprint(
            "/review", "verify", "Product.Tests.A", new(1, output, ""));

        var expected = Fingerprint(diagnostic);
        Assert.NotNull(expected);
        Assert.Equal(expected, Fingerprint(sibling + diagnostic));
        Assert.Equal(expected, Fingerprint(diagnostic + "\n" + sibling));
        Assert.Null(Fingerprint(sibling));
    }

    [Fact]
    public void Xunit_assertion_messages_keep_literal_error_labels_and_normalize_only_stack_sources()
    {
        static string? Fingerprint(string message, string workspace, int line) => ReviewTestFailureAttribution.AssertionFingerprint(
            "/review", "verify", "Product.Tests.A", new(1,
                "[xUnit.net 00:00:01] Product.Tests.A [FAIL]\n" + string.Join('\n',
                    (message + $"\n  Stack Trace:\n    {workspace}/test.cs({line},0): at Product.Tests.A()")
                    .Split('\n').Select(item => "[xUnit.net 00:00:01] " + item)), ""));
        var first = Fingerprint("Assert.True() Failure", "/review/repository", 10);
        Assert.NotNull(first);
        Assert.Equal(first, Fingerprint("Assert.True() Failure", "/review/baseline-clean-abc-123", 10));
        Assert.NotEqual(first, Fingerprint("Assert.True() Failure", "/review/repository", 11));
        Assert.NotEqual(first, Fingerprint("Error Message:\nAssert.True() Failure", "/review/repository", 10));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\n\n")]
    [InlineData("\n[xUnit.net 00:00:02] Finished: Product.Tests\n")]
    [InlineData("\n  Passed Product.Tests.B [1 ms]\n")]
    [InlineData("\n  Passed Product.Tests.B [1 ms]\nsibling wrote a different value\n")]
    [InlineData("\n  Skipped Product.Tests.B [1 ms]\n  Skipped because a dependency was absent\n")]
    [InlineData("\n  Passed Product.Tests.B [1 ms]\n  Standard Output Messages:\n   at Product.Tests.B() in /review/repository/test.cs:line 11\n")]
    [InlineData("\n  Passed Product.Tests.B [1 ms]\n  Standard Error Messages:\n   at Product.Tests.B()\n")]
    [InlineData("\n  Passed Product.Tests.B [1 ms]\n  Standard Output Messages:\n Test Run Failed.\n \n   at Product.Tests.B() in /review/repository/test.cs:line 11\n\n")]
    [InlineData("\n  Skipped Product.Tests.B [1 ms]\n  Standard Error Messages:\n Total tests: 1\n   at Product.Tests.B()\n")]
    [InlineData("\n  Passed Product.Tests.B [1 ms]\n  Standard Output Messages:\n  Passed Product.Tests.C [1 ms]\n   at Product.Tests.B() in /review/repository/test.cs:line 11\n\n")]
    [InlineData("\n  Skipped Product.Tests.B [1 ms]\n  Standard Error Messages:\n Skipped Product.Tests.C [1 ms]\n   at Product.Tests.B()\n")]
    [InlineData("\n  Passed Product.Tests.B [1 ms]\n  Failed Product.Tests.C [1 ms]\n  Error Message:\nAssert.False() Failure\n  Stack Trace:\n   at Product.Tests.C()\n")]
    public void Assertion_fingerprints_ignore_stack_footer_framing(string footer)
    {
        const string diagnostic = "  Failed Product.Tests.A [1 ms]\n  Error Message:\nAssert.True() Failure\n"
            + "  Stack Trace:\n   at Product.Tests.A() in /review/repository/test.cs:line 10";
        static string? Fingerprint(string output) => ReviewTestFailureAttribution.AssertionFingerprint(
            "/review", "verify", "Product.Tests.A", new(1, output, ""));
        var expected = Fingerprint(diagnostic);
        Assert.NotNull(expected);
        Assert.Equal(expected, Fingerprint(diagnostic + footer + "Test Run Failed.\n"));
    }

    [Theory]
    [InlineData("Product.Tests.A", "FullyQualifiedName=Product.Tests.A")]
    [InlineData("Product.Tests.A(value: 1)", "FullyQualifiedName=Product.Tests.A")]
    [InlineData("Product.Tests.A|FullyQualifiedName~Other", null)]
    public void Exact_test_filter_preserves_the_original_envelope_filter(string test, string? expected)
    {
        Assert.Equal(expected, ReviewRepeatFilterPolicy.ExactTestFilter(test, allowTheoryRows: true));
        var command = new ReviewCommandDto("verify", "build-tests", "dotnet",
            ["test", "runner.Tests/Synthetic.csproj", "--filter", "Category!=MachineBound"]);
        var exact = ReviewTargetedRerunPolicy.Select(command, [test], exactTest: true);
        if (expected is null) Assert.Same(command, exact);
        else Assert.Equal("(Category!=MachineBound)&(" + expected + ")", exact.Arguments[^1]);
    }

    private const string Intake = "CreateTaskByProjectHandleTests.Creation_and_intake_route_from_the_same_registered_tags";
    private const string Small = Intake + "(registered: False, expectedSize: \"small\", expectedThinking: \"medium\")";
    private const string Large = Intake + "(registered: True, expectedSize: \"large\", expectedThinking: \"high\")";
    private const string Explicit = "ModelQualificationTests.ExplicitRouteWinsOverPendingSwitch(pinMode: \"preference\", modelExplicit: True)";

    [Fact]
    public void Method_filter_requires_the_selected_row_and_only_complete_siblings()
    {
        Assert.True(ReviewRepeatFilterPolicy.ObservedSelectedFailure(Small, [Small]));
        Assert.True(ReviewRepeatFilterPolicy.ObservedSelectedFailure(Small, [Large, Small]));
        Assert.False(ReviewRepeatFilterPolicy.ObservedSelectedFailure(Small, null));
        Assert.False(ReviewRepeatFilterPolicy.ObservedSelectedFailure(Small, []));
        Assert.False(ReviewRepeatFilterPolicy.ObservedSelectedFailure(Small, [Large]));
        Assert.False(ReviewRepeatFilterPolicy.ObservedSelectedFailure(Small, [Small, Explicit]));
        Assert.False(ReviewRepeatFilterPolicy.ObservedSelectedFailure(Small, [Small, Small]));
        Assert.False(ReviewRepeatFilterPolicy.ObservedSelectedFailure(Small, [Small, null!]));
        Assert.False(ReviewRepeatFilterPolicy.ObservedSelectedFailure(Small, [Small, Large[..^1]]));
        Assert.False(ReviewRepeatFilterPolicy.ObservedSelectedFailure(Intake, [Intake, Small]));
        Assert.False(ReviewRepeatFilterPolicy.ObservedSelectedFailure("", [""]));
    }

    [Fact]
    public void Exact_base_pass_requires_one_uncaptured_result_for_the_selected_row()
    {
        var selected = $"  Passed {Small} [1 ms]\n";
        var sibling = $"  Passed {Large} [2 ms]\n";
        Assert.True(ReviewTestFailureAttribution.ObservedExactPass(sibling + selected, Small));
        Assert.False(ReviewTestFailureAttribution.ObservedExactPass(sibling, Small));
        Assert.False(ReviewTestFailureAttribution.ObservedExactPass(selected + selected, Small));
        Assert.False(ReviewTestFailureAttribution.ObservedExactPass(
            sibling + "  Standard Output Messages:\n " + selected, Small));
    }

    [Fact]
    public void Mixed_theory_diagnostics_identify_each_row_independently_of_console_colours()
    {
        static string Diagnostic(string row, string colour = "", string reset = "") => $"""
            {colour}  Failed {row} [1 ms]{reset}
              Error Message:
               Assert.Equal() Failure: Values differ
            Expected: 1
            Actual:   2
              Stack Trace:
               at {row.Split('(')[0]}() in /review/repository/test.cs:line 10
            """;
        static string? Fingerprint(string row, string output) => ReviewTestFailureAttribution.AssertionFingerprint(
            "/review", "verify-11", row, new ProcessResult(1, output, ""));
        var combined = string.Join('\n', Diagnostic(Small), Diagnostic(Large, "\u001b[31m", "\u001b[0m"),
            Diagnostic(Explicit, "\u001b[31m", "\u001b[0m"));
        foreach (var row in new[] { Small, Large, Explicit })
        {
            var fingerprint = Fingerprint(row, combined);
            Assert.NotNull(fingerprint);
            Assert.Equal(Fingerprint(row, Diagnostic(row)), fingerprint);
            Assert.Null(Fingerprint(row, combined + "\n" + Diagnostic(row)));
        }
    }

    [Theory]
    [InlineData("matching", "ProductFailure", null)]
    [InlineData("passing-repeat", "ReviewInfra", "candidate exact-test repeat")]
    [InlineData("sibling-repeat", "ReviewInfra", "candidate exact-test repeat")]
    [InlineData("changed-repeat", "ReviewInfra", "different assertion fingerprint")]
    [InlineData("failed-base", "ReviewInfra", "base exact-test control")]
    [InlineData("sibling-base", "ReviewInfra", "base exact-test control")]
    [InlineData("missing-source", "ReviewInfra", "first run")]
    [InlineData("invalid-name", "ReviewInfra", "test name")]
    public async Task Ordinary_dotnet_assertions_require_the_same_theory_row_on_both_checkouts(
        string scenario, string expected, string? missing)
    {
        if (OperatingSystem.IsWindows()) return;
        var (_, sha) = await SeedSubjectBranchAsync();
        var tool = Path.Combine(_root, "dotnet");
        ExecutableScript.Write(tool, $$"""
            #!/bin/sh
            fail() {
              printf '  Failed %s [1 ms]\n  Error Message:\n   Assert.Equal() Failure: Values differ\nExpected: 1\nActual:   %s\n' "$1" "$actual"
              printf '  Stack Trace:\n   at %s() in %s/test.cs:line 10\n' "${1%%(*}" "$PWD"
            }
            actual=2
            selected=class
            case "$*" in
              *FullyQualifiedName=ModelQualificationTests.*) selected=model;;
              *FullyQualifiedName=CreateTaskByProjectHandleTests.*) selected=intake;;
            esac
            if ! grep -q subject product.txt; then
              [ "$selected" = class ] && { fail Product.Tests.Unrelated; exit 1; }
              [ '{{scenario}}' = failed-base ] && { fail '{{Small}}'; exit 1; }
              [ '{{scenario}}' = sibling-base ] && { printf '  Passed %s [1 ms]\n' '{{Large}}'; exit 0; }
              if [ "$selected" = model ]; then
                printf '  Passed %s [1 ms]\n' '{{Explicit}}'
              else
                printf '  Passed %s [1 ms]\n' '{{Small}}' '{{Large}}'
              fi
              exit 0
            fi
            if [ "$selected" = intake ]; then
              [ '{{scenario}}' = passing-repeat ] && { printf '  Passed %s [1 ms]\n' '{{Small}}'; exit 0; }
              [ '{{scenario}}' = sibling-repeat ] && { fail '{{Large}}'; exit 1; }
              [ '{{scenario}}' = changed-repeat ] && actual=3
            fi
            case '{{scenario}}' in
              invalid-name) fail Product.Tests.Unsafe-Name;;
              missing-source) printf '  Failed %s [1 ms]\n  Error Message:\n   Assert.Equal() Failure: Values differ\n' '{{Small}}';;
              matching)
                if [ "$selected" != model ]; then fail '{{Small}}'; fail '{{Large}}'; fi
                if [ "$selected" != intake ]; then fail '{{Explicit}}'; fi
                ;;
              *) fail '{{Small}}';;
            esac
            exit 1
            """);
        var command = new ReviewCommandDto("verify-11", "build-tests", tool,
            ["test", "runner.Tests/Synthetic.csproj", "--filter", "Category!=MachineBound"], CompareToBaseline: true);
        var (workspace, subject) = Workspace("rows-" + scenario, sha, [command], 26400,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);
        var candidate = CandidateVerification(evidence);
        Assert.Equal(expected, evidence.Outcome);
        Assert.Equal(expected, AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(
            Report(evidence, workspace), subject.Plan).Outcome);
        if (missing is not null)
        {
            var incomplete = Assert.Single(candidate.AssertionEvidence);
            Assert.Contains(missing, incomplete.IncompleteReason);
            Assert.Contains(missing, Assert.Single(evidence.Verdicts).Summary);
            Assert.False(candidate.Diagnosis!.ChargesCard);
            return;
        }
        Assert.True(candidate.Diagnosis!.ChargesCard);
        Assert.Equal([Small, Large, Explicit], candidate.AssertionEvidence.Select(item => item.Test));
        Assert.Equal(2, candidate.AssertionEvidence.Select(item => item.Repeat!.WorkspaceRole).Distinct().Count());
        Assert.Equal(2, candidate.AssertionEvidence.Select(item => item.Control!.WorkspaceRole).Distinct().Count());
        foreach (var proof in candidate.AssertionEvidence)
        {
            Assert.Equal("FullyQualifiedName=" + proof.Test.Split('(')[0], proof.Filter);
            Assert.NotNull(proof.Fingerprint);
            Assert.Equal(proof.Fingerprint, proof.RepeatFingerprint);
            Assert.True(ReviewRepeatFilterPolicy.HasCompleteAssertionProof(proof, candidate, evidence.Commands));
        }
    }

    [Theory]
    [InlineData("matching", "ProductFailure")]
    [InlineData("passing-sibling-output", "ProductFailure")]
    [InlineData("ambiguous-stack-after-sibling", "ReviewInfra")]
    [InlineData("different", "ReviewInfra")]
    [InlineData("different-duration", "ReviewInfra")]
    [InlineData("different-whitespace", "ReviewInfra")]
    [InlineData("different-site", "ReviewInfra")]
    [InlineData("missing-site", "ReviewInfra")]
    [InlineData("absent", "ReviewInfra")]
    [InlineData("aborted", "ReviewInfra")]
    [InlineData("unavailable", "ReviewInfra")]
    [InlineData("initial-aborted", "ReviewInfra")]
    [InlineData("repeat-aborted", "ReviewInfra")]
    [InlineData("base-aborted", "ReviewInfra")]
    [InlineData("control-aborted", "ReviewInfra")]
    [InlineData("base-theory", "ReviewInfra")]
    [InlineData("bounded", "ProductFailure")]
    [InlineData("declarations", "ProductFailure")]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Mixed_failures_require_matching_exact_assertion_and_observed_base_control(
        string control, string expected)
    {
        if (OperatingSystem.IsWindows()) return;
        string sha;
        if (control == "declarations")
        {
            static string Definition(string key, string value) => $"""
                schemaVersion: 1
                stack: [dotnet]
                commands:
                  prepare: .agent-studio/prepare
                  test: [echo test]
                environment:
                  {key}: {value}
                """;
            await SeedOriginWithFilesAsync(new Dictionary<string, string>
            {
                [".agent-studio/project.yml"] = Definition("PROJECT_ASSERTION_BASE", "healthy"),
                [".agent-studio/prepare"] = "#!/bin/sh\nexit 0\n",
            });
            (_, sha) = await SeedSubjectBranchWithFileAsync("task/new-failure", ".agent-studio/project.yml",
                Definition("PROJECT_ASSERTION_CANDIDATE", "delivery"));
            Assert.Equal("delivery", ProjectDefinitionReader.ReadWorkspace(Path.Combine(_root, "seed"))
                .Definition!.Environment["PROJECT_ASSERTION_CANDIDATE"]);
        }
        else (_, sha) = await SeedSubjectBranchAsync();
        var tool = Path.Combine(_root, "dotnet");
        ExecutableScript.Write(tool, """
            #!/bin/sh
            if [ "$1" = test ]; then
              side=baseline
              if grep -q subject product.txt || [ "$PROJECT_ASSERTION_CANDIDATE" = delivery ]; then
                side=candidate
              fi
              printf '%s: %s\n' "$side" "$*" >> "$0.calls"
            fi
            exact=false
            for arg in "$@"; do
              case "$arg" in *FullyQualifiedName=Product.Tests.A*) exact=true;; esac
            done
            if $exact; then
              if grep -q subject product.txt || [ "$PROJECT_ASSERTION_CANDIDATE" = delivery ]; then
                actual=409
                [ 'CONTROL' = different ] && actual=500
                case 'CONTROL' in
                  different-duration) case "$PWD" in *baseline-clean-*) actual='2 ms';; *) actual='1 ms';; esac;;
                  different-whitespace) case "$PWD" in *baseline-clean-*) actual='a b';; *) actual='a  b';; esac;;
                esac
                printf '  Failed Product.Tests.A [1 ms]\n  Error Message:\nAssert.Equal() Failure: expected 204, actual %s\n' "$actual"
                line=10
                [ 'CONTROL' = different-site ] && line=11
                [ 'CONTROL' = missing-site ] && line=unknown
                printf '  Stack Trace:\n   at Product.Tests.A() in %s/test.cs:line %s\n' "$PWD" "$line"
                [ 'CONTROL' = aborted ] && printf 'Test Run Aborted\n'
                exit 1
              fi
              [ 'CONTROL' = declarations ] && [ "$PROJECT_ASSERTION_BASE" != healthy ] && exit 2
              [ 'CONTROL' = unavailable ] && exit 2
              [ 'CONTROL' = absent ] && { printf 'No test matches the given testcase filter\n'; exit 0; }
              [ 'CONTROL' = base-theory ] && { printf '  Passed Product.Tests.A(value: 1) [1 ms]\nTotal tests: 1\n'; exit 0; }
              printf '  Passed Product.Tests.A [1 ms]\nTotal tests: 1\n'
              [ 'CONTROL' = control-aborted ] && printf 'Test Run Aborted\n'
              exit 0
            fi
            if grep -q subject product.txt || [ "$PROJECT_ASSERTION_CANDIDATE" = delivery ]; then
              actual=409
              [ 'CONTROL' = different-duration ] && actual='1 ms'
              [ 'CONTROL' = different-whitespace ] && actual='a  b'
              case "$PWD" in
                *clean-repeat-*) other=C;;
                *) other=B;;
              esac
              if [ 'CONTROL' = ambiguous-stack-after-sibling ]; then
                printf '  Failed Product.Tests.%s [1 ms]\n  Error Message:\nAssert.True() Failure\n' "$other"
              fi
              printf '  Failed Product.Tests.A [1 ms]\n  Error Message:\nAssert.Equal() Failure: expected 204, actual %s\n' "$actual"
              printf '  Stack Trace:\n   at Product.Tests.A() in %s/test.cs:line 10\n' "$PWD"
              if [ 'CONTROL' = passing-sibling-output ]; then
                printf '  Passed Product.Tests.Passing [1 ms]\n  Standard Output Messages:\n Test Run Failed.\n Passed Product.Tests.Other [1 ms]\n Failed Product.Tests.A [1 ms]\n   at Product.Tests.Passing() in %s/test.cs:line 20\n\n' "$PWD"
              fi
              if [ 'CONTROL' = ambiguous-stack-after-sibling ]; then
                printf '  Passed Product.Tests.Passing [1 ms]\nTest Run Failed.\n  Stack Trace:\n   at Product.Tests.A() in %s/test.cs:line 11\n' "$PWD"
                exit 1
              fi
              case "$PWD" in
                *clean-repeat-*) [ 'CONTROL' = repeat-aborted ] && printf 'Test Run Aborted\n';;
                *) [ 'CONTROL' = initial-aborted ] && printf 'Test Run Aborted\n';;
              esac
              if [ 'CONTROL' = bounded ]; then
                for extra in D E F; do
                  printf '  Failed Product.Tests.%s [1 ms]\n  Error Message:\nAssert.True() Failure\n  Stack Trace:\n   at Product.Tests.Extra() in %s/test.cs:line 20\n' "$extra" "$PWD"
                done
              fi
              printf '  Failed Product.Tests.%s [1 ms]\n  Error Message:\nAssert.True() Failure\n' "$other"
            else
              printf '  Failed Product.Tests.B [1 ms]\n  Error Message:\nAssert.True() Failure\n'
              [ 'CONTROL' = base-aborted ] && printf 'Test Run Aborted\n'
            fi
            exit 1
            """.Replace("CONTROL", control, StringComparison.Ordinal));
        var command = new ReviewCommandDto("verify-mixed", "build-tests", tool,
            ["test", "runner.Tests/Synthetic.csproj", "--filter", "Category!=MachineBound"], CompareToBaseline: true);
        var (workspace, subject) = Workspace("mixed-" + control, sha, [command], 26400,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);
        var normalized = AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(
            Report(evidence, workspace), subject.Plan);

        Assert.Equal(expected, evidence.Outcome);
        Assert.Equal(expected, normalized.Outcome);
        var candidate = CandidateVerification(evidence);
        Assert.Contains("Product.Tests.A", candidate.NewFailures!);
        Assert.Contains("Product.Tests.B", candidate.PreExistingFailures!);
        Assert.Contains("Product.Tests.A", Assert.Single(evidence.Verdicts).Summary);
        var exactInvocations = (await File.ReadAllLinesAsync(tool + ".calls"))
            .Where(line => line.Contains("FullyQualifiedName=", StringComparison.Ordinal)).ToArray();
        Assert.InRange(exactInvocations.Length, 0, ReviewRepeatFilterPolicy.MaximumAssertionControls * 2);
        Assert.InRange(candidate.AssertionEvidence.Count, 1, ReviewRepeatFilterPolicy.MaximumAssertionControls);
        var proof = candidate.AssertionEvidence[0];
        Assert.Equal("Product.Tests.A", proof.Test);
        if (control is "matching" or "aborted" or "different")
        {
            const string filter = "FullyQualifiedName=Product.Tests.A";
            var candidateInvocation = Assert.Single(exactInvocations,
                invocation => invocation.StartsWith("candidate: ", StringComparison.Ordinal));
            Assert.Contains(filter, candidateInvocation, StringComparison.Ordinal);
            Assert.Equal(filter, proof.Filter);
            if (control == "matching")
            {
                var baselineInvocation = Assert.Single(exactInvocations,
                    invocation => invocation.StartsWith("baseline: ", StringComparison.Ordinal));
                Assert.Equal(candidateInvocation["candidate: ".Length..], baselineInvocation["baseline: ".Length..]);
                Assert.Equal(2, exactInvocations.Length);
                Assert.Equal(candidateInvocation, exactInvocations[0]);
                Assert.Equal(filter, proof.Control?.RepeatFilter);
            }
            else
            {
                Assert.Single(exactInvocations);
                Assert.Null(proof.Control);
                Assert.Equal(control == "aborted"
                    ? "candidate exact-test repeat aborted its test host"
                    : "candidate exact-test repeat has a different assertion fingerprint", proof.IncompleteReason);
            }
        }
        if (expected == "ReviewInfra")
        {
            Assert.NotNull(proof.IncompleteReason);
            Assert.Contains("Incomplete exact-test evidence", Assert.Single(evidence.Verdicts).Summary);
            return;
        }
        Assert.Null(proof.IncompleteReason);
        Assert.Equal(proof.Fingerprint, proof.RepeatFingerprint);
        Assert.True(ReviewRepeatFilterPolicy.HasCompleteAssertionProof(proof, candidate, evidence.Commands));
        Assert.Equal("Product.Tests.A", Assert.Single(evidence.Verdicts).Missing);
        var reduced = ReviewReportArtifactBudget.Reduce(Report(evidence, workspace));
        var serialized = System.Text.Json.JsonSerializer.Serialize(reduced);
        var replay = System.Text.Json.JsonSerializer.Deserialize<ReviewReportRequest>(serialized)!;
        Assert.Equal("ProductFailure", AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(replay, subject.Plan).Outcome);
        if (control == "bounded")
        {
            Assert.Equal(3, candidate.AssertionEvidence.Count);
            Assert.DoesNotContain(candidate.AssertionEvidence, item => item.Test == "Product.Tests.F");
            Assert.Equal(4, exactInvocations.Length);
            Assert.DoesNotContain(exactInvocations, line => line.Contains("FullyQualifiedName=Product.Tests.F", StringComparison.Ordinal));
            return;
        }
        var broken = new[]
        {
            proof with { RepeatFingerprint = "different" },
            proof with { Filter = "FullyQualifiedName~Product.Tests." },
            proof with { Repeat = proof.Repeat! with { Envelope = null } },
            proof with { Repeat = proof.Repeat! with { HostId = "another-host" } },
            proof with { Control = proof.Control! with { ExecutorId = "another-executor" } },
            proof with { Repeat = proof.Repeat! with { BaselineCacheHit = true } },
            proof with { Control = proof.Control! with { DependencyCacheHit = true } },
            proof with { Control = proof.Control! with { RepeatObservedTests = [] } },
            proof with { Control = proof.Control! with { HeadBefore = sha } },
            proof with { Control = proof.Control! with { Envelope = proof.Control!.Envelope! with { DeclaredEnvironmentDigest = "wrong-tree" } } },
            proof with { IncompleteReason = "test-host crash" },
        };
        foreach (var invalid in broken)
        {
            var report = reduced with { Commands = reduced.Commands.Select(item => item == candidate
                ? item with { AssertionEvidence = [invalid] } : item).ToArray() };
            Assert.Equal("ReviewInfra", AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(report, subject.Plan).Outcome);
        }
        var absent = reduced with { Commands = reduced.Commands.Select(item => item == candidate
            ? item with { AssertionEvidence = [] } : item).ToArray() };
        Assert.Equal("ReviewInfra", AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(absent, subject.Plan).Outcome);
        var missingClean = reduced with { Commands = reduced.Commands.Where(item => item.Phase != "clean-repeat").ToArray() };
        Assert.Equal("ReviewInfra", AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(missingClean, subject.Plan).Outcome);
        var missingRepeatedTest = reduced with { Commands = reduced.Commands.Select(item => item.Phase == "clean-repeat"
            ? item with { InitialFailures = ["Product.Tests.C"] } : item).ToArray() };
        Assert.Equal("ReviewInfra", AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(missingRepeatedTest, subject.Plan).Outcome);
    }

    [Fact]
    public void Varying_failed_tests_across_candidate_repeat_and_baseline_are_non_blocking()
    {
        string[] candidate = ["AgentStudio.Tests.IamHandlerAccessTests.Canonical_review_attempt_key_resolves_its_project_without_a_task_folder"];
        string[] repeat = ["AgentStudio.Tests.IamHandlerAccessTests.Operator_override_completion_needs_admin_or_owner"];
        string[] baseline = ["AgentStudio.Tests.IamHandlerAccessTests.Colliding_task_id_denies_scoped_reads_and_explicit_creation"];
        var diagnosis = ReviewTestFailureAttribution.Diagnose(
            candidate, repeat, baseline, baselineExitCode: 1,
            backendTest: true, backendChanged: true);
        var comparison = BaselineComparison.Create(new string('a', 40), baseline, candidate,
            cacheHit: false, baselineExitCode: 1) with { Diagnosis = diagnosis };

        var verdict = RemoteReviewWorkspace.BaselineVerdict(BaselineCommand("exit 1"), comparison);

        Assert.Equal("concerns", verdict.Status);
        Assert.Equal(DeliveryFailureDiagnosis.Environment, verdict.Classification);
        Assert.Contains("failed different tests", verdict.Summary, StringComparison.Ordinal);
        Assert.Contains(candidate[0], verdict.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Aborted_test_host_is_a_crash_not_new_failures_of_the_delivery()
    {
        string[] running = ["AgentStudio.Tests.IamHandlerAccessTests.Project_viewer_cannot_read_workspace_quota_auto_review_or_host_state"];
        const string output = """
            [UnobservedTaskException] System.ObjectDisposedException: Cannot access a disposed object.
               at AgentStudio.Gates.BatchGatePilotService.ConfiguredGateSlots()
            The active test run was aborted. Reason: Test host process crashed
            Test Run Aborted. The active Test Run was aborted because the host process exited unexpectedly.
            Total tests: Unknown
            """;
        Assert.True(ReviewTestFailureAttribution.TestHostAborted(output));
        Assert.False(ReviewTestFailureAttribution.TestHostAborted("Failed!  - Failed: 1, Passed: 9"));
        var diagnosis = ReviewTestFailureAttribution.Diagnose(
            running, running, [], baselineExitCode: 0,
            backendTest: true, backendChanged: true, runOutputs: ["Passed!", output]);
        var comparison = BaselineComparison.Create(new string('a', 40), [], running,
            cacheHit: false, baselineExitCode: 0) with { Diagnosis = diagnosis };

        var verdict = RemoteReviewWorkspace.BaselineVerdict(BaselineCommand("exit 1"), comparison);

        Assert.Equal("concerns", verdict.Status);
        Assert.Equal(DeliveryFailureDiagnosis.Environment, verdict.Classification);
        Assert.Contains("test-host crash", verdict.Summary, StringComparison.Ordinal);
        Assert.Contains("System.ObjectDisposedException: Cannot access a disposed object.", verdict.Summary, StringComparison.Ordinal);
        Assert.Contains("tests-running-at-abort=" + running[0], verdict.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("failed-tests=", verdict.Summary, StringComparison.Ordinal);
        Assert.Equal("none", verdict.Missing);
    }

    [Fact]
    public void Frontend_only_delivery_cannot_be_charged_for_a_red_backend_test()
    {
        string[] failure = ["AgentStudio.Tests.IamHandlerAccessTests.Change_project_requires_write_permission_and_a_non_product_role_in_the_destination"];
        var command = new ReviewCommandDto("verify-4", "build-tests", "dotnet",
            ["test", "backend.Tests/OrchestratorApi.Tests.csproj"],
            CompareToBaseline: true, BaselineMode: ReviewBaselineModes.TestFailures);
        Assert.True(ReviewTestFailureAttribution.IsTestCommand(command));
        Assert.False(ReviewTestFailureAttribution.IsTestCommand(BaselineCommand("exit 1")));
        Assert.True(ReviewTestFailureAttribution.IsBackendTestCommand(command));
        var changedPaths = new[] { "frontend/src/app/features/board/task-card.component.ts" };
        Assert.False(ReviewTestFailureAttribution.BackendChanged(changedPaths));
        Assert.Null(ReviewTestFailureAttribution.Diagnose(
            failure, failure, [], baselineExitCode: 0,
            backendTest: true, backendChanged: true));
        Assert.Equal(DeliveryFailureDiagnosis.FirstOccurrence,
            ReviewTestFailureAttribution.Diagnose(
                failure, failure, [], baselineExitCode: 0,
                backendTest: true, backendChanged: null)?.Classification);
        var diagnosis = ReviewTestFailureAttribution.Diagnose(
            failure, failure, [], baselineExitCode: 0,
            backendTest: true,
            backendChanged: ReviewTestFailureAttribution.BackendChanged(changedPaths));
        var comparison = BaselineComparison.Create(new string('a', 40), [], failure,
            cacheHit: false, baselineExitCode: 0) with { Diagnosis = diagnosis };

        var verdict = RemoteReviewWorkspace.BaselineVerdict(command, comparison);

        Assert.Equal("concerns", verdict.Status);
        Assert.Equal(DeliveryFailureDiagnosis.Environment, verdict.Classification);
        Assert.Contains("changes no file under backend/", verdict.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Red_baseline_blocks_the_new_test_failure_and_records_the_pre_existing_one()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.ExistingFailure [1 ms]\\n  Failed Product.NewFailure [1 ms]\\n'; " +
            "else printf '  Failed Product.ExistingFailure [1 ms]\\n'; fi; exit 1");
        var (workspace, subject) = Workspace(
            "attempt-new-failure",
            subjectSha,
            [command],
            26000,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);
        var normalized = ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan);

        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Equal("ProductFailure", normalized.Outcome);
        var commandEvidence = CandidateVerification(evidence);
        Assert.Equal(["Product.NewFailure"], commandEvidence.NewFailures);
        Assert.Equal(["Product.ExistingFailure"], commandEvidence.PreExistingFailures);
        Assert.True(commandEvidence.RetryPerformed);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("block", verdict.Status);
        Assert.Equal(DeliveryFailureDiagnosis.Product, verdict.Classification);
        Assert.Contains("pre-existing failures: Product.ExistingFailure", verdict.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Red_baseline_blocks_new_vitest_failure()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf ' FAIL  src/math.spec.ts > arithmetic > existing failure\\n" +
            " FAIL  src/math.spec.ts > arithmetic > new failure\\n'; " +
            "else printf ' FAIL  src/math.spec.ts > arithmetic > existing failure\\n'; fi; exit 1");
        var (workspace, _) = Workspace(
            "attempt-new-vitest-failure",
            subjectSha,
            [command],
            26004,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        var commandEvidence = CandidateVerification(evidence);
        Assert.Equal(
            ["src/math.spec.ts > arithmetic > new failure"],
            commandEvidence.NewFailures);
        Assert.Equal(
            ["src/math.spec.ts > arithmetic > existing failure"],
            commandEvidence.PreExistingFailures);
    }

    [Fact]
    public async Task Baseline_comparison_classifies_shared_red_tests_as_pre_existing()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "printf '  Failed Product.ExistingFailure [1 ms]\\n'; exit 1");
        var (workspace, subject) = Workspace(
            "attempt-pre-existing",
            subjectSha,
            [command],
            26008,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);
        var normalized = ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan);

        Assert.Equal("IntegrationBranchDefect", evidence.Outcome);
        Assert.Equal("IntegrationBranchDefect", normalized.Outcome);
        var commandEvidence = CandidateVerification(evidence);
        Assert.Empty(commandEvidence.NewFailures!);
        Assert.Equal(["Product.ExistingFailure"], commandEvidence.PreExistingFailures);
        Assert.True(commandEvidence.RetryPerformed);
        Assert.Equal(1, commandEvidence.BaselineExitCode);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("pass", verdict.Status);
        Assert.Equal(IntegrationBranchDefectClassification, verdict.Classification);
        Assert.Contains("pre-existing failures: Product.ExistingFailure", verdict.Summary, StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-2819, the observed incident. The frontend lint gate was red on
    /// <c>develop</c> itself, so it failed on the delivery too. A lint gate has no
    /// test-failure names, so it is compared on exit status: red on both sides is
    /// the integration branch's defect, and the review says so instead of grading
    /// the card <c>ProductFailure</c>.
    /// </summary>
    [Fact]
    public async Task A_lint_gate_red_on_the_merge_base_settles_as_an_integration_branch_defect()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = LintCommand("printf 'lint error\n' >&2; exit 1");
        var (workspace, _) = Workspace(
            "attempt-branch-lint",
            subjectSha,
            [command],
            26100,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("IntegrationBranchDefect", evidence.Outcome);
        var commandEvidence = CandidateVerification(evidence);
        Assert.Equal(1, commandEvidence.ExitCode);
        Assert.Equal(1, commandEvidence.BaselineExitCode);
        Assert.Empty(commandEvidence.NewFailures!);
        Assert.True(commandEvidence.RetryPerformed);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("pass", verdict.Status);
        Assert.Equal("IntegrationBranchDefect", verdict.Classification);
    }

    [Fact]
    public async Task A_lint_gate_only_the_delivery_breaks_is_still_a_product_failure()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = LintCommand("if grep -q subject product.txt; then exit 1; fi; exit 0");
        var (workspace, _) = Workspace(
            "attempt-card-lint",
            subjectSha,
            [command],
            26108,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        var commandEvidence = CandidateVerification(evidence);
        Assert.Equal(1, commandEvidence.ExitCode);
        Assert.Equal(0, commandEvidence.BaselineExitCode);
        Assert.Equal("block", Assert.Single(evidence.Verdicts).Status);
    }

    [Fact]
    public async Task Repeated_candidate_only_failure_blocks_with_measured_counts_after_a_passing_repeat()
    {
        const string test = "Product.Tests.Intermittent.Candidate_regression";
        var (_, sha) = await SeedSubjectBranchAsync();
        var marker = Path.Combine(_root, "sample-count");
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            $"echo \"$HOME\" >> '{marker}'; if [ \"$(wc -l < '{marker}')\" -ne 2 ]; then " +
            $"echo '  Failed {test} [1 ms]'; exit 1; fi; fi; echo '  Passed {test} [1 ms]'");
        var (workspace, subject) = Workspace("majority", sha, [command], 26043,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);
        var settled = AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(
            Report(evidence, workspace), subject.Plan);
        Assert.Equal("ProductFailure", settled.Outcome);
        var verdict = Assert.Single(settled.Verdicts);
        Assert.Equal("block", verdict.Status);
        Assert.Contains(test, verdict.Summary);
        var homes = await File.ReadAllLinesAsync(marker);
        Assert.Equal(3, homes.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("2/3 candidate", verdict.Summary);
        Assert.Contains("1/1 baseline", verdict.Summary);
        var withoutConfirmation = Report(evidence, workspace) with
        {
            Commands = evidence.Commands.Where(item => item.WorkspaceRole != ReviewRepeatFilterPolicy.ConfirmationRole).ToArray(),
        };
        var incomplete = AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(withoutConfirmation, subject.Plan);
        Assert.Equal("ReviewInfra", incomplete.Outcome);
        Assert.False(Assert.Single(incomplete.Verdicts).Diagnosis!.ChargesCard);
    }

    /// <summary>
    /// AGT-2916 review finding (2026-09-29): a lint or build failure has no
    /// parseable test names, so its fingerprint came from the raw output. That
    /// output names the workspace (the clean repeat clone carries a random
    /// suffix), the runtime temp directory and timings, so the first run and
    /// the clean repeat never matched and a reproducible regression settled
    /// as <c>unclassified-first-occurrence</c> instead of <c>product</c>.
    /// </summary>
    [Fact]
    public async Task A_lint_regression_whose_output_names_the_workspace_and_timings_is_a_product_failure()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = LintCommand(
            "if grep -q subject product.txt; then " +
            "printf '%s/src/app.ts\\n' \"$PWD\"; " +
            "printf '  3:7  error  %s is assigned a value but never used  no-unused-vars\\n' \"'unused'\"; " +
            "printf 'cache: %s/eslint-%s\\n' \"$TMPDIR\" \"$$\"; " +
            "printf 'Done in %s.%sms\\n' \"$$\" \"$$\"; exit 1; fi; exit 0");
        var (workspace, _) = Workspace(
            "attempt-lint-noisy",
            subjectSha,
            [command],
            26122,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        var candidate = CandidateVerification(evidence);
        var clean = Assert.Single(evidence.Commands, item =>
            item is { Phase: "clean-repeat", WorkspaceRole: "clean-repeat" });
        Assert.Equal(1, candidate.ExitCode);
        Assert.Equal(1, clean.ExitCode);
        Assert.Equal(0, candidate.BaselineExitCode);
        Assert.Equal(DeliveryFailureDiagnosis.Product, candidate.Diagnosis?.Classification);
        Assert.True(candidate.Diagnosis!.ChargesCard);
        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Equal("block", Assert.Single(evidence.Verdicts).Status);
    }

    [Fact]
    public async Task A_build_regression_without_diagnostic_lines_is_a_product_failure_by_exit_status()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf 'Building %s took %sms\\n' \"$PWD\" \"$$\"; exit 2; fi; exit 0");
        var (workspace, _) = Workspace(
            "attempt-build-noisy",
            subjectSha,
            [command],
            26124,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        var candidate = CandidateVerification(evidence);
        Assert.Equal(2, candidate.ExitCode);
        Assert.Equal(DeliveryFailureDiagnosis.Product, candidate.Diagnosis?.Classification);
        Assert.Equal("ProductFailure", evidence.Outcome);
    }

    [Fact]
    public async Task A_repeated_candidate_failure_shared_with_other_cards_stays_environmental()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then printf 'NU1301: registry unavailable\\n' >&2; exit 1; fi; exit 0");
        var (workspace, _) = Workspace(
            "attempt-shared-environment", subjectSha, [command], 26126,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main",
            historyReader: fingerprint => Task.FromResult<FailureFingerprintHistoryDto?>(new(
                fingerprint, DateTime.UnixEpoch, DateTime.UnixEpoch, 2,
                ["review-executor"], ["other-card", "task-attempt-shared-environment"])));
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ReviewInfra", evidence.Outcome);
        var candidate = CandidateVerification(evidence);
        Assert.Equal(0, candidate.BaselineExitCode);
        Assert.Equal(1, candidate.ExitCode);
        Assert.Equal(DeliveryFailureDiagnosis.Environment, candidate.Diagnosis?.Classification);
        Assert.False(candidate.Diagnosis!.ChargesCard);
        Assert.Equal("pass", Assert.Single(evidence.Verdicts).Status);
    }

    [Fact]
    public async Task Known_flaky_test_that_repeats_in_a_clean_workspace_remains_a_product_failure()
    {
        const string failure =
            "AgentRunner.Tests.RemoteTaskRunnerRestartTests.Restarted_runner_follows_fake_job_and_delivers_completion_without_a_zombie_lease";
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "if test ! -f \"$TMPDIR/retry-seen\"; then touch \"$TMPDIR/retry-seen\"; " +
            $"printf '  Failed {failure} [1 ms]\\n'; exit 1; fi; fi; exit 0");
        var (workspace, _) = Workspace(
            "attempt-flake",
            subjectSha,
            [command],
            26032,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        var assemblyDirectory = Path.Combine(workspace.RepositoryPath, ".git", "bin");
        Directory.CreateDirectory(assemblyDirectory);
        File.Copy(
            typeof(RemoteReviewWorkspaceTests).Assembly.Location,
            Path.Combine(assemblyDirectory, "AgentRunner.Tests.dll"));

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        var commandEvidence = CandidateVerification(evidence);
        Assert.True(commandEvidence.RetryPerformed);
        Assert.Equal([failure], commandEvidence.NewFailures);
        Assert.Empty(commandEvidence.FlakyQuarantinedFailures!);
        Assert.Equal(1, commandEvidence.ExitCode);
        Assert.False(evidence.Workspace.DirtyAfter);
        Assert.Equal(DeliveryFailureDiagnosis.Product, Assert.Single(evidence.Verdicts).Classification);
    }

    /// <summary>
    /// AGT-2916 review finding (2026-09-27): the clean repeat overwrote the
    /// candidate execution, so a failure the repeat cleared was reported as a
    /// candidate run with exit 0 and the clean workspace's output. The
    /// candidate evidence must keep the first run; the repeat has its own.
    /// </summary>
    [Fact]
    public async Task Clean_repeat_that_passes_keeps_the_failed_candidate_run_as_candidate_evidence()
    {
        const string failure = "Product.Tests.Sporadic.Fails_only_on_the_first_run";
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var marker = Path.Combine(_root, "first-candidate-run-seen");
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            $"if test ! -f '{marker}'; then touch '{marker}'; " +
            $"printf '  Failed {failure} [1 ms]\\n'; exit 1; fi; fi; exit 0");
        var (workspace, subject) = Workspace(
            "attempt-cleared",
            subjectSha,
            [command],
            26042,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        var candidate = CandidateVerification(evidence);
        var clean = Assert.Single(evidence.Commands, item =>
            item is { Phase: "clean-repeat", WorkspaceRole: "clean-repeat" });
        Assert.Equal(1, candidate.ExitCode);
        Assert.Equal(0, clean.ExitCode);
        Assert.True(candidate.RetryPerformed);
        Assert.Equal(0, candidate.BaselineExitCode);
        Assert.Contains(failure, ArtifactText(evidence.Artifacts, candidate.StdoutSha256), StringComparison.Ordinal);
        Assert.NotEqual(candidate.StdoutSha256, clean.StdoutSha256);
        Assert.DoesNotContain(evidence.Artifacts, artifact => artifact.Name.Contains(".initial.", StringComparison.Ordinal));
        Assert.Equal(DeliveryFailureDiagnosis.FirstOccurrence, candidate.Diagnosis?.Classification);
        Assert.False(candidate.Diagnosis!.ChargesCard);
        Assert.Equal("ReviewInfra", evidence.Outcome);
        Assert.Equal("pass", Assert.Single(evidence.Verdicts).Status);
        Assert.Equal(
            ReviewFailureOwner.Tolerated,
            ReviewFailureAttributionPolicy.Attribute(command, candidate));

        // Both authorities now see the failed candidate run and its diagnosis,
        // and neither may charge the card for it.
        var report = new ReviewReportRequest(
            "review-executor", "review-instance", "lease-attempt-cleared", 1, "report-attempt-cleared",
            evidence.Outcome, null, null, evidence.Workspace, workspace.EnvironmentEvidence(),
            evidence.Commands, evidence.Artifacts, evidence.Verdicts);
        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, subject.Plan);
        Assert.Equal("ReviewInfra", normalized.Outcome);
        Assert.Equal(DeliveryFailureDiagnosis.FirstOccurrence, normalized.FailureClassification);
    }

    /// <summary>
    /// AGT-3650 (AGT-3641 review, 2026-11-10): a clean repeat that passed was
    /// review infrastructure because its output never named the failed test.
    /// The repeat asks Vitest for its verbose reporter, sees the failed test
    /// pass by name, and records test-name proof.
    /// </summary>
    [Fact]
    public async Task Vitest_flake_whose_verbose_repeat_names_the_failed_test_is_not_review_infrastructure()
    {
        var (workspace, _) = await VitestFlakeAsync("attempt-vitest-verbose", 26650,
            "if [ \"$AGENT_STUDIO_VITEST_REPORTER\" = verbose ]; " +
            $"then cat '{RepeatFixture("vitest-verbose-passed.stdout.txt")}'; " +
            $"else cat '{RepeatFixture("vitest-default-passed.stdout.txt")}'; fi");

        var evidence = await workspace.ExecutePlanAsync(default);

        var candidate = CandidateVerification(evidence);
        var repeat = Assert.Single(evidence.Commands, item => item is { Phase: "clean-repeat", WorkspaceRole: "clean-repeat" });
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal([VitestFailure], candidate.InitialFailures);
        Assert.Empty(candidate.NewFailures!);
        Assert.Equal(0, repeat.ExitCode);
        Assert.Equal(ReviewRepeatObservation.TestNames, repeat.RepeatObservation);
        Assert.Null(repeat.RepeatFilter);
        Assert.False(candidate.Diagnosis!.ChargesCard);
        Assert.Equal("concerns", verdict.Status);
        Assert.Equal("Pass", evidence.Outcome);
        Assert.Contains($"failed-tests={VitestFailure}", verdict.Summary, StringComparison.Ordinal);
        var report = Report(evidence, workspace);
        Assert.True(ReviewRepeatFilterPolicy.IsValid(repeat, report.Commands));
        Assert.True(ReviewFlakeEvidencePolicy.HasPassingRepeat(candidate, report));
    }

    /// <summary>
    /// A repeat whose Vitest config ignores the reporter switch prints file
    /// names only. Every failed test's file passed, so the review uses that
    /// file-level evidence and records it as such.
    /// </summary>
    [Fact]
    public async Task Vitest_flake_whose_default_repeat_passes_the_failed_file_records_file_level_proof()
    {
        var (workspace, _) = await VitestFlakeAsync("attempt-vitest-default", 26652,
            $"cat '{RepeatFixture("vitest-default-passed.stdout.txt")}'");

        var evidence = await workspace.ExecutePlanAsync(default);

        var candidate = CandidateVerification(evidence);
        var repeat = Assert.Single(evidence.Commands, item => item is { Phase: "clean-repeat", WorkspaceRole: "clean-repeat" });
        Assert.Equal([VitestFailure], candidate.InitialFailures);
        Assert.Equal(ReviewRepeatObservation.TestFiles, repeat.RepeatObservation);
        Assert.False(candidate.Diagnosis!.ChargesCard);
        Assert.Equal("concerns", Assert.Single(evidence.Verdicts).Status);
        Assert.Equal("Pass", evidence.Outcome);
        Assert.True(ReviewFlakeEvidencePolicy.HasPassingRepeat(candidate, Report(evidence, workspace)));
    }

    /// <summary>
    /// A repeat that exits zero without running the failed test's file
    /// proves nothing about it and stays review infrastructure.
    /// </summary>
    [Fact]
    public async Task Vitest_repeat_that_does_not_run_the_failed_test_remains_review_infrastructure()
    {
        var (workspace, _) = await VitestFlakeAsync("attempt-vitest-unrun", 26654,
            $"cat '{RepeatFixture("vitest-default-other-file.stdout.txt")}'");

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("CleanRepeatUnavailable", exception.Classification);
        Assert.Contains(VitestFailure, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ReviewBaselineModes.ExitStatus)]
    [InlineData(ReviewBaselineModes.TestFailures)]
    public async Task Repeated_unparsed_command_failure_on_green_baseline_opens_a_product_fix_round_with_output(
        string baselineMode)
    {
        var (baselineSha, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf 'error: compile failed in %s\\n' \"$(cat /proc/sys/kernel/random/uuid)\"; " +
            "exit 1; fi; exit 0") with { BaselineMode = baselineMode };
        var (workspace, subject) = Workspace("attempt-unparsed-repeat", subjectSha,
            [command], 26050, resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);
        var normalized = ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan);
        var candidate = CandidateVerification(evidence);
        var repeat = Assert.Single(evidence.Commands, item => item is { Phase: "clean-repeat", WorkspaceRole: "clean-repeat" });
        var verdict = Assert.Single(evidence.Verdicts);

        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Equal("ProductFailure", normalized.Outcome);
        Assert.Equal(DeliveryFailureDiagnosis.Product, candidate.Diagnosis?.Classification);
        Assert.Equal(0, candidate.BaselineExitCode);
        Assert.Equal(1, candidate.ExitCode);
        Assert.Equal(1, repeat.ExitCode);
        if (baselineMode == ReviewBaselineModes.ExitStatus)
            Assert.Empty(candidate.NewFailures!);
        else
            Assert.Equal(["<unparsed failure in verify-2>"], candidate.NewFailures);
        Assert.Equal("block", verdict.Status);
        Assert.Contains("error: compile failed", verdict.Summary);
        Assert.Contains($"baseline={baselineSha} exit=0", verdict.Summary);
        Assert.Contains($"candidate={subjectSha} exit=1", verdict.Summary);
        Assert.Contains("clean-repeat exit=1", verdict.Summary);
        Assert.Contains("verify-2", verdict.Summary);
        var prompt = ReviewFindingRoundPrompt.Build(
            [new ReviewFollowUpFinding(verdict.Aspect, verdict.Status,
                verdict.Summary, verdict.EvidenceChecked, verdict.Missing, verdict.Classification)],
            "review-unparsed", true, "fixed-nonce");
        Assert.Contains("error: compile failed", prompt);
        Assert.Contains("verify-2", prompt);
    }

    [Fact]
    public async Task Timed_out_clean_repeat_is_review_infrastructure_even_after_a_green_baseline()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var marker = Path.Combine(_root, "first-failure-seen");
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            $"if test ! -f '{marker}'; then touch '{marker}'; exit 1; fi; " +
            "sleep 3; fi; exit 0") with { TimeoutSeconds = 1 };
        var (workspace, _) = Workspace("attempt-repeat-timeout", subjectSha,
            [command], 26052, resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("CommandTimeout", exception.Classification);
        Assert.Equal("ReviewInfra", exception.Evidence?.Outcome);
        Assert.Contains(exception.Evidence!.Commands, item =>
            item is { StepId: "verify-2", WorkspaceRole: "candidate" });
    }

    [Fact]
    public async Task First_candidate_timeout_gets_a_clean_repeat_and_does_not_charge_when_it_passes()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var marker = Path.Combine(_root, "candidate-timeout-seen");
        var command = BaselineCommand(
            "if grep -q subject product.txt && test ! -f '" + marker + "'; then " +
            "touch '" + marker + "'; sleep 3; fi; exit 0") with { TimeoutSeconds = 1 };
        var (workspace, _) = Workspace("attempt-first-timeout", subjectSha,
            [command], 26054, resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.NotEqual("ProductFailure", evidence.Outcome);
        Assert.Contains(evidence.Commands, item =>
            item is { StepId: "verify-2", WorkspaceRole: "clean-repeat", ExitCode: 0 });
        Assert.False(CandidateVerification(evidence).Diagnosis?.ChargesCard ?? false);
    }

    [Fact]
    public void Missing_baseline_comparison_is_reported_as_infrastructure_with_command_context()
    {
        var command = BaselineCommand("exit 1");
        var (workspace, _) = Workspace(
            "attempt-null-baseline",
            new string('a', 40),
            [command],
            26039,
            integrationRef: "refs/heads/main");

        var exception = Assert.Throws<ReviewInfrastructureException>(
            () => workspace.RequireBaselineComparison(null, command));

        Assert.Equal("BaselineUnavailable", exception.Classification);
        var facts = ReviewInfrastructureDiagnosis.Parse(exception.Message);
        Assert.Equal(ReviewInfrastructureDiagnosis.UnresolvedBase,
            facts[ReviewInfrastructureDiagnosis.BaseKey]);
        Assert.Equal("refs/heads/main", facts[ReviewInfrastructureDiagnosis.RefKey]);
        Assert.Equal("verify-2", facts[ReviewInfrastructureDiagnosis.StepKey]);
        Assert.Contains("exit 1", facts[ReviewInfrastructureDiagnosis.CommandKey],
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Baseline_failure_names_the_base_the_ref_and_the_command_it_used()
    {
        var (baselineSha, subjectSha) = await SeedSubjectBranchAsync();
        // AGT-2220 shape: the baseline command never completes normally. The
        // classification alone said nothing about which base it ran against.
        var command = new ReviewCommandDto(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "sleep 30"],
            TimeoutSeconds: 1,
            CompareToBaseline: true);
        var (workspace, _) = Workspace(
            "attempt-diagnosis",
            subjectSha,
            [command],
            26040,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("BaselineUnavailable", exception.Classification);
        var facts = ReviewInfrastructureDiagnosis.Parse(exception.Message);
        Assert.Equal(baselineSha, facts[ReviewInfrastructureDiagnosis.BaseKey]);
        Assert.Equal("refs/heads/main", facts[ReviewInfrastructureDiagnosis.RefKey]);
        Assert.Equal("verify-2", facts[ReviewInfrastructureDiagnosis.StepKey]);
        Assert.Contains(
            "sleep 30",
            facts[ReviewInfrastructureDiagnosis.CommandKey],
            StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Proof_keeps_the_integration_tip_from_before_commands_when_branch_advances()
    {
        var (baseline, subject) = await SeedSubjectBranchAsync();
        var (workspace, _) = Workspace("tip-proof", subject,
            [BaselineCommand("exit 0")], 26100,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        var seed = Path.Combine(_root, "seed");

        var evidence = await workspace.ExecutePlanAsync(default, null, async (_, ct) =>
        {
            await GitAsync(seed, "checkout", "main");
            await File.WriteAllTextAsync(Path.Combine(seed, "unrelated.txt"), "advanced", ct);
            await GitAsync(seed, "add", ".");
            await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "commit", "-m", "unrelated integration advance");
            await GitAsync(seed, "push", "origin", "main");
        });

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(baseline, evidence.Workspace.IntegrationTipSha);
        Assert.Equal(baseline, evidence.Workspace.MergeBaseSha);
        Assert.Equal(subject, evidence.Workspace.ActualHead);
        Assert.Equal((await GitAsync(seed, "rev-parse", $"{subject}^{{tree}}")).StdOut.Trim(),
            evidence.Workspace.TreeHash);
        Assert.NotEqual(baseline, (await GitAsync(seed, "rev-parse", "main")).StdOut.Trim());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Resumed_commands_do_not_acquire_a_new_integration_tip_proof()
    {
        var (_, subject) = await SeedSubjectBranchAsync();
        var (workspace, _) = Workspace("resume-tip-proof", subject,
            [BaselineCommand("exit 0")], 26200,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        ReviewExecutionCheckpoint? saved = null;
        await workspace.ExecutePlanAsync(default, null, (value, _) =>
        {
            saved = value;
            return Task.CompletedTask;
        });

        var evidence = await workspace.ExecutePlanAsync(default, saved, null);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Null(evidence.Workspace.IntegrationTipSha);
    }

    [Fact]
    public async Task An_unfetchable_integration_ref_is_reported_with_an_unresolved_base()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var (workspace, _) = Workspace(
            "attempt-missing-ref",
            subjectSha,
            [BaselineCommand("exit 1")],
            26048,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/retired-integration-line");
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("BaselineUnavailable", exception.Classification);
        var facts = ReviewInfrastructureDiagnosis.Parse(exception.Message);
        Assert.Equal(
            ReviewInfrastructureDiagnosis.UnresolvedBase,
            facts[ReviewInfrastructureDiagnosis.BaseKey]);
        Assert.Equal(
            "refs/heads/retired-integration-line",
            facts[ReviewInfrastructureDiagnosis.RefKey]);
    }

    [Fact]
    public async Task Delivery_compile_error_remains_product_failure_after_isolated_repeat_build()
    {
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["Fixture.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
            ["Fixture.cs"] = "public class Fixture { public int Value => 1; }",
        });
        var (_, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/compile-error", "Fixture.cs", "public class Fixture { public int Value => ; }");
        var (workspace, subject) = Workspace("attempt-compile-error", subjectSha,
            IsolatedBuildPlan(), 26200, resultRef: "refs/heads/task/compile-error",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);
        var normalized = ReviewReportDiagnosisPolicy.Normalize(
            Report(evidence, workspace), subject.Plan);

        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Equal("ProductFailure", normalized.Outcome);
        Assert.Contains(evidence.Commands, command => command is
            { StepId: "verify-build", WorkspaceRole: "clean-repeat", ExitCode: > 0 });
        Assert.Contains(evidence.Commands, command => command is
            { StepId: "verify-test", WorkspaceRole: "candidate", ExitCode: > 0 });
        Assert.Contains(evidence.Verdicts, verdict => verdict is
            { Aspect: "build", Status: "block", Classification: DeliveryFailureDiagnosis.Product });
        Assert.Contains(evidence.Artifacts, artifact =>
            artifact.Name == "clean-repeat.verify-build.stderr.log"
            && artifact.ContentBase64 is not null);
    }

    [Fact]
    public async Task Red_integration_branch_build_makes_the_test_baseline_unavailable()
    {
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["Fixture.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
            ["Fixture.cs"] = "public class Fixture { public int Value => ; }",
        });
        var (_, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/branch-build-error", "product.txt", "unrelated delivery");
        var (workspace, _) = Workspace("attempt-branch-build-error", subjectSha,
            IsolatedBuildPlan(), 26208, resultRef: "refs/heads/task/branch-build-error",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));
        var evidence = Assert.IsType<ReviewExecutionEvidence>(exception.Evidence);

        Assert.Equal("BaselineUnavailable", exception.Classification);
        Assert.Equal("ReviewInfra", evidence.Outcome);
        Assert.Contains(evidence.Commands, command => command.StepId == "verify-build"
            && command.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)
            && command.ExitCode is > 0);
        Assert.DoesNotContain(evidence.Verdicts, verdict => verdict.Aspect == "test");
    }

    /// <summary>
    /// AGT-3430 (Quality Studio, 2026-11-02): the candidate build failed after a
    /// dependency-cache hit, its clean repeat passed, and the baseline, also on
    /// a cache hit, failed the same way. A clean baseline repeat that passes
    /// blames the cache, evicts it, and does not charge the card.
    /// </summary>
    [Fact]
    public async Task Green_clean_baseline_after_red_cached_baseline_blames_the_dependency_cache()
    {
        var (baselineSha, subjectSha) = await SeedCachedBaselineFixtureAsync("immutable product");
        var preparation = CachePreparation();
        var build = CachedStateBuild("verify-1", "");
        var seed = Workspace("attempt-cache-seed", subjectSha, [build], 26300,
            resultRef: "refs/heads/task/cache-state", integrationRef: "refs/heads/main",
            preparation: [preparation], preserveGlobs: ["node_modules"]).Workspace;
        await seed.PrepareAsync(null!, default);
        Assert.Equal("Pass", (await seed.ExecutePlanAsync(default)).Outcome);
        await seed.CleanupAsync();
        PoisonDependencyCache(seed);

        var (workspace, subject) = Workspace("attempt-cache-poisoned", subjectSha, [build], 26308,
            resultRef: "refs/heads/task/cache-state", integrationRef: "refs/heads/main",
            preparation: [preparation], preserveGlobs: ["node_modules"]);
        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);
        var normalized = ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan);

        Assert.Equal("ReviewInfra", evidence.Outcome);
        Assert.Equal("ReviewInfra", normalized.Outcome);
        Assert.Equal(ReviewCachedBaselinePolicy.DependencyCacheDefect, normalized.FailureClassification);
        var candidate = CandidateVerification(evidence);
        Assert.Equal(1, candidate.ExitCode);
        Assert.Equal(0, candidate.BaselineExitCode);
        Assert.Equal(ReviewCachedBaselinePolicy.DependencyCacheDefect, candidate.Diagnosis!.Classification);
        Assert.False(candidate.Diagnosis.ChargesCard);
        Assert.Contains(evidence.Commands, command => command is
            { Phase: "verification", ExitCode: 1 }
            && command.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)
            && command.WorkspaceRole != ReviewCachedBaselinePolicy.WorkspaceRole);
        var cleanBaseline = Assert.Single(evidence.Commands, command => command is
            { Phase: ReviewCachedBaselinePolicy.Phase, WorkspaceRole: ReviewCachedBaselinePolicy.WorkspaceRole,
                StepId: "verify-1" });
        Assert.Equal(0, cleanBaseline.ExitCode);
        Assert.Equal(baselineSha, cleanBaseline.HeadBefore);
        Assert.Contains(evidence.Commands, command => command is
            { Phase: "preparation", WorkspaceRole: ReviewCachedBaselinePolicy.WorkspaceRole, DependencyCacheHit: false });
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("pass", verdict.Status);
        Assert.Equal(ReviewCachedBaselinePolicy.DependencyCacheDefect, verdict.Classification);
        Assert.Contains("dependency cache served a red baseline for verify-1", verdict.Summary, StringComparison.Ordinal);

        // The disproved cache entries are gone; the next attempt starts clean.
        Assert.False(Directory.Exists(DependencyCacheContent(workspace, "baseline")));
        Assert.False(Directory.Exists(DependencyCacheContent(workspace, "candidate")));
        Assert.Empty(Directory.EnumerateFiles(workspace.BaselineCacheRoot, "*.json", SearchOption.AllDirectories));

        // The failed runs keep a bounded tail of their output in the report.
        Assert.Contains("FATAL: cached dependency state", candidate.OutputTail!.Stdout, StringComparison.Ordinal);
        Assert.False(candidate.OutputTail.StdoutTruncated);
        Assert.Null(cleanBaseline.OutputTail);
        Assert.Null(Assert.Single(evidence.Commands, command => command is
            { Phase: "clean-repeat", WorkspaceRole: "clean-repeat" }).OutputTail);
    }

    /// <summary>
    /// AGT-3430: when the clean baseline repeat is red as well, the integration
    /// branch really is red. The attribution stays as before, the cache is kept,
    /// and a second such command in the same attempt gets no further repeat.
    /// </summary>
    /// <para>
    /// AGT-4654: with both steps marked independent they run side by side, and
    /// the result is the serial one: the failed later step handles its failure
    /// only after the earlier step finished, so the clean repeat stays with
    /// <c>verify-1</c>.
    /// </para>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Red_clean_baseline_after_red_cached_baseline_keeps_integration_branch_attribution(bool independent)
    {
        var (_, subjectSha) = await SeedCachedBaselineFixtureAsync("broken");
        var preparation = CachePreparation();
        IReadOnlyList<ReviewCommandDto> plan =
        [
            CachedStateBuild("verify-1", " || grep -q broken state.txt") with { DependsOn = independent ? [] : null },
            CachedStateBuild("verify-3", " || grep -q broken ./state.txt") with { DependsOn = independent ? [] : null },
        ];
        var seed = Workspace("attempt-cache-red-seed", subjectSha, plan, 26316,
            resultRef: "refs/heads/task/cache-state", integrationRef: "refs/heads/main",
            preparation: [preparation], preserveGlobs: ["node_modules"]).Workspace;
        await seed.PrepareAsync(null!, default);
        Assert.Equal("Pass", (await seed.ExecutePlanAsync(default)).Outcome);
        await seed.CleanupAsync();
        PoisonDependencyCache(seed);

        var (workspace, subject) = Workspace("attempt-cache-red", subjectSha, plan, 26324,
            resultRef: "refs/heads/task/cache-state", integrationRef: "refs/heads/main",
            preparation: [preparation], preserveGlobs: ["node_modules"]);
        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);
        var normalized = ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan);

        Assert.Equal("IntegrationBranchDefect", evidence.Outcome);
        Assert.Equal("IntegrationBranchDefect", normalized.Outcome);
        var cleanBaseline = Assert.Single(evidence.Commands, command => command is
            { Phase: ReviewCachedBaselinePolicy.Phase, WorkspaceRole: ReviewCachedBaselinePolicy.WorkspaceRole });
        Assert.Equal("verify-1", cleanBaseline.StepId);
        Assert.Equal(1, cleanBaseline.ExitCode);
        Assert.NotNull(cleanBaseline.OutputTail);
        Assert.All(evidence.Commands.Where(command => command is { Phase: "verification", WorkspaceRole: "candidate" }),
            command => Assert.Equal(IntegrationBranchDefectClassification, command.Diagnosis!.Classification));
        Assert.True(Directory.Exists(DependencyCacheContent(workspace, "baseline")));
    }
}
