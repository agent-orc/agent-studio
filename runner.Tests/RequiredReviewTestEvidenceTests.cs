using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class RequiredReviewTestEvidenceTests
{
    private const string Class = "Example.ContractTests";
    private const string Method = Class + ".Required";
    private const string Row = Method + "(enabled: true)";
    private const string Filter = "(Category!=MachineBound)&(FullyQualifiedName~Example.ContractTests.)";
    private static readonly string Head = new('a', 40);
    private static readonly string Tree = new('b', 40);
    private static readonly string Base = new('c', 40);
    private static readonly string BaseTree = new('d', 40);
    private static readonly string Digest = new('e', 64);
    private static readonly PostMergeEnvelopeFingerprint Envelope = new(Digest, Digest, "none", null, 2, null, "", null, null);
    private static readonly ReviewCommandDto Planned = new("verify-2", "build-tests", "sh",
        ["-lc", $"dotnet test backend.Tests/Test.csproj --no-build --filter \"{Filter}\""],
        CompareToBaseline: true, RequiredTests: new(Filter, [Class]));
    private static readonly ReviewCommandDto Broad = Planned with { StepId = "verify-3", RequiredTests = null };
    private static readonly ReviewPlanDto Plan = new([Planned, Broad], [Planned.Aspect]);

    [Theory]
    [InlineData("missing-command")]
    [InlineData("missing-receipt")]
    [InlineData("empty-class")]
    [InlineData("aborted")]
    [InlineData("different-filter")]
    [InlineData("different-tree")]
    public void Another_build_test_verdict_cannot_complete_required_evidence(string fault)
    {
        var evidence = Measurement("candidate", Head, Tree, 0);
        var receipt = evidence.TestRun!;
        evidence = evidence with { TestRun = fault switch
        {
            "missing-receipt" => null,
            "empty-class" => receipt with { Cases = [new("Example.OtherTests", "Example.OtherTests.Passes", "Passed")] },
            "aborted" => receipt with { IncompleteReason = "The test host did not complete." },
            "different-filter" => receipt with { Filter = "Category=Guard" },
            "different-tree" => receipt with { Tree = BaseTree },
            _ => receipt,
        } };

        var request = Report(fault == "missing-command" ? [] : [evidence], Pass(Planned));
        var settled = ReviewMeasurementPolicy.NormalizeReport(request, Plan);

        Assert.Equal("ReviewInfra", settled.Outcome);
        Assert.Equal(ReviewRequiredTestPolicy.Incomplete, settled.FailureClassification);
        Assert.Contains(settled.Verdicts, verdict => verdict.EvidenceChecked == "command:verify-2"
            && verdict.Classification == ReviewRequiredTestPolicy.Incomplete);
        Assert.Equal(settled.Summary, ReviewMeasurementPolicy.NormalizeReport(settled, Plan).Summary);
    }

    [Fact]
    public void Required_theory_row_uses_exact_method_control_and_keeps_spent_budget_blocking()
    {
        var narrowed = ReviewTargetedRerunPolicy.Select(Planned, [Row], exactTest: true);
        var exactFilter = $"FullyQualifiedName={Method}";
        var actualFilter = $"({Filter})&({exactFilter})";
        Assert.Equal(actualFilter, ReviewRequiredTestPolicy.Filter(narrowed.Arguments));
        var baseline = Measurement("baseline-control", Base, BaseTree, 0);
        var repeat = Measurement("clean-repeat", Head, Tree, 1) with { Phase = "clean-repeat" };
        var exact = Measurement("assertion-candidate", Head, Tree, 1, actualFilter) with { RepeatFilter = exactFilter };
        var control = Measurement("baseline-assertion-control", Base, BaseTree, 0, actualFilter) with
        {
            RepeatFilter = exactFilter, RepeatObservedTests = [Row],
        };
        const string attemptRoot = "/review/attempt";
        const string reportPath = attemptRoot + "/vstest-first/review.trx";
        static string AssertionOutput(string checkout) => $"""
              Failed {Row} [12 ms]
              Error Message:
               Assert.False() Failure
              Stack Trace:
                 at {Method}(Boolean enabled) in {checkout}/ContractTests.cs:line 6
            """;
        var firstResult = new ProcessResult(1,
            AssertionOutput(attemptRoot + "/repository") + $"\nResults File: {reportPath}\n\nFailed!  - Failed: 1\n", "")
            { ReviewTestReportPath = reportPath };
        var repeatResult = new ProcessResult(1,
            AssertionOutput(attemptRoot + "/baseline-clean-1234-5678") + $"\n  Passed {Method}(enabled: false) [4 ms]\n", "");
        var fingerprint = ReviewTestFailureAttribution.AssertionFingerprint(attemptRoot, Planned.StepId, Row, firstResult);
        var repeatFingerprint = ReviewTestFailureAttribution.AssertionFingerprint(attemptRoot, Planned.StepId, Row, repeatResult);
        Assert.NotNull(fingerprint);
        Assert.Equal(fingerprint, repeatFingerprint);
        var proof = new ReviewAssertionEvidenceDto(Row, exactFilter, fingerprint, repeatFingerprint, exact, control, null);
        var diagnosis = ReviewTestFailureAttribution.DiagnoseAssertions([proof]);
        var candidate = Measurement("candidate", Head, Tree, 1) with
        {
            BaselineSha = Base, BaselineExitCode = 0, NewFailures = [Row], Diagnosis = diagnosis,
            RetryPerformed = true, AssertionEvidence = [proof],
        };
        var block = new ReviewVerdictDto(Planned.Aspect, "block", diagnosis.Classification, Row,
            "command:verify-2", Diagnosis: diagnosis);
        var report = Report([candidate, baseline, repeat], block) with { Outcome = "ProductFailure" };

        var settled = ReviewMeasurementPolicy.NormalizeReport(report, Plan);
        Assert.Equal("ProductFailure", settled.Outcome);
        var budget = ReviewBudgetPolicy.Decide(new(settled.Outcome,
            [new(Planned.Aspect, "block", Row, "command:verify-2", Classification: diagnosis.Classification)], 0, 0, new(3, 3),
            ReviewRoundBudgetLedger.Empty, "attempt", 1, 1, 3, 3));
        Assert.False(budget.ShouldDegrade);
        Assert.Equal(CardRoundBudgetAction.Escalate, budget.CardAction);

        var wrongRow = control.TestRun!.Cases.Single() with { Name = Method + "(enabled: false)" };
        candidate = candidate with { AssertionEvidence = [proof with
        {
            Control = control with { TestRun = control.TestRun with { Cases = [wrongRow] } },
        }] };
        settled = ReviewMeasurementPolicy.NormalizeReport(report with { Commands = [candidate, baseline, repeat] }, Plan);
        Assert.Equal("ReviewInfra", settled.Outcome);
        Assert.Contains(settled.Verdicts, verdict => verdict.Classification == ReviewRequiredTestPolicy.Incomplete);
    }

    [Fact]
    public void Completed_shared_red_is_recorded_as_integration_branch_debt()
    {
        var diagnosis = new DeliveryFailureDiagnosisResult("IntegrationBranchDefect", 1, [Row]);
        var baseline = Measurement("baseline-control", Base, BaseTree, 1);
        var repeat = Measurement("clean-repeat", Head, Tree, 1) with { Phase = "clean-repeat" };
        var candidate = Measurement("candidate", Head, Tree, 1) with
        {
            BaselineSha = Base, BaselineExitCode = 1, PreExistingFailures = [Row], Diagnosis = diagnosis,
        };
        var verdict = new ReviewVerdictDto(Planned.Aspect, "concerns", diagnosis.Classification, Row,
            "command:verify-2", Diagnosis: diagnosis);

        var settled = ReviewMeasurementPolicy.NormalizeReport(Report([candidate, baseline, repeat], verdict), Plan);

        Assert.Equal("IntegrationBranchDefect", settled.Outcome);
        Assert.Equal(ReviewMeasurementDisposition.NonBlocking, ReviewMeasurementPolicy.Disposition(verdict));
    }

    [Fact]
    public void Vstest_receipt_records_individual_theory_rows_and_rejects_unrelated_run_errors()
    {
        var path = Path.GetTempFileName();
        try
        {
            const string failureMessage = "[xUnit.net 00:00:00.86]     " + Row + " [FAIL]";
            var report = $$"""
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <TestDefinitions><UnitTest id="test"><TestMethod className="{{Class}}" /></UnitTest></TestDefinitions>
                  <Results>
                    <UnitTestResult testId="test" testName="{{Row}}" outcome="Failed" />
                    <UnitTestResult testId="test" testName="{{Method}}(enabled: false)" outcome="Passed" />
                  </Results>
                  <ResultSummary outcome="Failed">
                    <Counters total="2" executed="2" passed="1" failed="1" error="0" timeout="0" aborted="0" />
                    <RunInfos><RunInfo outcome="Error"><Text>{{failureMessage}}</Text></RunInfo></RunInfos>
                  </ResultSummary>
                </TestRun>
                """;
            File.WriteAllText(path, report);
            var process = new ProcessResult(1, "", "");
            var receipt = ReviewDotNetTestRun.Read(path, Filter, Head, Tree, process, null);
            Assert.Null(ReviewRequiredTestPolicy.Missing(Planned.RequiredTests!, receipt, 1, null));
            Assert.Equal([Row], RemoteReviewWorkspace.ParsedTestFailures(process with { ReviewTestRun = receipt }));
            Assert.Equal(2, receipt.Cases.Count);
            receipt = ReviewDotNetTestRun.Read(path, Filter, Head, Tree, process with { StdErr = "Test Run Aborted." }, null);
            Assert.NotNull(receipt.IncompleteReason);
            Assert.False(ReviewRequiredTestPolicy.Completed(receipt, 1, null));

            File.WriteAllText(path, report.Replace(failureMessage, "The test adapter failed.", StringComparison.Ordinal));
            receipt = ReviewDotNetTestRun.Read(path, Filter, Head, Tree, process, null);
            Assert.NotNull(ReviewRequiredTestPolicy.Missing(Planned.RequiredTests!, receipt, 1, null));

            File.WriteAllText(path, report.Replace(failureMessage,
                "[xUnit.net 00:00:00.86]     " + Method + "(enabled: false) [FAIL]", StringComparison.Ordinal));
            receipt = ReviewDotNetTestRun.Read(path, Filter, Head, Tree, process, null);
            Assert.NotNull(ReviewRequiredTestPolicy.Missing(Planned.RequiredTests!, receipt, 1, null));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static ReviewCommandEvidenceDto Measurement(string role, string head, string tree, int exit, string filter = Filter)
        => new(Planned.StepId, Planned.Aspect, Planned.FileName, Planned.Arguments,
            Head, head, tree, DateTime.UnixEpoch, DateTime.UnixEpoch, exit, null, Digest, Digest,
            BaselineSha: role.StartsWith("baseline-", StringComparison.Ordinal) ? Base : null,
            NewFailures: [], PreExistingFailures: [], WorkspaceRole: role, ExecutorId: "executor", HostId: "host",
            AttemptId: "attempt", InitialFailures: exit == 0 ? [] : [Row])
        {
            Envelope = Envelope,
            TestRun = new(filter, head, tree, Digest, [new(Class, Row, exit == 0 ? "Passed" : "Failed")], null),
        };

    private static ReviewVerdictDto Pass(ReviewCommandDto command)
        => ReviewCommandVerdictPolicy.FromExitCode(command.Aspect, command.StepId, 0);

    private static ReviewReportRequest Report(IReadOnlyList<ReviewCommandEvidenceDto> commands, ReviewVerdictDto verdict)
        => new("executor", "instance", "lease", 1, "key", "Pass", null, null,
            new("repo", Head, Head, Tree, false, false, "workspace", "resource", MergeBaseSha: Base,
                ChangedPaths: ["contracts/Changed.cs"]),
            new("host", "executor", "instance", "Linux", "x64", "10", new Dictionary<string, string>(),
                new Dictionary<string, string>()), commands, [], [verdict, Pass(Broad)]);
}
