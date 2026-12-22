using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ProjectExecutionStageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("execution-stage-").FullName;

    [Theory]
    [InlineData("parallelGroup: Invalid Group")]
    [InlineData("memory: 1 GB")]
    [InlineData("memory: 0 MiB")]
    [InlineData("memory: 1025 GiB")]
    [InlineData("maxPerHost: 1")]
    [InlineData("memory: 1 GiB\n    maxPerHost: 65")]
    [InlineData("memory: 1 GiB\n    measuredFloor: 2 GiB\n    peakMarginPercent: 25")]
    [InlineData("memory: 1 GiB\n    measuredFloor: 1 GiB")]
    [InlineData("timeoutSeconds: 43201")]
    [InlineData("environment:\n      TMPDIR: /tmp")]
    [InlineData("environment:\n      CC_MODE: release\n      cc_mode: debug")]
    [InlineData("environment:\n      BUILD_TOKEN: fixture")]
    [InlineData("memory: 1 GiB\n    memory: 2 GiB")]
    [InlineData("memory: 1 GiB\n  - id: compile\n    kind: build\n    command: true")]
    public async Task Invalid_declarations_refuse_gate_and_dry_run_before_launch(string badFields)
    {
        WriteDefinition("true", badFields);
        var fallback = new BuildProfile { BuildCmds = ["exit 2"] };
        var dryRun = BuildProfileDryRunPlanner.Resolve(_root, fallback);
        Assert.Empty(dryRun.Steps);
        Assert.Equal(VerifyDefinitionState.Missing, VerifyDefinitionPolicy.Classify(dryRun.Verification));
        Assert.Contains(dryRun.Verification.StageIssues, issue => issue.Code == "stage-invalid");
        var gate = await Run(fallback);
        Assert.Equal(BuildTestGateFailureKind.InvalidStageDeclaration, gate.FailureKind);
        Assert.NotEmpty(gate.ProjectDefinitionIssues);
        Assert.Empty(gate.Processes);
    }

    [Fact]
    public async Task Stage_execution_deadline_is_independent_of_the_run_budget()
    {
        if (!OperatingSystem.IsLinux()) return;
        WriteDefinition("sleep 5", "memory: 1 MiB\n    timeoutSeconds: 1");
        var result = await Run(null, processLaunchAllowed: true);
        var process = Assert.Single(result.Processes);
        Assert.Equal("compile", process.Stage?.StageId);
        Assert.Equal("stage", process.ViolatedBudget?.Name);
        Assert.Equal(GateStageOutcome.ExecutionTimedOut, process.Stage?.Outcome);
        Assert.Equal(1000, process.Stage?.ExecutionBudgetMs);
        // AGT-5317: the run budget of verification is what the run deadline has left.
        Assert.InRange(process.Stage?.RunBudgetMs ?? 0, 10_000, 20_000);
    }

    [Fact]
    public async Task Full_gate_runs_declared_independent_stages_together_and_waits_at_the_barrier()
    {
        if (!OperatingSystem.IsLinux()) return;
        var studio = Directory.CreateDirectory(Path.Combine(_root, ".agent-studio")).FullName;
        File.WriteAllText(Path.Combine(studio, "prepare"), "#!/bin/sh\ntrue\n");
        File.WriteAllText(Path.Combine(_root, "first.sh"), """
            touch first-started
            for i in $(seq 1 100); do
              if [ -f second-started ]; then touch first-done; exit 0; fi
              sleep .05
            done
            exit 1
            """);
        File.WriteAllText(Path.Combine(_root, "second.sh"), """
            touch second-started
            for i in $(seq 1 100); do
              if [ -f first-started ] && [ -f third-started ]; then touch second-done; exit 0; fi
              sleep .05
            done
            exit 1
            """);
        File.WriteAllText(Path.Combine(_root, "third.sh"), """
            test -f first-done || exit 1
            touch third-started
            """);
        File.WriteAllText(Path.Combine(studio, "project.yml"), """
            schemaVersion: 1
            stack: [shell]
            commands:
              prepare: .agent-studio/prepare
              build:
                - sh first.sh
                - sh second.sh
                - sh third.sh
              test:
                - test -f first-done
                - test -f second-done
            stages:
              - id: first
                kind: build
                command: sh first.sh
                memory: 1 GiB
                parallelGroup: compile
              - id: second
                kind: build
                command: sh second.sh
                memory: 1 GiB
                parallelGroup: compile
              - id: third
                kind: build
                command: sh third.sh
                memory: 1 GiB
                parallelGroup: compile
              - id: first-test
                kind: test
                command: test -f first-done
                memory: 1 GiB
                parallelGroup: tests
              - id: second-test
                kind: test
                command: test -f second-done
                memory: 1 GiB
                parallelGroup: tests
            """);
        var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(_root, "cache"), shardLanes: 2)
        {
            HostMemory = new(Path.Combine(_root, "memory"), 10 * GateHostMemory.GiB, [], _ => []),
        };
        var result = await runner.RunAsync(new BuildTestGateRequest(_root, null, "local", RequireExactSubject: false)
        {
            RequiredTestLevel = TestExecutionLevels.Full,
        }, null, null, PostStepMode.Fail, TimeSpan.FromSeconds(20), CancellationToken.None);

        Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
        Assert.Equal(5, result.Processes.Count);
        Assert.True(result.Processes[1].StartedAtUtc < result.Processes[0].CompletedAtUtc);
        Assert.True(result.Processes[2].StartedAtUtc < result.Processes[1].CompletedAtUtc);
        Assert.True(result.Processes.Skip(3).Min(p => p.StartedAtUtc) >= result.Processes.Take(3).Max(p => p.CompletedAtUtc));
        Assert.True(result.TestSelection!.FullSuiteRan);
    }

    [Fact]
    public async Task Full_check_orders_suites_by_recorded_times_records_them_and_reports_its_plan()
    {
        if (!OperatingSystem.IsLinux()) return;
        var studio = Directory.CreateDirectory(Path.Combine(_root, ".agent-studio")).FullName;
        File.WriteAllText(Path.Combine(studio, "prepare"), "#!/bin/sh\ntrue\n");
        File.WriteAllText(Path.Combine(studio, "project.yml"), """
            schemaVersion: 1
            stack: [shell]
            commands:
              prepare: .agent-studio/prepare
              test:
                - echo runner >> order
                - echo task-server >> order
            testSuites:
              - id: runner-routine
                category: routine
                expectedDurationSeconds: 90
                command: echo runner >> order
              - id: task-server-routine
                category: routine
                expectedDurationSeconds: 150
                command: echo task-server >> order
            stages:
              - id: runner-tests
                kind: test
                command: echo runner >> order
                memory: 1 GiB
                parallelGroup: suites
              - id: task-server-tests
                kind: test
                command: echo task-server >> order
                memory: 1 GiB
                parallelGroup: suites
            """);
        var cache = Path.Combine(_root, "cache");
        var history = new GateSuiteDurationHistory(Path.Combine(cache, "gate-suite-durations"));

        // Declared times: the longer task server suite starts the only lane.
        var declared = await RunFullCheck();
        Assert.Equal(BuildTestGateVerdict.Ok, declared.Verdict);
        Assert.Equal(["task-server", "runner"], File.ReadAllLines(Path.Combine(_root, "order")));
        Assert.Contains("suites=task-server-tests(150s declared),runner-tests(90s declared)", declared.Output);
        Assert.Contains("# full-check plan: suites=2 lanes=1 slots=1 processors=unbounded", declared.Output);
        Assert.Matches(@"# full-check suite runner-tests: lane=1 processors=unbounded start=\S+ end=\S+ durationMs=\d+ outcome=passed",
            declared.Output);
        Assert.Single(history.Read("stage-order")["runner-routine"]);

        // Recorded runs of the runner suite now outweigh the declared task server time.
        foreach (var seconds in new[] { 420, 430 })
            await history.RecordAsync("stage-order", "runner-routine", TimeSpan.FromSeconds(seconds), CancellationToken.None);
        File.Delete(Path.Combine(_root, "order"));
        var recorded = await RunFullCheck();
        Assert.Equal(BuildTestGateVerdict.Ok, recorded.Verdict);
        Assert.Equal(["runner", "task-server"], File.ReadAllLines(Path.Combine(_root, "order")));
        Assert.Contains("suites=runner-tests(420s recorded),task-server-tests(150s declared)", recorded.Output);
        Assert.Equal(4, history.Read("stage-order")["runner-routine"].Count);

        Task<BuildTestGateResult> RunFullCheck()
        {
            var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
                BuildTestMachineGateMode.BypassForHermeticTest, cache, shardLanes: 1)
            {
                HostMemory = new(Path.Combine(_root, "memory"), 10 * GateHostMemory.GiB, [], _ => []),
            };
            return runner.RunAsync(new BuildTestGateRequest(_root, null, "local", RequireExactSubject: false)
            {
                Project = "stage-order",
                RequiredTestLevel = TestExecutionLevels.Full,
            }, null, null, PostStepMode.Fail, TimeSpan.FromSeconds(20), CancellationToken.None);
        }
    }

    [Fact]
    public void Grouped_full_suite_includes_its_guards_without_a_repeated_invocation()
    {
        const string text = "dotnet test Product.Tests.csproj --no-build --filter Category!=MachineBound";
        var command = new VerifyCommand(VerifyEcosystem.DotNet, VerifyCommandKind.Test, "", text)
        {
            TestScope = TestExecutionLevels.Full,
            Stage = new ProjectExecutionStage("tests", ProjectStageKind.Test, text)
            {
                ParallelGroup = "tests",
            },
        };
        Assert.Equal(2, GuardFirstGatePlan.Apply([command]).Count);
        Assert.Same(command, Assert.Single(GuardFirstGatePlan.Apply([command], omitCoveredGuards: true)));
        Assert.Equal(2, GuardFirstGatePlan.Apply(
            [command with { TestScope = TestExecutionLevels.WorkPackage }], omitCoveredGuards: true).Count);
    }

    [Fact]
    public void Full_gate_processor_allocation_is_bounded_and_favors_longer_suites()
    {
        var allocation = GateFullSuiteSchedule.Allocate(20, [600, 150, 360, 60], minimum: 3);
        Assert.Equal(20, allocation.Sum());
        Assert.All(allocation, count => Assert.True(count >= 3));
        Assert.True(allocation[0] > allocation[2]);
        Assert.True(allocation[2] >= allocation[1]);
        var weights = new[] { 1440, 360, 150, 90, 60, 30, 30, 10 };
        var lanes = GateFullSuiteSchedule.Lanes(weights, 3);
        Assert.Equal(Enumerable.Range(0, weights.Length), lanes.SelectMany(lane => lane).Order());
        Assert.Equal([0], lanes[0]);
        Assert.Contains(lanes, lane => lane.Count > 2);
        Assert.Throws<ArgumentOutOfRangeException>(() => GateFullSuiteSchedule.Allocate(2, [1, 1, 1]));
    }

    [Fact]
    public void Central_stages_apply_only_to_the_central_command_fallback()
    {
        var fallback = new BuildProfile
        {
            BuildCmds = ["true"],
            Stages = [new("central-build", ProjectStageKind.Build, "true", new(1024 * 1024))],
        };
        var central = BuildProfileDryRunPlanner.Resolve(_root, fallback);
        Assert.Equal(VerifyPlan.SourceBuildProfile, central.Verification.Source);
        Assert.Equal("central-build", Assert.Single(central.Steps).Stage?.Id);
        WriteDefinition("true", "memory: 2 MiB");
        var repository = BuildProfileDryRunPlanner.Resolve(_root, fallback);
        Assert.Equal(VerifyPlan.SourceProjectDefinition, repository.Verification.Source);
        Assert.Equal("compile", repository.Steps.Last().Stage?.Id);
        var contradictions = BuildProfileContradictionPolicy.Evaluate(ProjectDefinitionReader.ReadWorkspace(_root).Definition, fallback);
        Assert.Equal("stages", Assert.Single(contradictions).Field);
    }

    [Fact]
    public void Studio_declaration_binds_the_live_command_lists_without_slot_caps()
    {
        var root = RepositoryRoot.Find();
        var resolved = ProjectDefinitionReader.Parse(File.ReadAllText(Path.Combine(root, ".agent-studio", "project.yml")), root);

        Assert.True(resolved.IsValid, string.Join(" | ", resolved.Issues.Select(issue => issue.Message)));
        var definition = resolved.Definition!;
        Assert.Equal(definition.Commands.Build.Count + definition.Commands.Test.Count + definition.Commands.Lint.Count,
            definition.Stages.Count);
        Assert.All(definition.Stages, stage => Assert.Null(stage.Resources!.MaxPerHost));
        var frontend = Assert.Single(definition.Stages, stage => stage.Id == "frontend-build");
        Assert.Equal(16 * GateHostMemory.GiB, frontend.Resources!.MemoryBytes);
        Assert.Equal("8GiB", frontend.Environment["GOMEMLIMIT"]);
        // backend-tests, or one backend-<area>-tests stage per area project after the split of AGT-4750.
        var backend = definition.Stages.Where(stage => stage.Id.StartsWith("backend-", StringComparison.Ordinal)
            && stage.Id.EndsWith("-tests", StringComparison.Ordinal) && stage.Id != "backend-isolated-tests").ToList();
        Assert.NotEmpty(backend);
        Assert.All(backend, stage => Assert.Equal(new ProjectStageResources(16 * GateHostMemory.GiB,
            MeasuredFloorBytes: 4 * GateHostMemory.GiB, PeakMarginPercent: 25,
            MeasurementGroup: stage.Id[..^"-tests".Length] + "-routine"), stage.Resources));
    }

    [Fact]
    public void Studio_declaration_groups_full_gate_commands_and_runs_backend_whole()
    {
        var root = RepositoryRoot.Find();
        var read = ProjectDefinitionReader.ReadWorkspace(root);
        Assert.True(read.IsValid, string.Join(" | ", read.Issues.Select(issue => issue.Message)));
        var definition = read.Definition!;
        Assert.Equal(new[]
        {
            "dotnet build agent-taskboard.sln --no-restore",
            "bash scripts/npm-frontend.sh run build",
            "bash scripts/check-release-build.sh",
        }, definition.Commands.Build);

        var declared = VerifyCommandPlanner.Plan(root, null);
        Assert.Equal(VerifyPlan.SourceProjectDefinition, declared.Source);
        var full = DeterministicTestScope.Plan(root, declared, ["frontend/package.json"], null, null,
            "integration", TestExecutionLevels.Full);
        Assert.Equal(TestExecutionLevels.Full, full.Audit.Level);
        Assert.Equal(definition.Commands.Build.Concat(definition.Commands.Lint).Concat(definition.Commands.Test),
            full.Commands.Select(command => command.Command));

        var ordered = GuardFirstGatePlan.Apply(full.Commands, omitCoveredGuards: true);
        Assert.Equal(full.Commands, ordered);
        Assert.DoesNotContain(ordered, GuardFirstGatePlan.IsGuardStep);
        var groups = GateFullSuiteSchedule.Groups(ordered, parallel: true).ToArray();
        Assert.Collection(groups,
            group => AssertGroup(group, "build", "solution-build", "frontend-build"),
            group => AssertGroup(group, null, "release-build"),
            group => AssertGroup(group, "lint", "frontend-lint", "repository-lint"),
            group => AssertGroup(group, "suites", "tools-contract", "backend-tests", "backend-isolated-tests",
                "runner-tests", "task-server-tests", "orchestrator-engine-tests", "frontend-tests", "k8s-package-tests"));

        var backend = Assert.Single(definition.TestSuites, suite => suite.Id == "backend-routine");
        Assert.Null(backend.Shards);
        var command = Assert.Single(ordered, step => step.Command == backend.Command);
        Assert.Null(BuildTestGateRunner.PlanShardedSuite(definition.TestSuites, root, command, timings: null));

        static void AssertGroup(IReadOnlyList<VerifyCommand> group, string? name, params string[] ids)
        {
            Assert.Equal(ids, group.Select(step => step.Stage!.Id));
            Assert.All(group, step => Assert.Equal(name, step.Stage!.ParallelGroup));
        }
    }

    private Task<BuildTestGateResult> Run(BuildProfile? profile, bool processLaunchAllowed = false)
    {
        var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(_root, "cache"))
        {
            HostMemory = new(Path.Combine(_root, "memory"), 10 * GateHostMemory.GiB, [], _ => []),
            StartStage = processLaunchAllowed ? System.Diagnostics.Process.Start
                : _ => throw new InvalidOperationException("Invalid declaration reached launch."),
        };
        return runner.RunAsync(new BuildTestGateRequest(_root, null, "local", RequireExactSubject: false),
            null, profile, PostStepMode.Fail, TimeSpan.FromSeconds(20), CancellationToken.None);
    }

    private void WriteDefinition(string command, string fields)
    {
        var studio = Directory.CreateDirectory(Path.Combine(_root, ".agent-studio")).FullName;
        File.WriteAllText(Path.Combine(studio, "prepare"), "#!/bin/sh\ntrue\n");
        File.WriteAllText(Path.Combine(studio, "project.yml"), $$"""
            schemaVersion: 1
            stack: [shell]
            commands:
              prepare: .agent-studio/prepare
              build:
                - {{command}}
            stages:
              - id: compile
                kind: build
                command: {{command}}
                {{fields}}
            """);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
