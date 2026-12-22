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

public sealed partial class RemoteReviewWorkspaceTests : IDisposable
{
    private const string PrepareDefinition = """
        schemaVersion: 1
        stack: [dotnet]
        commands:
          prepare: .agent-studio/prepare
          test: [echo test]
        environment:
          PREPARE_MARKER: ready
        """;

    [Fact]
    public async Task Declared_prepare_runs_in_candidate_and_baseline_with_their_own_scripts()
    {
        if (OperatingSystem.IsWindows()) return;
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            [".agent-studio/project.yml"] = PrepareDefinition.Replace("stack: [dotnet]", "stack: [dotnet, node]").Replace("/prepare", "/prepare-base"),
            [".agent-studio/prepare-base"] = "test -z \"$PREPARE_TEST_SECRET\" && printf '%s-base' \"$PREPARE_MARKER\" > tool && printf '%s' \"${npm_config_cache:-$NPM_CONFIG_CACHE}\" > cache-path\n",
            [".agent-studio/prepare-candidate"] = "test -z \"$PREPARE_TEST_SECRET\" && printf '%s-candidate' \"$PREPARE_MARKER\" > tool && printf '%s' \"${npm_config_cache:-$NPM_CONFIG_CACHE}\" > cache-path\n",
            [".gitignore"] = "tool\ncache-path\n",
        });
        var (_, sha) = await SeedSubjectBranchWithFileAsync("task/new-failure", ".agent-studio/project.yml",
            PrepareDefinition.Replace("stack: [dotnet]", "stack: [dotnet, node]").Replace("/prepare", "/prepare-candidate"));
        var command = BaselineCommand(
            "if grep -q candidate .agent-studio/project.yml; then test \"$(cat tool)\" = ready-candidate; " +
            "else test \"$(cat tool)\" = ready-base; fi || exit 3; " +
            "test \"$(cat cache-path)\" = \"${npm_config_cache:-$NPM_CONFIG_CACHE}\" || exit 3; " +
            "if [ \"$(basename \"$PWD\")\" = repository ]; then " +
            $"cat '{RepeatFixture("vitest-default-failed.stdout.txt")}'; " +
            $"cat '{RepeatFixture("vitest-default-failed.stderr.txt")}' >&2; exit 1; fi; " +
            $"cat '{RepeatFixture("vitest-verbose-passed.stdout.txt")}'; exit 0");
        var normal = BaselineCommand("test \"$(cat tool)\" = ready-candidate") with { StepId = "verify-1" };
        var (workspace, _) = Workspace("declared-prepare", sha, [normal, command], 26100,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        ReviewExecutionEvidence evidence;
        var previousSecret = Environment.GetEnvironmentVariable("PREPARE_TEST_SECRET");
        Environment.SetEnvironmentVariable("PREPARE_TEST_SECRET", "test-only");
        try
        {
            evidence = await workspace.ExecutePlanAsync(default);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PREPARE_TEST_SECRET", previousSecret);
        }

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal("ready-candidate", File.ReadAllText(Path.Combine(workspace.RepositoryPath, "tool")));
        Assert.Contains(evidence.Commands, item => item.StepId == normal.StepId && item.ExitCode == 0);
        Assert.Contains(evidence.Commands, item => item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)
            && item.ExitCode == 0);
        Assert.Contains(evidence.Commands, item => item.Phase == "clean-repeat" && item.ExitCode == 0);
        var candidateReceipt = Assert.Single(evidence.Artifacts, item =>
            item.Name.StartsWith("candidate-project-prepare-", StringComparison.Ordinal));
        var baselineReceipt = Assert.Single(evidence.Artifacts, item =>
            item.Name.StartsWith("baseline-", StringComparison.Ordinal)
            && item.Name.Contains("-project-prepare-", StringComparison.Ordinal));
        foreach (var (receipt, script) in new[] { (candidateReceipt, "prepare-candidate"), (baselineReceipt, "prepare-base") })
        {
            using var manifest = JsonDocument.Parse(Convert.FromBase64String(receipt.ContentBase64!));
            Assert.True(manifest.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.True(manifest.RootElement.GetProperty("durationMs").GetInt64() >= 0);
            Assert.Equal(".agent-studio/" + script, manifest.RootElement.GetProperty("command").GetString());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Declared_prepare_failure_is_infrastructure_and_only_runs_for_verification(bool verify)
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            [".agent-studio/project.yml"] = PrepareDefinition,
            [".agent-studio/prepare"] = "echo tool-install-failed >&2; exit 3\n",
        });
        var (workspace, _) = Workspace("prepare-failure", sha,
            verify ? [BaselineCommand("exit 0")] : [], 26100);
        await workspace.PrepareAsync(null!, default);

        if (verify)
        {
            var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => workspace.ExecutePlanAsync(default));
            Assert.Equal("ProjectPreparationFailed", failure.Classification);
            Assert.Contains("candidate", failure.Message);
            Assert.Contains(".agent-studio/prepare", failure.Message);
            Assert.Contains("exit=3", failure.Message);
            Assert.Contains("tool-install-failed", failure.Message);
            Assert.Empty(failure.Evidence!.Commands);
        }
        else
        {
            var evidence = await workspace.ExecutePlanAsync(default);
            Assert.Equal("Pass", evidence.Outcome);
            Assert.DoesNotContain(evidence.Artifacts, item => item.Name.Contains("project-prepare-", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Baseline_prepare_failure_stops_comparison_as_infrastructure()
    {
        if (OperatingSystem.IsWindows()) return;
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            [".agent-studio/project.yml"] = PrepareDefinition,
            [".agent-studio/prepare"] = "echo base-tool-failed >&2; exit 3\n",
        });
        var (_, sha) = await SeedSubjectBranchWithFileAsync("task/new-failure", ".agent-studio/prepare", "exit 0\n");
        var (workspace, _) = Workspace("baseline-prepare-failed", sha,
            [BaselineCommand("printf '  Failed Product.Tests.Prepared [1 ms]\n'; exit 1")], 26100,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => workspace.ExecutePlanAsync(default));

        Assert.Equal("ProjectPreparationFailed", failure.Classification);
        Assert.Contains("baseline-", failure.Message);
        Assert.Contains("exit=3", failure.Message);
        Assert.Contains("base-tool-failed", failure.Message);
        Assert.Empty(failure.Evidence!.Verdicts);
    }

    [Fact]
    public async Task Declared_prepare_timeout_reports_the_last_output()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            [".agent-studio/project.yml"] = PrepareDefinition + "\npreparation:\n  timeoutSeconds: 1\n",
            [".agent-studio/prepare"] = "echo waiting-for-tool; sleep 20\n",
        });
        var (workspace, _) = Workspace("prepare-timeout", sha, [BaselineCommand("exit 0")], 26100);
        await workspace.PrepareAsync(null!, default);

        var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => workspace.ExecutePlanAsync(default));

        Assert.Equal("ProjectPreparationFailed", failure.Classification);
        Assert.Contains("124 (timeout)", failure.Message);
        Assert.Contains("waiting-for-tool", failure.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_project_prepare_keeps_existing_verification(bool hasDefinition)
    {
        if (OperatingSystem.IsWindows()) return;
        var files = new Dictionary<string, string> { ["README.md"] = "fixture" };
        if (hasDefinition)
            files[".agent-studio/project.yml"] = PrepareDefinition.Replace("  prepare: .agent-studio/prepare\n", "");
        var sha = await SeedOriginWithFilesAsync(files);
        var (workspace, _) = Workspace("no-project-prepare", sha, [BaselineCommand("exit 0")], 26100);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal("verify-2", Assert.Single(evidence.Commands).StepId);
        Assert.DoesNotContain(evidence.Artifacts, item => item.Name.Contains("project-prepare-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Changed_node_library_spec_blocks_fast_review_when_its_assertion_fails()
    {
        if (OperatingSystem.IsWindows()) return;
        const string spec = "projects/library/src/conversation.spec.ts";
        const string passing = "import { test } from 'node:test';\nimport assert from 'node:assert/strict';\n"
            + "test('shows first text', () => assert.equal('first', 'first'));\n";
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["package.json"] = """
                {"name":"library-fixture","version":"1.0.0","type":"module",
                 "scripts":{"build":"node --check projects/library/src/conversation.spec.ts",
                            "test":"node --test projects/library/src/conversation.spec.ts"}}
                """,
            ["package-lock.json"] = """
                {"name":"library-fixture","version":"1.0.0","lockfileVersion":3,
                 "packages":{"":{"name":"library-fixture","version":"1.0.0"}}}
                """,
            [spec] = passing,
        });
        var seed = Path.Combine(_root, "seed");
        const string resultRef = "refs/heads/task/new-failure";
        await GitAsync(seed, "switch", "-c", "task/new-failure");
        await File.WriteAllTextAsync(Path.Combine(seed, spec), passing.Replace("'first', 'first'", "'first', 'second'"));
        await GitAsync(seed, "add", spec);
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "Failing spec");
        var sha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        await GitAsync(seed, "push", "origin", "task/new-failure");
        await GitAsync(seed, "switch", "main");

        var folder = Path.Combine(_root, "task");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "prompt.md"), "Test the library conversation.");
        var config = new ConfigurationBuilder().Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var builder = new RemoteReviewPlanBuilder(new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance), config, git);
        var plan = builder.Build(new TaskInfo
        {
            Id = "library", TaskKey = "library", ProjectName = "project", FolderPath = folder,
            WatchPath = seed, State = TaskStates.AutoReview, Mode = TaskModes.Coding,
        }, seed, new ProjectSettings(), "main", sha, [spec], resultRef);
        var commands = plan.Commands.Where(command => command.Aspect == "build-tests").ToArray();
        Assert.Contains(commands, command => command.Arguments.Contains("npm run build"));
        var testCommand = Assert.Single(commands, command => command.Arguments.Contains("npm test"));
        var (workspace, subject) = Workspace("library-failure", sha, commands, 26231,
            resultRef: resultRef, integrationRef: "refs/heads/main", preparation: plan.Preparation);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Equal("ProductFailure", ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan).Outcome);
        var run = Assert.Single(evidence.Commands, item => item.StepId == testCommand.StepId
            && item.Phase == "verification" && item.WorkspaceRole == "candidate");
        Assert.Equal(1, run.ExitCode);
        Assert.Equal(0, run.BaselineExitCode);
        Assert.Contains("shows first text", run.NewFailures!);
        var verdict = Assert.Single(evidence.Verdicts, item => item.EvidenceChecked?.Contains($"command:{testCommand.StepId}", StringComparison.Ordinal) == true);
        Assert.Equal("block", verdict.Status);
        Assert.Equal(DeliveryFailureDiagnosis.Product, verdict.Classification);
        Assert.Contains("shows first text", verdict.Summary);
    }

    [Fact]
    public async Task Verify_definition_message_example_reaches_review_verdict_without_parsed_summary()
    {
        if (OperatingSystem.IsWindows()) return;
        var example = VerifyDefinitionPolicy.ExampleFor(null);
        var message = VerifyDefinitionPolicy.Message(example);
        var definition = message.Split("```yaml\n", 2)[1].Split("```", 2)[0];
        Assert.Contains("./scripts/test.sh", definition, StringComparison.Ordinal);
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            [".agent-studio/project.yml"] = definition,
            [".agent-studio/prepare"] = example.PrepareScript,
            ["scripts/test.sh"] = "#!/bin/sh\nset -eu\nprintf 'custom checks passed\\n'\n",
        });
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var planned = Assert.Single(VerifyCommandPlanner.Plan(Path.Combine(_root, "seed"), null).Commands);
        var command = new ReviewCommandDto("verify-1", "build-tests", PosixShell.RequirePath(),
            ["-lc", planned.Command], CompareToBaseline: true,
            BaselineMode: ReviewBaselineModes.TestFailures);
        Assert.Equal("./scripts/test.sh", planned.Command);
        var (workspace, _) = Workspace("message-example", subjectSha, [command], 26231,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal("pass", Assert.Single(evidence.Verdicts).Status);
        var run = Assert.Single(evidence.Commands, item => item.StepId == command.StepId);
        Assert.Equal(0, run.ExitCode);
    }
    [Trait("Category", "ReviewFlaky")]
    private sealed class ReviewFlakyClassTraitFixture
    {
    }

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "remote-review-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _origin;
    private readonly string _reviewRoot;

    private string TestTempBase => Path.Combine(_root, "t");

    public RemoteReviewWorkspaceTests()
    {
        _origin = Path.Combine(_root, "origin.git");
        _reviewRoot = Path.Combine(_root, "review");
    }

    public static TheoryData<string, string[]> NodeFailureFixtures => new()
    {
        {
            "npm-jest.stdout.txt",
            ["src/cart/cart.service.spec.ts > CartService > calculates the total"]
        },
        {
            "ng-karma.stdout.txt",
            ["CartComponent removes an item after confirmation"]
        },
        {
            "npm-vitest.stderr.txt",
            [
                "src/math.spec.ts > arithmetic > adds positive values",
                "src/math.spec.ts > arithmetic > rejects NaN",
            ]
        },
        {
            "node-test.stdout.txt",
            ["rejects an expired lease", "returns the current lease"]
        },
        {
            "npm-lifecycle.stderr.txt",
            ["npm script test:unit"]
        },
        {
            "npm-legacy.stderr.txt",
            ["npm script test"]
        },
    };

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

    private const string IncompleteCandidateRepeat =
        "candidate exact-test repeat did not complete with only the selected failure";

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
    [InlineData("missing-fingerprint", "candidate exact-test repeat has a different assertion fingerprint")]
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
    [InlineData("Product.Tests.A(value: 1)", null)]
    [InlineData("Product.Tests.A|FullyQualifiedName~Other", null)]
    public void Exact_test_filter_preserves_the_original_envelope_filter(string test, string? expected)
    {
        Assert.Equal(expected, ReviewRepeatFilterPolicy.ExactTestFilter(test));
        var command = new ReviewCommandDto("verify", "build-tests", "dotnet",
            ["test", "runner.Tests/Synthetic.csproj", "--filter", "Category!=MachineBound"]);
        var exact = ReviewTargetedRerunPolicy.Select(command, [test], exactTest: true);
        if (expected is null) Assert.Same(command, exact);
        else Assert.Equal("(Category!=MachineBound)&(" + expected + ")", exact.Arguments[^1]);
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
        await File.WriteAllTextAsync(tool, """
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
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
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
    public async Task Exact_sha_workspace_records_head_tree_commands_environment_and_clean_after()
    {
        var sha = await SeedOriginAsync();
        var (workspace, _) = Workspace(
            "attempt-a", sha,
            [new ReviewCommandDto("verify", "build-tests", "git", ["rev-parse", "HEAD"])],
            24000);

        var prepared = await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal(sha, prepared.ActualHead);
        Assert.False(prepared.DirtyBefore);
        Assert.Equal(sha, Assert.Single(evidence.Commands).HeadBefore);
        Assert.Equal("Pass", evidence.Outcome);
        Assert.False(evidence.Workspace.DirtyAfter);
        Assert.Equal("review-attempt-a-f1", evidence.Workspace.ResourceNamespace);
        Assert.Equal("24000", workspace.ProcessEnvironment()["PORT"]);
        Assert.StartsWith(workspace.AttemptRoot, workspace.ProcessEnvironment()["XDG_CACHE_HOME"]);
        var environment = workspace.EnvironmentEvidence();
        Assert.Contains("sha256=", environment.Toolchain["git"], StringComparison.Ordinal);
        Assert.Contains("sha256=", environment.Toolchain["command:verify"], StringComparison.Ordinal);
        Assert.Equal(workspace.BaselineCacheRoot, environment.Isolation["baselineResultCache"]);
        Assert.True(await workspace.CleanupAsync());
        Assert.False(Directory.Exists(workspace.AttemptRoot));
    }

    [Fact]
    public async Task Verdict_marker_quoted_in_green_command_output_does_not_judge_the_command()
    {
        if (OperatingSystem.IsWindows()) return;
        // AGT-3016: `dotnet test` prints AspectRunnerTests theory cases that
        // carry literal sentinels. The command exited 0, so it passes.
        const string testLog =
            "  Passed AgentStudio.Tests.AspectRunnerTests.ParseVerdict(output: \"[[ASPECT_VERDICT: status=concerns; summary=needs wor\"···, expectedStatus: Concerns, expectedSummary: \"needs work\") [< 1 ms]\n"
            + "  Passed AgentStudio.Tests.AspectRunnerTests.PassAspect_JsonTwin_HasNullTag [2 ms]\n"
            + "  Passed AgentStudio.Tests.AspectRunnerTests.Duplicate(output: \"[[ASPECT_VERDICT: status=concerns; summary=needs work; summary=again]]\") [< 1 ms]\n";
        var quoted = Assert.IsType<AspectVerdictMarker>(AspectVerdictMarkerParser.ParseLast(testLog));
        Assert.Equal("concerns", quoted.Status);
        Assert.Equal([AspectVerdictMarkerParser.DuplicateKey], quoted.Malformed);
        var sha = await SeedOriginAsync();
        var logPath = Path.Combine(_root, "aspect-runner-tests.log");
        await File.WriteAllTextAsync(logPath, testLog);
        var (workspace, _) = Workspace(
            "attempt-quoted-marker", sha,
            [new ReviewCommandDto("verify-3", "build-tests", PosixShell.RequirePath(), ["-c", $"cat '{logPath}'"])],
            24024);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal(0, Assert.Single(evidence.Commands).ExitCode);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("pass", verdict.Status);
        Assert.Equal(ReviewCommandVerdictPolicy.CommandPassed, verdict.Classification);
        Assert.Equal("command:verify-3", verdict.EvidenceChecked);
        Assert.Equal("Pass", evidence.Outcome);
    }

    [Fact]
    public async Task Agent_aspect_runs_read_only_on_remote_host_and_reports_attributed_evidence()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginAsync();
        var fakeCodex = Path.Combine(_root, "fake-codex.sh");
        await File.WriteAllTextAsync(fakeCodex, """
            #!/bin/sh
            printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"Looks good.\nREVIEW_FINDING_RECHECK {\"id\":\"test-finding-id\",\"disposition\":\"addressed\",\"evidence\":\"README.md:1\"}\n[[ASPECT_VERDICT: status=pass; summary=Remote aspect inspected the exact subject.]]"}}'
            printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":21,"output_tokens":8,"cached_input_tokens":5}}'
            """.Replace("test-finding-id", "rfi_" + new string('a', 64), StringComparison.Ordinal));
        File.SetUnixFileMode(
            fakeCodex,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = new ReviewCommandDto(
            "aspect-code-quality",
            "code-quality",
            "codex",
            [],
            TimeoutSeconds: 30,
            ExecutionKind: ReviewCommandKinds.AgentAspect,
            Prompt: "Inspect the exact result and return the required aspect sentinel.",
            CliType: CliSelection.CodexCli,
            Model: "gpt-5.4-mini",
            ThinkingLevel: "high");
        var (workspace, _) = Workspace(
            "attempt-agent-aspect",
            sha,
            [command],
            24100,
            integrationRef: "refs/heads/main",
            codexCliBin: fakeCodex, deliveryRange: new(sha));

        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);

        var executed = Assert.Single(evidence.Commands);
        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal("remote", executed.ExecutionLocation);
        Assert.Equal("review-host", executed.HostId);
        Assert.Equal("review-executor", executed.ExecutorId);
        Assert.Equal("attempt-agent-aspect", executed.AttemptId);
        Assert.Equal(ReviewCommandKinds.AgentAspect, executed.ExecutionKind);
        Assert.Equal("gpt-5.4-mini", executed.Model);
        Assert.Equal("high", executed.ThinkingLevel);
        Assert.Equal(16, executed.InputTokens);
        Assert.Equal(8, executed.OutputTokens);
        Assert.Equal(5, executed.CacheReadTokens);
        Assert.True(executed.InputIncludesCached);
        Assert.Contains(evidence.Artifacts, artifact =>
            artifact.Sha256 == executed.StdoutSha256 && artifact.ContentBase64 is not null);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("pass", verdict.Status);
        var recheck = Assert.Single(verdict.FindingRechecks!);
        Assert.Equal("addressed", recheck.Disposition);
        Assert.Equal("README.md:1", recheck.Evidence);
        Assert.False(evidence.Workspace.DirtyAfter);
    }

    [Theory]
    [InlineData(true, "block")]
    [InlineData(true, "concerns")]
    [InlineData(false, "concerns")]
    public async Task Concept_fit_reads_large_delivery_files_or_reports_infrastructure(bool canRead, string status)
    {
        if (OperatingSystem.IsWindows()) return;
        const string branch = "task/concept-mismatch";
        var largeIndex = new string('x', 520_000) + "<a href='cards.md'>Implementation cards</a>";
        const string cardText = "Combine every slice into one card";
        await SeedSubjectBranchWithFileAsync(branch, "docs/concept/cards.md", cardText);
        var seed = Path.Combine(_root, "seed");
        // This linked file is unchanged relative to the reviewed merge base.
        await GitAsync(seed, "push", "origin", "HEAD:refs/heads/main");
        await File.WriteAllTextAsync(Path.Combine(seed, "docs/concept/index.html"), largeIndex);
        await File.WriteAllTextAsync(Path.Combine(seed, "docs/concept/workbench.json"), "{\"implementationTasks\":[\"cards.md\"]}");
        await GitAsync(seed, "add", "docs/concept");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "add linked data");
        await GitAsync(seed, "push", "origin", branch);
        var subjectSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        var capturedPrompt = Path.Combine(_root, "concept-review-prompt.txt");
        var fakeCodex = Path.Combine(_root, "fake-concept-review.sh");
        // Follow the frozen snapshot instructions if they reach the CLI.
        const string legacyPrompt = """
            # Aspect review: concept fit

            Review the delivered Concept Dossier against the current task brief. This is a
            read-only content review. The brief below is `prompt.md` as frozen in the
            ReviewSubject. The published Dossier snapshot below contains the index and its
            linked files after delivery. Judge completeness against that snapshot.

            Check each requirement the brief actually makes:

            - Every open decision has a stated recommendation.

            If the exact Dossier content is absent or truncated so a required check cannot
            be made, return `concerns` and name the missing evidence. Do not claim a pass.

            ## Project and card

            ## Current brief (`prompt.md`)

            Use one card per independently reviewable slice.

            ## Published Dossier

            docs/concept/index.html: linked file is missing.

            End with `[[TASK_DONE]]` on its own line. Do not edit files or run tools.
            """;
        var denied = canRead ? "" : "Read denied";
        var finding = status == "block" ? "Implementation cards contradict the brief."
            : "The Dossier specifies no retry when review material is unavailable.";
        await File.WriteAllTextAsync(fakeCodex, $$$"""
            #!/bin/sh
            cat > '{{{capturedPrompt}}}'
            if grep -Eq 'Do not edit files or run tools|name the missing evidence|Judge completeness against that snapshot' '{{{capturedPrompt}}}' ||
               ! grep -q 'classification=ReviewMaterialUnavailable' '{{{capturedPrompt}}}'; then
              printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"[[ASPECT_VERDICT: status=concerns; summary=The published Dossier snapshot is incomplete.; missing=Full index.html]]"}}'
            elif [ -n '{{{denied}}}' ]; then
              printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"[[ASPECT_VERDICT: status=concerns; classification=ReviewMaterialUnavailable; summary=Read denied.; missing=docs/concept/index.html]]"}}'
            elif grep -q 'one card per independently reviewable slice' '{{{capturedPrompt}}}' &&
               test "$(wc -c < docs/concept/index.html)" -eq {{{largeIndex.Length}}} &&
               grep -q "href='cards.md'" docs/concept/index.html &&
               grep -q 'cards.md' docs/concept/workbench.json &&
               grep -q 'Combine every slice into one card' docs/concept/cards.md; then
              printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"The Dossier contradicts the brief.\n[[ASPECT_VERDICT: status={{{status}}}; summary={{{finding}}}; evidence_checked=docs/concept/workbench.json and prompt.md; missing=one card per independently reviewable slice]]"}}'
            else
              printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"[[ASPECT_VERDICT: status=pass; summary=No contradiction found.]]"}}'
            fi
            """);
        File.SetUnixFileMode(fakeCodex,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = new ReviewCommandDto(
            "aspect-concept-fit", "concept-fit", "codex", [],
            TimeoutSeconds: 30,
            ExecutionKind: ReviewCommandKinds.AgentAspect,
            Prompt: legacyPrompt.ReplaceLineEndings("\r\n"),
            CliType: CliSelection.CodexCli,
            Model: "gpt-5.4-mini",
            ThinkingLevel: "high");
        var (workspace, _) = Workspace(
            "attempt-concept-fit", subjectSha, [command], 24108,
            resultRef: "refs/heads/task/concept-mismatch",
            integrationRef: "refs/heads/main",
            codexCliBin: fakeCodex);

        await workspace.PrepareAsync(null!, default);
        if (!canRead)
        {
            var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => workspace.ExecutePlanAsync(default));
            Assert.Equal("ReviewMaterialUnavailable", failure.Classification);
            Assert.Contains("docs/concept/index.html", failure.Message);
            Assert.Equal("ReviewInfra", failure.Evidence!.Outcome);
            Assert.Empty(failure.Evidence.Verdicts);
            return;
        }
        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal(status == "block" ? "ProductFailure" : "Pass", evidence.Outcome);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal(status, verdict.Status);
        Assert.Equal(finding, verdict.Summary);
        Assert.True(verdict.UsesDossierCheckout);
        var prompt = await File.ReadAllTextAsync(capturedPrompt);
        Assert.Contains("Every open decision has a stated recommendation.", prompt);
        Assert.Contains("End with `[[TASK_DONE]]` on its own line.", prompt);
        Assert.DoesNotContain(cardText, prompt);
        Assert.DoesNotContain(largeIndex, prompt);
        Assert.Contains("docs/concept/index.html:", prompt);
        Assert.Contains("diff characters omitted", prompt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "ReviewFlaky")]
    [Trait("Category", "MachineBound")]
    public async Task Codex_checkout_failure_requires_sandbox_confirmation(bool sandboxReady)
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginAsync();
        var fakeCodex = Path.Combine(_root, "fake-codex-checkout-read.sh");
        const string failure = "bwrap: loopback: Failed RTM_NEWADDR: Operation not permitted";
        await File.WriteAllTextAsync(fakeCodex, $$$"""
            #!/bin/sh
            if [ "$3" = sandbox ]; then
                if [ "$4" = --help ]; then
                    printf '%s\n' 'Usage: codex sandbox [OPTIONS] [COMMAND]...'
                    exit 0
                fi
                [ "$#" -eq 6 ] && [ "$4" = -- ] && [ "$5" = /bin/cat ] && [ "$6" = probe.txt ] || exit 64
                if [ "{{{(sandboxReady ? "yes" : "no")}}}" = yes ]; then
                    exec "$5" "$6"
                fi
                printf '%s\n' '{{{failure}}}' >&2
                exit 1
            fi
            [ "$1" = exec ] || exit 64
            case " $* " in *" --sandbox read-only "*) ;; *) exit 64 ;; esac
            printf '%s\n' '{"type":"item.completed","item":{"type":"command_execution","command":"cat README.md","exit_code":1,"aggregated_output":"{{{failure}}}"}}'
            printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"[[ASPECT_VERDICT: status=pass; summary=Reviewed README.md; evidence_checked=README.md; missing=none]]"}}'
            """);
        File.SetUnixFileMode(fakeCodex, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = new ReviewCommandDto("aspect-code-quality", "code-quality", "codex", [],
            ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Review the delivery.",
            CliType: "codex", Model: "gpt-5.4-mini");
        var (workspace, _) = Workspace("attempt-checkout-read", sha, [command], 24108,
            integrationRef: "refs/heads/main", codexCliBin: fakeCodex, deliveryRange: new(sha));
        await workspace.PrepareAsync(null!, default);

        if (sandboxReady)
        {
            var review = await workspace.ExecutePlanAsync(default);
            Assert.Equal("Pass", review.Outcome);
            Assert.Equal("pass", Assert.Single(review.Verdicts).Status);
            return;
        }

        var error = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => workspace.ExecutePlanAsync(default));

        Assert.Equal(ReviewCheckoutReadPolicy.FailureClassification, error.Classification);
        var evidence = Assert.Single(error.Evidence!.Commands);
        Assert.Contains(evidence.HostId!, error.Message);
        Assert.Contains(failure, error.Message);
        Assert.Equal("ReviewInfra", error.Evidence.Outcome);
    }

    [Theory]
    [InlineData(null, "pass", "Pass", null)]
    [InlineData("pass", "pass", "Pass", "pass")]
    [InlineData("block", "block", "ProductFailure", "concerns")]
    [InlineData("block", "pass", "Pass", "concerns")]
    [InlineData("unavailable", "pass", "Pass", "concerns")]
    public async Task Non_blocking_reviewer_reports_separately_from_the_primary_verdict(
        string? additionalReply, string primaryReply, string outcome, string? additionalStatus)
    {
        if (OperatingSystem.IsWindows()) return;
        var (baseSha, sha) = await SeedSubjectBranchAsync();
        var fakeCodex = Path.Combine(_root, "fake-codex-reviewers.sh");
        var calls = Path.Combine(_root, "reviewer-calls");
        await File.WriteAllTextAsync(fakeCodex, $$$"""
            #!/bin/sh
            prompt=$(cat)
            case "$prompt" in *product.txt*) ;; *) exit 125 ;; esac
            case "$*" in
              *gpt-6.2-sol*) model=gpt-6.2-sol; verdict={{{additionalReply ?? "unexpected"}}} ;;
              *) model=gpt-5.4-mini; verdict={{{primaryReply}}} ;;
            esac
            echo "$model" >> '{{{calls}}}'
            if [ "$verdict" = unavailable ]; then exit 125; fi
            printf '%s\n' "{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"[[ASPECT_VERDICT: status=$verdict; classification=review; summary=Reviewed by $model; evidence_checked=product.txt; missing=product.txt contract]]\"}}"
            """);
        File.SetUnixFileMode(fakeCodex, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var primary = new ReviewCommandDto("aspect-requirement-fit", "requirement-fit", "codex", [],
            ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Review the delivery.",
            CliType: "codex", Model: "gpt-5.4-mini");
        var command = additionalReply is null ? primary : primary with
        {
            NonBlockingReviewer = primary with { StepId = "aspect-requirement-fit-non-blocking", Model = "gpt-6.2-sol" },
        };
        var (workspace, _) = Workspace("attempt-reviewers", sha, [command], 24108,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main",
            codexCliBin: fakeCodex, deliveryRange: new(baseSha));
        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal(outcome, evidence.Outcome);
        Assert.Single(evidence.Commands);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal(primaryReply, verdict.Status);
        Assert.Equal(additionalStatus, verdict.NonBlockingReview?.Status);
        Assert.Equal(additionalReply is null ? ["gpt-5.4-mini"] : new[] { "gpt-5.4-mini", "gpt-6.2-sol" },
            await File.ReadAllLinesAsync(calls));
        if (additionalReply is "pass" or "block")
        {
            Assert.Equal("gpt-6.2-sol", verdict.NonBlockingReview!.Model);
            Assert.Equal("Reviewed by gpt-6.2-sol", verdict.NonBlockingReview.Summary);
            Assert.Equal("product.txt", verdict.NonBlockingReview.EvidenceChecked);
        }
    }

    // Serial aspects (parallelism 1): the run stops right after the second
    // checkpoint, so no other aspect was started. The parallel crash path is in
    // RemoteReviewAspectParallelismTests.
    [Fact]
    public async Task Restart_after_two_of_four_graded_aspects_resumes_without_rerunning_them()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginAsync();
        var invocationLog = Path.Combine(_root, "aspect-invocations.log");
        var fakeCodex = Path.Combine(_root, "checkpoint-codex.sh");
        await File.WriteAllTextAsync(
            fakeCodex,
            "#!/bin/sh\n"
            + $"printf 'aspect\\n' >> '{invocationLog}'\n"
            + "printf '%s\\n' '{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"Checkpointed verdict.\\\\n[[ASPECT_VERDICT: status=pass; summary=Checkpointed aspect passed.; evidence_checked=delivery diff; missing=none]]\"}}'\n");
        File.SetUnixFileMode(
            fakeCodex,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var commands = Enumerable.Range(1, 4)
            .Select(index => new ReviewCommandDto(
                $"aspect-{index}",
                $"aspect-{index}",
                "codex",
                [],
                TimeoutSeconds: 30,
                ExecutionKind: ReviewCommandKinds.AgentAspect,
                Prompt: $"Grade aspect {index}.",
                CliType: CliSelection.CodexCli,
                Model: "gpt-5.4-mini",
                ThinkingLevel: "high"))
            .ToArray();
        var (workspace, _) = Workspace(
            "attempt-checkpoint-resume",
            sha,
            commands,
            24120,
            integrationRef: "refs/heads/main",
            codexCliBin: fakeCodex,
            reviewAspectParallelism: 1, deliveryRange: new(sha));
        await workspace.PrepareAsync(null!, default);

        ReviewExecutionCheckpoint? saved = null;
        await Assert.ThrowsAsync<StopAfterCheckpointException>(() => workspace.ExecutePlanAsync(
            default,
            resume: null,
            checkpoint: (progress, _) =>
            {
                saved = progress;
                if (progress.CompletedStepIds.Count == 2)
                    throw new StopAfterCheckpointException();
                return Task.CompletedTask;
            }));

        Assert.NotNull(saved);
        Assert.Equal(2, saved!.Verdicts?.Count);
        var evidence = await workspace.ExecutePlanAsync(default, saved, checkpoint: null);

        Assert.Equal(4, evidence.Commands.Count);
        Assert.Equal(4, evidence.Verdicts.Count);
        Assert.Equal(4, File.ReadAllLines(invocationLog).Length);
        Assert.Equal(4, evidence.Commands.Select(command => command.StepId).Distinct().Count());
    }

    private sealed class StopAfterCheckpointException : Exception;

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    public async Task Fixture_delivery_docs_change_is_present_in_every_aspect_input(
        bool contained, bool blocking, bool restartAfterAspect)
    {
        if (OperatingSystem.IsWindows()) return;
        const string documentationPath = "docs/system/domains/review.md";
        var (baselineSha, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/review-material",
            documentationPath,
            "# Review\n\nThe delivery diff is authoritative.\n");
        var seed = Path.Combine(_root, "seed");
        await File.WriteAllTextAsync(Path.Combine(seed, "one.txt"), "one");
        await File.WriteAllTextAsync(Path.Combine(seed, "two.txt"), "two");
        await GitAsync(seed, "add", "one.txt", "two.txt");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "complete delivery");
        subjectSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        await GitAsync(seed, "push", "origin", "task/review-material");
        if (contained) await GitAsync(seed, "push", "origin", "HEAD:refs/heads/main");
        var promptCapture = Path.Combine(_root, "aspect-prompt.txt");
        var fakeCodex = Path.Combine(_root, "capture-codex.sh");
        var verdict = blocking
            ? "[[ASPECT_VERDICT: status=block; summary=Missing response field.; evidence_checked=docs/system/domains/review.md:1; missing=Document the response field]]"
            : "[[ASPECT_VERDICT: status=pass; summary=Verified the delivery.]]";
        await File.WriteAllTextAsync(
            fakeCodex,
            $$$"""
            #!/bin/sh
            cat > '{{{promptCapture}}}'
            printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"Checked the documentation diff.\n{{{verdict}}}"}}'
            """);
        File.SetUnixFileMode(
            fakeCodex,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = new ReviewCommandDto(
            "aspect-documentation-impact",
            "documentation-impact",
            "codex",
            [],
            TimeoutSeconds: 30,
            ExecutionKind: ReviewCommandKinds.AgentAspect,
            Prompt: "Review documentation impact.",
            CliType: CliSelection.CodexCli,
            Model: "gpt-5.4-mini",
            ThinkingLevel: "high");
        RemoteReviewWorkspace CreateWorkspace() => Workspace(
            "attempt-doc-material",
            subjectSha,
            [command],
            24110,
            resultRef: "refs/heads/task/review-material",
            integrationRef: "refs/heads/main",
            codexCliBin: fakeCodex, deliveryRange: new ReviewDeliveryRange(baselineSha, "original-review", baselineSha)).Workspace;

        var workspace = CreateWorkspace();
        await workspace.PrepareAsync(null!, default);
        ReviewExecutionEvidence evidence;
        if (restartAfterAspect)
        {
            string? saved = null;
            await Assert.ThrowsAsync<StopAfterCheckpointException>(() => workspace.ExecutePlanAsync(
                default, resume: null, checkpoint: (progress, _) =>
                {
                    saved = JsonSerializer.Serialize(progress);
                    throw new StopAfterCheckpointException();
                }));
            Assert.NotNull(saved);
            var checkpoint = JsonSerializer.Deserialize<ReviewExecutionCheckpoint>(saved);
            Assert.NotNull(checkpoint);
            Assert.Single(checkpoint.Commands!);
            File.Delete(fakeCodex);
            var restarted = CreateWorkspace();
            await restarted.AdoptPreparedAsync(default, relaunched: true);
            evidence = await restarted.ExecutePlanAsync(default, checkpoint, checkpoint: null);
        }
        else
        {
            evidence = await workspace.ExecutePlanAsync(default);
        }
        var prompt = await File.ReadAllTextAsync(promptCapture);

        Assert.Equal(blocking ? "ProductFailure" : "Pass", evidence.Outcome);
        string[] expectedPaths = [documentationPath, "one.txt", "two.txt"];
        Assert.Equal(expectedPaths, evidence.Workspace.ReviewedPaths);
        if (contained)
        {
            Assert.Empty(evidence.Workspace.ChangedPaths!);
            Assert.Equal(expectedPaths, evidence.Workspace.DeliveryChangedPaths);
        }
        else
        {
            Assert.Equal(expectedPaths, evidence.Workspace.ChangedPaths);
            Assert.Null(evidence.Workspace.DeliveryChangedPaths);
        }
        Assert.Contains($"- Target merge base: `{(contained ? subjectSha : baselineSha)}`", prompt);
        Assert.Contains($"- Delivery base: `{baselineSha}`", prompt);
        Assert.Contains($"- Target contains the result: {(contained ? "yes" : "no")}", prompt);
        Assert.Contains("- Changed files: 3", prompt);
        Assert.Contains("- `one.txt`", prompt);
        Assert.Contains("- `two.txt`", prompt);
        Assert.Contains("failure reproduced on the baseline alone", prompt);
        Assert.Equal(contained ? subjectSha : baselineSha, evidence.Workspace.MergeBaseSha);
        Assert.Contains($"- `{documentationPath}`", prompt, StringComparison.Ordinal);
        Assert.Contains("+# Review", prompt, StringComparison.Ordinal);
        Assert.Contains("### Unified diff", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("missing")]
    [InlineData("unreachable")]
    [InlineData("wrong-reviewed-base")]
    public async Task Contained_material_distinguishes_a_verified_empty_range_from_missing_proof(string source)
    {
        var (parent, result) = await SeedSubjectBranchAsync();
        await GitAsync(Path.Combine(_root, "seed"), "push", "origin", "HEAD:refs/heads/main");
        var range = source switch
        {
            "empty" => new ReviewDeliveryRange(result),
            "wrong-reviewed-base" => new ReviewDeliveryRange(parent, "prior", result),
            "unreachable" => new ReviewDeliveryRange(new string('9', 40)),
            _ => null,
        };
        var (workspace, _) = Workspace("contained", result, [], 24112,
            integrationRef: "refs/heads/main", deliveryRange: range);
        await workspace.PrepareAsync(null!, default);
        if (source == "empty")
        {
            var material = await workspace.BuildReviewMaterialAsync(10, 100, default);
            Assert.Contains("- Changed files: 0", material);
            Assert.Contains("_No changed files._", material);
        }
        else
        {
            var error = await Assert.ThrowsAsync<ReviewInfrastructureException>(() =>
                workspace.BuildReviewMaterialAsync(10, 100, default));
            Assert.Equal(ReviewDeliveryRange.Unavailable, error.Classification);
            Assert.Contains("Original delivery range unavailable", error.Message);
        }
    }

    [Fact]
    public async Task Review_material_emits_explicit_truncation_note_when_budget_is_exceeded()
    {
        var (_, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/truncated-material",
            "docs/large.md",
            string.Join('\n', Enumerable.Range(1, 30).Select(index => $"line {index}")));
        var (workspace, _) = Workspace(
            "attempt-truncated-material",
            subjectSha,
            [new ReviewCommandDto("verify", "build-tests", "git", ["status", "--short"])],
            24120,
            resultRef: "refs/heads/task/truncated-material",
            integrationRef: "refs/heads/main");

        await workspace.PrepareAsync(null!, default);
        var material = await workspace.BuildReviewMaterialAsync(10, 5, default);

        Assert.Contains("diff truncated at 1 files/5 lines", material, StringComparison.Ordinal);
        Assert.Contains("budget 10 files/5 lines", material, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Review_material_from_the_producer_object_is_byte_identical_to_the_fallback()
    {
        var (baselineSha, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/source-facts-material",
            "docs/material.md",
            string.Join('\n', Enumerable.Range(1, 12).Select(index => $"material line {index}")));
        var facts = new FakeSourceFactsClient();
        var (fallbackWorkspace, subject) = Workspace(
            "attempt-material-fallback", subjectSha,
            [new ReviewCommandDto("verify", "build-tests", "git", ["status", "--short"])],
            24130, resultRef: "refs/heads/task/source-facts-material", integrationRef: "refs/heads/main",
            sourceFacts: facts);
        await fallbackWorkspace.PrepareAsync(null!, default);

        // No object yet: the review runs the local diff, records the miss as a
        // demand and reports a fallback read.
        var fallback = await fallbackWorkspace.BuildReviewMaterialAsync(
            ReviewMaterialFiles, ReviewMaterialLines, default);
        var demand = Assert.Single(facts.Demands).Request;
        Assert.Equal((SourceFactKinds.Diff, "review-material-miss", baselineSha, subjectSha),
            (demand.Kind, demand.Reason, demand.BaseSha, demand.HeadSha));
        Assert.Equal(SourceReviewMaterialSources.Fallback, Assert.Single(facts.Reads).Report.Source);
        Assert.Equal("object-missing", facts.Reads[0].Report.MissReason);

        // The producer runs on another checkout whose Git configuration would
        // change plain diff output: prefixes, abbreviation length and colour.
        var seed = Path.Combine(_root, "seed");
        await GitAsync(seed, "config", "diff.noprefix", "true");
        await GitAsync(seed, "config", "diff.mnemonicPrefix", "true");
        await GitAsync(seed, "config", "core.abbrev", "12");
        await GitAsync(seed, "config", "color.ui", "always");
        await GitAsync(seed, "fetch", "origin");
        var producer = new AgentRunner.SourceFacts.SourceFactsProducer(facts, "producer-host:1", _ => { });
        var published = await producer.PublishHandoffAsync(
            subject.RepositoryId, seed, subjectSha, baselineSha, "main", null, default);
        Assert.True(published.Published);

        var (objectWorkspace, _) = Workspace(
            "attempt-material-object", subjectSha,
            [new ReviewCommandDto("verify", "build-tests", "git", ["status", "--short"])],
            24140, resultRef: "refs/heads/task/source-facts-material", integrationRef: "refs/heads/main",
            sourceFacts: facts);
        await objectWorkspace.PrepareAsync(null!, default);
        var fromObject = await objectWorkspace.BuildReviewMaterialAsync(
            ReviewMaterialFiles, ReviewMaterialLines, default);

        Assert.Equal(SourceReviewMaterialSources.Object, facts.Reads[^1].Report.Source);
        Assert.Single(facts.Demands);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(fallback), System.Text.Encoding.UTF8.GetBytes(fromObject));
        Assert.Contains("+material line 12", fromObject, StringComparison.Ordinal);
    }

    private const int ReviewMaterialFiles = 200;
    private const int ReviewMaterialLines = 12_000;

    [Fact]
    public async Task Node_fixture_without_node_modules_prepares_before_angular_style_build()
    {
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["frontend/package.json"] = """
                {
                  "name": "remote-review-node",
                  "version": "1.0.0",
                  "scripts": { "build": "ng build" },
                  "devDependencies": { "fixture-cli": "file:fixture-cli" }
                }
                """,
            ["frontend/package-lock.json"] = """
                {
                  "name": "remote-review-node",
                  "version": "1.0.0",
                  "lockfileVersion": 3,
                  "requires": true,
                  "packages": {
                    "": { "name": "remote-review-node", "version": "1.0.0", "devDependencies": { "fixture-cli": "file:fixture-cli" } },
                    "fixture-cli": { "name": "fixture-cli", "version": "1.0.0", "bin": { "ng": "index.js" } },
                    "node_modules/fixture-cli": { "resolved": "fixture-cli", "link": true }
                  }
                }
                """,
            ["frontend/fixture-cli/package.json"] = """
                { "name": "fixture-cli", "version": "1.0.0", "bin": { "ng": "index.js" } }
                """,
            ["frontend/fixture-cli/index.js"] = "#!/usr/bin/env node\nconsole.log('angular-build=ready');\n",
        });
        var preparation = new ReviewPreparationCommandDto(
            "prepare-1",
            PosixShell.RequirePath(),
            ["-c", "npm ci"],
            "frontend",
            DependencyScopes:
            [
                new ReviewDependencyScopeDto("frontend", ["package-lock.json"]),
            ]);
        var (workspace, _) = Workspace(
            "attempt-node-prepare",
            sha,
            [new ReviewCommandDto(
                "verify-node",
                "build-tests",
                PosixShell.RequirePath(),
                ["-c", "npm --prefix frontend run build"],
                TimeoutSeconds: 120)],
            24004,
            preparation: [preparation],
            preserveGlobs: ["frontend/node_modules", "frontend/.angular"]);

        await workspace.PrepareAsync(null!, default);
        Assert.False(Directory.Exists(Path.Combine(workspace.RepositoryPath, "frontend", "node_modules")));
        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Collection(evidence.Commands,
            install =>
            {
                Assert.Equal("preparation", install.Phase);
                Assert.Equal("candidate", install.WorkspaceRole);
                Assert.Equal(0, install.ExitCode);
                Assert.False(install.DependencyCacheHit);
            },
            verify =>
            {
                Assert.Equal("verification", verify.Phase);
                Assert.Equal(0, verify.ExitCode);
            });
        Assert.False(evidence.Workspace.DirtyAfter);
    }

    [Fact]
    public async Task Candidate_and_baseline_run_the_same_preparation_contract()
    {
        var (baselineSha, subjectSha) = await SeedSubjectBranchAsync();
        var preparation = new ReviewPreparationCommandDto(
            "prepare-1",
            PosixShell.RequirePath(),
            ["-c", "mkdir -p node_modules && printf ready > node_modules/prepared"],
            DependencyScopes:
            [
                new ReviewDependencyScopeDto("", []),
            ]);
        var command = new ReviewCommandDto(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "test -f node_modules/prepared || exit 127; if grep -q subject product.txt; then exit 1; fi; printf 'Total tests: 1\\n'"],
            CompareToBaseline: true);
        var (workspace, _) = Workspace(
            "attempt-symmetry",
            subjectSha,
            [command],
            24006,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main",
            preparation: [preparation],
            preserveGlobs: ["node_modules"]);

        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        var preparationEvidence = evidence.Commands
            .Where(item => item.Phase == "preparation")
            .ToArray();
        Assert.Contains(preparationEvidence, item => item.WorkspaceRole == "candidate");
        Assert.Contains(preparationEvidence, item =>
            item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
        Assert.All(preparationEvidence, item => Assert.Equal(0, item.ExitCode));
    }

    [Fact]
    public async Task Red_backend_comparison_keeps_frontend_dependencies_for_later_candidate_command()
    {
        if (OperatingSystem.IsWindows()) return;
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["frontend/package-lock.json"] = "lock-v1",
            [".gitignore"] = "frontend/node_modules/\nfrontend/.nm-state\n",
        });
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var preparation = new ReviewPreparationCommandDto(
            "prepare-frontend", PosixShell.RequirePath(),
            ["-c", "mkdir -p node_modules/.bin && printf '#!/bin/sh\nexit 0\n' > node_modules/.bin/ng && chmod +x node_modules/.bin/ng"],
            "frontend",
            DependencyScopes: [new ReviewDependencyScopeDto("frontend", ["package-lock.json"])],
            CoveredByDependencyScopes: true);
        var commands = new[]
        {
            new ReviewCommandDto("verify-3", "build-tests", PosixShell.RequirePath(),
                ["-c", "printf '  Failed Example.Tests.Sample.Fails [1 ms]\\n'; exit 1"],
                CompareToBaseline: true),
            new ReviewCommandDto("verify-6", "build-tests", PosixShell.RequirePath(),
                ["-c", "frontend/node_modules/.bin/ng"], CompareToBaseline: true,
                BaselineMode: ReviewBaselineModes.ExitStatus),
        };
        var logs = new List<string>();
        var (workspace, _) = Workspace("attempt-red-backend-frontend", subjectSha, commands, 24007,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main",
            preparation: [preparation], preserveGlobs: ["frontend/node_modules"], log: logs.Add);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal(0, Assert.Single(evidence.Commands, item =>
            item.StepId == "verify-6" && item.WorkspaceRole == "candidate").ExitCode);
        Assert.Contains(evidence.Commands, item => item.StepId == "prepare-frontend"
            && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("invalidated scope=frontend after step=verify-3", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("state=workspace-removed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Package_without_lockfile_skips_install_and_verifies()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["frontend/package.json"] = """{"name":"no-lock","version":"1.0.0","scripts":{"build":"true"}}""",
        });
        var plan = GatePreparationPlanner.PlanWithSkips(Path.Combine(_root, "seed"), null,
            [new VerifyCommand(VerifyEcosystem.Node, VerifyCommandKind.Build, "frontend", "npm run build")]);
        Assert.Empty(plan.Commands);
        var skip = Assert.Single(plan.Skips);
        Assert.Equal("frontend", skip.WorkingSubdir);
        Assert.Equal("no-tracked-lockfile", skip.Reason);

        var command = new ReviewCommandDto("verify-no-lock", "build-tests", PosixShell.RequirePath(),
            ["-c", "test -f frontend/package.json && test ! -e frontend/node_modules"]);
        var (workspace, _) = Workspace("no-lock-package", sha, [command], 24035);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.DoesNotContain(evidence.Commands, item => item.Phase == "preparation");
    }

    [Fact]
    public async Task Empty_lockfile_scope_is_prepared_without_node_modules()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["frontend/package.json"] = """{"name":"empty-lock","version":"1.0.0","scripts":{"build":"true"}}""",
            ["frontend/package-lock.json"] = """{"name":"empty-lock","version":"1.0.0","lockfileVersion":3,"packages":{"":{"name":"empty-lock","version":"1.0.0"}}}""",
            [".gitignore"] = "frontend/.nm-state\nfrontend/node_modules/\n",
        });
        var preparation = new ReviewPreparationCommandDto("prepare-empty", PosixShell.RequirePath(),
            ["-c", "true"], "frontend",
            DependencyScopes: [new ReviewDependencyScopeDto("frontend", ["package-lock.json"])],
            CoveredByDependencyScopes: true);
        var commands = new[]
        {
            new ReviewCommandDto("verify-empty-1", "build-tests", PosixShell.RequirePath(),
                ["-c", "test ! -e frontend/node_modules"]),
            new ReviewCommandDto("verify-empty-2", "build-tests", PosixShell.RequirePath(),
                ["-c", "test ! -e frontend/node_modules"]),
        };
        var (workspace, _) = Workspace("empty-lock-package", sha, commands, 24036,
            preparation: [preparation]);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(2, evidence.Commands.Count(item => item.Phase == "verification"));
        Assert.Single(evidence.Commands, item => item.StepId == "prepare-empty");
    }

    [Fact]
    public async Task Lost_dependency_that_cannot_be_reprepared_names_scope_and_removing_step()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["frontend/package-lock.json"] = "lock-v1",
            [".gitignore"] = "frontend/node_modules/\nfrontend/.nm-state\nfrontend/installed-once\n",
        });
        var preparation = new ReviewPreparationCommandDto("prepare-frontend", PosixShell.RequirePath(),
            ["-c", "if test -f installed-once; then exit 9; fi; mkdir -p node_modules; touch installed-once"],
            "frontend", DependencyScopes: [new ReviewDependencyScopeDto("frontend", ["package-lock.json"])],
            CoveredByDependencyScopes: true);
        var commands = new[]
        {
            new ReviewCommandDto("verify-removes", "build-tests", PosixShell.RequirePath(),
                ["-c", "rm -rf frontend/node_modules"]),
            new ReviewCommandDto("verify-needs-deps", "build-tests", PosixShell.RequirePath(),
                ["-c", "test -d frontend/node_modules"]),
        };
        var (workspace, _) = Workspace("attempt-lost-deps", sha, commands, 24008,
            preparation: [preparation], preserveGlobs: ["frontend/node_modules"]);
        await workspace.PrepareAsync(null!, default);

        var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("DependencyDirectoryMissing", failure.Classification);
        Assert.Contains("frontend", failure.Message, StringComparison.Ordinal);
        Assert.Contains("verify-removes", failure.Message, StringComparison.Ordinal);
        Assert.Contains("verify-needs-deps", failure.Message, StringComparison.Ordinal);
        Assert.Equal("ReviewInfra", failure.Evidence?.Outcome);
    }

    [Fact]
    public async Task Missing_directory_before_candidate_command_is_prepared_again_with_evidence()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["frontend/package-lock.json"] = "lock-v1",
            [".gitignore"] = "frontend/node_modules/\nfrontend/.nm-state\n",
        });
        var preparation = new ReviewPreparationCommandDto("prepare-frontend", PosixShell.RequirePath(),
            ["-c", "mkdir -p node_modules && touch node_modules/ready"], "frontend",
            DependencyScopes: [new ReviewDependencyScopeDto("frontend", ["package-lock.json"])],
            CoveredByDependencyScopes: true);
        var commands = new[]
        {
            new ReviewCommandDto("verify-removes", "build-tests", PosixShell.RequirePath(),
                ["-c", "rm -rf frontend/node_modules"]),
            new ReviewCommandDto("verify-needs-deps", "build-tests", PosixShell.RequirePath(),
                ["-c", "test -f frontend/node_modules/ready"]),
        };
        var (workspace, _) = Workspace("attempt-reprepare-deps", sha, commands, 24009,
            preparation: [preparation], preserveGlobs: ["frontend/node_modules"]);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(0, Assert.Single(evidence.Commands, item =>
            item.StepId == "verify-needs-deps").ExitCode);
        Assert.Contains(evidence.Commands, item => item.StepId == "prepare-frontend"
            && item.WorkspaceRole == "candidate"
            && item.DependencyCache?.Any(scope => scope.Reason == "deps-dir-missing" && scope.InstallRan) == true);
    }

    [Fact]
    public async Task Dependency_cache_reuses_unchanged_lock_and_reinstalls_after_digest_change()
    {
        var counter = Path.Combine(_root, "install-counter.txt");
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["package-lock.json"] = "lock-v1",
            [".gitignore"] = "node_modules/\n.nm-state\n",
        });
        var shell = $"mkdir -p node_modules && printf x >> '{counter}'";
        var preparation = new ReviewPreparationCommandDto(
            "prepare-1",
            PosixShell.RequirePath(),
            ["-c", shell],
            DependencyScopes:
            [
                new ReviewDependencyScopeDto("", ["package-lock.json"]),
            ],
            CoveredByDependencyScopes: true);
        var verify = new ReviewCommandDto(
            "verify",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "test -d node_modules"]);

        async Task<ReviewExecutionEvidence> RunAsync(string attempt, string revision)
        {
            var (workspace, _) = Workspace(
                attempt,
                revision,
                [verify],
                24010,
                resultRef: revision,
                preparation: [preparation],
                preserveGlobs: ["node_modules"]);
            await workspace.PrepareAsync(null!, default);
            return await workspace.ExecutePlanAsync(default);
        }

        var cold = await RunAsync("cache-cold", sha);
        var warm = await RunAsync("cache-warm", sha);
        var seed = Path.Combine(_root, "seed");
        await File.WriteAllTextAsync(Path.Combine(seed, "package-lock.json"), "lock-v2");
        await GitAsync(seed, "add", "package-lock.json");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "change lock");
        await GitAsync(seed, "push", "origin", "main");
        var changedSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        var changed = await RunAsync("cache-changed", changedSha);

        Assert.False(cold.Commands[0].DependencyCacheHit);
        Assert.True(warm.Commands[0].DependencyCacheHit);
        Assert.Contains(changed.Commands[0].DependencyCache!, item => item.Reason == "lock-changed");
        Assert.Equal(2, (await File.ReadAllTextAsync(counter)).Length);
    }

    /// <summary>
    /// AGT-3748: a review whose dependencies came from the cache fails with a
    /// missing tool. The entry is quarantined once, the report names it, the
    /// outcome stays infrastructure, and the next review prepares fresh.
    /// </summary>
    [Fact]
    public async Task Missing_tool_from_a_restored_entry_quarantines_it_and_the_next_review_reinstalls()
    {
        var counter = Path.Combine(_root, "install-counter.txt");
        var broken = Path.Combine(_root, "tool-broken.flag");
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["package-lock.json"] = "lock-v1",
            [".gitignore"] = "node_modules/\n.nm-state\n",
        });
        var preparation = new ReviewPreparationCommandDto(
            "prepare-1",
            PosixShell.RequirePath(),
            ["-c", $"mkdir -p node_modules/.bin node_modules/fixture-a && touch node_modules/.bin/fixture-tool && printf x >> '{counter}'"],
            DependencyScopes:
            [
                new ReviewDependencyScopeDto("", ["package-lock.json"]),
            ],
            CoveredByDependencyScopes: true);
        var verify = new ReviewCommandDto(
            "verify-3",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", $"if [ -f '{broken}' ]; then echo 'Error [ERR_MODULE_NOT_FOUND]' >&2; exit 127; fi"]);

        async Task<(RemoteReviewWorkspace Workspace, Func<Task<ReviewExecutionEvidence>> Run)> CreateAsync(string attempt)
        {
            var (workspace, _) = Workspace(
                attempt,
                sha,
                [verify],
                24021,
                preparation: [preparation],
                preserveGlobs: ["node_modules"]);
            await workspace.PrepareAsync(null!, default);
            return (workspace, () => workspace.ExecutePlanAsync(default));
        }

        var (cold, runCold) = await CreateAsync("quarantine-cold");
        Assert.Equal("Pass", (await runCold()).Outcome);

        await File.WriteAllTextAsync(broken, "1");
        var (_, runWarm) = await CreateAsync("quarantine-warm");
        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => runWarm());
        var entryRoot = DependencyCacheSession.CachePath(
            cold.DependencyCacheRoot, TaskServerClient.RepositoryIdentity(_origin)!, "candidate");
        var quarantined = Assert.Single(Directory.EnumerateDirectories(
            Path.Combine(entryRoot, DependencyCacheSession.QuarantineDirectoryName)));

        Assert.Equal("ToolUnavailable", exception.Classification);
        Assert.Equal("ReviewInfra", exception.Evidence!.Outcome);
        Assert.Contains($"quarantinedCacheEntry={quarantined}", exception.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(quarantined, "node_modules", ".bin", "fixture-tool")));
        Assert.False(Directory.Exists(Path.Combine(entryRoot, "content")));

        File.Delete(broken);
        var (_, runNext) = await CreateAsync("quarantine-next");
        var next = await runNext();
        Assert.Equal("Pass", next.Outcome);
        Assert.False(Assert.Single(next.Commands, item => item.Phase == "preparation").DependencyCacheHit);
        Assert.Equal(2, (await File.ReadAllTextAsync(counter)).Length);
        Assert.Single(Directory.EnumerateDirectories(
            Path.Combine(entryRoot, DependencyCacheSession.QuarantineDirectoryName)));
    }

    /// <summary>
    /// AGT-3429 rule: a dependency-cache hit proves only that each lockfile
    /// scope still matches. It may skip a preparation command only when the plan
    /// marks that command as covered by its scopes; an opaque build-profile
    /// install, which may also run <c>dotnet restore</c>, runs on every attempt.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task Cache_hit_skips_only_a_preparation_command_its_lockfile_scopes_cover(
        bool covered,
        int expectedInstalls)
    {
        var counter = Path.Combine(_root, "install-counter.txt");
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["package-lock.json"] = "lock-v1",
            [".gitignore"] = "node_modules/\n.nm-state\n",
        });
        var preparation = new ReviewPreparationCommandDto(
            "prepare-1",
            PosixShell.RequirePath(),
            ["-c", $"mkdir -p node_modules && printf x >> '{counter}'"],
            DependencyScopes:
            [
                new ReviewDependencyScopeDto("", ["package-lock.json"]),
            ],
            CoveredByDependencyScopes: covered);
        var verify = new ReviewCommandDto(
            "verify",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "test -d node_modules"]);

        async Task<ReviewExecutionEvidence> RunAsync(string attempt)
        {
            var (workspace, _) = Workspace(
                attempt,
                sha,
                [verify],
                24020,
                preparation: [preparation],
                preserveGlobs: ["node_modules"]);
            await workspace.PrepareAsync(null!, default);
            return await workspace.ExecutePlanAsync(default);
        }

        await RunAsync("cover-cold");
        var warm = await RunAsync("cover-warm");

        var install = Assert.Single(warm.Commands, item => item.Phase == "preparation");
        Assert.Equal("Pass", warm.Outcome);
        Assert.All(install.DependencyCache!, item => Assert.Equal("hit", item.State));
        Assert.Equal(covered, install.DependencyCacheHit);
        Assert.All(install.DependencyCache!, item => Assert.Equal(!covered, item.InstallRan));
        Assert.Equal(expectedInstalls, (await File.ReadAllTextAsync(counter)).Length);
    }

    /// <summary>
    /// AGT-3429 fault 1: <c>NUGET_PACKAGES</c> pointed into the attempt, the
    /// dependency cache preserved <c>**/obj</c>, and the second attempt's cache
    /// hit restored a <c>project.assets.json</c> naming a package folder that
    /// was deleted with the first attempt (NETSDK1064 on
    /// <c>dotnet build --no-restore</c>). The fixture restore writes the package
    /// folder into the assets file exactly as NuGet does; the fixture build
    /// fails the same way NuGet does when that folder is gone.
    /// </summary>
    [Fact]
    public async Task Second_attempt_cache_hit_finds_the_package_folder_its_cached_assets_file_names()
    {
        var counter = Path.Combine(_root, "restore-counter.txt");
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["package-lock.json"] = "lock-v1",
            ["src/App.csproj"] = "<Project />",
            [".gitignore"] = "node_modules/\n.nm-state\nobj/\n",
        });
        var restore = """
            mkdir -p node_modules src/obj "$NUGET_PACKAGES/humanizer.core/3.0.10" &&
            touch "$NUGET_PACKAGES/humanizer.core/3.0.10/.nupkg.metadata" &&
            printf '{"packageFolders":{"%s/":{}}}' "$NUGET_PACKAGES" > src/obj/project.assets.json &&
            printf x >> 'COUNTER'
            """.Replace("COUNTER", counter, StringComparison.Ordinal);
        var build = """
            folder=$(sed -e 's/.*"packageFolders":{"//' -e 's/\/":.*//' src/obj/project.assets.json)
            if [ ! -f "$folder/humanizer.core/3.0.10/.nupkg.metadata" ]; then
              echo 'error NETSDK1064: Package Humanizer.Core, version 3.0.10 was not found.' >&2
              exit 1
            fi
            """;
        var preparation = new ReviewPreparationCommandDto(
            "prepare-1",
            PosixShell.RequirePath(),
            ["-c", restore],
            DependencyScopes:
            [
                new ReviewDependencyScopeDto("", ["package-lock.json"]),
            ],
            CoveredByDependencyScopes: true);
        var verify = new ReviewCommandDto(
            "verify-build",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", build]);

        async Task<(RemoteReviewWorkspace Workspace, ReviewExecutionEvidence Evidence)> RunAsync(string attempt)
        {
            var (workspace, _) = Workspace(
                attempt,
                sha,
                [verify],
                24022,
                preparation: [preparation],
                preserveGlobs: ["node_modules", "**/obj"]);
            await workspace.PrepareAsync(null!, default);
            var evidence = await workspace.ExecutePlanAsync(default);
            Assert.True(await workspace.CleanupAsync(attempt));
            return (workspace, evidence);
        }

        var (first, cold) = await RunAsync("nuget-cold");
        var (second, warm) = await RunAsync("nuget-warm");

        Assert.Equal("Pass", cold.Outcome);
        Assert.Equal("Pass", warm.Outcome);
        Assert.True(Assert.Single(warm.Commands, item => item.Phase == "preparation").DependencyCacheHit);
        Assert.Equal(1, (await File.ReadAllTextAsync(counter)).Length);
        Assert.Equal(first.NuGetPackagesPath, second.NuGetPackagesPath);
        Assert.False(Directory.Exists(first.AttemptRoot));

        var cachedAssets = Path.Combine(
            DependencyCacheSession.CachePath(
                second.DependencyCacheRoot,
                TaskServerClient.RepositoryIdentity(_origin)!,
                "candidate"),
            "content", "src", "obj", "project.assets.json");
        var packageFolder = (await File.ReadAllTextAsync(cachedAssets))
            .Split("\"packageFolders\":{\"", 2)[1]
            .Split("\"", 2)[0];
        Assert.Equal(second.NuGetPackagesPath + "/", packageFolder);
        Assert.True(Directory.Exists(Path.Combine(packageFolder, "humanizer.core", "3.0.10")));
    }

    /// <summary>
    /// AGT-3429 fault 2: <c>TMPDIR</c> under the attempt directory left no room
    /// for Chrome's <c>$TMPDIR/org.chromium.Chromium.XXXXXX/SingletonSocket</c>
    /// and Karma's ChromeHeadless could not start. Measured with the longest
    /// namespace shape the Task Server issues (32-hex attempt id, largest fence)
    /// and a full 64-hex command hash, on the production temp base.
    /// </summary>
    [Fact]
    public void Longest_attempt_temp_paths_leave_room_for_a_chrome_singleton_socket()
    {
        var (workspace, _) = Workspace(
            "review_" + new string('f', 32),
            new string('a', 40),
            [],
            24024,
            fence: long.MaxValue,
            productionTempBase: true);
        var commandHash = new string('e', 64);
        var temps = new[]
        {
            workspace.TempPath,
            workspace.BaselineTempPath(commandHash),
            workspace.BaselineTempPath("clean-" + commandHash),
        };

        foreach (var temp in temps)
        {
            var socket = Path.Combine(temp, "org.chromium.Chromium.PJ3y8e", "SingletonSocket");
            var bytes = System.Text.Encoding.UTF8.GetByteCount(socket);
            Assert.True(
                bytes < ReviewAttemptTemp.UnixSocketPathLimit,
                $"{socket} uses {bytes} of {ReviewAttemptTemp.UnixSocketPathLimit} bytes");
            Assert.True(ReviewTempResidue.IsInside(temp, workspace.TempRoot));
        }
        Assert.Equal(temps.Length, temps.Distinct(StringComparer.Ordinal).Count());
        Assert.StartsWith(ReviewAttemptTemp.DefaultBase(), workspace.TempRoot, StringComparison.Ordinal);
    }

    [Fact]
    public void Chrome_style_singleton_socket_binds_in_the_longest_baseline_temp()
    {
        if (OperatingSystem.IsWindows()) return;
        var (workspace, _) = Workspace(
            "review_" + new string('f', 32),
            new string('a', 40),
            [],
            24025,
            fence: long.MaxValue,
            productionTempBase: true);
        ReviewAttemptTemp.Ensure(workspace.TempRoot, workspace.AttemptRoot, mustBeNew: true);
        try
        {
            var singleton = Path.Combine(
                workspace.BaselineTempPath(new string('e', 64)),
                "org.chromium.Chromium.PJ3y8e");
            Directory.CreateDirectory(singleton);
            var socketPath = Path.Combine(singleton, "SingletonSocket");
            using var socket = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.Unix,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Unspecified);

            socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(socketPath));

            Assert.True(File.Exists(socketPath));
        }
        finally
        {
            Assert.True(ReviewAttemptTemp.Remove(workspace.TempRoot));
        }
    }

    [Fact]
    public async Task Attempt_temp_root_lives_outside_the_attempt_and_is_removed_with_it()
    {
        var sha = await SeedOriginAsync();
        var (workspace, _) = Workspace("attempt-temp-cleanup", sha, [], 24026);

        await workspace.PrepareAsync(null!, default);

        Assert.True(Directory.Exists(workspace.TempPath));
        Assert.False(ReviewTempResidue.IsInside(workspace.TempPath, workspace.AttemptRoot));
        Assert.Equal(workspace.TempPath, workspace.ProcessEnvironment()["TMPDIR"]);
        Assert.Equal(workspace.NuGetPackagesPath, workspace.ProcessEnvironment()["NUGET_PACKAGES"]);
        Assert.Equal(workspace.NuGetScratchPath, workspace.ProcessEnvironment()["NUGET_SCRATCH"]);
        Assert.True(await workspace.CleanupAsync("attempt-temp-cleanup"));
        Assert.False(Directory.Exists(workspace.TempRoot));
        Assert.False(Directory.Exists(workspace.AttemptRoot));
    }

    [Fact]
    public async Task Preparation_failure_is_review_infrastructure_with_unabridged_command_evidence()
    {
        var sha = await SeedOriginAsync();
        var preparation = new ReviewPreparationCommandDto(
            "prepare-fails",
            PosixShell.RequirePath(),
            ["-c", "printf 'complete stdout'; printf 'complete stderr' >&2; exit 9"],
            TimeoutSeconds: 17);
        var (workspace, _) = Workspace(
            "attempt-prepare-fails",
            sha,
            [new ReviewCommandDto("must-not-run", "build-tests", "git", ["status"])],
            24012,
            preparation: [preparation]);
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("PreparationFailed", exception.Classification);
        var evidence = Assert.IsType<ReviewExecutionEvidence>(exception.Evidence);
        Assert.Equal("ReviewInfra", evidence.Outcome);
        var command = Assert.Single(evidence.Commands);
        Assert.Equal("prepare-fails", command.StepId);
        Assert.Equal(9, command.ExitCode);
        Assert.Equal(17_000, command.Budget!.LimitMs);
        Assert.Contains("exit=9", exception.Message, StringComparison.Ordinal);
        Assert.Equal(
            $"complete stdout{Environment.NewLine}",
            ArtifactText(evidence.Artifacts, command.StdoutSha256));
        Assert.Equal(
            $"complete stderr{Environment.NewLine}",
            ArtifactText(evidence.Artifacts, command.StderrSha256));
    }

    [Fact]
    public async Task Missing_preparation_directory_is_named_in_failure_detail()
    {
        var sha = await SeedOriginAsync();
        var preparation = new ReviewPreparationCommandDto(
            "prepare-missing",
            PosixShell.RequirePath(),
            ["-c", "npm ci"],
            "stale-salvage");
        var (workspace, _) = Workspace(
            "attempt-prepare-missing",
            sha,
            [new ReviewCommandDto("must-not-run", "build-tests", "git", ["status"])],
            24013,
            preparation: [preparation]);
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        var missingPath = Path.Combine(workspace.RepositoryPath, "stale-salvage");
        Assert.Equal("PreparationFailed", exception.Classification);
        Assert.Contains(
            $"Dependency preparation directory is missing: {missingPath}",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_toolchain_exit_127_is_never_a_product_failure()
    {
        var sha = await SeedOriginAsync();
        var preparation = new ReviewPreparationCommandDto(
            "prepare-1",
            PosixShell.RequirePath(),
            ["-c", "mkdir -p node_modules && printf ready > node_modules/prepared"],
            DependencyScopes:
            [
                new ReviewDependencyScopeDto("", []),
            ]);
        var (workspace, _) = Workspace(
            "attempt-tool-missing",
            sha,
            [new ReviewCommandDto(
                "verify-node",
                "build-tests",
                PosixShell.RequirePath(),
                ["-c", "missing-review-fixture-binary"])],
            24014,
            preparation: [preparation],
            preserveGlobs: ["node_modules"]);
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("ToolUnavailable", exception.Classification);
        Assert.Equal("ReviewInfra", exception.Evidence!.Outcome);
        Assert.Equal(
            127,
            Assert.Single(exception.Evidence.Commands, item => item.Phase == "verification").ExitCode);
        Assert.False(exception.Evidence.Workspace.DirtyAfter);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task New_plan_script_on_target_branch_sends_delivery_to_merge_without_running_commands()
    {
        if (OperatingSystem.IsWindows()) return;
        var (_, deliverySha) = await SeedSubjectBranchAsync();
        var seed = Path.Combine(_root, "seed");
        await GitAsync(seed, "checkout", "main");
        Directory.CreateDirectory(Path.Combine(seed, "scripts"));
        const string script = "scripts/lint-repository.mjs";
        await File.WriteAllTextAsync(Path.Combine(seed, script), "console.log('plan script ran');\n");
        await GitAsync(seed, "add", script);
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "add target review script");
        await GitAsync(seed, "push", "origin", "main");
        var planSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        const string testClass = "Example.RequiredTests";
        const string filter = "FullyQualifiedName~" + testClass + ".";
        var commands = new ReviewCommandDto[]
        {
            new("verify-1", "build-tests", "sh", ["-lc", "printf 'build ran\\n'"]),
            new("verify-2", "lint", "sh", ["-lc", $"node {script}"]),
            new("verify-required", "build-tests", "sh", ["-lc", $"dotnet test --no-build --filter \"{filter}\""],
                RequiredTests: new(filter, [testClass])),
        };
        var (workspace, subject) = Workspace("plan-skew", deliverySha, commands, 26441,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main",
            planCommitSha: planSha);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal(ReviewOutcomeKinds.DeliveryPredatesReviewPlan, evidence.Outcome);
        Assert.Contains(script, evidence.Summary, StringComparison.Ordinal);
        Assert.Empty(evidence.Commands);
        Assert.False(evidence.Workspace.DirtyAfter);

        var report = Report(evidence, workspace) with { Summary = evidence.Summary };
        var settled = ReviewMeasurementPolicy.NormalizeReport(report, subject.Plan);
        Assert.Same(report, settled);
        var oldSettlement = ReviewMeasurementPolicy.NormalizeReport(report, subject.Plan, replayInfrastructureOutcome: true);
        Assert.Equal(ReviewOutcomeKinds.ReviewInfra, oldSettlement.Outcome);
        Assert.Equal(ReviewRequiredTestPolicy.Incomplete, oldSettlement.FailureClassification);
        Assert.Equal("verify-required: The planned command needs one candidate result.", oldSettlement.Summary);
        Assert.Equal(ReviewOutcomeKinds.ReviewInfra,
            ReviewMeasurementPolicy.NormalizeReport(report with { Summary = null }, subject.Plan).Outcome);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Delivery_with_declared_script_runs_review_as_before()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["scripts/check-release-build.sh"] = "#!/bin/sh\nprintf 'passed\\n'\n",
        });
        var command = new ReviewCommandDto("verify-2", "build-tests", PosixShell.RequirePath(),
            ["-lc", "bash scripts/check-release-build.sh"]);
        var (workspace, _) = Workspace("plan-present", sha, [command], 26442,
            integrationRef: "refs/heads/main", planCommitSha: sha);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(0, Assert.Single(evidence.Commands, item => item.StepId == "verify-2").ExitCode);
    }

    /// <summary>
    /// AGT-2750: a review worker whose <c>/tmp</c> mount was torn down by a
    /// <c>PrivateTmp=true</c> unit restart mid-build produces no parseable
    /// test output (MSBuild's node pipe / NuGet's mkdtemp both fail). Before
    /// this check, that fell through to <c>CompareToBaselineAsync</c>, which
    /// treats the unparsed failure as a genuinely new test and reports
    /// <c>NewTestFailures</c>/<c>ProductFailure</c> instead of
    /// <c>ReviewInfra</c>. Uses the exact captured signature (MSB1025 +
    /// SocketException (99)) from the agent-runner-01 incident log.
    /// </summary>
    [Theory]
    [InlineData(
        "MSB1025: Startup of MSBuild's node communication pipe failed: " +
        "SocketException (99): Cannot assign requested address")]
    [InlineData(
        "System.IO.IOException: mkdtemp(\"/tmp/.dotnet.AbC123\") == nullptr; errno == ENOENT")]
    public async Task Tmp_mount_teardown_signature_is_never_a_new_test_failure(string signature)
    {
        var (baselineSha, subjectSha) = await SeedSubjectBranchAsync();
        var command = new ReviewCommandDto(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", $"printf '{signature}\\n' 1>&2; exit 1"],
            CompareToBaseline: true);
        var (workspace, _) = Workspace(
            "attempt-tmp-teardown",
            subjectSha,
            [command],
            24015,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");

        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("TmpMountTornDown", exception.Classification);
        Assert.Equal("ReviewInfra", exception.Evidence!.Outcome);
        Assert.DoesNotContain("NewTestFailures", exception.Message);
    }

    /// <summary>
    /// AGT-2857: review attempt <c>review_849e4484f1454ea2bfcc8b4d7be6dd31</c>
    /// (AGT-2819) was settled as <c>ReviewInfra</c>/<c>TmpMountTornDown</c>
    /// because a passing theory case quoted the NuGet mkdtemp ENOENT signature
    /// in its display name, while the one genuinely failed test never reached
    /// the card and the replacement attempt never fired. The captured verify-3
    /// excerpt must reach the normal baseline comparison and name the failed
    /// test.
    /// </summary>
    [Fact]
    public async Task Tmp_signature_inside_a_test_display_name_is_still_a_product_failure()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then cat <<'CAPTURED'\n"
            + ReviewInfraAttributionPolicyTests.CapturedVerifyOutput
            + "\nCAPTURED\nexit 1; fi; exit 0");
        var (workspace, _) = Workspace(
            "attempt-tmp-display-name",
            subjectSha,
            [command],
            24017,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");

        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        var candidate = CandidateVerification(evidence);
        Assert.Equal(
            [ReviewInfraAttributionPolicyTests.FailedTestName],
            candidate.NewFailures);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal(DeliveryFailureDiagnosis.Product, verdict.Classification);
        Assert.Equal("block", verdict.Status);
        Assert.Contains(
            ReviewInfraAttributionPolicyTests.FailedTestName,
            verdict.Summary,
            StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Disk_full_verify_never_runs_baseline_or_returns_product_failure()
    {
        if (OperatingSystem.IsWindows()) return;
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = new ReviewCommandDto("verify-disk", "build-tests", PosixShell.RequirePath(),
            ["-c", "printf 'error: No space left on device\\n' >&2; exit 1"], CompareToBaseline: true);
        var (workspace, _) = Workspace("attempt-disk-full", subjectSha, [command], 24018,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        var error = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => workspace.ExecutePlanAsync(default));
        Assert.Equal("DiskFull", error.Classification);
        Assert.Contains("No space left", error.Message);
        Assert.Empty(Directory.GetDirectories(workspace.AttemptRoot, "baseline-runtime-*"));
    }

    [Fact]
    public void Retention_removes_only_expired_inactive_attempt_workspaces()
    {
        var now = new DateTime(2026, 8, 2, 18, 0, 0, DateTimeKind.Utc);
        Directory.CreateDirectory(_reviewRoot);
        var expired = CreateReviewDirectory("review-expired-f1", now.AddHours(-73));
        var active = CreateReviewDirectory("review-active-f2", now.AddDays(-8));
        var young = CreateReviewDirectory("review-young-f1", now.AddHours(-71));
        var baseline = CreateReviewDirectory(".baseline-cache", now.AddDays(-30));
        var verify = CreateReviewDirectory(".verify-cache", now.AddDays(-30));
        var unrelated = CreateReviewDirectory("operator-notes", now.AddDays(-30));

        var result = ReviewWorkspaceRetention.Sweep(
            _reviewRoot,
            ["review-active-f2"],
            now,
            _ => { });

        Assert.False(Directory.Exists(expired));
        Assert.True(Directory.Exists(active));
        Assert.True(Directory.Exists(young));
        Assert.True(Directory.Exists(baseline));
        // AGT-4753: the per-host verify cache is obsolete and ages out.
        Assert.False(Directory.Exists(verify));
        Assert.True(Directory.Exists(unrelated));
        Assert.Equal(new ReviewWorkspaceRetentionResult(4, 2, 1, 1, 1), result);
    }

    [Fact]
    public void Retention_preserves_attempt_at_exact_72_hour_boundary()
    {
        var now = new DateTime(2026, 8, 2, 18, 0, 0, DateTimeKind.Utc);
        Directory.CreateDirectory(_reviewRoot);
        var boundary = CreateReviewDirectory(
            "review-boundary-f1",
            now - ReviewWorkspaceRetention.MaximumOrphanAge);

        var result = ReviewWorkspaceRetention.Sweep(_reviewRoot, [], now, _ => { });

        Assert.True(Directory.Exists(boundary));
        Assert.Equal(0, result.Removed);
        Assert.Equal(1, result.YoungSkipped);
    }

    [Fact]
    public void Retention_removes_attempt_temp_roots_whose_attempt_is_gone()
    {
        var now = new DateTime(2026, 11, 2, 18, 0, 0, DateTimeKind.Utc);
        Directory.CreateDirectory(_reviewRoot);
        string TempFor(string attemptRoot)
        {
            var temp = ReviewAttemptTemp.Root(TestTempBase, attemptRoot);
            ReviewAttemptTemp.Ensure(temp, attemptRoot, mustBeNew: true);
            return temp;
        }
        var gone = TempFor(Path.Combine(_reviewRoot, "review-gone-f1"));
        var live = TempFor(CreateReviewDirectory("review-live-f1", now));
        var expiredAttempt = CreateReviewDirectory("review-expired-f1", now.AddHours(-73));
        var expired = TempFor(expiredAttempt);
        var foreign = TempFor(Path.Combine(_root, "other-review-root", "review-gone-f1"));

        var result = ReviewWorkspaceRetention.Sweep(_reviewRoot, [], now, _ => { }, TestTempBase);

        Assert.False(Directory.Exists(gone));
        Assert.False(Directory.Exists(expired));
        Assert.False(Directory.Exists(expiredAttempt));
        Assert.True(Directory.Exists(live));
        Assert.True(Directory.Exists(foreign));
        Assert.Equal(1, result.TempRemoved);
    }

    [Fact]
    public void Retention_prunes_old_shared_nuget_packages_only_while_no_attempt_is_active()
    {
        var now = new DateTime(2026, 11, 2, 18, 0, 0, DateTimeKind.Utc);
        var packages = Path.Combine(
            _reviewRoot,
            ".dependency-cache",
            RemoteReviewWorkspace.NuGetPackagesDirectoryName);
        string Package(string id, string version, DateTime extractedAt)
        {
            var path = Path.Combine(packages, id, version);
            Directory.CreateDirectory(path);
            var marker = Path.Combine(path, ".nupkg.metadata");
            File.WriteAllText(marker, "{}");
            File.SetLastWriteTimeUtc(marker, extractedAt);
            return path;
        }
        var old = Package("humanizer.core", "3.0.9", now.AddDays(-31));
        var current = Package("humanizer.core", "3.0.10", now.AddDays(-2));
        var oldOnly = Package("legacy.package", "1.0.0", now.AddDays(-45));

        var busy = ReviewWorkspaceRetention.Sweep(_reviewRoot, ["review-active-f1"], now, _ => { }, TestTempBase);
        Assert.Equal(0, busy.PackagesRemoved);
        Assert.True(Directory.Exists(old));

        var idle = ReviewWorkspaceRetention.Sweep(_reviewRoot, [], now, _ => { }, TestTempBase);

        Assert.Equal(2, idle.PackagesRemoved);
        Assert.False(Directory.Exists(old));
        Assert.False(Directory.Exists(Path.GetDirectoryName(oldOnly)));
        Assert.True(Directory.Exists(current));
    }

    [Fact]
    public async Task Wrong_sha_fails_before_any_review_command()
    {
        await SeedOriginAsync();
        var wrong = new string('a', 40);
        var (workspace, _) = Workspace(
            "attempt-wrong", wrong,
            [new ReviewCommandDto("must-not-run", "requirements", "git", ["status"])],
            24008);

        var error = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.PrepareAsync(null!, default));

        Assert.Equal("ShaMismatch", error.Classification);
        Assert.Empty(Directory.Exists(workspace.ArtifactPath)
            ? Directory.EnumerateFiles(workspace.ArtifactPath)
            : []);
    }

    [Fact]
    public async Task Review_mutation_is_detected_even_when_the_command_exits_zero()
    {
        var sha = await SeedOriginAsync();
        var (workspace, _) = Workspace(
            "attempt-mutates", sha,
            [new ReviewCommandDto(
                "mutation", "code-quality", PosixShell.RequirePath(),
                ["-c", "printf mutation > unexpected.txt"])],
            24016);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.True(evidence.Workspace.DirtyAfter);
        Assert.Equal("Pass", evidence.Outcome);
    }

    [Fact]
    public async Task Three_parallel_reviews_use_distinct_workspaces_caches_ports_and_outputs()
    {
        var sha = await SeedOriginAsync();
        var items = Enumerable.Range(0, 3)
            .Select(index => Workspace(
                $"attempt-{index}", sha,
                [new ReviewCommandDto($"step-{index}", "artifacts", "git", ["status", "--short"])],
                25000 + index * 8))
            .ToArray();

        await Task.WhenAll(items.Select(item => item.Workspace.PrepareAsync(null!, default)));
        var evidence = await Task.WhenAll(items.Select(item => item.Workspace.ExecutePlanAsync(default)));

        Assert.Equal(3, items.Select(item => item.Workspace.AttemptRoot).Distinct().Count());
        Assert.Equal(3, items.Select(item => item.Workspace.CachePath).Distinct().Count());
        Assert.Equal(3, items.Select(item => item.Workspace.ProcessEnvironment()["PORT"]).Distinct().Count());
        Assert.Equal(6, evidence.SelectMany(item => item.Artifacts)
            .Select(item => item.Name).Distinct().Count());
        Assert.All(evidence, item => Assert.False(item.Workspace.DirtyAfter));
    }

    /// <summary>
    /// AGT-4654 guard: tool steps the plan marks independent really run at the
    /// same time, and every one of them sees its own TMPDIR and its own port
    /// range inside the attempt's leased range. Each step waits until all have
    /// started, so a serial executor fails this test instead of passing it.
    /// </summary>
    [Fact]
    [Trait("Category", "Guard")]
    public async Task Independent_tool_steps_overlap_with_their_own_temp_path_and_port_range()
    {
        if (OperatingSystem.IsWindows()) return;
        // The first step reserves at least two cores, so only the remaining
        // cores can host other simultaneously starting steps.
        var steps = Math.Min(3, TestEnvelope.ProcessorCount - 1);
        if (steps < 2) return;
        var sha = await SeedOriginAsync();
        var marks = Path.Combine(_root, "overlap-marks");
        var outputs = Path.Combine(_root, "overlap-outputs");
        Directory.CreateDirectory(marks);
        Directory.CreateDirectory(outputs);
        var commands = Enumerable.Range(0, steps).Select(index => new ReviewCommandDto(
            $"step-{index}", "build-tests", PosixShell.RequirePath(),
            ["-c",
                $"touch '{marks}/{index}'; i=0; " +
                $"while [ \"$(ls '{marks}' | wc -l)\" -lt {steps} ] && [ $i -lt 300 ]; do sleep 0.1; i=$((i+1)); done; " +
                $"printf '%s %s %s\\n' \"$TMPDIR\" \"$AGENT_REVIEW_PORT_BASE\" \"$AGENT_REVIEW_PORT_COUNT\" > '{outputs}/{index}'; " +
                $"[ \"$(ls '{marks}' | wc -l)\" -ge {steps} ]"],
            DependsOn: [])).ToArray();
        var (workspace, _) = Workspace("attempt-overlap", sha, commands, 25200);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        var lanes = Enumerable.Range(0, steps)
            .Select(index => File.ReadAllText(Path.Combine(outputs, index.ToString())).Trim().Split(' '))
            .ToArray();
        Assert.Equal(steps, lanes.Select(lane => lane[0]).Distinct(StringComparer.Ordinal).Count());
        Assert.All(lanes, lane => Assert.StartsWith(workspace.TempRoot + Path.DirectorySeparatorChar, lane[0]));
        var ranges = lanes.Select(lane => (Start: int.Parse(lane[1]), End: int.Parse(lane[1]) + int.Parse(lane[2]) - 1))
            .ToArray();
        Assert.All(ranges, range =>
        {
            Assert.InRange(range.Start, 25200, 25207);
            Assert.InRange(range.End, range.Start, 25207);
        });
        for (var first = 0; first < ranges.Length; first++)
            for (var second = first + 1; second < ranges.Length; second++)
                Assert.True(ranges[first].End < ranges[second].Start || ranges[second].End < ranges[first].Start,
                    $"steps {first} and {second} share ports {ranges[first]} / {ranges[second]}");
        // Outside a tool step the attempt keeps its whole range.
        Assert.Equal("25200", workspace.ProcessEnvironment()["PORT"]);
    }

    /// <summary>
    /// AGT-4654: focused runs of one test project run once with the combined
    /// filter. A step takes the combined pass only when the run's VSTest report
    /// holds a passed case of its own filter; the other step runs on its own.
    /// </summary>
    [Fact]
    public async Task Focused_runs_of_one_test_project_share_one_run_and_keep_their_own_verdicts()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginAsync();
        var log = Path.Combine(_root, "fake-dotnet.log");
        var trx = Path.Combine(_root, "fake.trx");
        await File.WriteAllTextAsync(trx, """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="a" testName="App.Tests.AlphaTests.Works" outcome="Passed" />
                <UnitTestResult testId="b" testName="App.Tests.BetaTests.Works" outcome="Passed" />
              </Results>
              <TestDefinitions>
                <UnitTest id="a"><TestMethod className="App.Tests.AlphaTests" name="Works" /></UnitTest>
                <UnitTest id="b"><TestMethod className="App.Tests.BetaTests" name="Works" /></UnitTest>
              </TestDefinitions>
              <ResultSummary outcome="Completed"><Counters total="2" passed="2" failed="0" /></ResultSummary>
            </TestRun>
            """);
        const string alpha = "FullyQualifiedName~AlphaTests";
        const string beta = "FullyQualifiedName~BetaTests";
        const string empty = "FullyQualifiedName~AlphaTests&Category=Missing";
        ReviewCommandDto Focused(string step, string filter) => new(step, "build-tests", "sh",
            ["-lc", $"dotnet test App.Tests.csproj --no-build --filter \"{filter}\""], DependsOn: []);
        var (workspace, _) = Workspace("attempt-merged", sha,
            [Focused("alpha", alpha), Focused("beta", beta), Focused("empty", empty)], 25216);
        await workspace.PrepareAsync(null!, default);
        await File.WriteAllTextAsync(Path.Combine(workspace.HomePath, ".profile"), $$"""
            dotnet() {
              echo "$*" >> '{{log}}'
              results=''
              filter=''
              while [ $# -gt 0 ]; do
                if [ "$1" = "--results-directory" ]; then results="$2"; fi
                if [ "$1" = "--filter" ]; then filter="$2"; fi
                shift
              done
              if [ -n "$results" ]; then
                mkdir -p "$results"
                cp '{{trx}}' "$results/review.trx"
              elif [ "$filter" = '{{empty}}' ]; then
                printf 'No test matches the given testcase filter `%s`\n' "$filter"
                return 0
              fi
              echo 'Passed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2'
            }
            """);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        var runs = await File.ReadAllLinesAsync(log);
        Assert.Equal(2, runs.Length);
        Assert.Contains(runs, run => run.Contains($"({alpha})|({beta})", StringComparison.Ordinal));
        Assert.Contains(runs, run => run.Contains($"--filter {empty}", StringComparison.Ordinal));
        Assert.Equal(["alpha", "beta"], evidence.Commands.Single(item => item.StepId == "alpha").MergedTestRun!.StepIds);
        Assert.NotNull(evidence.Commands.Single(item => item.StepId == "beta").MergedTestRun);
        Assert.Null(evidence.Commands.Single(item => item.StepId == "empty").MergedTestRun);
        var verdicts = evidence.Verdicts.OrderBy(item => item.EvidenceChecked, StringComparer.Ordinal).ToArray();
        Assert.Equal(["alpha", "beta", "empty"], verdicts.Select(item => item.EvidenceChecked!["command:".Length..]));
        Assert.Equal(["pass", "pass", "not-applicable"], verdicts.Select(item => item.Status));
    }

    [Fact]
    public async Task Planned_category_filters_each_run_once_without_merging()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginAsync();
        var log = Path.Combine(_root, "planned-dotnet.log");
        var journal = new System.Collections.Concurrent.ConcurrentQueue<string>();
        const string guards = "(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)";
        const string focused = "((Category!=MachineBound)&(FullyQualifiedName~AlphaTests))&(Category!=Guard&FullyQualifiedName!~.Architecture.)";
        ReviewCommandDto Step(string id, string filter) => new(id, "build-tests", "sh",
            ["-lc", $"dotnet test App.Tests.csproj --no-build --filter \"{filter}\""], DependsOn: []);
        var (workspace, _) = Workspace("attempt-planned-filters", sha,
            [Step("guards", guards), Step("focused", focused)], 25224, log: journal.Enqueue);
        await workspace.PrepareAsync(null!, default);
        await File.WriteAllTextAsync(Path.Combine(workspace.HomePath, ".profile"), $$"""
            dotnet() {
              echo "$*" >> '{{log}}'
              echo 'Passed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2'
            }
            """);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        var runs = await File.ReadAllLinesAsync(log);
        Assert.Equal(2, runs.Length);
        Assert.Contains($"test App.Tests.csproj --no-build --filter {guards}", runs);
        Assert.Contains($"test App.Tests.csproj --no-build --filter {focused}", runs);
        Assert.DoesNotContain(journal, line => line.Contains("review-merged-test-run", StringComparison.Ordinal));
        Assert.All(evidence.Commands, command => Assert.Null(command.MergedTestRun));
        Assert.Equal(["pass", "pass"], evidence.Verdicts.Select(item => item.Status));
    }

    [Fact]
    public void Restart_takeover_of_one_attempt_uses_a_new_fenced_workspace()
    {
        var sha = new string('a', 40);
        var first = Workspace("attempt-restart", sha, [], 25100, fence: 1).Workspace;
        var takeover = Workspace("attempt-restart", sha, [], 25108, fence: 2).Workspace;

        Assert.NotEqual(first.AttemptRoot, takeover.AttemptRoot);
        Assert.NotEqual(
            first.ProcessEnvironment()["AGENT_REVIEW_NAMESPACE"],
            takeover.ProcessEnvironment()["AGENT_REVIEW_NAMESPACE"]);
    }

    [Fact]
    public async Task Review_child_process_does_not_inherit_unapproved_coding_credentials()
    {
        var sha = await SeedOriginAsync();
        const string variable = "AGENT_TEST_WRITE_CREDENTIAL";
        Environment.SetEnvironmentVariable(variable, "must-not-leak");
        try
        {
            var (workspace, _) = Workspace(
                "attempt-credentials", sha,
                [new ReviewCommandDto(
                    "credential-check", "evidence", PosixShell.RequirePath(),
                    ["-c", $"test -z \"${{{variable}:-}}\""])],
                25032);
            await workspace.PrepareAsync(null!, default);

            var evidence = await workspace.ExecutePlanAsync(default);

            Assert.Equal("Pass", evidence.Outcome);
            Assert.Equal(0, Assert.Single(evidence.Commands).ExitCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Declared_quarantined_review_failure_is_reported_and_remains_non_blocking(bool fromStore)
    {
        var (_, sha) = fromStore ? await SeedSubjectBranchAsync()
            : await SeedSubjectBranchWithFileAsync("task/new-failure", TestQuarantineFile.RelativePath,
                """{"tests":[{"test":"Product.Tests.Isolated","card":"repair","expiresOn":"9999-12-31"}]}""");
        var command = BaselineCommand(": 'dotnet test'; printf '  Failed Product.Tests.Isolated [1 ms]\\n'; exit 1");
        var (workspace, subject) = Workspace("attempt-declared-quarantine", sha, [command], 26330,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main",
            quarantines: fromStore ? [new("quarantine-one", "Product.Tests.Isolated", "repair", DateOnly.MaxValue,
                null, "confirmed twice", "held", "system:post-merge", DateTimeOffset.UnixEpoch,
                DateTimeOffset.MaxValue, "fingerprint", [], ["backend/Features/Pipeline/PostMerge"])] : []);
        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);
        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal("Pass", ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan).Outcome);
        var failed = Assert.Single(evidence.Commands);
        Assert.Equal(1, failed.ExitCode);
        Assert.False(failed.RetryPerformed);
        Assert.Equal("Product.Tests.Isolated", Assert.Single(failed.QuarantinedFailures).Test);
        Assert.Contains("Product.Tests.Isolated", Assert.Single(evidence.Verdicts).Summary);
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
    /// AGT-5326: a review on runner-01 held nine baseline checkouts of 3 GB
    /// each. Each step's baseline records how many checkouts exist while it
    /// runs; the checkout and its runtime folders are gone once it has ended.
    /// </summary>
    [Fact]
    public async Task Three_baselines_hold_at_most_one_checkout_and_keep_their_evidence()
    {
        if (OperatingSystem.IsWindows()) return;
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var observed = Path.Combine(_root, "checkouts-during-baseline.txt");
        ReviewCommandDto Step(int index) => BaselineCommand(
            $"case \"$PWD\" in */baseline-*) ls -d \"$PWD\"/../baseline-* | grep -vc /baseline-runtime- >> '{observed}';; esac; " +
            $"printf '  Failed Product.Step{index} [1 ms]\\n'; exit 1") with { StepId = $"verify-{index}" };
        var (workspace, subject) = Workspace("attempt-checkout-bound", subjectSha, [Step(1), Step(2), Step(3)], 26532,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        var counts = await File.ReadAllLinesAsync(observed);
        Assert.True(counts.Length >= 3, $"baseline runs observed: {counts.Length}");
        Assert.All(counts, count => Assert.Equal("1", count.Trim()));
        Assert.Empty(Directory.GetDirectories(workspace.AttemptRoot, "baseline-*"));
        var worktrees = await GitAsync(workspace.RepositoryPath, "worktree", "list", "--porcelain");
        Assert.Single(worktrees.StdOut.Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
        var report = Report(evidence, workspace);
        foreach (var step in new[] { "verify-1", "verify-2", "verify-3" })
        {
            var baseline = Assert.Single(report.Commands, item => item.StepId == step
                && item.Phase == "verification" && item.BaselineSha is not null
                && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
            Assert.Equal(1, baseline.ExitCode);
            var stdout = Assert.Single(report.Artifacts, item => item.Sha256 == baseline.StdoutSha256
                && item.Name.StartsWith(baseline.WorkspaceRole + "." + step, StringComparison.Ordinal));
            Assert.Contains($"Product.Step{step[^1]}",
                await File.ReadAllTextAsync(Path.Combine(workspace.ArtifactPath, stdout.Name)));
        }
    }

    [Fact]
    public async Task Failed_baseline_leaves_no_checkout_behind()
    {
        if (OperatingSystem.IsWindows()) return;
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            [".agent-studio/project.yml"] = PrepareDefinition,
            [".agent-studio/prepare"] = "echo base-tool-failed >&2; exit 3\n",
        });
        var (_, sha) = await SeedSubjectBranchWithFileAsync("task/new-failure", ".agent-studio/prepare", "exit 0\n");
        var (workspace, _) = Workspace("attempt-failed-checkout", sha,
            [BaselineCommand("printf '  Failed Product.Tests.Prepared [1 ms]\n'; exit 1")], 26540,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => workspace.ExecutePlanAsync(default));

        Assert.Equal("ProjectPreparationFailed", failure.Classification);
        Assert.Empty(Directory.GetDirectories(workspace.AttemptRoot, "baseline-*"));
        var worktrees = await GitAsync(workspace.RepositoryPath, "worktree", "list", "--porcelain");
        Assert.Single(worktrees.StdOut.Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
        Assert.Contains("baseline-", failure.Message);
    }

    [Fact]
    public async Task Relaunched_worker_removes_the_baseline_checkout_of_the_dead_worker()
    {
        if (OperatingSystem.IsWindows()) return;
        var (baselineSha, subjectSha) = await SeedSubjectBranchAsync();
        var (workspace, _) = Workspace("attempt-relaunch-checkout", subjectSha, [BaselineCommand("exit 0")], 26548,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        // What a worker that died during its baseline leaves behind.
        const string key = "0123456789ab";
        var checkout = Path.Combine(workspace.AttemptRoot, "baseline-" + key);
        Assert.True((await GitAsync(workspace.RepositoryPath, "worktree", "add", "--detach", checkout, baselineSha)).Success);
        var runtime = Path.Combine(workspace.AttemptRoot, "baseline-runtime-" + key, "home");
        Directory.CreateDirectory(runtime);
        await File.WriteAllTextAsync(Path.Combine(runtime, "state"), "left");
        var temp = workspace.BaselineTempPath(key);
        Directory.CreateDirectory(temp);
        await File.WriteAllTextAsync(Path.Combine(temp, "socket"), "left");

        var log = new List<string>();
        var restarted = Workspace("attempt-relaunch-checkout", subjectSha, [BaselineCommand("exit 0")], 26548,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main", log: log.Add).Workspace;
        await restarted.AdoptPreparedAsync(default, relaunched: true);

        Assert.Empty(Directory.GetDirectories(restarted.AttemptRoot, "baseline-*"));
        Assert.False(Directory.Exists(temp));
        Assert.True(Directory.Exists(restarted.RepositoryPath));
        var worktrees = await GitAsync(restarted.RepositoryPath, "worktree", "list", "--porcelain");
        Assert.Single(worktrees.StdOut.Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
        Assert.Contains(log, line => line.StartsWith("review isolated checkout removed restart freedBytes=", StringComparison.Ordinal)
            && !line.Contains("freedBytes=0 ", StringComparison.Ordinal));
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
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Verification_uses_the_typed_working_subdirectory()
    {
        var (_, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/typed-directory", "frontend/delivery.txt", "subject");
        var command = new ReviewCommandDto("verify-directory", "build-tests",
            PosixShell.RequirePath(), ["-c", "test -f delivery.txt"],
            WorkingSubdir: "frontend");
        var (workspace, _) = Workspace("attempt-typed-directory", subjectSha,
            [command], 26116, resultRef: "refs/heads/task/typed-directory");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(0, CandidateVerification(evidence).ExitCode);
    }

    [Theory]
    [InlineData(ReviewBaselineModes.TestFailures)]
    [InlineData(ReviewBaselineModes.ExitStatus)]
    public async Task Declared_variable_regression_uses_pinned_control_environment_with_warm_cache(string mode)
    {
        const string definitionPath = ".agent-studio/project.yml";
        static string Definition(string value) => $"""
            schemaVersion: 1
            stack: [dotnet]
            commands:
              prepare: .agent-studio/prepare
              test: [echo test]
            environment:
              FEATURE_MODE: {value}
            """;
        var baselineSha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            [definitionPath] = Definition("healthy"),
            [".agent-studio/prepare"] = "#!/bin/sh\nexit 0\n",
        });
        var seed = Path.Combine(_root, "seed");
        Assert.Equal("healthy", ProjectDefinitionReader.ReadWorkspace(seed).Definition!.Environment["FEATURE_MODE"]);
        var command = BaselineCommand(
            "printf 'FEATURE_MODE=%s\\n' \"$FEATURE_MODE\"; " +
            "if [ \"$FEATURE_MODE\" != healthy ]; then " +
            "printf '  Failed Product.DeclaredMode [1 ms]\\n'; exit 1; fi") with { BaselineMode = mode };
        var preparation = new ReviewPreparationCommandDto("prepare-env", PosixShell.RequirePath(),
            ["-c", "printf 'prepare FEATURE_MODE=%s\\n' \"$FEATURE_MODE\""]);
        var attempts = new List<ReviewExecutionEvidence>();
        foreach (var value in new[] { "broken", "broken-again" })
        {
            await GitAsync(seed, "checkout", "-B", "task/" + value, baselineSha);
            await File.WriteAllTextAsync(Path.Combine(seed, definitionPath), Definition(value));
            await GitAsync(seed, "add", definitionPath);
            await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "commit", "-m", "change only declared environment");
            await GitAsync(seed, "push", "origin", "task/" + value);
            var sha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
            var workspace = Workspace("declared-" + value, sha, [command], 26400,
                resultRef: "refs/heads/task/" + value, integrationRef: "refs/heads/main",
                preparation: [preparation]).Workspace;
            await workspace.PrepareAsync(null!, default);
            attempts.Add(await workspace.ExecutePlanAsync(default));
            await workspace.CleanupAsync();
        }

        Assert.All(attempts, evidence => Assert.Equal("ProductFailure", evidence.Outcome));
        for (var index = 0; index < attempts.Count; index++)
        {
            var evidence = attempts[index];
            Assert.Equal("ProductFailure", evidence.Outcome);
            var candidate = CandidateVerification(evidence);
            Assert.Equal(0, candidate.BaselineExitCode);
            Assert.Equal(index == 1, candidate.BaselineCacheHit);
            if (!ReviewBaselineModes.IsExitStatus(mode))
                Assert.Contains("Product.DeclaredMode", candidate.NewFailures!);
            var baseline = Assert.Single(evidence.Commands, item => item.Phase == "verification"
                && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
            Assert.Equal(baselineSha, baseline.HeadBefore);
            var declared = new Dictionary<string, string> { ["FEATURE_MODE"] = "healthy" };
            var sharedAllowlist = TestEnvelope.NamesDigest(
                TestEnvelope.BuildEnvironment(declared, "home", "temp").Keys.Append("TEST_ENVELOPE_CGROUP"));
            Assert.Equal(sharedAllowlist, baseline.Envelope!.AllowlistDigest);
            Assert.Equal(sharedAllowlist, candidate.Envelope!.AllowlistDigest);
            Assert.Equal(TestEnvelope.DeclaredDigest(new Dictionary<string, string> { ["FEATURE_MODE"] = "healthy" }),
                baseline.Envelope!.DeclaredEnvironmentDigest);
            Assert.Equal(TestEnvelope.DeclaredDigest(new Dictionary<string, string>
                { ["FEATURE_MODE"] = index == 0 ? "broken" : "broken-again" }),
                candidate.Envelope!.DeclaredEnvironmentDigest);
            Assert.Equal(RemoteReviewWorkspace.HashText($"FEATURE_MODE=healthy{Environment.NewLine}Total tests: 1{Environment.NewLine}"),
                Assert.Single(evidence.Artifacts, artifact => artifact.Name ==
                    $"{baseline.WorkspaceRole}.{command.StepId}.stdout.log").Sha256);
            Assert.All(evidence.Commands.Where(item => item.Phase == "preparation"
                && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)), item =>
                Assert.Equal(baseline.Envelope.DeclaredEnvironmentDigest, item.Envelope!.DeclaredEnvironmentDigest));
        }
    }

    [Fact]
    public async Task Baseline_result_is_reused_for_same_repository_sha_and_command()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "printf '  Failed Product.ExistingFailure [1 ms]\\n'; exit 1");
        var first = Workspace(
            "attempt-cache-fill",
            subjectSha,
            [command],
            26016,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await first.PrepareAsync(null!, default);
        var firstEvidence = await first.ExecutePlanAsync(default);
        await first.CleanupAsync();

        var second = Workspace(
            "attempt-cache-hit",
            subjectSha,
            [command],
            26024,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await second.PrepareAsync(null!, default);
        var secondEvidence = await second.ExecutePlanAsync(default);

        Assert.False(CandidateVerification(firstEvidence).BaselineCacheHit);
        var reused = CandidateVerification(secondEvidence);
        Assert.True(reused.BaselineCacheHit);
        Assert.Equal("attempt-cache-fill", reused.BaselineReusedFromAttemptId);
        Assert.Single(Directory.EnumerateFiles(second.BaselineCacheRoot, "*.json", SearchOption.AllDirectories));

        // The reused result carries the complete baseline evidence a fresh run
        // would have produced, so the grade can cite the same streams.
        var baselineEvidence = Assert.Single(secondEvidence.Commands, item =>
            item is { Phase: "verification" } && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
        Assert.Equal("attempt-cache-fill", baselineEvidence.BaselineReusedFromAttemptId);
        Assert.Equal(
            BaselineArtifactText(firstEvidence, "stdout"),
            BaselineArtifactText(secondEvidence, "stdout"));
        Assert.Contains(
            $"baseline result reused from attempt attempt-cache-fill (",
            Assert.Single(secondEvidence.Verdicts).Summary,
            StringComparison.Ordinal);
        Assert.Contains(
            "baseline executed in this attempt",
            Assert.Single(firstEvidence.Verdicts).Summary,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Baseline_result_past_the_cache_lifetime_is_re_executed_instead_of_reused()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "printf '  Failed Product.ExistingFailure [1 ms]\\n'; exit 1");
        var first = Workspace(
            "attempt-expiry-fill",
            subjectSha,
            [command],
            26120,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await first.PrepareAsync(null!, default);
        await first.ExecutePlanAsync(default);
        await first.CleanupAsync();
        AgeBaselineCacheEntries(first.BaselineCacheRoot, DateTime.UtcNow.AddHours(-25));

        var second = Workspace(
            "attempt-expiry-miss",
            subjectSha,
            [command],
            26128,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await second.PrepareAsync(null!, default);
        var evidence = await second.ExecutePlanAsync(default);

        var candidate = CandidateVerification(evidence);
        Assert.False(candidate.BaselineCacheHit);
        Assert.Null(candidate.BaselineReusedFromAttemptId);
        // The expired entry was dropped and refilled by this attempt, not kept
        // alongside a second copy.
        var entry = Assert.Single(
            Directory.EnumerateFiles(second.BaselineCacheRoot, "*.json", SearchOption.AllDirectories));
        Assert.True(
            DateTime.UtcNow - File.GetLastWriteTimeUtc(entry) < TimeSpan.FromMinutes(5),
            "The refilled entry must be the one this attempt wrote.");
    }

    [Fact]
    public async Task Candidate_failure_against_a_reused_baseline_is_still_classified_as_new()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.ExistingFailure [1 ms]\\n  Failed Product.NewFailure [1 ms]\\n'; " +
            "else printf '  Failed Product.ExistingFailure [1 ms]\\n'; fi; exit 1");
        var first = Workspace(
            "attempt-new-fill",
            subjectSha,
            [command],
            26136,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await first.PrepareAsync(null!, default);
        await first.ExecutePlanAsync(default);
        await first.CleanupAsync();

        var second = Workspace(
            "attempt-new-reuse",
            subjectSha,
            [command],
            26144,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await second.PrepareAsync(null!, default);
        var evidence = await second.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        var candidate = CandidateVerification(evidence);
        Assert.True(candidate.BaselineCacheHit);
        Assert.Equal(["Product.NewFailure"], candidate.NewFailures);
        Assert.Equal(["Product.ExistingFailure"], candidate.PreExistingFailures);
        // A hit replaces the baseline run only: the candidate command still ran
        // in this attempt's own workspace, including its one flake retry.
        Assert.True(candidate.RetryPerformed);
        Assert.Equal(1, candidate.ExitCode);
        Assert.Equal("attempt-new-reuse", candidate.AttemptId);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal(DeliveryFailureDiagnosis.Product, verdict.Classification);
        Assert.Equal("block", verdict.Status);
    }

    /// <summary>
    /// AGT-3089 (AGT-3033 shape): the merge-base test run exited 1 with only
    /// "The argument ... is invalid" on stderr. It ran no test, so it is an
    /// unavailable baseline, not a red merge base, and it is never cached.
    /// </summary>
    [Fact]
    public async Task Unrun_test_failures_baseline_is_unavailable_and_never_cached()
    {
        var (baselineSha, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.NewFailure [1 ms]\\n'; " +
            "else printf 'The argument /review/baseline/bin/Debug/net10.0/Fixture.dll is invalid.\\n' >&2; fi; exit 1");
        var (workspace, _) = Workspace(
            "attempt-unrun-baseline",
            subjectSha,
            [command],
            26216,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("BaselineUnavailable", exception.Classification);
        Assert.Contains(
            "baseline verify-2 exited 1 without reporting a test result: " +
            "The argument /review/baseline/bin/Debug/net10.0/Fixture.dll is invalid.",
            exception.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain("already exiting", exception.Message, StringComparison.Ordinal);
        var facts = ReviewInfrastructureDiagnosis.Parse(exception.Message);
        Assert.Equal(baselineSha, facts[ReviewInfrastructureDiagnosis.BaseKey]);
        Assert.Equal("refs/heads/main", facts[ReviewInfrastructureDiagnosis.RefKey]);
        Assert.Equal("verify-2", facts[ReviewInfrastructureDiagnosis.StepKey]);
        var evidence = Assert.IsType<ReviewExecutionEvidence>(exception.Evidence);
        Assert.Equal("ReviewInfra", evidence.Outcome);
        Assert.Empty(evidence.Verdicts);
        Assert.Contains(evidence.Commands, item =>
            item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal) && item.ExitCode == 1);
        Assert.Empty(Directory.EnumerateFiles(
            workspace.BaselineCacheRoot, "*.json", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unreadable_baseline_requires_a_completed_retry_on_the_frozen_candidate(bool mutateRetryBuild)
    {
        if (OperatingSystem.IsWindows()) return;
        await SeedOriginWithFilesAsync(new Dictionary<string, string> { [".gitignore"] = "bin/\n" });
        var (baselineSha, subjectSha) = await SeedSubjectBranchAsync();
        var build = new ReviewCommandDto("verify-1", "build", PosixShell.RequirePath(),
            ["-c", ": 'dotnet build'; cp product.txt bin/compiled"
                + (mutateRetryBuild
                    ? " && { if [ -f ../candidate-ran ] && grep -q subject product.txt; then " +
                      "printf 'changed subject\\n' > product.txt; fi; }"
                    : "")]);
        var preparation = new ReviewPreparationCommandDto(
            "prepare-bin", PosixShell.RequirePath(), ["-c", "mkdir -p bin"]);
        var command = BaselineCommand(
            ": 'dotnet test --no-build'; " +
            "if ! grep -q subject bin/compiled; then " +
            "printf '  Passed Product.Tests.Other [1 ms]\\n'; exit 1; fi; " +
            "if [ -f ../candidate-ran ]; then printf 'Total tests: 1\\n'; exit 0; fi; " +
            "touch ../candidate-ran; printf 'stale build output\\n' > bin/compiled; " +
            "printf '  Failed Product.Tests.Example [1 ms]\\n'; exit 1",
            reportPassingTest: false);
        var fakeCodex = Path.Combine(_root, "fake-codex.sh");
        await File.WriteAllTextAsync(fakeCodex, """
            #!/bin/sh
            printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"[[ASPECT_VERDICT: status=pass; summary=Reviewed the source.]]"}}'
            """);
        File.SetUnixFileMode(fakeCodex, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var aspect = new ReviewCommandDto("aspect-code-quality", "code-quality", "codex", [],
            TimeoutSeconds: 30, ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Review the delivery.",
            CliType: CliSelection.CodexCli, Model: "gpt-5.4-mini", ThinkingLevel: "high");
        var (workspace, subject) = Workspace(
            "attempt-unreadable-baseline", subjectSha, [build, command, aspect], 26219,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main",
            preparation: [preparation], codexCliBin: fakeCodex, deliveryRange: new(baselineSha));
        await workspace.PrepareAsync(null!, default);

        if (mutateRetryBuild)
        {
            var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(
                () => workspace.ExecutePlanAsync(default));
            Assert.Equal("CommandSubjectMismatch", failure.Classification);
            Assert.DoesNotContain(failure.Evidence!.Commands, item => item.StepId == command.StepId
                && item.WorkspaceRole == "candidate");
            return;
        }

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.False(evidence.Workspace.DirtyAfter);
        var verdict = Assert.Single(evidence.Verdicts, item => item.Aspect == command.Aspect);
        Assert.Equal("BaselineUnavailableCandidatePassed", verdict.Classification);
        Assert.Contains("Baseline unavailable, candidate passed", verdict.Summary, StringComparison.Ordinal);
        var candidate = Assert.Single(evidence.Commands, item => item.StepId == command.StepId
            && item is { Phase: "verification", WorkspaceRole: "candidate" });
        Assert.Equal(0, candidate.ExitCode);
        Assert.True(candidate.RetryPerformed);
        Assert.Null(candidate.BaselineExitCode);
        Assert.Equal(subjectSha, candidate.HeadBefore);
        Assert.Equal((await GitAsync(Path.Combine(_root, "seed"), "rev-parse", $"{subjectSha}^{{tree}}")).StdOut.Trim(),
            candidate.TreeBefore);
        Assert.Contains(evidence.Commands, item => item.StepId == preparation.StepId
            && item.WorkspaceRole == ReviewRepeatFilterPolicy.CandidateReportRetryRolePrefix + command.StepId);
        Assert.Contains(evidence.Commands, item => item is { WorkspaceRole: "candidate-report-first", ExitCode: 1 });
        Assert.Equal(2, evidence.Commands.Count(item => item.StepId == command.StepId
            && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal) && item.ExitCode == 1));
        Assert.Contains(evidence.Verdicts, item => item.Aspect == aspect.Aspect && item.Status == "pass");
        Assert.Equal("Pass", ReviewMeasurementPolicy.NormalizeReport(Report(evidence, workspace), subject.Plan).Outcome);
        Assert.Empty(Directory.EnumerateFiles(workspace.BaselineCacheRoot, "*.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Green_incomplete_runner_is_unavailable_and_never_cached()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.NewFailure [1 ms]\\n'; exit 1; fi; " +
            "printf 'Application bundle generation complete.\\n'",
            reportPassingTest: false);
        var (workspace, _) = Workspace(
            "attempt-unrun-green-baseline", subjectSha, [command], 26220,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("BaselineUnavailable", exception.Classification);
        Assert.Contains("exited 0 without reporting a test result", exception.Message, StringComparison.Ordinal);
        Assert.Contains("report path:", exception.Message, StringComparison.Ordinal);
        Assert.Equal(2, exception.Evidence!.Commands.Count(item =>
            item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)));
        Assert.Empty(Directory.EnumerateFiles(
            workspace.BaselineCacheRoot, "*.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Baseline_missing_report_retries_once_and_uses_the_second_report()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.NewFailure [1 ms]\\n'; exit 1; " +
            "else n=$(cat ../baseline-report-runs 2>/dev/null || echo 0); n=$((n+1)); " +
            "printf '%s' \"$n\" > ../baseline-report-runs; " +
            "if [ \"$n\" -eq 2 ]; then printf 'Total tests: 1\\n'; " +
            "else printf 'Application bundle generation complete.\\n'; fi; fi",
            reportPassingTest: false);
        var (workspace, _) = Workspace("attempt-baseline-report-retry", subjectSha, [command], 26221,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);
        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Equal(2, evidence.Commands.Count(item =>
            item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Baseline_report_retry_keeps_declared_dependencies_until_the_second_run()
    {
        if (OperatingSystem.IsWindows()) return;
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var preparation = new ReviewPreparationCommandDto(
            "prepare-dependencies", PosixShell.RequirePath(),
            ["-c", "mkdir -p node_modules && touch node_modules/ready"],
            DependencyScopes: [new ReviewDependencyScopeDto("", [])]);
        var command = BaselineCommand(
            "test -f node_modules/ready || exit 127; " +
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.NewFailure [1 ms]\\n'; exit 1; " +
            "else n=$(cat ../baseline-report-runs 2>/dev/null || echo 0); n=$((n+1)); " +
            "printf '%s' \"$n\" > ../baseline-report-runs; " +
            "if [ \"$n\" -eq 2 ]; then printf 'Total tests: 1\\n'; " +
            "else printf 'Application bundle generation complete.\\n'; fi; fi",
            reportPassingTest: false);
        var (workspace, _) = Workspace("attempt-baseline-report-dependencies", subjectSha,
            [command], 26225, resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main", preparation: [preparation],
            preserveGlobs: ["node_modules"]);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        var baselineRuns = evidence.Commands.Where(item =>
            item.StepId == command.StepId && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, baselineRuns.Length);
        Assert.All(baselineRuns, item => Assert.Equal(0, item.ExitCode));
        Assert.Contains("report-retry", baselineRuns[1].WorkspaceRole, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Candidate_missing_report_without_setup_change_is_review_infrastructure(int exitCode)
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(exitCode == 0 ? "printf 'Application bundle generation complete.\\n'" :
            "printf 'Vitest completed without a readable report at /tmp/review-vite/report.json: ENOENT\\n' >&2; exit 2",
            reportPassingTest: false);
        var passed = BaselineCommand("exit 0") with { StepId = "verify-1" };
        var (workspace, subject) = Workspace("attempt-candidate-report-missing", subjectSha, [passed, command], 26222,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));
        Assert.Equal(ReviewTestReportPolicy.MissingReportClassification, exception.Classification);
        Assert.Contains("report path:", exception.Message, StringComparison.Ordinal);
        if (exitCode == 2)
            Assert.Contains("report path: /tmp/review-vite/report.json", exception.Message,
                StringComparison.Ordinal);
        var evidence = Assert.IsType<ReviewExecutionEvidence>(exception.Evidence);
        Assert.Equal(2, evidence.Commands.Count(item => item.StepId == command.StepId
            && item.WorkspaceRole.StartsWith("candidate", StringComparison.Ordinal)));
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("pass", verdict.Status);
        Assert.Equal("command:verify-1", verdict.EvidenceChecked);
        var settled = AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(
            Report(evidence, workspace) with { FailureClassification = exception.Classification }, subject.Plan);
        Assert.Equal("ReviewInfra", settled.Outcome);
        Assert.Equal(verdict, Assert.Single(settled.Verdicts));
    }

    [Fact]
    public async Task Candidate_explicit_empty_filter_records_the_selection_without_retrying()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var filter = "FullyQualifiedName~" + new string('X', 260);
        var command = BaselineCommand(
            "dotnet() { printf 'No test matches the given testcase filter `%.256s...` in Fixture.Tests.dll\\n' \"$6\"; }; "
            + $"dotnet test Fixture.Tests.csproj -f net10.0 --filter '{filter}'", reportPassingTest: false);
        var (workspace, subject) = Workspace("attempt-empty-test-filter", subjectSha, [command], 26228,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("not-applicable", verdict.Status);
        Assert.Equal("EmptyTestSelection", verdict.Classification);
        Assert.Equal($"command:{command.StepId}", verdict.EvidenceChecked);
        Assert.Contains(filter, verdict.Summary, StringComparison.Ordinal);
        Assert.False(Assert.Single(evidence.Commands, item => item.StepId == command.StepId).RetryPerformed);
        Assert.Equal("Pass", ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan).Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Required_assertion_reports_inherited_red_and_missing_trx_remains_incomplete(bool writeReport)
    {
        if (OperatingSystem.IsWindows()) return;
        const string testClass = "Example.RequiredTests";
        const string testName = testClass + ".Assertion";
        const string filter = "FullyQualifiedName~" + testClass + ".";
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["test.sh"] = $$"""
                while [ "$1" != --results-directory ]; do shift; done
                mkdir -p "$2"
                cat > "$2/review.trx" <<'TRX'
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <TestDefinitions><UnitTest id="one"><TestMethod className="{{testClass}}" /></UnitTest></TestDefinitions>
                  <Results><UnitTestResult testId="one" testName="{{testName}}" outcome="Failed" /></Results>
                  <ResultSummary outcome="Failed">
                    <Counters total="1" passed="0" failed="1" error="0" aborted="0" />
                    <RunInfos><RunInfo outcome="Error"><Text>[xUnit.net 00:00:00.10]     {{testName}} [FAIL]</Text></RunInfo></RunInfos>
                  </ResultSummary>
                </TestRun>
                TRX
                exit 1
                """,
        });
        var (baseline, subjectSha) = await SeedSubjectBranchAsync();
        var body = writeReport ? """sh test.sh "$@" """ : "exit 1";
        var command = new ReviewCommandDto("verify-required", "build-tests", "sh",
            ["-lc", $$"""dotnet() { {{body}}; }; dotnet test Fixture.csproj --filter "{{filter}}" """],
            CompareToBaseline: true, RequiredTests: new(filter, [testClass]));
        var next = BaselineCommand("exit 0") with { StepId = "verify-next" };
        var (workspace, subject) = Workspace("required-review", subjectSha, [command, next], 26235,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var run = await workspace.ExecutePlanAsync(default);
        var settled = AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(
            Report(run, workspace), subject.Plan);
        var verdict = Assert.Single(settled.Verdicts, item => item.EvidenceChecked!
            .Split(';')[0] == "command:" + command.StepId);
        if (writeReport)
        {
            Assert.Equal("IntegrationBranchDefect", settled.Outcome);
            Assert.Equal("IntegrationBranchDefect", verdict.Classification);
            Assert.Contains(testName, verdict.Summary, StringComparison.Ordinal);
            var measured = Assert.Single(settled.Commands, item => item.StepId == command.StepId
                && item.WorkspaceRole == "candidate");
            Assert.Equal(baseline, measured.BaselineSha);
            Assert.Equal([testName], measured.PreExistingFailures);
            Assert.Empty(measured.NewFailures!);
            Assert.Contains(settled.Verdicts, item => item.EvidenceChecked == "command:" + next.StepId
                && item.Status == "pass");
        }
        else
        {
            Assert.Equal("ReviewInfra", settled.Outcome);
            Assert.Equal(ReviewRequiredTestPolicy.Incomplete, settled.FailureClassification);
            Assert.Equal(ReviewRequiredTestPolicy.Incomplete, verdict.Classification);
            Assert.Contains("VSTest report unavailable", verdict.Summary, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Candidate_report_retry_with_missing_declared_dependencies_is_harness_defect()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["package-lock.json"] = "lock-v1",
            [".gitignore"] = "node_modules/\n.nm-state\n",
        });
        var preparation = new ReviewPreparationCommandDto(
            "prepare-dependencies", PosixShell.RequirePath(),
            ["-c", "mkdir -p node_modules && touch node_modules/ready"],
            DependencyScopes: [new ReviewDependencyScopeDto("", ["package-lock.json"])],
            CoveredByDependencyScopes: true);
        var command = BaselineCommand("rm -rf node_modules; printf 'Application bundle generation complete.\\n'",
            reportPassingTest: false);
        var (workspace, _) = Workspace("attempt-candidate-report-lost-dependencies", sha,
            [command], 26226, preparation: [preparation], preserveGlobs: ["node_modules"]);
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("DependencyDirectoryMissing", exception.Classification);
        Assert.Contains("Review harness defect", exception.Message, StringComparison.Ordinal);
        Assert.Contains("candidate report retry", exception.Message, StringComparison.Ordinal);
        Assert.Equal("ReviewInfra", exception.Evidence!.Outcome);
    }

    [Fact]
    public async Task Candidate_missing_report_after_spec_list_change_is_product_finding()
    {
        var (_, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/new-spec", "frontend/src/new.spec.ts", "test('new', () => {})");
        var command = BaselineCommand(
            "case \"$PWD\" in *baseline-*) printf 'Total tests: 1\\n';; " +
            "*) printf '# tests 0\\n';; esac",
            reportPassingTest: false);
        var (workspace, subject) = Workspace("attempt-candidate-new-spec-no-report", subjectSha, [command], 26223,
            resultRef: "refs/heads/task/new-spec", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);
        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Contains("spec file list changed", Assert.Single(evidence.Verdicts).Summary, StringComparison.Ordinal);
        Assert.Equal("ProductFailure",
            ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan).Outcome);
    }

    [Fact]
    public async Task Candidate_without_report_after_test_project_change_is_product_finding()
    {
        var (_, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/disabled-tests", "backend.Tests.csproj", "<Project />");
        var command = BaselineCommand("printf 'custom check passed\\n'", reportPassingTest: false);
        var (workspace, _) = Workspace("attempt-disabled-tests-no-report", subjectSha, [command], 26227,
            resultRef: "refs/heads/task/disabled-tests", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("block", verdict.Status);
        Assert.Equal(ReviewTestReportPolicy.MissingReportClassification, verdict.Classification);
        Assert.Contains("test configuration or runner changed: backend.Tests.csproj", verdict.Summary,
            StringComparison.Ordinal);
        Assert.Equal(2, evidence.Commands.Count(item =>
            item.WorkspaceRole.StartsWith("candidate", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Zero_test_baseline_retries_and_remains_unavailable()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.NewFailure [1 ms]\\n'; exit 1; fi; " +
            "printf 'No test is available in backend.Tests.dll\\n'",
            reportPassingTest: false);
        var (workspace, _) = Workspace("attempt-zero-test-baseline", subjectSha, [command], 26228,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("BaselineUnavailable", exception.Classification);
        Assert.Equal(2, exception.Evidence!.Commands.Count(item =>
            item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Candidate_missing_report_after_spec_renamed_to_non_spec_is_product_finding()
    {
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["frontend/src/existing.spec.ts"] = "test('existing', () => {})",
        });
        var seed = Path.Combine(_root, "seed");
        await GitAsync(seed, "checkout", "-b", "task/removed-spec");
        await GitAsync(seed, "mv", "frontend/src/existing.spec.ts", "frontend/src/helper.ts");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "rename spec to helper");
        await GitAsync(seed, "push", "origin", "task/removed-spec");
        var subjectSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        var command = BaselineCommand(
            "case \"$PWD\" in *baseline-*) printf 'Total tests: 1\\n';; " +
            "*) printf 'No tests found, exiting with code 0\\n';; esac",
            reportPassingTest: false);
        var (workspace, subject) = Workspace("attempt-candidate-removed-spec-no-report", subjectSha,
            [command], 26225, resultRef: "refs/heads/task/removed-spec", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Contains("spec file list changed: frontend/src/existing.spec.ts",
            Assert.Single(evidence.Verdicts).Summary, StringComparison.Ordinal);
        Assert.Equal("ProductFailure",
            ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan).Outcome);
        Assert.Equal(2, evidence.Commands.Count(item =>
            item.WorkspaceRole.StartsWith("candidate", StringComparison.Ordinal)));
    }

    /// <summary>
    /// AGT-3089: entries written before this change (parser version 3) and an
    /// unrun test-failures result (exit 1, no failure name) are both cache
    /// misses. The baseline executes again in the next attempt.
    /// </summary>
    [Theory]
    [InlineData("parser version 3")]
    [InlineData("exit 1 without failures")]
    public async Task Unusable_baseline_cache_entry_is_executed_again_instead_of_reused(string variant)
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.ExistingFailure [1 ms]\\n  Failed Product.NewFailure [1 ms]\\n'; " +
            "else printf '  Failed Product.ExistingFailure [1 ms]\\n'; fi; exit 1");
        var first = Workspace(
            "attempt-unusable-fill",
            subjectSha,
            [command],
            26224,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await first.PrepareAsync(null!, default);
        await first.ExecutePlanAsync(default);
        await first.CleanupAsync();
        if (variant == "parser version 3")
            RewriteBaselineCacheEntries(first.BaselineCacheRoot, parserVersion: 3);
        else
            RewriteBaselineCacheEntries(first.BaselineCacheRoot, exitCode: 1, clearFailures: true);

        var second = Workspace(
            "attempt-unusable-miss",
            subjectSha,
            [command],
            26232,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await second.PrepareAsync(null!, default);
        var evidence = await second.ExecutePlanAsync(default);

        var candidate = CandidateVerification(evidence);
        Assert.False(candidate.BaselineCacheHit);
        Assert.Null(candidate.BaselineReusedFromAttemptId);
        Assert.Equal(["Product.ExistingFailure"], candidate.PreExistingFailures);
        var baseline = Assert.Single(evidence.Commands, item =>
            item is { Phase: "verification" } && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
        Assert.Null(baseline.BaselineReusedFromAttemptId);
        Assert.Equal("attempt-unusable-miss", baseline.AttemptId);
        Assert.Contains(
            ReviewBaselineReuse.ExecutedInThisAttempt,
            Assert.Single(evidence.Verdicts).Summary,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-3089 Expected 5 (AGT-3033 shape on an upgraded worker): the host
    /// still holds a version-3 entry with exit 1 and no failures for the key.
    /// The worker ignores it, builds the baseline before its --no-build test,
    /// finds it green, and the clean repeat reproduces both failures, so the
    /// delivery is charged with both names.
    /// </summary>
    [Fact]
    public async Task Upgraded_worker_ignores_an_unrun_cached_baseline_and_charges_the_reproduced_failures()
    {
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["Fixture.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
            ["Fixture.cs"] = "public class Fixture { public int Value => 1; }",
        });
        var (_, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/clock-guard", "product.txt", "subject product");
        IReadOnlyList<ReviewCommandDto> plan =
        [
            IsolatedBuildPlan()[0],
            new("verify-test", "test", PosixShell.RequirePath(),
                ["-c",
                    "test -f bin/Debug/net10.0/Fixture.dll || " +
                    "{ printf 'The argument bin/Debug/net10.0/Fixture.dll is invalid.\\n' >&2; exit 1; }; " +
                    ": 'dotnet test --no-build'; " +
                    "if grep -q subject product.txt; then " +
                    "printf '  Failed Product.ClockGuard [1 ms]\\n  Failed Product.WaitsOn [1 ms]\\n'; exit 1; fi; " +
                    "printf 'Total tests: 1\\n'"],
                CompareToBaseline: true),
        ];
        var first = Workspace("attempt-clock-guard-fill", subjectSha, plan, 26240,
            resultRef: "refs/heads/task/clock-guard", integrationRef: "refs/heads/main").Workspace;
        await first.PrepareAsync(null!, default);
        await first.ExecutePlanAsync(default);
        await first.CleanupAsync();
        RewriteBaselineCacheEntries(
            first.BaselineCacheRoot, parserVersion: 3, exitCode: 1, clearFailures: true);

        var (second, subject) = Workspace("attempt-clock-guard", subjectSha, plan, 26248,
            resultRef: "refs/heads/task/clock-guard", integrationRef: "refs/heads/main");
        await second.PrepareAsync(null!, default);
        var evidence = await second.ExecutePlanAsync(default);
        var normalized = ReviewReportDiagnosisPolicy.Normalize(Report(evidence, second), subject.Plan);

        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Equal("ProductFailure", normalized.Outcome);
        Assert.Equal(DeliveryFailureDiagnosis.Product, normalized.FailureClassification);
        var candidate = Assert.Single(evidence.Commands, item =>
            item is { StepId: "verify-test", Phase: "verification", WorkspaceRole: "candidate" });
        Assert.False(candidate.BaselineCacheHit);
        Assert.Equal(0, candidate.BaselineExitCode);
        // The baseline test exits 1 unless the DLL exists, so a green baseline
        // proves it was built before its --no-build run.
        Assert.Contains(evidence.Commands, item => item.StepId == "verify-test"
            && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal) && item.ExitCode == 0);
        Assert.Contains(evidence.Commands, item => item is
            { StepId: "verify-test", WorkspaceRole: "clean-repeat", ExitCode: > 0 });
        var verdict = Assert.Single(evidence.Verdicts, item => item.Aspect == "test");
        Assert.Equal("block", verdict.Status);
        Assert.Equal(DeliveryFailureDiagnosis.Product, verdict.Classification);
        Assert.Contains("Product.ClockGuard", verdict.Missing, StringComparison.Ordinal);
        Assert.Contains("Product.WaitsOn", verdict.Missing, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("same key", true)]
    [InlineData("other repository", false)]
    [InlineData("other baseline", false)]
    [InlineData("other command", false)]
    [InlineData("other toolchain", false)]
    [InlineData("other declaration", false)]
    [InlineData("old environment contract", false)]
    [InlineData("other environment contract", false)]
    [InlineData("missing envelope", false)]
    [InlineData("wrong measured declaration", false)]
    [InlineData("older parser", false)]
    [InlineData("parser version 3", false)]
    [InlineData("expired", false)]
    [InlineData("wrong mode", false)]
    [InlineData("test-failures exit 1 without failures", false)]
    [InlineData("test-failures exit 0 without failures", false)]
    [InlineData("test-failures exit 0 with zero tests", false)]
    [InlineData("test-failures exit 0 with test summary", true)]
    [InlineData("test-failures exit 1 with wrapper only", false)]
    [InlineData("exit-status exit 1", true)]
    public void Baseline_cache_reuse_decision_matrix(string variant, bool reusable)
    {
        var now = new DateTime(2026, 9, 15, 20, 0, 0, DateTimeKind.Utc);
        Assert.Equal(TimeSpan.FromHours(24), ReviewBaselineResultCache.MaximumAge);
        var key = new ReviewBaselineCacheKey("repo", new string('a', 40), "command", "toolchain",
            TestEnvelope.DeclaredDigest(TestEnvelope.EmptyEnvironment), ReviewBaselineResultCache.EnvironmentContractVersion);
        var entry = Entry(key, now.AddHours(-2));
        var mode = ReviewBaselineModes.TestFailures;
        entry = variant switch
        {
            "same key" => entry,
            "other repository" => entry with { RepositoryId = "other-repo" },
            "other baseline" => entry with { BaselineSha = new string('b', 40) },
            "other command" => entry with { CommandHash = "other-command" },
            "other toolchain" => entry with { ToolchainFingerprint = "other-toolchain" },
            "other declaration" => entry with { DeclaredEnvironmentDigest = "other-declaration" },
            "old environment contract" => entry with { DeclaredEnvironmentDigest = null, EnvironmentContractVersion = 0 },
            "other environment contract" => entry with { EnvironmentContractVersion = key.EnvironmentContractVersion + 1 },
            "missing envelope" => entry with { Envelope = null },
            "wrong measured declaration" => entry with
                { Envelope = entry.Envelope! with { DeclaredEnvironmentDigest = "candidate-declaration" } },
            "older parser" => entry with { ParserVersion = 2 },
            "parser version 3" => entry with { ParserVersion = 3 },
            "expired" => entry with { CreatedAt = now.AddHours(-25) },
            "wrong mode" => entry with { BaselineMode = ReviewBaselineModes.ExitStatus },
            // AGT-3089: "The argument ... is invalid" exited 1 and ran no test.
            "test-failures exit 1 without failures" => entry with { ExitCode = 1, Failures = [] },
            "test-failures exit 0 without failures" => entry with { ExitCode = 0, Failures = [] },
            "test-failures exit 0 with zero tests" => entry with
            {
                ExitCode = 0,
                Failures = [],
                StdOut = "Passed! - Failed: 0, Passed: 0, Skipped: 0, Total: 0",
            },
            "test-failures exit 0 with test summary" => entry with
            {
                ExitCode = 0,
                Failures = [],
                StdOut = "Passed! - Failed: 0, Passed: 12, Skipped: 0, Total: 12",
            },
            "test-failures exit 1 with wrapper only" => entry with
            {
                Failures = ["npm script test"],
                StdOut = "npm ERR! test failed",
            },
            "exit-status exit 1" => entry with
            {
                BaselineMode = mode = ReviewBaselineModes.ExitStatus,
                ExitCode = 1,
                Failures = [],
            },
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, null),
        };

        Assert.Equal(
            reusable,
            ReviewBaselineResultCache.IsReusable(entry, key, CurrentParserVersion, mode, now));
    }

    [Fact]
    public void Baseline_cache_path_binds_declaration_and_environment_contract()
    {
        var key = new ReviewBaselineCacheKey("repo", new string('a', 40), "command", "toolchain",
            "healthy-digest", ReviewBaselineResultCache.EnvironmentContractVersion);
        var path = ReviewBaselineResultCache.EntryPath(_root, key);

        Assert.NotEqual(path, ReviewBaselineResultCache.EntryPath(_root,
            key with { DeclaredEnvironmentDigest = "broken-digest" }));
        Assert.NotEqual(path, ReviewBaselineResultCache.EntryPath(_root,
            key with { EnvironmentContractVersion = 0 }));
    }

    [Fact]
    public async Task Baseline_cache_prune_drops_results_the_integration_branch_no_longer_contains()
    {
        var now = new DateTime(2026, 9, 15, 20, 0, 0, DateTimeKind.Utc);
        var root = Path.Combine(_root, "baseline-cache");
        var onBranch = new ReviewBaselineCacheKey("repo", new string('a', 40), "command", "toolchain",
            TestEnvelope.DeclaredDigest(TestEnvelope.EmptyEnvironment), ReviewBaselineResultCache.EnvironmentContractVersion);
        var rebasedAway = onBranch with { BaselineSha = new string('b', 40) };
        var stale = onBranch with { BaselineSha = new string('c', 40) };
        await ReviewBaselineResultCache.WriteAsync(
            ReviewBaselineResultCache.EntryPath(root, onBranch), Entry(onBranch, now.AddHours(-1)), default);
        await ReviewBaselineResultCache.WriteAsync(
            ReviewBaselineResultCache.EntryPath(root, rebasedAway), Entry(rebasedAway, now.AddHours(-1)), default);
        await ReviewBaselineResultCache.WriteAsync(
            ReviewBaselineResultCache.EntryPath(root, stale),
            Entry(stale, now.AddHours(-25)),
            default);

        var result = await ReviewBaselineResultCache.PruneAsync(
            root,
            "repo",
            (sha, _) => Task.FromResult(!sha.Equals(rebasedAway.BaselineSha, StringComparison.Ordinal)),
            now,
            _ => { },
            default);

        Assert.Equal(new ReviewBaselineCachePruneResult(3, 1, 1, 0), result);
        Assert.True(File.Exists(ReviewBaselineResultCache.EntryPath(root, onBranch)));
        Assert.False(File.Exists(ReviewBaselineResultCache.EntryPath(root, rebasedAway)));
        Assert.False(File.Exists(ReviewBaselineResultCache.EntryPath(root, stale)));
    }

    /// <summary>Parser version the workspace writes and requires (AGT-3089 raised it to 4).</summary>
    private const int CurrentParserVersion = 4;

    private static BaselineCacheEntry Entry(
        ReviewBaselineCacheKey key,
        DateTime createdAt,
        int parserVersion = CurrentParserVersion)
        => new(
            parserVersion,
            key.RepositoryId,
            key.BaselineSha,
            key.CommandHash,
            key.ToolchainFingerprint,
            "attempt-source",
            key.BaselineSha,
            new string('t', 40),
            1,
            ["Product.ExistingFailure"],
            "baseline stdout",
            "baseline stderr",
            createdAt,
            ReviewBaselineModes.TestFailures,
            key.DeclaredEnvironmentDigest,
            key.EnvironmentContractVersion,
            new PostMergeEnvelopeFingerprint("names", key.DeclaredEnvironmentDigest!, "none", null,
                TestEnvelope.ProcessorCount, null, "verify", null, null));

    /// <summary>
    /// Rewrites every stored baseline entry in place and keeps its CreatedAt,
    /// so the entry stays within the cache lifetime and only the rewritten
    /// fields can make it unusable.
    /// </summary>
    private static void RewriteBaselineCacheEntries(
        string root,
        int? parserVersion = null,
        int? exitCode = null,
        bool clearFailures = false)
    {
        var paths = Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories).ToArray();
        Assert.NotEmpty(paths);
        foreach (var path in paths)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            if (parserVersion is { } version) node["ParserVersion"] = version;
            if (exitCode is { } code) node["ExitCode"] = code;
            if (clearFailures) node["Failures"] = new System.Text.Json.Nodes.JsonArray();
            File.WriteAllText(path, node.ToJsonString());
        }
    }

    private static void AgeBaselineCacheEntries(string root, DateTime createdAt)
    {
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories))
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            node["CreatedAt"] = createdAt;
            File.WriteAllText(path, node.ToJsonString());
        }
    }

    private static string BaselineArtifactText(ReviewExecutionEvidence evidence, string stream)
    {
        var command = Assert.Single(evidence.Commands, item =>
            item is { Phase: "verification" }
            && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
        var artifact = Assert.Single(evidence.Artifacts, item =>
            item.Name == $"{command.WorkspaceRole}.{command.StepId}.{stream}.log");
        return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(artifact.ContentBase64!));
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

    private const string VitestFailure =
        "|frontend| src/app/agt3650-flaky-fixture.spec.ts > ReviewFlakyFixture > nested group > fails only on the first run (AGT-3650)";

    private static string RepeatFixture(string name)
        => Path.Combine(AppContext.BaseDirectory, "Fixtures", "review-repeats", name);

    /// <summary>
    /// A Vitest step whose first run fails one test and whose clean repeat
    /// prints <paramref name="repeat"/> (real Vitest output). The repeat
    /// shell honours the reporter switch the way frontend/vitest.config.ts does.
    /// </summary>
    private async Task<(RemoteReviewWorkspace Workspace, ReviewCommandDto Command)> VitestFlakeAsync(
        string attemptId, int portBase, string repeat)
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var marker = Path.Combine(_root, attemptId + "-first-run-seen");
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            $"if test ! -f '{marker}'; then touch '{marker}'; " +
            $"cat '{RepeatFixture("vitest-default-failed.stdout.txt")}'; " +
            $"cat '{RepeatFixture("vitest-default-failed.stderr.txt")}' >&2; exit 1; fi; " +
            $"{repeat}; fi; exit 0");
        var (workspace, _) = Workspace(attemptId, subjectSha, [command], portBase,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        return (workspace, command);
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

    /// <summary>
    /// AGT-2993: a compose scenario on an almost full runner disk is refused as
    /// a typed infrastructure outcome before it builds anything, with the
    /// measured free space in the journal.
    /// </summary>
    [Fact]
    public async Task A_compose_scenario_below_the_free_disk_floor_is_refused_before_it_starts()
    {
        var sha = await SeedOriginAsync();
        var marker = Path.Combine(_root, "compose-scenario-started");
        var command = await FakeComposeScenarioCommandAsync(marker);
        var journal = new List<string>();
        // Every real disk has less than 100 % free, so this floor always refuses.
        var (workspace, _) = Workspace(
            "attempt-scenario-disk-low",
            sha,
            [command],
            26990,
            composeScenarioMinFreePercent: 100,
            log: line => { lock (journal) journal.Add(line); });
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal(ComposeScenarioDiskAdmission.DiskLowClassification, exception.Classification);
        Assert.Equal("ReviewInfra", exception.Evidence?.Outcome);
        Assert.Contains("below the 100 % floor", exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(marker));
        Assert.Contains(journal, line =>
            line.StartsWith("review-compose-scenario-disk step=verify-scenario ", StringComparison.Ordinal)
            && line.Contains("minFreePercent=100 decision=refuse", StringComparison.Ordinal));
    }

    /// <summary>
    /// AGT-2993 review finding: <c>out=$(scripts/scenario.sh --target compose)</c>
    /// executes the scenario as much as a bare call does, so it is refused too.
    /// </summary>
    [Fact]
    public async Task A_compose_scenario_inside_a_command_substitution_is_refused_below_the_floor()
    {
        var sha = await SeedOriginAsync();
        var marker = Path.Combine(_root, "compose-scenario-substituted");
        var command = await FakeComposeScenarioCommandAsync(marker, viaCommandSubstitution: true);
        var journal = new List<string>();
        var (workspace, _) = Workspace(
            "attempt-scenario-substitution",
            sha,
            [command],
            27005,
            composeScenarioMinFreePercent: 100,
            log: line => { lock (journal) journal.Add(line); });
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal(ComposeScenarioDiskAdmission.DiskLowClassification, exception.Classification);
        Assert.False(File.Exists(marker));
        Assert.Contains(journal, line =>
            line.StartsWith("review-compose-scenario-disk step=verify-scenario ", StringComparison.Ordinal)
            && line.Contains("decision=refuse", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("-u FOO")]
    [InlineData("-a scenario-run")]
    [InlineData("--argv0 scenario-run")]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task An_env_operand_wrapped_compose_scenario_is_refused_before_it_starts(string envOptions)
    {
        var sha = await SeedOriginAsync();
        var marker = Path.Combine(_root, "compose-scenario-env-operand");
        var command = await FakeComposeScenarioCommandAsync(marker, envOptions: envOptions);
        var (workspace, _) = Workspace(
            "attempt-scenario-env-operand",
            sha,
            [command],
            27006,
            composeScenarioMinFreePercent: 100);
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal(ComposeScenarioDiskAdmission.DiskLowClassification, exception.Classification);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task A_compose_scenario_above_the_floor_runs_and_logs_the_free_disk()
    {
        var sha = await SeedOriginAsync();
        var marker = Path.Combine(_root, "compose-scenario-admitted");
        var command = await FakeComposeScenarioCommandAsync(marker);
        var journal = new List<string>();
        var (workspace, _) = Workspace(
            "attempt-scenario-disk-ok",
            sha,
            [command],
            26995,
            composeScenarioMinFreePercent: 0,
            log: line => { lock (journal) journal.Add(line); });
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.True(File.Exists(marker));
        Assert.Contains(journal, line =>
            line.StartsWith("review-compose-scenario-disk step=verify-scenario ", StringComparison.Ordinal)
            && line.Contains("decision=admit", StringComparison.Ordinal)
            && !line.Contains("freeBytes=unknown", StringComparison.Ordinal));
    }

    /// <summary>
    /// AGT-2993 review finding: a step that only mentions the scenario (in a
    /// comment, an <c>echo</c> or quoted data) never builds an image, so even a
    /// floor that refuses every real compose scenario must not refuse it.
    /// </summary>
    [Fact]
    public async Task A_command_that_only_mentions_the_compose_scenario_is_not_gated_on_disk()
    {
        var sha = await SeedOriginAsync();
        var marker = PosixShell.ToShellPath(Path.Combine(_root, "mention-only-ran"));
        var command = new ReviewCommandDto(
            "verify-mention",
            "build-tests",
            PosixShell.RequirePath(),
            ["-lc", $"echo 'scripts/scenario.sh --target compose' && touch '{marker}' # scripts/scenario.sh --target compose --level full"]);
        var journal = new List<string>();
        var (workspace, _) = Workspace(
            "attempt-scenario-mention",
            sha,
            [command],
            27000,
            composeScenarioMinFreePercent: 100,
            log: line => { lock (journal) journal.Add(line); });
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.True(File.Exists(Path.Combine(_root, "mention-only-ran")));
        Assert.DoesNotContain(journal, line =>
            line.StartsWith("review-compose-scenario-disk ", StringComparison.Ordinal));
    }

    /// <summary>
    /// A stand-in <c>scripts/scenario.sh</c> outside the checkout that only
    /// touches <paramref name="marker"/>, executed the way a verify command
    /// runs the real one: <c>sh -lc 'SCENARIO_PROVIDER_REVIEW=1 sh .../scripts/scenario.sh --target compose --level full'</c>,
    /// or captured as <c>out=$(...)</c>.
    /// </summary>
    private async Task<ReviewCommandDto> FakeComposeScenarioCommandAsync(
        string marker,
        bool viaCommandSubstitution = false,
        string? envOptions = null)
    {
        var script = Path.Combine(_root, "fake-scenario", "scripts", "scenario.sh");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        await File.WriteAllTextAsync(script, $"touch '{PosixShell.ToShellPath(marker)}'\n");
        return new ReviewCommandDto(
            "verify-scenario",
            "scenario",
            PosixShell.RequirePath(),
            ["-lc", viaCommandSubstitution
                ? $"out=$(SCENARIO_PROVIDER_REVIEW=1 sh '{PosixShell.ToShellPath(script)}' --target compose --level full) && echo \"$out\""
                : $"SCENARIO_PROVIDER_REVIEW=1 {(envOptions is not null ? $"env {envOptions} " : "")}sh '{PosixShell.ToShellPath(script)}' --target compose --level full"]);
    }

    /// <summary>
    /// AGT-2820: four concurrent reviews sat on the same <c>dotnet test</c> at
    /// 0.0% CPU with nothing written for ten minutes and a host load average of
    /// 0.47. Each would have held its review slot for the full two-hour command
    /// budget, so one stuck batch cost eight review-hours.
    /// </summary>
    [Fact]
    public async Task A_command_that_goes_completely_silent_is_killed_long_before_its_budget()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = new ReviewCommandDto(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "echo working; sleep 600"],
            TimeoutSeconds: 7200);
        var (workspace, _) = Workspace(
            "attempt-stalled",
            subjectSha,
            [command],
            26160,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main",
            commandSilenceWatchdogSeconds: 2);
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("CommandStalled", exception.Classification);
        Assert.Contains("produced no output for", exception.Message, StringComparison.Ordinal);
        Assert.Contains("silence watchdog", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-2851 incident: an operator raised the silence window past the
    /// no-CPU-progress window trying to stop false-positive kills, but attempts
    /// kept getting reported as <c>CommandStalled</c> (silence) rather than
    /// <c>NoCpuProgress</c> - the wrong detector for the operator to have tuned.
    /// A command that is both silent and CPU-idle the whole time must be
    /// attributed to whichever watchdog actually reaches its own threshold
    /// first, never to the one with the larger configured window.
    /// </summary>
    [SkippableFact]
    public async Task A_looser_silence_window_never_relabels_a_no_cpu_progress_kill_as_silence()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The hang watchdog reads process CPU time from /proc.");
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = new ReviewCommandDto(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "sleep 100"],
            TimeoutSeconds: 30);
        var (workspace, _) = Workspace(
            "attempt-mislabel-guard",
            subjectSha,
            [command],
            26192,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main",
            // Silence window (25s) is deliberately looser than the derived
            // no-CPU-progress window (max(2, 30 * 0.5) = 15s): the CPU detector
            // must reach its own threshold first and own the classification.
            commandSilenceWatchdogSeconds: 25,
            reviewNoCpuProgressSeconds: 2);
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("NoCpuProgress", exception.Classification);
        Assert.Contains("detector=no-cpu-progress", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("detector=silence", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("silence watchdog", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The watchdog must never shorten a command that is still talking, and a
    /// command whose own budget is tighter than the window keeps its budget.
    /// </summary>
    [Fact]
    public async Task A_command_that_keeps_talking_is_left_alone_by_the_silence_watchdog()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = new ReviewCommandDto(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "for i in 1 2 3 4 5 6; do echo tick $i; sleep 1; done"],
            TimeoutSeconds: 7200);
        var (workspace, _) = Workspace(
            "attempt-talking",
            subjectSha,
            [command],
            26168,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main",
            commandSilenceWatchdogSeconds: 3);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        var commandEvidence = CandidateVerification(evidence);
        Assert.Equal(0, commandEvidence.ExitCode);
        Assert.Null(commandEvidence.Signal);
    }

    /// <summary>
    /// AGT-2851: a review host's no-CPU-progress watchdog cannot tell a test
    /// process sleeping through a real integration wait apart from a deadlock by
    /// CPU alone, so its window has to scale with the command's own budget
    /// instead of staying a small fixed floor. Seven seconds of pure silence
    /// would have tripped the old flat 3s-style floor immediately; it survives
    /// here because the effective window grows to half the 20s budget.
    /// </summary>
    [SkippableFact]
    public async Task A_quiet_test_wait_within_budget_survives_the_no_cpu_progress_watchdog()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The hang watchdog reads process CPU time from /proc.");
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = new ReviewCommandDto(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "sleep 7; echo done"],
            TimeoutSeconds: 20);
        var (workspace, _) = Workspace(
            "attempt-quiet-wait",
            subjectSha,
            [command],
            26176,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main",
            reviewNoCpuProgressSeconds: 3);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        var commandEvidence = CandidateVerification(evidence);
        Assert.Equal(0, commandEvidence.ExitCode);
        Assert.Null(commandEvidence.Signal);
    }

    /// <summary>
    /// AGT-2851: growing the no-CPU-progress window with the command budget must
    /// not defeat the watchdog outright - a tree that never clears its CPU floor
    /// is still reaped well inside its budget, and the report names the detector
    /// and the effective window and measured CPU instead of guessing.
    /// </summary>
    [SkippableFact]
    public async Task A_command_with_no_cpu_progress_is_still_killed_and_the_report_names_the_detector()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The hang watchdog reads process CPU time from /proc.");
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = new ReviewCommandDto(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "sleep 100"],
            TimeoutSeconds: 30);
        var (workspace, _) = Workspace(
            "attempt-blocked-tree",
            subjectSha,
            [command],
            26184,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main",
            reviewNoCpuProgressSeconds: 2);
        await workspace.PrepareAsync(null!, default);
        var started = DateTime.UtcNow;

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));
        var elapsed = DateTime.UtcNow - started;

        Assert.Equal("NoCpuProgress", exception.Classification);
        Assert.Contains("detector=no-cpu-progress", exception.Message, StringComparison.Ordinal);
        Assert.Contains("15s no-CPU-progress window", exception.Message, StringComparison.Ordinal);
        Assert.Contains("verify-2", exception.Message, StringComparison.Ordinal);
        // Reaped around the derived window (half the 30s budget), never the
        // full budget and never the command's own 100s sleep.
        Assert.True(elapsed < TimeSpan.FromSeconds(25), $"expected a kill near the 15s window, took {elapsed}");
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

    /// <summary>
    /// A deterministic lint gate: baseline-compared on exit status, because there
    /// are no test-failure names to diff (AGT-2819).
    /// </summary>
    private static ReviewCommandDto LintCommand(string shell)
        => new(
            "verify-5",
            "lint",
            PosixShell.RequirePath(),
            ["-c", shell],
            CompareToBaseline: true,
            BaselineMode: ReviewBaselineModes.ExitStatus);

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

    private const string IntegrationBranchDefectClassification = "IntegrationBranchDefect";

    private async Task<(string BaselineSha, string SubjectSha)> SeedCachedBaselineFixtureAsync(string baselineState)
    {
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["package-lock.json"] = "lock-v1",
            [".gitignore"] = "node_modules/\n.nm-state\n",
            ["state.txt"] = baselineState,
        });
        return await SeedSubjectBranchWithFileAsync("task/cache-state", "state.txt", "fixed");
    }

    private static ReviewPreparationCommandDto CachePreparation()
        => new("prepare-1", PosixShell.RequirePath(), ["-c", "mkdir -p node_modules"],
            DependencyScopes: [new ReviewDependencyScopeDto("", ["package-lock.json"])]);

    /// <summary>
    /// A build-like step (it names <c>dotnet build</c>, as the incident's
    /// verify-1 did) that fails on a poisoned dependency directory.
    /// </summary>
    private static ReviewCommandDto CachedStateBuild(string stepId, string extraFailure)
        => new(stepId, "build", PosixShell.RequirePath(),
            ["-c", $"if [ -f node_modules/poison ]{extraFailure}; then " +
                   "echo 'FATAL: cached dependency state is broken'; echo 'npm notice' >&2; exit 1; fi; " +
                   ": 'dotnet build'"],
            CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus);

    private string DependencyCacheContent(RemoteReviewWorkspace workspace, string role)
        => Path.Combine(DependencyCacheSession.CachePath(
            workspace.DependencyCacheRoot, TaskServerClient.RepositoryIdentity(_origin)!, role), "content");

    /// <summary>Poisons the saved candidate entry and copies it to the baseline role.</summary>
    private void PoisonDependencyCache(RemoteReviewWorkspace workspace)
    {
        var candidate = DependencyCacheContent(workspace, "candidate");
        Assert.True(Directory.Exists(Path.Combine(candidate, "node_modules")), "the seed attempt saved no cache entry");
        File.WriteAllText(Path.Combine(candidate, "node_modules", "poison"), "torn");
        var baseline = DependencyCacheContent(workspace, "baseline");
        foreach (var file in Directory.EnumerateFiles(candidate, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(baseline, Path.GetRelativePath(candidate, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static IReadOnlyList<ReviewCommandDto> IsolatedBuildPlan()
        => [
            new("verify-build", "build", PosixShell.RequirePath(),
                ["-c", "dotnet build Fixture.csproj --nologo -v:q"],
                CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus),
            new("verify-test", "test", PosixShell.RequirePath(),
                ["-c", "test -f bin/Debug/net10.0/Fixture.dll; result=$?; : 'dotnet test --no-build'; exit $result"],
                CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus),
        ];

    private static ReviewReportRequest Report(
        ReviewExecutionEvidence evidence, RemoteReviewWorkspace workspace)
        => new("review-executor", "review-instance", "lease-test", 1, "report-test",
            evidence.Outcome, null, null, evidence.Workspace, workspace.EnvironmentEvidence(),
            evidence.Commands, evidence.Artifacts, evidence.Verdicts);

    private static ReviewCommandDto BaselineCommand(string shell, bool reportPassingTest = true)
        => new(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", reportPassingTest
                ? $"( {shell}\n); result=$?; if [ \"$result\" -eq 0 ]; then printf 'Total tests: 1\\n'; fi; exit \"$result\""
                : shell],
            CompareToBaseline: true);

    private string CreateReviewDirectory(string name, DateTime lastWriteTimeUtc)
    {
        var path = Path.Combine(_reviewRoot, name);
        Directory.CreateDirectory(path);
        Directory.SetLastWriteTimeUtc(path, lastWriteTimeUtc);
        return path;
    }

    private (RemoteReviewWorkspace Workspace, ReviewSubjectDto Subject) Workspace(
        string attemptId,
        string sha,
        IReadOnlyList<ReviewCommandDto> commands,
        int portBase,
        long fence = 1,
        string? resultRef = null,
        string? integrationRef = null,
        IReadOnlyList<ReviewPreparationCommandDto>? preparation = null,
        IReadOnlyList<string>? preserveGlobs = null,
        string? codexCliBin = null,
        int commandSilenceWatchdogSeconds = 600,
        int reviewNoCpuProgressSeconds = 900,
        int composeScenarioMinFreePercent = ComposeScenarioDiskAdmission.DefaultMinFreePercent,
        int reviewAspectParallelism = ReviewAspectFanOut.MaximumParallelism,
        Action<string>? log = null,
        Func<string, Task<FailureFingerprintHistoryDto?>>? historyReader = null,
        AgentRunner.SourceFacts.ISourceFactsClient? sourceFacts = null,
        bool productionTempBase = false,
        string? planCommitSha = null,
        IReadOnlyList<ProjectTestQuarantine>? quarantines = null,
        ReviewDeliveryRange? deliveryRange = null,
        ScopedReviewPlanDto? scopedReview = null)
    {
        var repositoryId = TaskServerClient.RepositoryIdentity(_origin)!;
        var subject = new ReviewSubjectDto(
            "subject-" + attemptId,
            "task-" + attemptId,
            "run-" + attemptId,
            repositoryId,
            _origin,
            sha,
            resultRef ?? "refs/heads/main",
            null,
            null,
            "coding-host",
            "policy",
            new ReviewPlanDto(
                commands,
                commands.Select(command => command.Aspect).ToArray(),
                IntegrationRef: integrationRef,
                Preparation: preparation,
                PreserveGlobs: preserveGlobs,
                ScopedReview: scopedReview,
                PlanCommitSha: planCommitSha) { Quarantines = quarantines ?? [] },
            DateTime.UtcNow) { DeliveryRange = deliveryRange };
        var lease = new ReviewLeaseDto(
            "lease-" + attemptId,
            attemptId,
            subject.SubjectId,
            "review-executor",
            "review-instance",
            "review-host",
            fence,
            DateTime.UtcNow,
            DateTime.UtcNow.AddMinutes(2),
            "active",
            $"review-{attemptId}-f{fence}",
            portBase);
        var options = new RunnerOptions
        {
            ServerUrl = "http://localhost",
            RunnerId = "review-executor",
            RunnerName = "review-executor",
            Hostname = "review-host",
            BackendName = "remote-review",
            Role = "review",
            WorkDir = Path.Combine(_root, "coding"),
            ReviewWorkDir = _reviewRoot,
            BaseBranch = "main",
            ClaudeCliBin = "unused",
            CodexCliBin = codexCliBin ?? "codex",
            TtlSeconds = 120,
            HeartbeatSeconds = 30,
            CommandSilenceWatchdogSeconds = commandSilenceWatchdogSeconds,
            ReviewNoCpuProgressSeconds = reviewNoCpuProgressSeconds,
            ComposeScenarioMinFreePercent = composeScenarioMinFreePercent,
            ReviewAspectParallelism = reviewAspectParallelism,
            // Keeps the short attempt temp roots inside the test root; the
            // socket-length tests measure the production base.
            ReviewTempBase = productionTempBase ? null : TestTempBase,
        };
        return (new RemoteReviewWorkspace(options, subject, lease, log ?? (_ => { }),
            historyReader ?? (_ => Task.FromResult<FailureFingerprintHistoryDto?>(null)),
            sourceFacts: sourceFacts), subject);
    }

    private async Task<(string BaselineSha, string SubjectSha)> SeedSubjectBranchAsync()
    {
        var baselineSha = await SeedOriginAsync();
        var seed = Path.Combine(_root, "seed");
        var branch = await GitAsync(seed, "branch", "--list", "task/new-failure");
        if (branch.StdOut.Length == 0)
        {
            await GitAsync(seed, "checkout", "-b", "task/new-failure");
            await File.WriteAllTextAsync(Path.Combine(seed, "product.txt"), "subject product");
            await GitAsync(seed, "add", "product.txt");
            await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "commit", "-m", "subject");
            await GitAsync(seed, "push", "origin", "task/new-failure");
        }
        var subjectSha = (await GitAsync(seed, "rev-parse", "task/new-failure")).StdOut.Trim();
        return (baselineSha, subjectSha);
    }

    private async Task<(string BaselineSha, string SubjectSha)> SeedSubjectBranchWithFileAsync(
        string branch,
        string relativePath,
        string content)
    {
        var baselineSha = await SeedOriginAsync();
        var seed = Path.Combine(_root, "seed");
        await GitAsync(seed, "checkout", "-b", branch);
        var path = Path.Combine(seed, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
        await GitAsync(seed, "add", relativePath);
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "fixture delivery");
        await GitAsync(seed, "push", "origin", branch);
        return (baselineSha, (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim());
    }

    private async Task<string> SeedOriginAsync()
    {
        Directory.CreateDirectory(_root);
        if (Directory.Exists(_origin))
            return (await GitAsync(_origin, "rev-parse", "refs/heads/main")).StdOut.Trim();
        var seed = Path.Combine(_root, "seed");
        // Built once per test process; each test starts from a copy (AGT-3419).
        GitRepositoryTemplate.CopyTo("remote-review-workspace:origin:v1", _root,
            root => Task.Run(() => BuildSeededOriginAsync(root)).GetAwaiter().GetResult());
        return (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
    }

    private static async Task BuildSeededOriginAsync(string root)
    {
        var origin = Path.Combine(root, "origin.git");
        var seed = Path.Combine(root, "seed");
        await GitAsync(root, "init", "--bare", origin);
        await GitAsync(root, "init", "-b", "main", seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "product.txt"), "immutable product");
        await GitAsync(seed, "add", "product.txt");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "result");
        await GitAsync(seed, "remote", "add", "origin", origin);
        await GitAsync(seed, "push", "origin", "main");
    }

    private async Task<string> SeedOriginWithFilesAsync(IReadOnlyDictionary<string, string> files)
    {
        Directory.CreateDirectory(_root);
        var seed = Path.Combine(_root, "seed");
        await GitAsync(_root, "init", "--bare", _origin);
        await GitAsync(_root, "init", "-b", "main", seed);
        foreach (var (relativePath, content) in files)
        {
            var path = Path.Combine(seed, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content);
            if (!OperatingSystem.IsWindows()
                && (relativePath.Equals("frontend/fixture-cli/index.js", StringComparison.Ordinal)
                    || relativePath.Equals("scripts/test.sh", StringComparison.Ordinal)
                    || relativePath.Equals(".agent-studio/prepare", StringComparison.Ordinal)))
            {
                File.SetUnixFileMode(
                    path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }
        await File.WriteAllTextAsync(Path.Combine(seed, "product.txt"), "immutable product");
        await GitAsync(seed, "add", "--all");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "result");
        await GitAsync(seed, "remote", "add", "origin", _origin);
        await GitAsync(seed, "push", "origin", "main");
        return (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
    }

    private static string ArtifactText(
        IReadOnlyList<ReviewArtifactEvidenceDto> artifacts,
        string digest)
    {
        var artifact = Assert.Single(artifacts, item => item.Sha256 == digest);
        return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(artifact.ContentBase64!));
    }

    private static ReviewCommandEvidenceDto CandidateVerification(ReviewExecutionEvidence evidence)
        => Assert.Single(evidence.Commands, item =>
            item is { Phase: "verification", WorkspaceRole: "candidate" });

    private static async Task<ProcessResult> GitAsync(string workingDirectory, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, workingDirectory);
        Assert.True(result.Success, result.StdErr);
        return result;
    }

    public void Dispose()
    {
        ResilientDirectory.TryDelete(_root);
    }
}
