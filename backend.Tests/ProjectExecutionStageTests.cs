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
            testSuites:
              - id: first-suite
                category: routine
                expectedDurationSeconds: 5
                command: test -f first-done
              - id: second-suite
                category: routine
                expectedDurationSeconds: 7
                command: test -f second-done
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
        // AGT-5342: the check report names each phase's plan and each command's lane, estimate, start and end.
        Assert.Contains("# full-check plan: group=compile lanes=2 processors=n/a", result.Output);
        Assert.Contains("# full-check plan: group=tests lanes=2 processors=n/a modelled-ms=7000", result.Output);
        Assert.Matches(@"# full-check suite: second-test lane=\d processors=n/a estimate=7s source=declared start=\S+ end=\S+ durationMs=\d+ result=passed",
            result.Output);
        Assert.Matches(@"# full-check suite: third lane=\d processors=n/a estimate=60s source=default ", result.Output);
        // The green suites feed the recorded medians of later checks.
        var recorded = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_root, "cache", "suite-durations"), "*.json")));
        Assert.Contains("\"first-suite\"", recorded);
        Assert.Contains("\"second-suite\"", recorded);
    }

    [Theory]
    [InlineData(TestExecutionLevels.CompileOnly)]
    [InlineData(TestExecutionLevels.BuildOnly)]
    public async Task Short_check_runs_grouped_builds_together_and_lint_alone(string level)
    {
        if (!OperatingSystem.IsLinux()) return;
        // Each build ends only after it has seen the other two start.
        string[] names = ["one", "two", "three"];
        foreach (var name in names)
            WriteScript(name, $"touch {name}-started\n" + string.Concat(names.Select(other => WaitFor(other + "-started"))));
        WriteBuilds("parallelGroup: build", ["1 GiB", "1 GiB", "1 GiB"], names, lint: true);

        var result = await RunLevel(level, lanes: 3);

        Assert.True(result.Verdict == BuildTestGateVerdict.Ok, result.Reason + "\n" + result.Output);
        Assert.Equal(level, result.TestSelection!.Level);
        Assert.Contains("# full-check plan: group=build lanes=3", result.Output);
        var builds = result.Processes.Where(process => process.CommandKind == VerifyCommandKind.Build).ToArray();
        Assert.Equal(3, builds.Length);
        Assert.True(builds.Max(process => process.StartedAtUtc) < builds.Min(process => process.CompletedAtUtc));
        var lint = result.Processes.Where(process => process.CommandKind == VerifyCommandKind.Lint).ToArray();
        Assert.Equal(level == TestExecutionLevels.BuildOnly ? 2 : 0, lint.Length);
        Assert.DoesNotContain("group=lint", result.Output);
        if (lint.Length == 2)
        {
            Assert.True(lint[0].StartedAtUtc >= builds.Max(process => process.CompletedAtUtc));
            Assert.True(lint[1].StartedAtUtc >= lint[0].CompletedAtUtc);
        }
        // Suite durations stay a rule of the full level.
        Assert.False(Directory.Exists(Path.Combine(_root, "cache", "suite-durations")));
    }

    [Fact]
    public async Task Short_check_with_a_failed_build_keeps_the_evidence_of_every_started_build()
    {
        if (!OperatingSystem.IsLinux()) return;
        WriteScript("one", "touch one-started\n" + WaitFor("two-failed") + "sleep .2\necho one-finished\n");
        WriteScript("two", WaitFor("one-started") + WaitFor("three-started") + "touch two-failed\necho broken build\nexit 7\n");
        WriteScript("three", "touch three-started\n" + WaitFor("two-failed") + "sleep .2\necho three-finished\n");
        WriteBuilds("parallelGroup: build", ["1 GiB", "1 GiB", "1 GiB"], ["one", "two", "three"]);

        var result = await RunLevel(TestExecutionLevels.CompileOnly, lanes: 3);

        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        Assert.Equal(7, result.ExitCode);
        Assert.Contains("sh two.sh", result.Reason);
        Assert.Equal(["sh one.sh", "sh two.sh", "sh three.sh"], result.Processes.Select(process => process.Command));
        Assert.Equal([0, 7, 0], result.Processes.Select(process => process.ExitCode));
        Assert.Contains("one-finished", result.Processes[0].StandardOutput);
        Assert.Contains("three-finished", result.Processes[2].StandardOutput);
    }

    [Fact]
    public async Task Short_check_without_a_parallel_group_keeps_the_declared_order()
    {
        if (!OperatingSystem.IsLinux()) return;
        foreach (var name in new[] { "one", "two", "three" }) WriteScript(name, "sleep .1\n");
        WriteBuilds("", ["1 GiB", "1 GiB", "1 GiB"], ["one", "two", "three"]);

        var result = await RunLevel(TestExecutionLevels.CompileOnly, lanes: 3);

        Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
        Assert.Equal(["sh one.sh", "sh two.sh", "sh three.sh"], result.Processes.Select(process => process.Command));
        Assert.True(result.Processes[1].StartedAtUtc >= result.Processes[0].CompletedAtUtc);
        Assert.True(result.Processes[2].StartedAtUtc >= result.Processes[1].CompletedAtUtc);
        Assert.DoesNotContain("# full-check plan:", result.Output);
    }

    [Fact]
    public async Task Short_check_runs_builds_one_after_another_when_their_memory_does_not_fit()
    {
        if (!OperatingSystem.IsLinux()) return;
        foreach (var name in new[] { "one", "two" }) WriteScript(name, "sleep .5\n");
        WriteBuilds("parallelGroup: build", ["6 GiB", "16 GiB"], ["one", "two"]);

        // The host admits 90 % of its limit: 18 GiB.
        var result = await RunLevel(TestExecutionLevels.CompileOnly, lanes: 2, memoryLimitGiB: 20);

        Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
        // Both lanes were open; only the memory admission kept the builds apart.
        Assert.Contains("# full-check plan: group=build lanes=2", result.Output);
        var ordered = result.Processes.OrderBy(process => process.StartedAtUtc).ToArray();
        Assert.Equal(2, ordered.Length);
        Assert.Equal(18 * GateHostMemory.GiB, new GateHostMemory("unused", 20 * GateHostMemory.GiB, [], _ => []).CapacityBytes);
        Assert.True(ordered[1].StartedAtUtc >= ordered[0].CompletedAtUtc);
    }

    [Theory]
    [InlineData(TestExecutionLevels.Full, false, false, true, true, true)]
    [InlineData(TestExecutionLevels.CompileOnly, false, false, true, true, false)]
    [InlineData(TestExecutionLevels.BuildOnly, false, false, true, true, false)]
    [InlineData(TestExecutionLevels.WorkPackage, false, false, true, false, false)]
    [InlineData(TestExecutionLevels.Continuous, false, false, true, false, false)]
    [InlineData(TestExecutionLevels.BatchPreCheck, false, false, true, false, false)]
    [InlineData("unknown", false, false, true, false, false)]
    [InlineData(null, false, false, true, false, false)]
    [InlineData(TestExecutionLevels.Full, true, false, true, false, false)]
    [InlineData(TestExecutionLevels.CompileOnly, true, false, true, false, false)]
    [InlineData(TestExecutionLevels.Full, false, true, true, false, false)]
    [InlineData(TestExecutionLevels.CompileOnly, false, true, true, false, false)]
    [InlineData(TestExecutionLevels.Full, false, false, false, false, false)]
    [InlineData(TestExecutionLevels.CompileOnly, false, false, false, false, false)]
    public void Phase_rules_follow_level_scope_and_declaration(
        string? level, bool narrowCheck, bool hostPart, bool grouped, bool parallel, bool fullSuiteRules)
        => Assert.Equal(new GatePhaseRules(parallel, fullSuiteRules), GateFullSuiteSchedule.PhaseRules(
            level, narrowCheck, hostPart, [GroupedCommand(VerifyCommandKind.Build, "one", grouped ? "build" : null)]));

    [Fact]
    public void Only_build_groups_share_a_phase_outside_the_full_level()
    {
        VerifyCommand[] commands =
        [
            GroupedCommand(VerifyCommandKind.Build, "one", "build"), GroupedCommand(VerifyCommandKind.Build, "two", "build"),
            GroupedCommand(VerifyCommandKind.Lint, "three", "lint"), GroupedCommand(VerifyCommandKind.Lint, "four", "lint"),
            GroupedCommand(VerifyCommandKind.Test, "five", "suites"), GroupedCommand(VerifyCommandKind.Test, "six", "suites"),
        ];
        int[] Sizes(bool parallel, bool buildsOnly)
            => GateFullSuiteSchedule.Groups(commands, parallel, buildsOnly).Select(group => group.Count).ToArray();

        Assert.Equal([2, 2, 2], Sizes(parallel: true, buildsOnly: false));
        Assert.Equal([2, 1, 1, 1, 1], Sizes(parallel: true, buildsOnly: true));
        Assert.Equal([1, 1, 1, 1, 1, 1], Sizes(parallel: false, buildsOnly: true));
    }

    private static VerifyCommand GroupedCommand(VerifyCommandKind kind, string text, string? group)
        => new(VerifyEcosystem.Custom, kind, "", text)
        {
            Stage = new ProjectExecutionStage(text, kind switch
            {
                VerifyCommandKind.Build => ProjectStageKind.Build,
                VerifyCommandKind.Lint => ProjectStageKind.Lint,
                _ => ProjectStageKind.Test,
            }, text) { ParallelGroup = group },
        };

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
    [Trait("Category", "Guard")]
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
    [Trait("Category", "Guard")]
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
            group => AssertGroup(group, "build", "solution-build", "frontend-build", "release-build"),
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

    private Task<BuildTestGateResult> RunLevel(string level, int lanes, int memoryLimitGiB = 20)
        => new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(_root, "cache"), shardLanes: lanes)
        {
            HostMemory = new(Path.Combine(_root, "memory"), memoryLimitGiB * GateHostMemory.GiB, [], _ => []),
        }.RunAsync(new BuildTestGateRequest(_root, null, "local", RequireExactSubject: false)
        {
            RequiredTestLevel = level,
        }, null, null, PostStepMode.Fail, TimeSpan.FromSeconds(30), CancellationToken.None);

    private void WriteScript(string name, string body) => File.WriteAllText(Path.Combine(_root, name + ".sh"), body);

    /// <summary>Shell lines that wait up to ten seconds for a marker file and fail without it.</summary>
    private static string WaitFor(string marker)
        => $"i=0; while [ ! -f {marker} ]; do i=$((i+1)); [ $i -le 200 ] || exit 1; sleep .05; done\n";

    private void WriteBuilds(string group, string[] memory, string[] names, bool lint = false)
    {
        var studio = Directory.CreateDirectory(Path.Combine(_root, ".agent-studio")).FullName;
        File.WriteAllText(Path.Combine(studio, "prepare"), "#!/bin/sh\ntrue\n");
        var lines = new List<string>
        {
            "schemaVersion: 1", "stack: [shell]", "commands:", "  prepare: .agent-studio/prepare", "  build:",
        };
        lines.AddRange(names.Select(name => $"    - sh {name}.sh"));
        if (lint) lines.AddRange(["  lint:", "    - sleep .1", "    - sleep .2"]);
        lines.Add("stages:");
        for (var index = 0; index < names.Length; index++)
        {
            lines.AddRange([$"  - id: {names[index]}", "    kind: build", $"    command: sh {names[index]}.sh",
                $"    memory: {memory[index]}"]);
            if (group.Length > 0) lines.Add("    " + group);
        }
        if (lint)
            foreach (var (id, command) in new[] { ("lint-one", "sleep .1"), ("lint-two", "sleep .2") })
                lines.AddRange([$"  - id: {id}", "    kind: lint", $"    command: {command}", "    memory: 1 GiB",
                    "    parallelGroup: lint"]);
        File.WriteAllLines(Path.Combine(studio, "project.yml"), lines);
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
