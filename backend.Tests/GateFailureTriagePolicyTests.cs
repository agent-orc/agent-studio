using AgentStudio.Pipeline;
using ProjectDefinitionIssueText = AgentStudio.TaskServer.Contracts.ProjectDefinitionIssueText;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: all dated inputs exercise pure policy formatting with no current clock.

/// <summary>
/// AGT-3009: one test per gate-failure class, each fed a captured merge-gate
/// evidence log (see <c>Fixtures/gate-failure-triage/README.md</c> for the two
/// derived ones). The assertions name the marker or experiment that decided
/// the class, so a changed marker list fails here rather than on the board.
/// </summary>
public sealed class GateFailureTriagePolicyTests
{
    private const string SharedFailure =
        "AgentStudio.Tests.BatchMoveJobTests.Endpoint_ReportsProgress_ContinuesAfterItemFailure_AndDoesNotBlockReviewRead";

    internal static string Fixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gate-failure-triage", name));

    [Theory]
    [InlineData("environment-worker-crash.AGT-2724.log", GateEnvironmentKinds.WorkerCrash, "Worker exited unexpectedly")]
    [InlineData("environment-run-budget.AGT-2839.log", GateEnvironmentKinds.RunBudget, "violated gate-run budget")]
    [InlineData("environment-transport.derived.log", GateEnvironmentKinds.Transport, "ECONNRESET")]
    public void EnvironmentLog_IsEnvironment_WithTheDecidingMarker(string fixture, string kind, string marker)
    {
        var triage = GateFailureTriagePolicy.Classify(Fixture(fixture));

        Assert.Equal(GateFailureClasses.Environment, triage.Class);
        Assert.Equal(kind, triage.Kind);
        Assert.Contains(marker, triage.Markers);
        Assert.Empty(triage.FailingItems);
        Assert.Equal("gate-environment:" + kind, triage.Fingerprint);
    }

    [Fact]
    public void RealTestFailure_IsProduct_CarryingTheFailingItemNames()
    {
        var triage = GateFailureTriagePolicy.Classify(Fixture("product.AGT-2722.log"));

        Assert.Equal(GateFailureClasses.Product, triage.Class);
        Assert.Equal(["AgentStudio.Tests.AutoPushStrategyTests.CompletedPushWorker_PushesQueuedCommitToMain"],
            triage.FailingItems);
        Assert.Contains("AutoPushStrategyTests.CompletedPushWorker_PushesQueuedCommitToMain", triage.ReasonLine);
        Assert.StartsWith("gate-items:", triage.Fingerprint);
    }

    [Fact]
    public void AngularBundleBudgetError_IsProduct_WithTheBudgetAndOvershoot()
    {
        var triage = GateFailureTriagePolicy.Classify(Fixture("frontend-budget.AGT-4906.log"));

        Assert.Equal(GateFailureClasses.Product, triage.Class);
        Assert.Equal(
            ["bundle initial exceeded maximum budget. Budget 2.12 MB was not met by 596 bytes with a total of 2.12 MB."],
            triage.FailingItems);
        Assert.Contains("Budget 2.12 MB was not met by 596 bytes", triage.ReasonLine);
    }

    [Theory]
    [InlineData("src/app/example.ts(4,2): error TS2322: Type 'number' is not assignable to type 'string'.")]
    [InlineData("src/app/example.ts:4:2 - error TS2322: Type 'number' is not assignable to type 'string'.")]
    [InlineData("TS2322: Type 'number' is not assignable to type 'string'. [plugin angular-compiler]")]
    public void CompilerFailure_IsProduct_WithTheFirstErrorLine(string diagnostic)
    {
        var output = diagnostic.EndsWith("[plugin angular-compiler]", StringComparison.Ordinal)
            ? $"✘ [ERROR] {diagnostic}"
            : diagnostic;
        var triage = ClassifyBuildOutput($"[stderr] \u001b[31m{output}\u001b[0m\n" +
            "[stderr] src/app/second.ts(5,2): error TS2304: Cannot find name 'value'.");

        Assert.Equal(GateFailureClasses.Product, triage.Class);
        Assert.Equal([diagnostic], triage.FailingItems);
        Assert.Contains(diagnostic, triage.ReasonLine);
    }

