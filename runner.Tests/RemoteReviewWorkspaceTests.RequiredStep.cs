using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed partial class RemoteReviewWorkspaceAttributionTests : RemoteReviewWorkspaceTests
{
    /// <summary>
    /// AGT-5044: a required test that the delivery breaks fails its candidate
    /// run and its clean repeat. The repeat and the exact-test controls stay
    /// beside the one candidate result, and settlement charges the card with
    /// the failing test name instead of "needs one candidate result".
    /// </summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Failing_required_step_with_rerun_reports_one_candidate_and_a_product_failure()
    {
        if (OperatingSystem.IsWindows()) return;
        const string testClass = "Example.RequiredTests";
        const string testName = testClass + ".Assertion";
        const string filter = "(Category!=MachineBound)&(FullyQualifiedName~" + testClass + ".)";
        var bin = Path.Combine(_root, "bin");
        Directory.CreateDirectory(bin);
        var path = bin + ":" + Environment.GetEnvironmentVariable("PATH");
        // The command finds dotnet through the declared PATH; a host whose
        // login profile resets PATH cannot run this fixture.
        var login = await ProcessRunner.RunAsync("sh", ["-lc", "printf %s \"$PATH\""], _root,
            environment: new Dictionary<string, string?> { ["PATH"] = path, ["HOME"] = _root }, clearEnvironment: true);
        if (!login.StdOut.StartsWith(bin + ":", StringComparison.Ordinal)) return;
        var tool = Path.Combine(bin, "dotnet");
        await File.WriteAllTextAsync(tool, $$"""
            #!/bin/sh
            [ "$1" = test ] || exit 0
            results=''
            while [ $# -gt 0 ]; do
              [ "$1" = --results-directory ] && results="$2"
              shift
            done
            outcome=Passed passed=1 failed=0
            grep -q subject product.txt && outcome=Failed passed=0 failed=1
            mkdir -p "$results"
            cat > "$results/review.trx" <<TRX
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <TestDefinitions><UnitTest id="one"><TestMethod className="{{testClass}}" /></UnitTest></TestDefinitions>
              <Results><UnitTestResult testId="one" testName="{{testName}}" outcome="$outcome" /></Results>
              <ResultSummary outcome="$outcome"><Counters total="1" passed="$passed" failed="$failed" error="0" aborted="0" /></ResultSummary>
            </TestRun>
            TRX
            if [ "$outcome" = Failed ]; then
              printf '  Failed %s [12 ms]\n  Error Message:\n   Assert.False() Failure\n  Stack Trace:\n     at %s() in %s/RequiredTests.cs:line 6\n\nResults File: %s/review.trx\n\nFailed!  - Failed: 1\n' \
                '{{testName}}' '{{testName}}' "$PWD" "$results"
              exit 1
            fi
            printf '  Passed %s [4 ms]\n\nPassed!  - Failed: 0, Passed: 1\n' '{{testName}}'
            """);
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            [".agent-studio/project.yml"] = $"""
                schemaVersion: 1
                stack: [dotnet]
                commands:
                  prepare: .agent-studio/prepare
                  test: [echo test]
                environment:
                  PATH: '{path}'
                """,
            [".agent-studio/prepare"] = "#!/bin/sh\nexit 0\n",
        });
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = new ReviewCommandDto("verify-required-7be870d99f20f0949bd02007", "build-tests", "sh",
            ["-lc", $"dotnet test Fixture.Tests.csproj --filter \"{filter}\""],
            CompareToBaseline: true, BaselineMode: ReviewBaselineModes.TestFailures,
            RequiredTests: new(filter, [testClass]));
        var (workspace, subject) = Workspace("required-rerun", subjectSha, [command], 26239,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);
        var settled = ReviewMeasurementPolicy.NormalizeReport(Report(evidence, workspace), subject.Plan);

        var candidate = Assert.Single(settled.Commands, item => item.StepId == command.StepId
            && item is { Phase: "verification", WorkspaceRole: "candidate" });
        Assert.Equal(1, candidate.ExitCode);
        Assert.True(candidate.RetryPerformed);
        Assert.Contains(settled.Commands, item => item.StepId == command.StepId
            && item is { Phase: "clean-repeat", WorkspaceRole: "clean-repeat", ExitCode: 1 });
        Assert.Null(ReviewRequiredTestPolicy.Missing(command, settled));
        Assert.Equal(ReviewOutcomeKinds.ProductFailure, settled.Outcome);
        Assert.DoesNotContain(settled.Verdicts, item => item.Classification == ReviewRequiredTestPolicy.Incomplete);
        var verdict = Assert.Single(settled.Verdicts, item => item.EvidenceChecked!
            .Split(';')[0] == "command:" + command.StepId);
        Assert.Equal("block", verdict.Status);
        Assert.Contains(testName, verdict.Summary, StringComparison.Ordinal);
        Assert.Contains(testName, settled.Summary, StringComparison.Ordinal);
    }
}
