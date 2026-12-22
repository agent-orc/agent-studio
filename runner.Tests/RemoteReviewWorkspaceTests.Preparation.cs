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
/// Declared project preparation, dependency preparation and its cache, attempt
/// temp paths, retention, and tool or disk failures that are review infrastructure.
/// </summary>
public sealed partial class RemoteReviewWorkspacePreparationTests : RemoteReviewWorkspaceTests
{
    private protected override int PortBlock => 30_000;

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
}
