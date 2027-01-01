using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class ReviewTestReportPolicyTests
{
    private static readonly ReviewCommandDto Angular = new("verify-9", "build-tests", "npx",
        ["ng", "test", "--watch=false"], CompareToBaseline: true);

    private const string Bundle = "Application bundle generation complete.\n";

    private static string VitestOutput(bool color, string summary = "")
    {
        const string banner = "\u001b[1m\u001b[30m\u001b[46m RUN \u001b[49m\u001b[39m\u001b[22m \u001b[36mv4.1.9 \u001b[39m\n";
        return Bundle + (color ? banner : " RUN  v4.1.9 \n") + summary;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Angular_vitest_summary_proves_a_run(bool color, bool failed)
    {
        var summary = color
            ? "\u001b[2m Test Files \u001b[22m \u001b[1m\u001b[32m51 passed\u001b[39m\n" +
              "\u001b[2m      Tests \u001b[22m \u001b[1m\u001b[32m636 passed\u001b[39m\n"
            : " Test Files  51 passed\n      Tests  636 passed\n";
        var report = VitestOutput(color, summary);
        var failure = color
            ? "\u001b[31m FAIL \u001b[39m src/a.spec.ts > suite > adds\u001b[0m\n Test Files  1 failed\n      Tests  1 failed\n"
            : " FAIL  src/a.spec.ts > suite > adds\n Test Files  1 failed\n      Tests  1 failed\n";
        var error = failed ? failure : string.Empty;
        var result = new ProcessResult(failed ? 1 : 0, report, error);

        Assert.False(ReviewTestReportPolicy.Missing(Angular, result));
        Assert.False(ReviewTestReportPolicy.NeedsSetupCheck(Angular, result));
        if (failed)
        {
            Assert.Equal(["src/a.spec.ts > suite > adds"], RemoteReviewWorkspace.ParsedTestFailures(result));
            // The clean repeat must prove the selection ran without the original failure names.
            Assert.True(ReviewBaselineTestResultPolicy.HasResult([], report, ""));
        }
        Assert.Equal(report, result.StdOut);
        Assert.Equal(error, result.StdErr);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Angular_without_completed_tests_is_missing_even_on_exit_zero(bool color)
    {
        var bundle = new ProcessResult(0, Bundle, "");
        Assert.True(ReviewTestReportPolicy.Missing(Angular, bundle));
        Assert.Equal("Angular bundle completed but Vitest did not report a run", ReviewTestReportPolicy.MissingPhase(bundle));
        var started = new ProcessResult(0, VitestOutput(color), "");
        Assert.True(ReviewTestReportPolicy.Missing(Angular, started));
        Assert.Equal("Vitest started but did not report a completed test", ReviewTestReportPolicy.MissingPhase(started));
    }

    [Theory]
    [InlineData(" Test Files \u001b[22m \u001b[32m51 passed\u001b[39m")]
    [InlineData("      Tests \u001b[22m \u001b[32m636 passed\u001b[39m")]
    [InlineData("Total tests: \u001b[32m4\u001b[0m")]
    [InlineData("Passed: \u001b[32m3\u001b[0m")]
    [InlineData("# tests \u001b[32m2\u001b[0m")]
    [InlineData(" Tests \u001b]8;;file:///suite\u001b\\7 passed\u001b]8;;\u001b\\")]
    public void Summary_in_stderr_proves_a_run(string summary)
        => Assert.False(ReviewTestReportPolicy.Missing(Angular, new ProcessResult(0, Bundle, summary)));

    [Fact]
    public void Color_does_not_hide_zero_tests()
        => Assert.True(ReviewTestReportPolicy.Missing(Angular, new ProcessResult(0, " Tests \u001b[2m0\u001b[0m", "")));

    [Fact]
    public void Missing_report_path_excludes_color_codes()
    {
        var result = new ProcessResult(1, "", "Vitest completed without test results in \u001b[31m/tmp/report.json\u001b[0m: empty");
        Assert.True(ReviewTestReportPolicy.HasExplicitMissingReport(result));
        Assert.Equal("/tmp/report.json", ReviewTestReportPolicy.MissingReportPath(result, "stdout.log"));
    }

    [Fact]
    public void Color_preserves_an_empty_selection_and_an_abort_still_invalidates_it()
    {
        const string filter = "Category=Guard";
        var command = new ReviewCommandDto("verify", "build-tests", "dotnet",
            ["test", "--filter", filter], CompareToBaseline: true);
        var result = new ProcessResult(0, $"No test matches the given filter `\u001b[33m{filter}\u001b[0m`", "");
        Assert.Equal(filter, ReviewTestReportPolicy.EmptySelectionFilter(command, result));
        Assert.True(ReviewTestReportPolicy.Missing(command, result with { StdErr = "Test Run \u001b[31mAborted\u001b[0m." }));
    }

    [Theory]
    [InlineData("FullyQualifiedName~.Architecture.|Category=Guard")]
    [InlineData("(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)")]
    public void Explicit_empty_guard_selection_is_valid_even_when_delivery_adds_tests(string filter)
    {
        var command = new ReviewCommandDto("verify-8", "build-tests", "sh",
            ["-lc", $"dotnet test engine.Tests.csproj -f net10.0 --no-build --filter \"{filter}\""], CompareToBaseline: true);
        var result = new ProcessResult(0,
            $"No test matches the given testcase filter `{filter}` in engine.Tests.dll", string.Empty);
        Assert.False(ReviewTestReportPolicy.Missing(command, result, setupChanged: true));
        Assert.False(ReviewTestReportPolicy.NeedsSetupCheck(command, result));
        Assert.True(ReviewTestReportPolicy.Missing(command, result with { ExitCode = 1 }));
        Assert.True(ReviewTestReportPolicy.Missing(command, result with { StdOut = string.Empty }));
    }

    [Theory]
    [InlineData("Category!=MachineBound")]
    [InlineData("FullyQualifiedName~MachineBlockerPolicyTests")]
    [InlineData("FullyQualifiedName~.Architecture.|Category=Guard|Category=Acceptance")]
    public void Explicit_empty_ordinary_or_broadened_selection_records_the_exact_filter(string filter)
    {
        var command = new ReviewCommandDto("verify-9", "build-tests", "dotnet",
            ["test", "engine.Tests.csproj", "-f", "net10.0", "--no-build", "--filter", filter], CompareToBaseline: true);
        var output = $"No test matches the given testcase filter `{filter}` in engine.Tests.dll";
        var result = new ProcessResult(0, string.Empty, output);
        Assert.Equal(filter, ReviewTestReportPolicy.EmptySelectionFilter(command, result));
        Assert.False(ReviewTestReportPolicy.Missing(command, result, setupChanged: true));
        Assert.True(ReviewTestReportPolicy.Missing(command, result with { StdErr = output.Replace(filter, "wrong") }));
        Assert.True(ReviewTestReportPolicy.Missing(command, result with { StdOut = "Test Run Aborted." }));
        Assert.Null(ReviewTestReportPolicy.EmptySelectionFilter(command, result with { StdOut = "Total tests: 1" }));
        Assert.Null(ReviewTestReportPolicy.EmptySelectionFilter(command with
        {
            RequiredTests = new(filter, ["Example.RequiredTests"]),
        }, result));
    }

    [Fact]
    public void Vitest_test_files_summary_is_a_parseable_report()
    {
        var command = new ReviewCommandDto("verify-9", "build-tests", "sh", ["-c", "ng test"],
            CompareToBaseline: true);
        Assert.False(ReviewTestReportPolicy.Missing(command,
            new ProcessResult(0, "Test Files  1 passed (1)", string.Empty)));
        Assert.True(ReviewTestReportPolicy.Missing(command,
            new ProcessResult(0, "Application bundle generation complete.", string.Empty)));
        Assert.False(ReviewTestReportPolicy.NeedsSetupCheck(command,
            new ProcessResult(0, "Application bundle generation complete.", string.Empty)));
        Assert.Equal("Angular bundle completed but Vitest did not report a run",
            ReviewTestReportPolicy.MissingPhase(new ProcessResult(
                0, "Application bundle generation complete.", string.Empty)));
        Assert.False(ReviewTestReportPolicy.Missing(command,
            new ProcessResult(0, "custom check passed", string.Empty)));
    }

    [Theory]
    [InlineData("dotnet", "test backend.Tests.csproj", "No test is available in backend.Tests.dll")]
    [InlineData("node", "--test", "# tests 0")]
    [InlineData("npx", "jest --passWithNoTests", "No tests found, exiting with code 0")]
    [InlineData("npx", "vitest run", "Test Files  0 passed (0)")]
    [InlineData("sh", "-c printf", "No test is available in backend.Tests.dll")]
    [InlineData("sh", "-c printf", "# tests 0")]
    [InlineData("sh", "-c printf", "No tests found, exiting with code 0")]
    [InlineData("sh", "-c printf", "Test Files  0 passed (0)")]
    public void Zero_tests_from_recognized_runner_is_missing(string fileName, string arguments, string output)
    {
        var command = new ReviewCommandDto("verify-9", "build-tests", fileName,
            arguments.Split(' '), CompareToBaseline: true);
        Assert.True(ReviewTestReportPolicy.Missing(command, new ProcessResult(0, output, string.Empty)));
    }

    [Fact]
    public void Changed_test_setup_requires_a_report_even_for_an_unrecognized_command()
    {
        var command = new ReviewCommandDto("verify-9", "build-tests", "sh",
            ["-c", "./scripts/check.sh"], CompareToBaseline: true);
        var result = new ProcessResult(0, "custom check passed", string.Empty);
        Assert.True(ReviewTestReportPolicy.NeedsSetupCheck(command, result));
        Assert.False(ReviewTestReportPolicy.Missing(command, result));
        Assert.True(ReviewTestReportPolicy.Missing(command, result, setupChanged: true));
    }

    [Fact]
    public void Playwright_summary_is_a_parseable_report_when_the_spec_file_list_changed()
    {
        // AGT-4239: the product-start base suite ends with a Playwright run.
        var command = new ReviewCommandDto("verify-8", "build-tests", "sh",
            ["-lc", "bash scripts/base-product-start.sh"], CompareToBaseline: true);
        var passed = new ProcessResult(0, "Running 1 test using 1 worker\n\n  1 passed (24.1s)\n", string.Empty);
        Assert.False(ReviewTestReportPolicy.Missing(command, passed, setupChanged: true));
        Assert.False(ReviewTestReportPolicy.Missing(command, new ProcessResult(0,
            "\u001b[32m  1 passed\u001b[39m\u001b[2m (24.1s)\u001b[22m\n", string.Empty), setupChanged: true));
        Assert.True(ReviewTestReportPolicy.Missing(command,
            new ProcessResult(0, "  0 passed (0.1s)\n", string.Empty), setupChanged: true));
    }

    [Fact]
    public void Missing_vitest_file_report_path_is_named_in_diagnostic()
    {
        var result = new ProcessResult(2, string.Empty,
            "Vitest completed without a readable report at /tmp/review-vite/report.json: ENOENT");
        Assert.Equal("/tmp/review-vite/report.json",
            ReviewTestReportPolicy.MissingReportPath(result, "/review/artifacts/verify.stdout.log"));
        Assert.True(ReviewTestReportPolicy.HasExplicitMissingReport(result));
        Assert.Equal("/review/artifacts/verify.stdout.log",
            ReviewTestReportPolicy.MissingReportPath(new ProcessResult(0, "bundle complete", ""),
                "/review/artifacts/verify.stdout.log"));
        Assert.False(ReviewTestReportPolicy.HasExplicitMissingReport(
            new ProcessResult(1, "", "ordinary test crash")));
    }

    [Theory]
    [InlineData("M\tfrontend/vitest.config.ts", true)]
    [InlineData("A\tfrontend/src/new.spec.ts", true)]
    [InlineData("M\tfrontend/src/existing.spec.ts", false)]
    [InlineData("M\tfrontend/src/component.ts", false)]
    [InlineData("R100\tfrontend/src/old.spec.ts\tfrontend/src/helper.ts", true)]
    [InlineData("R100\tfrontend/src/helper.ts\tfrontend/src/new.spec.ts", true)]
    [InlineData("R100\tfrontend/vitest.config.ts\tfrontend/old-config.ts", true)]
    [InlineData("R100\tfrontend/src/old.ts\tfrontend/src/new.ts", false)]
    public void Setup_change_requires_configuration_or_spec_list_change(string line, bool expected)
        => Assert.Equal(expected, ReviewTestReportPolicy.SetupChangeReason([line]) is not null);

    [Fact]
    public void Renaming_a_spec_to_a_non_spec_cites_the_removed_spec()
        => Assert.Equal("spec file list changed: frontend/src/old.spec.ts",
            ReviewTestReportPolicy.SetupChangeReason(
                ["R100\tfrontend/src/old.spec.ts\tfrontend/src/helper.ts"]));
}