    [Theory]
    [InlineData("[stderr] scripts/npm-frontend.sh: line 6: npm: command not found")]
    [InlineData("[stderr] ▲ [WARNING] bundle initial exceeded maximum budget. Budget 2.06 MB was not met by 56.60 kB.")]
    [InlineData("[stderr] ✘ [ERROR] Cannot find module './javascript-transformer-worker'\n[stderr] Require stack: node_modules/@angular/build/index.js")]
    [InlineData("[stderr] ✘ [ERROR] A previous command printed a diagnostic\n> bash scripts/npm-frontend.sh run build\n[stderr] npm: command not found")]
    public void BuildWithoutCompilerErrors_KeepsTheToolchainVerdict(string output)
    {
        var triage = ClassifyBuildOutput(output);

        Assert.Equal(GateFailureClasses.Environment, triage.Class);
        Assert.Equal(GateEnvironmentKinds.Toolchain, triage.Kind);
        Assert.Empty(triage.FailingItems);
    }

    private static GateFailureTriage ClassifyBuildOutput(string output) =>
        GateFailureTriagePolicy.Classify($"""
            verdict=Fail exit=1 failureKind=Environment
            expectedSha=n/a testedSha=n/a
            reason=`bash scripts/npm-frontend.sh run build` exit 1
            --- last-300-lines ---
            > bash scripts/npm-frontend.sh run build
            {output}
            """);

    [Theory]
    [InlineData("green", GateFailureClasses.Product)]
    [InlineData("red", GateFailureClasses.IntegrationBranch)]
    [InlineData("unavailable", GateFailureClasses.Undecidable)]
    public void Reproduced_non_test_failure_in_an_old_receipt_is_attributed_by_its_baseline(
        string baseline, string expectedClass)
    {
        var triage = GateFailureTriagePolicy.Classify(RepeatedCommandLog(baseline, "stale document index entry"));

        Assert.Equal(expectedClass, triage.Class);
        Assert.False(triage.IsEnvironment);
        Assert.Contains("clean-repeat=red", triage.Markers);
        Assert.Contains("node scripts/lint-repository.mjs", Assert.Single(triage.FailingItems));
    }

    [Theory]
    [InlineData("csc exited with code 139", GateEnvironmentKinds.Toolchain)]
    [InlineData("System.ExecutionEngineException", GateEnvironmentKinds.Toolchain)]
    [InlineData("at testCaseInsensitiveFS (/repo/node_modules/vite/dist/node/chunks/config.js:1911:42)", GateEnvironmentKinds.Toolchain)]
    [InlineData("JavaScript heap out of memory", GateEnvironmentKinds.WorkerCrash)]
    [InlineData("stage-stalled: build made no progress", GateEnvironmentKinds.StageStalled)]
    public void Crash_signature_outranks_a_reproduced_red_and_a_red_baseline(string output, string kind)
    {
        var triage = GateFailureTriagePolicy.Classify(RepeatedCommandLog("red", output));

        Assert.Equal(GateFailureClasses.Environment, triage.Class);
        Assert.Equal(kind, triage.Kind);
        Assert.Equal("gate-environment:" + kind, triage.Fingerprint);
    }

    [Theory]
    [InlineData("csc exited with code 139")]
    [InlineData("System.ExecutionEngineException")]
    [InlineData("at testCaseInsensitiveFS (/repo/node_modules/vite/dist/node/chunks/config.js:1911:42)")]
    [InlineData("JavaScript heap out of memory")]
    [InlineData("Worker exited unexpectedly")]
    [InlineData("stage-stalled: build made no progress")]
    [InlineData("oom-killed: the cgroup recorded an out of memory kill during verification")]
    public void Crash_text_in_a_failed_test_does_not_override_product_evidence(string signature)
    {
        var displayName = $"Product.Tests.ReportsCrash(message: {signature})";
        var log = RepeatedCommandLog("green",
            $"  Failed {displayName} [12 ms]\n[stderr]   Error Message:\n[stderr]     Expected: {signature}");

        foreach (var failureKind in new[] { "Code", "Environment" })
        {
            var receipt = log.Replace("failureKind=Environment", $"failureKind={failureKind}", StringComparison.Ordinal);
            var triage = GateFailureTriagePolicy.Classify(receipt);

            Assert.Equal(GateFailureClasses.Product, triage.Class);
            Assert.Null(triage.Kind);
            Assert.Equal([displayName], triage.FailingItems);
        }
    }

