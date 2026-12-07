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
        Assert.Equal(20000, process.Stage?.RunBudgetMs);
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
    public void Studio_phase_two_fixture_binds_the_live_command_lists_without_slot_caps()
    {
        var root = RepositoryRoot.Find();
        var yaml = File.ReadAllText(Path.Combine(root, ".agent-studio", "project.yml"));
        var stages = File.ReadAllText(Path.Combine(root, "backend.Tests", "Fixtures", "project-stage-resources", "studio-phase-2.yml"));
        var resolved = ProjectDefinitionReader.Parse(yaml + "\n" + stages, root);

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
