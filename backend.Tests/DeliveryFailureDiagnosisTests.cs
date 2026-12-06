using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: command evidence timestamps are inputs to a pure diagnosis policy.

public sealed class DeliveryFailureDiagnosisTests
{
    public static IEnumerable<object[]> RecordedCases()
    {
        // CAC-18: repeated npm preparation exit 127 / missing local Angular CLI.
        yield return ["CAC-18 npm ci exit 127", new DeliveryFailureDiagnosisInput(
            "npm-ci:127", false, "npm-ci:127", false, "npm-ci:127", 2, 400),
            DeliveryFailureDiagnosis.Environment];
        // A green delivery with a reviewer block that cites no changed file.
        yield return ["green delivery blocked as delivery-gate failure", new DeliveryFailureDiagnosisInput(
            "review:uncited-block", true, null, true, null,
            ReviewerBlocked: true, EvidenceAgainstDiff: false),
            DeliveryFailureDiagnosis.Concern];
        // AGT-2858: the path-length guard failed reproducibly on the delivered diff.
        yield return ["path-length guard test", new DeliveryFailureDiagnosisInput(
            "test:long-ref-guard", true, null, false, "test:long-ref-guard"),
            DeliveryFailureDiagnosis.Product];
        // AGT-2858 preparation cache: incomplete immutable entry on the same host.
        yield return ["incomplete dependency cache", new DeliveryFailureDiagnosisInput(
            "cache:incomplete", false, "cache:incomplete", true, null, 1, 2),
            DeliveryFailureDiagnosis.Environment];
    }

    [Theory]
    [MemberData(nameof(RecordedCases))]
    public void Replays_recorded_failure_shapes(
        string caseName, DeliveryFailureDiagnosisInput input, string expected)
    {
        var result = DeliveryFailureDiagnosis.Classify(input);
        Assert.Equal(expected, result.Classification);
        Assert.Equal(expected == DeliveryFailureDiagnosis.Product, result.ChargesCard);
        Assert.NotEmpty(result.Evidence);
        Assert.True(result.Confidence > 0, caseName);
    }

    [Theory]
    [InlineData(true, false, 0, 0, false, "product")]
    [InlineData(false, false, 0, 0, false, "environment")]
    [InlineData(true, true, 0, 0, false, "unclassified-first-occurrence")]
    [InlineData(true, true, 0, 1, false, "intermittent")]
    [InlineData(true, true, 0, 0, true, "intermittent")]
    [InlineData(true, false, 1, 0, false, "environment")]
    public void Classifies_all_evidence_branches(
        bool baselineGreen, bool cleanGreen, int otherCards, int prior,
        bool knownPattern, string expected)
    {
        var result = DeliveryFailureDiagnosis.Classify(new(
            "test:guard", baselineGreen, null, cleanGreen,
            cleanGreen ? null : "test:guard", otherCards, prior, knownPattern));
        Assert.Equal(expected, result.Classification);
        Assert.Equal(expected == DeliveryFailureDiagnosis.Product, result.ChargesCard);
        Assert.InRange(result.Confidence, 0, 1);
        Assert.Equal(4, result.Evidence.Count);
    }

    [Fact]
    public void Same_baseline_fingerprint_is_environment()
        => Assert.Equal(DeliveryFailureDiagnosis.Environment,
            DeliveryFailureDiagnosis.Classify(new(
                "npm-ci:127", false, "npm-ci:127", false, "npm-ci:127")).Classification);

    [Fact]
    public void Missing_proof_never_charges_card()
        => Assert.Equal(DeliveryFailureDiagnosis.FirstOccurrence,
            DeliveryFailureDiagnosis.Classify(new("test:guard", null, null, null, null)).Classification);

    [Fact]
    public void Uncited_review_block_is_a_concern_even_with_red_tests()
    {
        var result = DeliveryFailureDiagnosis.Classify(new(
            "test:guard", true, null, false, "test:guard",
            ReviewerBlocked: true, EvidenceAgainstDiff: false));
        Assert.Equal(DeliveryFailureDiagnosis.Concern, result.Classification);
        Assert.False(result.ChargesCard);
    }

    [Fact]
    public void Different_clean_failure_does_not_prove_product()
        => Assert.Equal(DeliveryFailureDiagnosis.FirstOccurrence,
            DeliveryFailureDiagnosis.Classify(new(
                "test:guard", true, null, false, "test:other")).Classification);

    [Fact]
    public void Reviewer_block_without_changed_file_citation_becomes_concern()
    {
        var block = new ReviewVerdictDto(
            "requirements", "block", "RequirementGap", "Missing behavior.",
            "README.md", "src/guard.cs");
        var concern = ReviewDiffEvidencePolicy.Normalize(block, ["src/guard.cs"]);
        Assert.Equal("concerns", concern.Status);
        Assert.Equal(DeliveryFailureDiagnosis.Concern, concern.Diagnosis?.Classification);
        Assert.Equal("block", ReviewDiffEvidencePolicy.Normalize(
            block with { EvidenceChecked = "src/guard.cs:12" },
            ["src/guard.cs"]).Status);
        Assert.True(ReviewDiffEvidencePolicy.Normalize(
            block with { EvidenceChecked = "src/guard.cs:12" },
            ["src/guard.cs"]).Diagnosis!.ChargesCard);
        Assert.Equal("concerns", ReviewDiffEvidencePolicy.Normalize(
            block with { EvidenceChecked = "src/guard.cs.bak" },
            ["src/guard.cs"]).Status);
    }