    [Fact]
    public void Crash_text_in_a_vitest_assertion_without_diagnosis_is_a_test_failure()
    {
        var triage = ClassifyBuildOutput(
            "[stderr]  FAIL  src/app/check.spec.ts > reports a worker crash\n" +
            "[stderr] AssertionError: expected Worker exited unexpectedly");

        Assert.Equal(GateFailureClasses.Product, triage.Class);
        Assert.Equal(["src/app/check.spec.ts > reports a worker crash"], triage.FailingItems);
    }

    [Fact]
    public void Old_diagnostic_crash_marker_from_a_failed_test_does_not_spend_host_repair()
    {
        var log = RepeatedCommandLog("green",
                "  Failed Product.Tests.ReportsCrash [12 ms]\n[stderr] Expected: csc exited with code 139")
            .Replace("diagnosis=unclassified-first-occurrence confidence=0.20",
                "diagnosis=environment confidence=1.00", StringComparison.Ordinal)
            .Replace("clean-repeat=red", "clean-repeat=red; diagnostic-crash=toolchain", StringComparison.Ordinal);

        var triage = GateFailureTriagePolicy.Classify(log);

        Assert.Equal(GateFailureClasses.Product, triage.Class);
        Assert.Equal(["Product.Tests.ReportsCrash"], triage.FailingItems);
    }

    [Theory]
    [InlineData("exit=139 failureKind=Code", "reason=dotnet test exit 139", "none", GateEnvironmentKinds.Toolchain)]
    [InlineData("exit=137 failureKind=Environment", "reason=stage-stalled: dotnet test stopped", "stage-stalled", GateEnvironmentKinds.StageStalled)]
    [InlineData("exit=137 failureKind=Environment", "reason=oom-killed: the cgroup recorded an out of memory kill during verification", "none", GateEnvironmentKinds.OomKilled)]
    [InlineData("exit=137 failureKind=Environment", "reason=guard step failed without a failing guard test (gate environment), full suite not run: oom-killed: the cgroup recorded an out of memory kill during verification", "none", GateEnvironmentKinds.OomKilled)]
    public void Recorded_termination_outranks_test_failures(string header, string reason, string budget, string kind)
    {
        var triage = GateFailureTriagePolicy.Classify($"""
            verdict=Fail {header}
            {reason}
            budget={budget}
            --- last-300-lines ---
            [stdout]   Failed Product.Tests.Example [12 ms]
            """);

        Assert.Equal(GateFailureClasses.Environment, triage.Class);
        Assert.Equal(kind, triage.Kind);
    }

    private static string RepeatedCommandLog(string baseline, string output) => $"""
        verdict=Fail exit=1 failureKind=Environment
        reason=`node scripts/lint-repository.mjs` exit 1; diagnosis=unclassified-first-occurrence confidence=0.20; baseline={baseline}; baseline-same-failure={(baseline == "red" ? "true" : "false")}; baseline-sha=0123456789abcdef0123456789abcdef01234567; clean-repeat=red
        --- last-300-lines ---
        > node scripts/lint-repository.mjs
        [stderr] {output}
        """;

    [Fact]
    public void Gate_budget_killing_a_command_does_not_invent_an_oom_crash()
    {
        var triage = GateFailureTriagePolicy.Classify("""
            verdict=Fail exit=137 failureKind=Environment
            reason=build exceeded its gate-run budget
            budget=gate-run limitMs=20000 consumedMs=20050
            --- last-300-lines ---
            [stderr] The service was stopped: signal: killed
            """);

        Assert.Equal(GateEnvironmentKinds.RunBudget, triage.Kind);
    }

    // AGT-5307 on 22 December 2026: the full check used up its 25 minute budget
    // with two suites not started, and a diagnosis baseline that ran into the
    // same budget recorded baseline=red. The card was replayed as inconclusive.
    private const string RunBudgetStopLog = """
        verdict=Fail exit=-1 durationMs=1500536 failureKind=Environment
        expectedSha=ce2f43d5a1b2c3d4e5f60718293a4b5c6d7e8f90 testedSha=ce2f43d5a1b2c3d4e5f60718293a4b5c6d7e8f90
        reason=`dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build` violated gate-run budget (limit=1500000ms, consumed=1500536ms, phase=verification); diagnosis=environment confidence=0.50; baseline=red; clean-repeat=unavailable; baseline-sha=abc123
        suites-ran=backend,runner; suites-selected-but-not-started=task-server,orchestrator-engine; suites-omitted=none; selection-reason=package-version;
        budget=gate-run limitMs=1500000 consumedMs=1500536 phase=verification
        --- test-selection.json ---
        {
          "Level": "full",
          "SelectedSuites": ["backend", "runner", "task-server", "orchestrator-engine"],
          "AttemptedSuites": ["backend", "runner"],
          "SuiteCommands": {
            "backend": "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build",
            "runner": "dotnet test runner.Tests/AgentRunner.Tests.csproj --no-build"
          }
        }
        --- resource-evidence.json ---
        [
          { "Command": "dotnet test runner.Tests/AgentRunner.Tests.csproj --no-build", "Stage": { "DurationMs": 312000 } },
          { "Command": "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build", "Stage": { "DurationMs": 1100000 } }
        ]
        --- last-300-lines ---
        > dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build
        [stdout] Starting test execution, please wait...
        """;

    [Fact]
    public void RunBudgetUsedUpWithoutARedTest_IsItsOwnEnvironmentOutcome_NamingLimitAndSuites()
    {
        var triage = GateFailureTriagePolicy.Classify(RunBudgetStopLog);

        // Not undecidable/missing-items: the red baseline ran into the same budget.
        Assert.Equal(GateFailureClasses.Environment, triage.Class);
        Assert.Equal(GateEnvironmentKinds.RunBudget, triage.Kind);
        Assert.False(triage.CanReplayEvidence);
        Assert.Equal([GateFailureTriagePolicy.RunBudgetMarker], triage.Markers);
        var evidence = Assert.IsType<GateRunBudgetEvidence>(triage.RunBudget);
        Assert.Equal(1500000, evidence.LimitMs);
        Assert.Equal(1500536, evidence.ConsumedMs);
        Assert.Equal([new GateRunBudgetSuite("backend", 1100000), new GateRunBudgetSuite("runner", 312000)],
            evidence.SuitesRan);
        Assert.Equal(["task-server", "orchestrator-engine"], evidence.SuitesNotStarted);
        Assert.Equal(
            "The merge gate used up its gate-run budget of 25 min without a red test after 25 min in the "
            + "verification phase. Suites that ran: backend (18 min 20 s), runner (5 min 12 s). "
            + "Selected but not started: task-server, orchestrator-engine.",
            triage.ReasonLine);
        Assert.True(GateFailureTriagePolicy.NamesRunBudgetStop(triage.ReasonLine));
    }

    [Fact]
    public void RunBudgetStop_FromAnOlderLogWithoutSuiteEvidence_StillNamesTheLimit()
    {
        var triage = GateFailureTriagePolicy.Classify(Fixture("environment-run-budget.AGT-2839.log"));

        Assert.NotNull(triage.RunBudget);
        Assert.StartsWith("The merge gate used up its gate-run budget of 30 min without a red test", triage.ReasonLine);
        Assert.EndsWith("The gate log does not record which suites ran.", triage.ReasonLine);
    }

    [Fact]
    public void RunBudgetStop_ParksWithoutReplay_UntilItsSubjectChanged()
    {
        var triage = GateFailureTriagePolicy.Classify(RunBudgetStopLog);
        var facts = new GateFailureRoutingFacts(ReplayBudgetLeft: true, null, 0, AutomaticRoundsEnabled: true);

        var unchanged = GateFailureRoutingPolicy.Decide(triage, facts);
        Assert.Equal(GateFailureRouteAction.ParkExhausted, unchanged.Action);
        Assert.Equal(GateFailureParkCategories.RunBudget, unchanged.Category);
        var park = GateFailureRoutingPolicy.ParkReason(triage, unchanged);
        Assert.StartsWith("[gate-run-budget] ", park);
        Assert.Contains("Selected but not started: task-server, orchestrator-engine.", park);
        Assert.Contains("is not replayed", park);
        Assert.Contains("use Retry integration for one operator attempt", park);

        Assert.Equal(GateFailureRouteAction.ReplayGate,
            GateFailureRoutingPolicy.Decide(triage, facts with { RunBudgetSubjectChanged = true }).Action);
        Assert.Equal(GateFailureRouteAction.ParkExhausted, GateFailureRoutingPolicy.Decide(triage,
            facts with { RunBudgetSubjectChanged = true, ReplayBudgetLeft = false }).Action);
    }