    [Fact]
    public void Green_review_report_cannot_charge_as_product_failure()
    {
        var report = ReviewReportDiagnosisPolicy.Normalize(
            EmptyReport("ProductFailure"), new ReviewPlanDto([], []));
        Assert.Equal("Pass", report.Outcome);
        Assert.Null(report.FailureClassification);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mixed_deterministic_failures_charge_when_any_is_confirmed_product(bool productFirst)
    {
        var product = FailedCommand("product", DeliveryFailureDiagnosis.Product, true);
        var environment = FailedCommand("environment", DeliveryFailureDiagnosis.Environment, false);
        var ordered = productFirst ? new[] { product, environment } : [environment, product];
        var report = EmptyReport("ReviewInfra") with
        {
            FailureClassification = DeliveryFailureDiagnosis.Environment,
            Commands = ordered.SelectMany(command => new[]
            {
                command,
                command with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat",
                    ExitCode = command.Diagnosis!.ChargesCard ? 1 : 0 },
            }).ToArray(),
        };

        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));

        Assert.Equal("ProductFailure", normalized.Outcome);
        Assert.Equal(DeliveryFailureDiagnosis.Product, normalized.FailureClassification);
    }

    /// <summary>
    /// AGT-2916 review finding (2026-09-27): the candidate evidence keeps the
    /// failed first run when the clean repeat passes. The report policy must see
    /// that failure, keep it off the card, and name its diagnosis.
    /// </summary>
    [Fact]
    public void Failed_candidate_cleared_by_the_clean_repeat_is_diagnosed_but_never_charged()
    {
        var cleared = FailedCommand("cleared", DeliveryFailureDiagnosis.Intermittent, false);
        var report = EmptyReport("ReviewInfra") with
        {
            Commands =
            [
                cleared,
                cleared with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat", ExitCode = 0,
                    Diagnosis = null },
            ],
        };

        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));

        Assert.Equal("ReviewInfra", normalized.Outcome);
        Assert.Equal(DeliveryFailureDiagnosis.Intermittent, normalized.FailureClassification);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Unattributed_backend_test_failure_remains_a_non_blocking_review_concern(int baselineExit)
    {
        var failed = FailedCommand("verify-4", DeliveryFailureDiagnosis.Environment, false) with
        {
            BaselineSha = "base",
            BaselineExitCode = baselineExit,
            Diagnosis = new DeliveryFailureDiagnosisResult(
                DeliveryFailureDiagnosis.Environment, 0.9,
                [ReviewUnattributedTestFailurePolicy.EvidencePrefix + "failure names vary"]),
        };
        var report = EmptyReport("ReviewInfra") with
        {
            Commands =
            [
                failed,
                failed with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat",
                    Diagnosis = null },
            ],
            Verdicts = [new ReviewVerdictDto("build-tests", "concerns",
                DeliveryFailureDiagnosis.Environment, "failure names vary")],
        };

        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));

        Assert.Equal("Pass", normalized.Outcome);
        Assert.Null(normalized.FailureClassification);
        Assert.Equal("concerns", Assert.Single(normalized.Verdicts).Status);
        Assert.Equal(ReviewFailureOwner.Tolerated,
            ReviewFailureAttributionPolicy.Attribute(null, failed));
    }

    [Fact]
    public void Product_diagnosis_on_a_run_the_clean_repeat_cleared_is_invalid_evidence()
    {
        var product = FailedCommand("product", DeliveryFailureDiagnosis.Product, true);
        var report = EmptyReport("ProductFailure") with
        {
            Commands =
            [
                product,
                product with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat", ExitCode = 0 },
            ],
        };

        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));

        Assert.Equal("ReviewInfra", normalized.Outcome);
        Assert.Equal("DiagnosisEvidenceInvalid", normalized.FailureClassification);
    }

    [Theory]
    [InlineData(ReviewBaselineModes.TestFailures, true, "ProductFailure")]
    [InlineData(ReviewBaselineModes.TestFailures, false, "ReviewInfra")]
    [InlineData(ReviewBaselineModes.ExitStatus, true, "ReviewInfra")]
    public void Red_baseline_can_charge_only_reproduced_new_test_failures(
        string mode, bool hasNewFailure, string expected)
    {
        var failed = FailedCommand("verify-6", DeliveryFailureDiagnosis.Product, true) with
        {
            BaselineExitCode = 1,
            NewFailures = hasNewFailure ? ["Product.Tests.NewFailure"] : [],
            PreExistingFailures = ["Product.Tests.OldFailure"],
        };
        var report = EmptyReport("ProductFailure") with
        {
            Commands = [failed, failed with
            {
                Phase = "clean-repeat", WorkspaceRole = "clean-repeat", Diagnosis = null,
            }],
        };
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("verify-6", "build-tests", "dotnet", [],
                CompareToBaseline: true, BaselineMode: mode)], []);

        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, plan);

        Assert.Equal(expected, normalized.Outcome);
    }

    [Fact]
    public void Mixed_failure_with_missing_diagnosis_cannot_charge()
    {
        var product = FailedCommand("product", DeliveryFailureDiagnosis.Product, true);
        var missing = FailedCommand("missing", DeliveryFailureDiagnosis.Environment, false)
            with { Diagnosis = null };
        var report = EmptyReport("ProductFailure") with
        {
            Commands =
            [
                product,
                product with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat" },
                missing,
                missing with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat" },
            ],
        };

        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));

        Assert.Equal("ReviewInfra", normalized.Outcome);
        Assert.Equal("DiagnosisMissing", normalized.FailureClassification);
    }

    /// <summary>
    /// AGT-3089 (AGT-3033 shape): a worker that predates the diagnosis contract
    /// reports ProductFailure with an undiagnosed failed command and no clean
    /// repeat. It would give the same report on every retry.
    /// </summary>
    [Fact]
    public void Pre_diagnosis_worker_report_is_diagnosis_contract_unsupported()
    {
        var report = EmptyReport("ProductFailure") with
        {
            Commands = [FailedCommand("verify-3", DeliveryFailureDiagnosis.Product, true) with { Diagnosis = null }],
        };

        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));

        Assert.True(ReviewReportDiagnosisPolicy.IsDiagnosisContractUnsupported(report));
        Assert.Equal("ReviewInfra", normalized.Outcome);
        Assert.Equal(ReviewReportDiagnosisPolicy.DiagnosisContractUnsupported, normalized.FailureClassification);
    }

    /// <summary>
    /// A current worker that ends with its own infrastructure classification
    /// (CommandStalled, NoCpuProgress, ToolUnavailable, TmpMountTornDown) also
    /// leaves the failed candidate undiagnosed; that keeps today's result.
    /// </summary>
    [Theory]
    [InlineData("CommandStalled")]
    [InlineData("NoCpuProgress")]
    [InlineData("ToolUnavailable")]
    [InlineData("TmpMountTornDown")]
    public void Worker_infrastructure_exit_without_diagnosis_stays_diagnosis_missing(string classification)
    {
        var report = EmptyReport("ReviewInfra") with
        {
            FailureClassification = classification,
            Commands = [FailedCommand("verify-3", DeliveryFailureDiagnosis.Product, true) with { Diagnosis = null }],
        };

        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));

        Assert.False(ReviewReportDiagnosisPolicy.IsDiagnosisContractUnsupported(report));
        Assert.Equal("ReviewInfra", normalized.Outcome);
        Assert.Equal("DiagnosisMissing", normalized.FailureClassification);
    }

    [Fact]
    public void Undiagnosed_failure_with_clean_repeat_evidence_stays_diagnosis_missing()
    {
        var missing = FailedCommand("verify-3", DeliveryFailureDiagnosis.Product, true) with { Diagnosis = null };
        var report = EmptyReport("ProductFailure") with
        {
            Commands = [missing, missing with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat" }],
        };

        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));

        Assert.False(ReviewReportDiagnosisPolicy.IsDiagnosisContractUnsupported(report));
        Assert.Equal("DiagnosisMissing", normalized.FailureClassification);
    }

    [Theory]
    [InlineData(ReviewReportDiagnosisPolicy.DiagnosisContractUnsupported, false)]
    [InlineData("DiagnosisMissing", true)]
    [InlineData("CommandStalled", true)]
    [InlineData("NoCpuProgress", true)]
    [InlineData("ToolUnavailable", true)]
    [InlineData("TmpMountTornDown", true)]
    [InlineData("BaselineUnavailable", true)]
    [InlineData(null, true)]
    public void Only_diagnosis_contract_unsupported_skips_the_infrastructure_retry(
        string? classification, bool retries)
        => Assert.Equal(retries, ReviewReportDiagnosisPolicy.RetriesOnUnchangedSubject(classification));

    [Theory]
    [InlineData("20260928T1211Z-v0.9.4-6759fe303", "20260928T1211Z-v0.9.4-6759fe303")]
    [InlineData("0.9.4+sha.unknown", "0.9.4+sha.unknown")]
    [InlineData(null, "unknown")]
    [InlineData(" ", "unknown")]
    public void Diagnosis_contract_reason_names_the_executor_and_the_worker_release(
        string? release, string expected)
        => Assert.Equal(
            $"Review worker {expected} on agent-runner-01-review predates the diagnosis contract; upgrade the review host.",
            ReviewReportDiagnosisPolicy.DiagnosisContractUnsupportedReason("agent-runner-01-review", release));

    [Fact]
    public void Semantic_block_without_diff_evidence_cannot_charge_as_product_failure()
    {
        var report = EmptyReport("ProductFailure") with
        {
            Verdicts = [new ReviewVerdictDto(
                "requirements", "block", "RequirementGap", "Missing guard.",
                "README.md", "src/guard.cs")],
            Workspace = EmptyReport("ProductFailure").Workspace with
            {
                ChangedPaths = ["src/guard.cs"],
            },
        };
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("review-1", "requirements", "codex", [],
                ExecutionKind: ReviewCommandKinds.AgentAspect)],
            ["requirements"]);
        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, plan);
        Assert.Equal("Pass", normalized.Outcome);
        Assert.Equal("concerns", Assert.Single(normalized.Verdicts).Status);
    }

    [Theory]
    [InlineData("missing-repeat")]
    [InlineData("red-repeat")]
    [InlineData("different-tree")]
    [InlineData("different-head")]
    [InlineData("different-command")]
    [InlineData("different-item-filter")]
    [InlineData("cancelled-repeat")]
    public void Grade_rejects_unsupported_flake_and_preserves_failing_item(string gap)
    {
        var failed = FailedCommand("tests", DeliveryFailureDiagnosis.Intermittent, false) with
        {
            RetryPerformed = true,
            FlakyQuarantinedFailures = ["Product.Tests.Guard"],
        };
        var repeat = failed with
        {
            Phase = "clean-repeat", WorkspaceRole = "clean-repeat", ExitCode = 0,
            Diagnosis = null, FlakyQuarantinedFailures = [],
        };
        repeat = gap switch
        {
            "red-repeat" => repeat with { ExitCode = 1 },
            "different-tree" => repeat with { TreeBefore = "different" },
            "different-head" => repeat with { HeadBefore = "different" },
            "different-command" => repeat with { FileName = "echo" },
            "different-item-filter" => repeat with { Arguments = ["--filter", "other-test"] },
            "cancelled-repeat" => repeat with { Signal = "cancelled" },
            _ => repeat,
        };
        var report = EmptyReport("Pass") with
        {
            Commands = gap == "missing-repeat" ? [failed] : [failed, repeat],
            Verdicts = [new ReviewVerdictDto("build-tests", "pass", ReviewFlakyQuarantine.Classification,
                "Product.Tests.Guard is flaky.")],
        };

        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));

        Assert.Equal("ReviewInfra", normalized.Outcome);
        Assert.Equal(DeliveryFailureDiagnosis.FirstOccurrence, normalized.FailureClassification);
        Assert.Equal(["Product.Tests.Guard"], normalized.Commands[0].NewFailures);
        Assert.Empty(normalized.Commands[0].FlakyQuarantinedFailures!);
        Assert.Equal(DeliveryFailureDiagnosis.FirstOccurrence, Assert.Single(normalized.Verdicts).Classification);
        Assert.Contains(ReviewFlakeEvidencePolicy.MissingProof, normalized.Summary);
        Assert.Equal(normalized, ReviewReportDiagnosisPolicy.Normalize(normalized, new ReviewPlanDto([], [])));
    }

    [Fact]
    public void Grade_keeps_flake_only_with_green_repeat_of_same_command_and_tree()
    {
        var failed = FailedCommand("tests", DeliveryFailureDiagnosis.Intermittent, false) with
        {
            RetryPerformed = true,
            FlakyQuarantinedFailures = ["Product.Tests.Guard"],
        };
        var report = EmptyReport("ReviewInfra") with
        {
            Commands = [failed, failed with
            {
                Phase = "clean-repeat", WorkspaceRole = "clean-repeat", ExitCode = 0,
                Diagnosis = null, FlakyQuarantinedFailures = [],
            }],
            Verdicts = [new ReviewVerdictDto("build-tests", "pass", ReviewFlakyQuarantine.Classification,
                "Product.Tests.Guard passed its repeat.")],
        };
        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));
        Assert.Equal(DeliveryFailureDiagnosis.Intermittent, normalized.FailureClassification);
        Assert.Equal(["Product.Tests.Guard"], normalized.Commands[0].FlakyQuarantinedFailures);
        Assert.Equal(ReviewFlakyQuarantine.Classification, Assert.Single(normalized.Verdicts).Classification);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Grade_admits_class_subset_repeat_only_when_failed_test_was_observed(bool observed)
    {
        var failed = FailedCommand("tests", DeliveryFailureDiagnosis.Intermittent, false) with
        {
            RetryPerformed = true,
            InitialFailures = ["Product.Tests.Guard"],
            NewFailures = [],
            PreExistingFailures = [],
            FlakyQuarantinedFailures = [],
        };
        var repeat = failed with
        {
            Phase = "clean-repeat", WorkspaceRole = "clean-repeat", ExitCode = 0,
            Diagnosis = null, FlakyQuarantinedFailures = [],
            RepeatFilter = "FullyQualifiedName~Product.Tests.",
            RepeatObservedTests = observed ? ["Product.Tests.Guard"] : [],
        };
        var report = EmptyReport("ReviewInfra") with
        {
            Commands = [failed, repeat],
            Verdicts = [new ReviewVerdictDto("build-tests", "pass", ReviewFlakyQuarantine.Classification,
                "Product.Tests.Guard passed its repeat.")],
        };

        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));
        Assert.Equal(observed ? DeliveryFailureDiagnosis.Intermittent : DeliveryFailureDiagnosis.FirstOccurrence,
            normalized.FailureClassification);
    }

    /// <summary>
    /// AGT-3650: a passing clean repeat records how it showed the failed tests
    /// ran. Only a known level on a passing repeat is admitted.
    /// </summary>
    [Theory]
    [InlineData(ReviewRepeatObservation.TestNames, 0, true)]
    [InlineData(ReviewRepeatObservation.TestFiles, 0, true)]
    [InlineData("guessed", 0, false)]
    [InlineData(ReviewRepeatObservation.TestFiles, 1, false)]
    public void Repeat_observation_is_admitted_only_as_a_known_level_on_a_passing_repeat(
        string observation, int exitCode, bool valid)
    {
        var failed = FailedCommand("tests", DeliveryFailureDiagnosis.Intermittent, false) with
        {
            RetryPerformed = true,
            InitialFailures = ["src/lease.spec.ts > lease > renews"],
        };
        var repeat = failed with
        {
            Phase = "clean-repeat", WorkspaceRole = "clean-repeat", ExitCode = exitCode,
            Diagnosis = null, RepeatObservation = observation,
        };

        Assert.Equal(valid, ReviewRepeatFilterPolicy.IsValid(repeat, [failed, repeat]));
        Assert.False(ReviewRepeatFilterPolicy.IsValid(failed with { RepeatObservation = observation }, [failed]));
    }

    [Fact]
    public void Semantic_flake_claim_without_measured_repeat_cannot_pass_the_grade()
    {
        var report = EmptyReport("Pass") with
        {
            Verdicts = [new ReviewVerdictDto("requirements", "pass", "RemoteAspectVerdict",
                "The failing pin test is a known flake.")],
        };
        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));
        Assert.Equal("ReviewInfra", normalized.Outcome);
        Assert.Equal(DeliveryFailureDiagnosis.FirstOccurrence, normalized.FailureClassification);
        Assert.Contains("Undecidable", Assert.Single(normalized.Verdicts).Summary);
    }

    [Theory]
    [InlineData("The flake policy is covered by regression tests.")]
    [InlineData("0 flaky quarantined failures; baseline comparison completed.")]
    [InlineData("A failed retry is not a flake.")]
    public void Discussing_flake_policy_is_not_a_failure_attribution(string summary)
    {
        var report = EmptyReport("Pass") with
        {
            Verdicts = [new ReviewVerdictDto("requirements", "pass", "RemoteAspectVerdict", summary)],
        };
        Assert.Equal("Pass", ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], [])).Outcome);
    }

    /// <summary>
    /// AGT-3430: a cache that served a red baseline is review infrastructure,
    /// not an integration-branch defect, once both clean runs passed.
    /// </summary>
    [Theory]
    [InlineData(ReviewCachedBaselinePolicy.DependencyCacheDefect)]
    [InlineData(ReviewCachedBaselinePolicy.BaselineResultCacheDefect)]
    public void Cache_defect_with_green_clean_repeat_and_green_clean_baseline_is_review_infrastructure(
        string classification)
    {
        var report = CacheDefectReport(classification, cleanBaselineExit: 0);

        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));

        Assert.Equal("ReviewInfra", normalized.Outcome);
        Assert.Equal(classification, normalized.FailureClassification);
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(null, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 0, 1)]
    public void Cache_defect_without_both_clean_proofs_is_invalid_evidence(
        int? cleanBaselineExit, int cleanRepeatExit, int reportedBaselineExit)
    {
        var report = CacheDefectReport(
            ReviewCachedBaselinePolicy.DependencyCacheDefect, cleanBaselineExit, cleanRepeatExit, reportedBaselineExit);

        var normalized = ReviewReportDiagnosisPolicy.Normalize(report, new ReviewPlanDto([], []));

        Assert.Equal("ReviewInfra", normalized.Outcome);
        Assert.Equal("DiagnosisEvidenceInvalid", normalized.FailureClassification);
    }

    private static ReviewReportRequest CacheDefectReport(
        string classification, int? cleanBaselineExit, int cleanRepeatExit = 0, int reportedBaselineExit = 0)
    {
        var baselineSha = new string('b', 40);
        var candidate = FailedCommand("verify-1", classification, false) with
        {
            BaselineSha = baselineSha,
            BaselineExitCode = reportedBaselineExit,
        };
        var commands = new List<ReviewCommandEvidenceDto>
        {
            candidate,
            candidate with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat", ExitCode = cleanRepeatExit,
                Diagnosis = null },
            candidate with { WorkspaceRole = "baseline-0123456789ab", HeadBefore = baselineSha, Diagnosis = null,
                BaselineExitCode = null },
        };
        if (cleanBaselineExit is { } exit)
            commands.Add(candidate with
            {
                Phase = ReviewCachedBaselinePolicy.Phase,
                WorkspaceRole = ReviewCachedBaselinePolicy.WorkspaceRole,
                HeadBefore = baselineSha,
                ExitCode = exit,
                Diagnosis = null,
                BaselineExitCode = null,
            });
        return EmptyReport("ReviewInfra") with { FailureClassification = classification, Commands = commands };
    }

    [Theory]
    [InlineData(DeliveryFailureDiagnosis.Environment, true, false, "none")]
    [InlineData(DeliveryFailureDiagnosis.Environment, false, false, "none")]
    [InlineData("IntegrationBranchDefect", true, false, "none")]
    [InlineData(DeliveryFailureDiagnosis.Product, false, false, "none")]
    [InlineData(DeliveryFailureDiagnosis.Environment, true, true, "none")]
    [InlineData(DeliveryFailureDiagnosis.Environment, true, false, "initial")]
    [InlineData(DeliveryFailureDiagnosis.Environment, false, false, "new")]
    [InlineData(DeliveryFailureDiagnosis.Environment, true, false, "repeat")]
    [InlineData(DeliveryFailureDiagnosis.Environment, true, false, "empty-repeat")]
    [InlineData(DeliveryFailureDiagnosis.Product, true, false, "clean")]
    [InlineData(DeliveryFailureDiagnosis.Product, true, false, "disjoint")]
    public void Mixed_assertion_proof_loss_stays_incomplete_through_grading(
        string classification, bool differentSets, bool retainedIncomplete, string gap)
    {
        var candidate = FailedCommand("verify-mixed", classification, false) with
        {
            FileName = "dotnet", Arguments = ["test", "runner.Tests/Synthetic.csproj"],
            BaselineSha = "base", BaselineExitCode = 1,
            Diagnosis = new(classification, 0.9, [ReviewUnattributedTestFailurePolicy.EvidencePrefix + "failure sets vary"]),
            InitialFailures = gap == "initial" ? null : ["Product.Tests.A", "Product.Tests.B"],
            NewFailures = gap == "new" ? [] : ["Product.Tests.A"], PreExistingFailures = ["Product.Tests.B"],
            AssertionEvidence = retainedIncomplete
                ? [new("Product.Tests.A", "FullyQualifiedName=Product.Tests.A", "first", "other", null, null, "different fingerprint")]
                : [],
        };
        var clean = candidate with
        {
            Phase = "clean-repeat", WorkspaceRole = "clean-repeat", Diagnosis = null, AssertionEvidence = [],
            InitialFailures = gap == "repeat" ? null : gap == "empty-repeat" ? [] : gap == "disjoint" ? ["Product.Tests.C"]
                : differentSets ? ["Product.Tests.A", "Product.Tests.C"] : candidate.InitialFailures,
        };
        var diagnosis = candidate.Diagnosis!;
        var report = EmptyReport("Pass") with
        {
            Commands = gap == "clean" ? [candidate] : [candidate, clean],
            Verdicts = [new("build-tests", classification == DeliveryFailureDiagnosis.Product ? "block" : "concerns",
                classification, "mixed assertion evidence", "command:verify-mixed", Diagnosis: diagnosis)],
        };
        var plan = new ReviewPlanDto([new("verify-mixed", "build-tests", "dotnet", candidate.Arguments,
            CompareToBaseline: true)], []);
        var settled = AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(report, plan);
        Assert.Equal("ReviewInfra", settled.Outcome);
        Assert.Equal("DiagnosisEvidenceInvalid", settled.FailureClassification);
        Assert.Equal(DeliveryFailureDiagnosis.FirstOccurrence, Assert.Single(settled.Verdicts).Diagnosis?.Classification);
        Assert.Contains("Product.Tests.A", Assert.Single(settled.Commands, item => item.WorkspaceRole == "candidate").InitialFailures
            ?? candidate.NewFailures!);
        Assert.Equal("ReviewInfra", AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(settled, plan).Outcome);
    }

    [Theory]
    [InlineData(DeliveryFailureDiagnosis.Environment, false, "Pass")]
    [InlineData("IntegrationBranchDefect", false, "IntegrationBranchDefect")]
    [InlineData(DeliveryFailureDiagnosis.Environment, true, "Pass")]
    public void Shared_base_failures_and_unreproduced_sets_keep_their_disposition(
        string classification, bool disjoint, string expected)
    {
        var candidate = FailedCommand("verify-shared", classification, false) with
        {
            FileName = "dotnet", Arguments = ["test", "runner.Tests/Synthetic.csproj"],
            BaselineSha = "base", BaselineExitCode = 1,
            InitialFailures = disjoint ? ["Product.Tests.A", "Product.Tests.B"] : ["Product.Tests.B"],
            NewFailures = disjoint ? ["Product.Tests.A"] : [], PreExistingFailures = ["Product.Tests.B"],
            Diagnosis = new(classification, 0.9, [ReviewUnattributedTestFailurePolicy.EvidencePrefix + "shared base or varying tests"]),
        };
        var report = EmptyReport("ReviewInfra") with
        {
            Commands = [candidate, candidate with
            {
                Phase = "clean-repeat", WorkspaceRole = "clean-repeat", Diagnosis = null,
                InitialFailures = disjoint ? ["Product.Tests.C"] : candidate.InitialFailures,
            }],
            Verdicts = [new("build-tests", "concerns", classification, "shared base or varying tests",
                "command:verify-shared", Diagnosis: candidate.Diagnosis)],
        };
        var plan = new ReviewPlanDto([new("verify-shared", "build-tests", "dotnet", candidate.Arguments,
            CompareToBaseline: true)], []);
        Assert.Equal(expected, AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(report, plan).Outcome);
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData(false, false, DeliveryFailureDiagnosis.Environment, "Pass", false)]
    [InlineData(false, true, DeliveryFailureDiagnosis.Environment, "Pass", false)]
    [InlineData(true, false, DeliveryFailureDiagnosis.Environment, "Pass", false)]
    [InlineData(true, true, DeliveryFailureDiagnosis.Environment, "Pass", false)]
    [InlineData(false, false, DeliveryFailureDiagnosis.Product, "ReviewInfra", false)]
    [InlineData(false, true, DeliveryFailureDiagnosis.Product, "ReviewInfra", false)]
    [InlineData(true, false, DeliveryFailureDiagnosis.Product, "ReviewInfra", false)]
    [InlineData(true, true, DeliveryFailureDiagnosis.Product, "ReviewInfra", false)]
    [InlineData(true, true, DeliveryFailureDiagnosis.Environment, "ReviewInfra", true)]
    public void Repeat_only_new_failure_is_not_a_reproduced_candidate_assertion(
        bool candidateOnlyFailure, bool sharedRepeatFailure, string classification, string expected, bool originalRepeated)
    {
        var candidate = FailedCommand("verify-repeat-only", classification, false) with
        {
            FileName = "dotnet", Arguments = ["test", "runner.Tests/Synthetic.csproj"],
            BaselineSha = "base", BaselineExitCode = 1,
            InitialFailures = candidateOnlyFailure ? ["Product.Tests.A", "Product.Tests.B"] : ["Product.Tests.B"],
            NewFailures = originalRepeated ? ["Product.Tests.A", "Product.Tests.C"] : ["Product.Tests.C"],
            PreExistingFailures = ["Product.Tests.B"],
            Diagnosis = new(classification, 0.9,
                [ReviewUnattributedTestFailurePolicy.EvidencePrefix + "failure sets vary"]),
        };
        var clean = candidate with
        {
            Phase = "clean-repeat", WorkspaceRole = "clean-repeat", Diagnosis = null,
            InitialFailures = originalRepeated ? ["Product.Tests.A", "Product.Tests.B", "Product.Tests.C"]
                : sharedRepeatFailure ? ["Product.Tests.B", "Product.Tests.C"] : ["Product.Tests.C"],
        };
        var productClaim = classification == DeliveryFailureDiagnosis.Product;
        var requiresProof = productClaim || originalRepeated;
        Assert.Equal(requiresProof, ReviewRepeatFilterPolicy.RequiresAssertionProof(candidate, clean));
        var report = EmptyReport("Pass") with
        {
            Commands = [candidate, clean],
            Verdicts = [new("build-tests", productClaim ? "block" : "concerns", classification,
                "failure sets vary", "command:verify-repeat-only", Diagnosis: candidate.Diagnosis)],
        };
        var plan = new ReviewPlanDto([new("verify-repeat-only", "build-tests", "dotnet", candidate.Arguments,
            CompareToBaseline: true)], []);

        var settled = AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(report, plan);

        Assert.Equal(expected, settled.Outcome);
        Assert.Equal(requiresProof ? DeliveryFailureDiagnosis.FirstOccurrence : classification,
            Assert.Single(settled.Verdicts).Diagnosis?.Classification);
        Assert.DoesNotContain("Product.Tests.C", Assert.Single(settled.Verdicts).Summary);
        Assert.Equal(candidate.InitialFailures, Assert.Single(settled.Commands, item => item.WorkspaceRole == "candidate").InitialFailures);
        Assert.Equal(clean.InitialFailures, Assert.Single(settled.Commands, item => item.WorkspaceRole == "clean-repeat").InitialFailures);
        Assert.Equal(expected, AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(settled, plan).Outcome);
    }

    [Theory]
    [InlineData(DeliveryFailureDiagnosis.Environment, "DiagnosisMissing")]
    [InlineData(DeliveryFailureDiagnosis.Product, "DiagnosisEvidenceInvalid")]
    public void Missing_clean_repeat_does_not_make_a_repeat_only_failure_an_original_assertion(
        string classification, string expectedFailure)
    {
        var candidate = FailedCommand("verify-no-repeat", classification, false) with
        {
            FileName = "dotnet", Arguments = ["test", "runner.Tests/Synthetic.csproj"],
            BaselineSha = "base", BaselineExitCode = 1,
            InitialFailures = ["Product.Tests.Shared"],
            NewFailures = ["Product.Tests.RepeatOnly"], PreExistingFailures = ["Product.Tests.Shared"],
            Diagnosis = new(classification, 0.9,
                [ReviewUnattributedTestFailurePolicy.EvidencePrefix + "failure sets vary"]),
        };
        var report = EmptyReport("Pass") with
        {
            Commands = [candidate],
            Verdicts = [new("build-tests", classification == DeliveryFailureDiagnosis.Product ? "block" : "concerns", classification,
                "failure sets vary", "command:verify-no-repeat", Diagnosis: candidate.Diagnosis)],
        };
        var plan = new ReviewPlanDto([new("verify-no-repeat", "build-tests", "dotnet", candidate.Arguments,
            CompareToBaseline: true)], []);

        var settled = AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(report, plan);

        Assert.Equal("ReviewInfra", settled.Outcome);
        Assert.Equal(expectedFailure, settled.FailureClassification);
        Assert.DoesNotContain("Product.Tests.RepeatOnly", Assert.Single(settled.Verdicts).Summary);
        Assert.Equal("ReviewInfra", AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(settled, plan).Outcome);
    }

    [Theory]
    [InlineData(ReviewBaselineModes.ExitStatus, false, "IntegrationBranchDefect")]
    [InlineData(ReviewBaselineModes.TestFailures, false, "Pass")]
    [InlineData(ReviewBaselineModes.TestFailures, true, "ReviewInfra")]
    public void Assertion_proof_inference_respects_the_frozen_comparison_and_backend_diff(
        string mode, bool backendChanged, string expected)
    {
        var candidate = FailedCommand("verify-scope", DeliveryFailureDiagnosis.Environment, false) with
        {
            FileName = "dotnet", Arguments = ["test", "backend.Tests/Synthetic.csproj"],
            BaselineSha = "base", BaselineExitCode = 1,
            InitialFailures = ["Product.Tests.A", "Product.Tests.B"],
            NewFailures = [], PreExistingFailures = ["Product.Tests.B"],
            Diagnosis = new(DeliveryFailureDiagnosis.Environment, 0.9,
                [ReviewUnattributedTestFailurePolicy.EvidencePrefix + "backend unchanged or red exit-status baseline"]),
        };
        var report = EmptyReport("Pass") with
        {
            Workspace = EmptyReport("Pass").Workspace with { ChangedPaths = backendChanged ? ["backend/Product.cs"] : ["frontend/product.ts"] },
            Commands = [candidate, candidate with
            {
                Phase = "clean-repeat", WorkspaceRole = "clean-repeat", Diagnosis = null,
                InitialFailures = ["Product.Tests.A", "Product.Tests.C"],
            }],
            Verdicts = [new("build-tests", "concerns", DeliveryFailureDiagnosis.Environment, "measured limitation",
                "command:verify-scope", Diagnosis: candidate.Diagnosis)],
        };
        var plan = new ReviewPlanDto([new("verify-scope", "build-tests", "dotnet", candidate.Arguments,
            CompareToBaseline: true, BaselineMode: mode)], []);
        Assert.Equal(expected, AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(report, plan).Outcome);
    }

    [Fact]
    public void A_failed_baseline_prerequisite_keeps_branch_debt_when_no_test_repeat_completed()
    {
        var candidate = FailedCommand("verify-dependent", "IntegrationBranchDefect", false) with
        {
            FileName = "dotnet", Arguments = ["test", "backend.Tests/Synthetic.csproj", "--no-build"],
            BaselineSha = "base", BaselineExitCode = 1,
            InitialFailures = ["Product.Tests.A"], NewFailures = ["Product.Tests.A"],
        };
        var baselineBuild = candidate with
        {
            StepId = "build", Arguments = ["build"], WorkspaceRole = "baseline-control",
            HeadBefore = "base", InitialFailures = [], NewFailures = [], Diagnosis = null,
        };
        var report = EmptyReport("IntegrationBranchDefect") with { Commands = [candidate, baselineBuild] };
        var plan = new ReviewPlanDto([
            new("build", "build-tests", "dotnet", ["build"], CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus),
            new("verify-dependent", "build-tests", "dotnet", candidate.Arguments, CompareToBaseline: true),
        ], []);
        Assert.Equal("IntegrationBranchDefect", ReviewReportDiagnosisPolicy.Normalize(report, plan).Outcome);
    }

    private static ReviewReportRequest EmptyReport(string outcome)
        => new("executor", "instance", "lease", 1, "report-1", outcome,
            "legacy-classification", null,
            new ReviewWorkspaceProofDto("repo", "sha", "sha", "tree", false, false,
                "identity", "namespace"),
            new ReviewEnvironmentDto("host", "executor", "instance", "Linux", "x64", "10",
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [], []);

    private static ReviewCommandEvidenceDto FailedCommand(
        string step, string classification, bool chargesCard)
        => new(step, "build-tests", "sh", [], "sha", "sha", "tree",
            new DateTime(2026, 9, 29, 12, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 9, 29, 12, 0, 0, DateTimeKind.Utc),
            1, null, "stdout", "stderr",
            BaselineExitCode: 0,
            Diagnosis: new DeliveryFailureDiagnosisResult(classification, 1,
                [chargesCard ? "confirmed regression" : "environment fault"]));
}