    [Fact]
    public void UnreachableGateHost_KeepsItsTransportRoute()
    {
        var triage = GateFailureTriagePolicy.Classify(Fixture("environment-transport.derived.log"));
        Assert.Null(triage.RunBudget);
        var since = new DateTimeOffset(2026, 12, 22, 7, 51, 42, TimeSpan.Zero);
        var facts = new GateFailureRoutingFacts(true, null, 0, true, RunBudgetSubjectChanged: true);

        Assert.Equal(GateFailureRouteAction.WaitForGateHost,
            GateFailureRoutingPolicy.Decide(triage, facts with { GateHostOutageSinceUtc = since }).Action);
        var spent = GateFailureRoutingPolicy.Decide(triage, facts);
        Assert.Equal("transport-gate-retry-spent", spent.Reason);
        Assert.Equal(GateFailureParkCategories.EnvironmentExhausted, spent.Category);
    }

    [Fact]
    public void SameFailingItemOnTwoCards_IsOneFingerprint()
    {
        var first = GateFailureTriagePolicy.Classify(Fixture("shared-cause.AGT-2677.log"));
        var second = GateFailureTriagePolicy.Classify(Fixture("shared-cause.AGT-2752.log"));

        Assert.Equal(GateFailureClasses.Product, first.Class);
        Assert.Equal([SharedFailure], first.FailingItems);
        Assert.Equal(first.Fingerprint, second.Fingerprint);
    }

    [Fact]
    public void LegacyRedBaselineMarkerWithoutMatchingFailureIsProduct()
    {
        var log = Fixture("integration-branch.derived-from-AGT-2752.log")
            .Replace("; baseline-same-failure=true", "", StringComparison.Ordinal);
        Assert.Equal(GateFailureClasses.Product, GateFailureTriagePolicy.Classify(log).Class);
    }

    [Fact]
    public void RedIntegrationBaseline_IsIntegrationBranch_NotChargedToTheCard()
    {
        var triage = GateFailureTriagePolicy.Classify(Fixture("integration-branch.derived-from-AGT-2752.log"));

        Assert.Equal(GateFailureClasses.IntegrationBranch, triage.Class);
        Assert.Equal([SharedFailure], triage.FailingItems);
        Assert.Contains("baseline=red", triage.Markers);
        // The same items keep the same fingerprint whichever class they land in,
        // so a branch defect and the cards it reddened are counted as one cause.
        Assert.Equal(
            GateFailureTriagePolicy.Classify(Fixture("shared-cause.AGT-2752.log")).Fingerprint,
            triage.Fingerprint);
    }

    [Fact]
    public void BudgetMarkerAndFailingTest_Conflict_IsUndecidable_StatingTheMissingEvidence()
    {
        var triage = GateFailureTriagePolicy.Classify(Fixture("undecidable-conflict.AGT-2712.log"));

        Assert.Equal(GateFailureClasses.Undecidable, triage.Class);
        Assert.Contains("violated gate-run budget", triage.Markers);
        Assert.Contains(
            "AgentStudio.Tests.WikiContentCacheTests.WatcherEvent_EagerlyRebuilds_BeforePublishingTheEvent",
            triage.FailingItems);
        Assert.Contains("no clean repeat on the same tree", triage.MissingEvidence);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NoGateLog_IsUndecidable(string? log)
    {
        var triage = GateFailureTriagePolicy.Classify(log);

        Assert.Equal(GateFailureClasses.Undecidable, triage.Class);
        Assert.Contains("no merge-gate evidence log", triage.MissingEvidence);
    }

    [Fact]
    public void FlakeLabelWithoutARerun_IsUndecidable_NotASilentFlake()
    {
        var log = WithHeaderLine(Fixture("product.AGT-2722.log"),
            "retryPerformed=false classification=FlakyQuarantine flakyQuarantined=" +
            "AgentStudio.Tests.AutoPushStrategyTests.CompletedPushWorker_PushesQueuedCommitToMain");

        var triage = GateFailureTriagePolicy.Classify(log);

        Assert.Equal(GateFailureClasses.Undecidable, triage.Class);
        Assert.Contains("without a passing re-run", triage.MissingEvidence);
        // Counted like any other failure: the items keep their fingerprint.
        Assert.StartsWith("gate-items:", triage.Fingerprint);
    }

    [Fact]
    public void FlakeLabelWithARerunOnTheSameTree_IsAllowed()
    {
        Assert.True(GateFlakeLabelPolicy.Check(true, "FlakyQuarantine", ["A.B.C"]).Allowed);
        Assert.False(GateFlakeLabelPolicy.Check(false, "FlakyQuarantine", ["A.B.C"]).Allowed);
        Assert.True(GateFlakeLabelPolicy.Check(false, "none", []).Allowed);
    }

    [Fact]
    public void CleanRepeatGreenOnTheSameTree_IsAProvenIntermittentEnvironmentFailure()
    {
        var log = WithReasonSuffix(Fixture("product.AGT-2722.log"),
            "; diagnosis=intermittent confidence=0.90; fingerprint=gate:a; baseline=green; fingerprint=none; " +
            "clean-repeat=green; fingerprint=none; history-24h: other-cards=0; prior=2");

        var triage = GateFailureTriagePolicy.Classify(log);

        Assert.Equal(GateFailureClasses.Environment, triage.Class);
        Assert.Equal(GateEnvironmentKinds.ProvenIntermittent, triage.Kind);
    }

    [Fact]
    public void VitestFailureLines_AreFailingItems_WithoutTheWorkspaceLabel()
    {
        var items = GateFailureTriagePolicy.FailingItems(
            "[stderr]  FAIL  |frontend| src/app/features/orchestrator/orchestrator-side-sheet.pin.spec.ts > OrchestratorSideSheet > pins the sheet\n" +
            "[stderr]  \u001b[31mFAIL\u001b[39m  src/app/features/orchestrator/orchestrator-side-sheet.pin.spec.ts > OrchestratorSideSheet > pins the sheet\n");

        Assert.Equal(
            ["src/app/features/orchestrator/orchestrator-side-sheet.pin.spec.ts > OrchestratorSideSheet > pins the sheet"],
            items);
    }

    [Fact]
    public void GreenNewestLogAfterAProvenFlake_IsNotTreatedAsAFailure()
    {
        // AGT-2867's gate went green after a targeted re-run of its two failures:
        // a legitimate flake label, and nothing for the router to act on.
        var triage = GateFailureTriagePolicy.Classify(Fixture("green-proven-flake.AGT-2867.log"));

        Assert.Equal(GateFailureClasses.Undecidable, triage.Class);
        Assert.Contains("verdict Ok", triage.MissingEvidence);
    }

    /// <summary>The newest pre-main gate log of AOW-15, as written before the fix.</summary>
    internal const string Aow15Log =
        "verdict=Fail exit=n/a durationMs=812 failureKind=Environment\n" +
        "expectedSha=4f1c2e9a0b7d3c5e8f6a1b2c3d4e5f6a7b8c9d0e testedSha=4f1c2e9a0b7d3c5e8f6a1b2c3d4e5f6a7b8c9d0e\n" +
        "reason=Repository execution definition is invalid.; diagnosis=unclassified-first-occurrence confidence=0.20; " +
        "fingerprint=unavailable; baseline=green; fingerprint=none; clean-repeat=unavailable; fingerprint=none; " +
        "history-24h: other-cards=0; prior=0\n" +
        "budget=none\n" +
        "--- last-300-lines ---\n";

    [Fact]
    public void Aow15_InvalidDefinitionLoggedAsEnvironment_IsADefinitionProductFailure()
    {
        var triage = GateFailureTriagePolicy.Classify(Aow15Log);

        Assert.Equal(GateFailureClasses.Product, triage.Class);
        Assert.Equal(GateProductKinds.Definition, triage.Kind);
        Assert.Equal(["definition-invalid"], triage.Markers);
        Assert.DoesNotContain("diagnosis=", triage.ReasonLine);
        Assert.DoesNotContain("toolchain", triage.ReasonLine);
        Assert.Contains("commands.prepare is required", triage.ReasonLine);
    }

    [Fact]
    public void InvalidDefinitionWithIssues_CarriesEachIssueAsAFailingItem()
    {
        var reason = ProjectDefinitionIssueText.InvalidReason(
        [
            new("commands.prepare", "prepare-path-invalid", "Prepare must be a repository-relative path without traversal."),
            new("testSuites[0].id", "suite-id-invalid", "Test suite ids are required and unique."),
        ]);
        var log = Aow15Log
            .Replace("failureKind=Environment", "failureKind=Code", StringComparison.Ordinal)
            .Replace("reason=Repository execution definition is invalid.; diagnosis=", "reason=" + reason + " ignored=",
                StringComparison.Ordinal);

        var triage = GateFailureTriagePolicy.Classify(log);

        Assert.Equal(GateFailureClasses.Product, triage.Class);
        Assert.Equal(GateProductKinds.Definition, triage.Kind);
        Assert.Equal(["commands.prepare [prepare-path-invalid]", "testSuites[0].id [suite-id-invalid]"],
            triage.FailingItems);
        Assert.StartsWith("gate-definition:", triage.Fingerprint);
        Assert.Contains("commands.prepare [prepare-path-invalid] Prepare must be a repository-relative path",
            triage.ReasonLine);
    }

    [Fact]
    public void InvalidDefinitionWithSuiteIssue_QuotesCodeAndLineWithoutPrepareAdvice()
    {
        var reason = ProjectDefinitionIssueText.InvalidReason(
            [new("testSuites[0].id", "suite-id-invalid", "Test suite ids are required and unique.", 14)]);
        var log = "verdict=Fail exit=n/a durationMs=1 failureKind=Code\n"
            + "reason=" + reason + "\n"
            + "budget=none\n--- last-300-lines ---\n";

        var triage = GateFailureTriagePolicy.Classify(log);
        var prompt = GateFailureFixRoundPrompt.Build(
            "SHOP-13", "refs/heads/shop-13", new string('a', 40), "develop",
            "pre-main-test-gate", triage, null);

        Assert.Contains("testSuites[0].id (line 14) [suite-id-invalid]", prompt);
        Assert.DoesNotContain("commands.prepare is required", prompt);
    }

    private static string WithHeaderLine(string log, string line)
    {
        var lines = log.Split('\n').ToList();
        lines.Insert(3, line);
        return string.Join('\n', lines);
    }

    private static string WithReasonSuffix(string log, string suffix)
    {
        var lines = log.Split('\n');
        var index = Array.FindIndex(lines, item => item.StartsWith("reason=", StringComparison.Ordinal));
        lines[index] = lines[index].TrimEnd('\r') + suffix;
        return string.Join('\n', lines);
    }
}

/// <summary>AGT-3009: the routing matrix, one row per class and budget state.</summary>
public sealed class GateFailureRoutingPolicyTests
{
    private static GateFailureTriage Triage(string cls, params string[] items) => new(
        cls,
        cls == GateFailureClasses.Environment ? GateEnvironmentKinds.WorkerCrash : null,
        items.Length == 0 ? "gate-environment:worker-crash" : GateFailureTriagePolicy.ItemFingerprint(items),
        items,
        "reason.",
        cls == GateFailureClasses.Undecidable ? "evidence" : null,
        []);

    public static TheoryData<string, bool, int?, int, bool, GateFailureRouteAction, string?> Matrix => new()
    {
        { GateFailureClasses.Environment, true, null, 0, true, GateFailureRouteAction.ReplayGate, null },
        { GateFailureClasses.Environment, false, null, 0, true, GateFailureRouteAction.ParkExhausted, GateFailureParkCategories.EnvironmentExhausted },
        { GateFailureClasses.Product, true, 0, 0, true, GateFailureRouteAction.FixRound, null },
        { GateFailureClasses.Product, true, null, 0, true, GateFailureRouteAction.FixRound, null },
        { GateFailureClasses.Product, true, 1, 0, true, GateFailureRouteAction.AttachToCause, GateFailureParkCategories.SharedCause },
        { GateFailureClasses.Product, true, 0, 1, true, GateFailureRouteAction.ParkExhausted, GateFailureParkCategories.Product },
        { GateFailureClasses.Product, true, 0, 0, false, GateFailureRouteAction.ParkExhausted, GateFailureParkCategories.Product },
        { GateFailureClasses.IntegrationBranch, true, 0, 0, true, GateFailureRouteAction.AttachToCause, GateFailureParkCategories.SharedCause },
        { GateFailureClasses.Undecidable, true, 5, 0, true, GateFailureRouteAction.ParkUndecidable, GateFailureParkCategories.Undecidable },
    };

    [Theory]
    [MemberData(nameof(Matrix))]
    public void Decide_RoutesEveryClass(
        string cls, bool replayBudgetLeft, int? otherCards, int fixRounds, bool automatic,
        GateFailureRouteAction expected, string? category)
    {
        var triage = cls == GateFailureClasses.Environment ? Triage(cls) : Triage(cls, "A.B.C");

        var route = GateFailureRoutingPolicy.Decide(triage,
            new GateFailureRoutingFacts(replayBudgetLeft, otherCards, fixRounds, automatic));

        Assert.Equal(expected, route.Action);
        Assert.Equal(category, route.Category);
    }

    [Theory]
    [InlineData(GateEnvironmentKinds.Transport, true, false, GateFailureRouteAction.WaitForGateHost)]
    [InlineData(GateEnvironmentKinds.Transport, true, true, GateFailureRouteAction.ParkExhausted)]
    [InlineData(GateEnvironmentKinds.Transport, false, false, GateFailureRouteAction.ParkExhausted)]
    [InlineData(GateEnvironmentKinds.Toolchain, true, false, GateFailureRouteAction.ReplayGate)]
    public void Host_outage_changes_only_transport_routing(string kind, bool open, bool expired,
        GateFailureRouteAction expected)
    {
        var since = new DateTimeOffset(2026, 12, 21, 7, 31, 0, TimeSpan.Zero);
        var triage = Triage(GateFailureClasses.Environment) with { Kind = kind };
        var route = GateFailureRoutingPolicy.Decide(triage, new GateFailureRoutingFacts(true, 0, 0, true,
            GateHostOutageSinceUtc: open ? since : null, GateHostOutageExpired: expired));
        Assert.Equal(expected, route.Action);
        Assert.Equal(kind == GateEnvironmentKinds.Transport && open ? since : (DateTimeOffset?)null,
            route.GateHostOutageSinceUtc);
        if (expected == GateFailureRouteAction.WaitForGateHost)
        {
            Assert.False(route.Parks);
            Assert.Equal("gate-host-reachable", route.Reason);
            Assert.Contains("Waiting for the gate host since 2026-12-21 07:31Z",
                GateFailureRoutingPolicy.ParkReason(triage, route));
        }
        if (expected == GateFailureRouteAction.ParkExhausted)
            Assert.Equal("transport-gate-retry-spent", route.Reason);
    }

    [Fact]
    public void Aow15_InvalidDefinition_StartsTheFixRound_WithoutReplayBudgetOrSharedCause()
    {
        var triage = GateFailureTriagePolicy.Classify(GateFailureTriagePolicyTests.Aow15Log);

        // AOW-15 had spent its replay ladder; a definition failure never reads it.
        var route = GateFailureRoutingPolicy.Decide(triage, new GateFailureRoutingFacts(false, 4, 0, true));

        Assert.Equal(GateFailureRouteAction.FixRound, route.Action);
        Assert.False(route.Parks);
        var prompt = GateFailureFixRoundPrompt.Build(
            "AOW-15", "refs/heads/aow-15", new string('a', 40), "develop", "pre-main-test-gate", triage, null);
        Assert.Contains(ProjectDefinitionIssueText.InvalidPrefix, prompt);
        Assert.Contains("commands.prepare is required", prompt);
    }

    [Fact]
    public void InvalidDefinition_SpentFixRound_ParksAsProduct_WithoutAHostRepairHint()
    {
        var triage = GateFailureTriagePolicy.Classify(GateFailureTriagePolicyTests.Aow15Log);
        var route = GateFailureRoutingPolicy.Decide(triage, new GateFailureRoutingFacts(false, 0, 1, true));

        var reason = GateFailureRoutingPolicy.ParkReason(triage, route);

        Assert.Equal(GateFailureParkCategories.Product, route.Category);
        Assert.Contains("class product/definition", reason);
        Assert.DoesNotContain("repair the gate host", reason);
        Assert.DoesNotContain("toolchain", reason);
    }

    [Fact]
    public void EnvironmentWithBudget_NeverParks()
    {
        var route = GateFailureRoutingPolicy.Decide(Triage(GateFailureClasses.Environment),
            new GateFailureRoutingFacts(true, 9, 9, true));

        Assert.False(route.Parks);
    }

    [Fact]
    public void ParkReason_IsTyped_AndNamesClassAndMissingEvidence()
    {
        var triage = Triage(GateFailureClasses.Undecidable, "A.B.C");
        var route = GateFailureRoutingPolicy.Decide(triage, new GateFailureRoutingFacts(true, 0, 0, true));

        var reason = GateFailureRoutingPolicy.ParkReason(triage, route);

        Assert.Equal(GateFailureParkCategories.Undecidable, ParkedBlockerCatalog.ReadBlockerType(reason));
        Assert.Contains("class undecidable", reason);
        Assert.Contains("Missing evidence: evidence", reason);
    }
}
