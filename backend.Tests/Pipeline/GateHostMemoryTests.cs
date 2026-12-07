using System.Diagnostics;
using AgentStudio.TaskServer.Contracts;
using System.Globalization;
using AgentStudio.Pipeline;
using Microsoft.Extensions.Logging.Abstractions;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

public sealed class GateHostMemoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gate-memory-test-").FullName;
    private long _currentBytes;

    [Fact]
    public async Task A_new_cgroup_oom_kill_stops_the_stage_tree_and_preserves_environment_attribution()
    {
        if (!OperatingSystem.IsLinux()) return;
        var events = Path.Combine(_root, "memory.events");
        await File.WriteAllTextAsync(events, "oom 5\noom_kill 4\n");
        var childSurvived = Path.Combine(_root, "survived");
        var command = $"(sleep 4; touch '{childSurvived}') & " +
            $"printf 'oom 6\\noom_kill 5\\n' > '{events}'; wait";
        var result = await Run(command, events).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(BuildTestGateFailureKind.Environment, result.FailureKind);
        Assert.StartsWith("oom-killed: the cgroup recorded an out of memory kill during verification stage", result.Reason);
        Assert.Contains(command, result.Reason);
        Assert.Null(result.ViolatedBudget);
        var stage = Assert.Single(result.Processes);
        Assert.True(stage.OomKilled);
        Assert.Equal("central-fallback", stage.Stage?.Source);
        Assert.Equal(GateHostMemory.GiB, stage.Stage?.ReservedBytes);
        Assert.False(stage.TimedOut);
        Assert.False(File.Exists(childSurvived));
        Assert.True((stage.CompletedAtUtc - stage.StartedAtUtc) < TimeSpan.FromSeconds(4));
        IntegrationGateReceipts.Record(_root, "pre-develop-build-gate", result);
        var log = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_root, "post-steps"), "*.log")));
        Assert.Equal(GateEnvironmentKinds.OomKilled, GateFailureTriagePolicy.Classify(log).Kind);
    }

    [Fact]
    public async Task Undeclared_Studio_command_lists_match_pre_migration_admission()
    {
        if (!OperatingSystem.IsLinux()) return;
        const long gib = GateHostMemory.GiB;
        var repository = RepositoryRoot.Find();
        var plan = VerifyCommandPlanner.Plan(repository, profile: null);
        Assert.False(plan.HasStageDeclarations);

        // Baseline from the AGT-4698 admission rules at the merge base.
        // Entries follow commands.prepare, build, test and lint in project.yml.
        // Every backend test project (one, or one per area after the split of
        // AGT-4750) is admitted like the former backend test command.
        var backendTests = plan.Commands.Count(command => command.Command.StartsWith("dotnet test backend.Tests/", StringComparison.Ordinal));
        Assert.True(backendTests > 0);
        (long Reserved, string? GoLimit, int Concurrent)[] before =
        [
            (gib, null, 30),
            (gib, null, 30), (gib, null, 30), (16 * gib, "8GiB", 1),
            (gib, null, 30), .. Enumerable.Repeat((16 * gib, (string?)null, 1), backendTests), (16 * gib, null, 1),
            (16 * gib, null, 1), (16 * gib, null, 1), (16 * gib, null, 1), (gib, null, 30),
            (gib, null, 30),
        ];
        var commands = new[] { (Command: plan.Prepare!, Stage: (ProjectExecutionStage?)null) }
            .Concat(plan.Commands.Select(command => (command.Command, command.Stage))).ToArray();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var memory = Memory();
        var after = new List<(long, string?, int)>();
        foreach (var (command, stage) in commands)
        {
            var admission = GateHostMemory.Request.Resolve(stage, command, null, allowExclusive: plan.HasStageDeclarations);
            var environment = new Dictionary<string, string?>();
            admission.ApplyEnvironment(environment, stage);
            Assert.True(admission.CentralFallback);
            Assert.Null(admission.Resources?.MaxPerHost);
            using var lease = await memory.AcquireAsync("studio", "legacy", null, admission.Resources, deadline.Token,
                trackStage: false, centralFallback: admission.CentralFallback, legacyMeasuredCommand: admission.LegacyMeasuredCommand);
            after.Add((lease.ReservedBytes, environment.GetValueOrDefault("GOMEMLIMIT"),
                (int)(memory.CapacityBytes / lease.ReservedBytes)));
        }
        Assert.Equal(before, after);

        var backend = plan.Commands.First(command => command.Command.Contains("dotnet test backend.Tests/", StringComparison.Ordinal));
        var backendFallback = GateHostMemory.Request.Resolve(null, backend.Command, null, allowExclusive: false);
        using (var cold = await memory.AcquireAsync("studio", "legacy", null, backendFallback.Resources, deadline.Token,
            trackStage: false, centralFallback: true, legacyMeasuredCommand: backendFallback.LegacyMeasuredCommand))
            await cold.RecordPeakAsync(gib, deadline.Token);
        using (var floor = await memory.AcquireAsync("studio", "legacy", null, backendFallback.Resources, deadline.Token,
            trackStage: false, centralFallback: true, legacyMeasuredCommand: backendFallback.LegacyMeasuredCommand))
        {
            Assert.Equal(4 * gib, floor.ReservedBytes);
            await floor.RecordPeakAsync(8 * gib, deadline.Token);
        }
        using var warm = await memory.AcquireAsync("studio", "legacy", null, backendFallback.Resources, deadline.Token,
            trackStage: false, centralFallback: true, legacyMeasuredCommand: backendFallback.LegacyMeasuredCommand);
        Assert.Equal(10 * gib, warm.ReservedBytes);
    }

    [Theory]
    [InlineData("npm run build")]
    [InlineData("dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build")]
    public async Task Central_reservations_still_clamp_on_a_smaller_host(string command)
    {
        var memory = new GateHostMemory(Path.Combine(_root, "small"), 10 * GateHostMemory.GiB, [], _ => []);
        var fallback = GateHostMemory.Request.Resolve(null, command, null, allowExclusive: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var lease = await memory.AcquireAsync("project", "legacy", null, fallback.Resources, deadline.Token,
            trackStage: false, centralFallback: fallback.CentralFallback, legacyMeasuredCommand: fallback.LegacyMeasuredCommand);

        Assert.Equal(16 * GateHostMemory.GiB, lease.RequestedBytes);
        Assert.Equal(memory.CapacityBytes, lease.ReservedBytes);
    }

    [Fact]
    public async Task Exclusive_admission_applies_only_to_uncovered_gated_stages_in_an_opted_in_plan()
    {
        if (!OperatingSystem.IsLinux()) return;
        var studio = Directory.CreateDirectory(Path.Combine(_root, ".agent-studio")).FullName;
        await File.WriteAllTextAsync(Path.Combine(studio, "prepare"), "#!/bin/sh\ntrue\n");
        await File.WriteAllTextAsync(Path.Combine(studio, "project.yml"), """
            schemaVersion: 1
            stack: [shell]
            commands:
              prepare: .agent-studio/prepare
              build:
                - echo declared
                - echo uncovered
              lint:
                - echo lint
            stages:
              - id: compile
                kind: build
                command: echo declared
                memory: 1 GiB
            """);
        var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(_root, "cache"))
        {
            HostMemory = Memory(),
        };
        var result = await runner.RunAsync(new BuildTestGateRequest(_root, null, "test", RequireExactSubject: false),
            null, null, PostStepMode.Fail, TimeSpan.FromSeconds(20), CancellationToken.None);

        Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
        Assert.Equal("declared", result.Processes.Single(process => process.Command == "echo declared").Stage?.Source);
        var uncovered = result.Processes.Single(process => process.Command == "echo uncovered").Stage;
        Assert.Equal("exclusive-legacy", uncovered?.Source);
        Assert.Equal(Memory().CapacityBytes, uncovered?.ReservedBytes);
        Assert.Equal(GateHostMemory.GiB, result.Processes.Single(process => process.Command == "echo lint").Stage?.ReservedBytes);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task An_independent_process_cannot_take_a_held_stage_slot()
    {
        if (!OperatingSystem.IsLinux()) return;
        var declared = new ProjectStageResources(GateHostMemory.GiB, MaxPerHost: 1);
        using var holder = await Memory().AcquireAsync("project", "compile", "old", declared, CancellationToken.None);
        var path = Assert.Single(Directory.GetFiles(_root, "memory.stage-*.0.lock"));
        using var child = Process.Start(new ProcessStartInfo("flock")
        {
            ArgumentList = { "-n", path, "true" },
            UseShellExecute = false,
        })!;
        await child.WaitForExitAsync();
        Assert.Equal(1, child.ExitCode);
    }

    [Fact]
    public async Task Distinct_workers_use_the_project_stage_cap_without_blocking_other_stages()
    {
        if (!OperatingSystem.IsLinux()) return;
        var declared = new ProjectStageResources(GateHostMemory.GiB, MaxPerHost: 1);
        using var holder = await Memory().AcquireAsync("project", "compile", "old", declared, CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var waiting = Memory().AcquireAsync("project", "compile", "new", declared, deadline.Token);
        Assert.False(waiting.IsCompleted);
        using var unrelated = await Memory().AcquireAsync("project", "test", "new", declared, deadline.Token);
        holder.Dispose();
        using var admitted = await waiting;
        Assert.Equal(GateHostMemory.GiB, admitted.ReservedBytes);
    }

    [Fact]
    public async Task Cancelling_partial_memory_admission_releases_the_stage_slot_and_memory_units()
    {
        if (!OperatingSystem.IsLinux()) return;
        var oneGiB = new ProjectStageResources(GateHostMemory.GiB, MaxPerHost: 1);
        using var occupant = await Memory().AcquireAsync("project", "other", null, oneGiB, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var blocked = Memory().AcquireAsync("project", "compile", null, null, cancellation.Token);
        Assert.False(blocked.IsCompleted);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var admitted = await Memory().AcquireAsync("project", "compile", null, oneGiB, deadline.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await blocked);
    }

    [Fact]
    public async Task Replay_waits_for_a_competing_stage_even_when_the_ordinary_charge_would_fit()
    {
        if (!OperatingSystem.IsLinux()) return;
        var normal = Memory();
        var replay = Memory(replay: true);
        using var competitor = await normal.AcquireAsync("project", "test", null,
            new ProjectStageResources(GateHostMemory.GiB), CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var waiting = replay.AcquireAsync("project", "build", null, new ProjectStageResources(GateHostMemory.GiB), deadline.Token);
        Assert.False(waiting.IsCompleted);
        competitor.Dispose();
        using var admitted = await waiting;
        Assert.Equal(replay.CapacityBytes, admitted.ReservedBytes);
    }

    [Fact]
    public async Task A_test_stage_uses_its_recorded_peak_in_the_next_worker()
    {
        if (!OperatingSystem.IsLinux()) return;
        var resources = new ProjectStageResources(16 * GateHostMemory.GiB, MeasuredFloorBytes: 4 * GateHostMemory.GiB,
            PeakMarginPercent: 25, MeasurementGroup: "suite");
        var full = new ProjectExecutionStage("full-suite", ProjectStageKind.Test, "dotnet test", resources);
        var shard = full with { Id = "suite-shard", Command = "dotnet test --filter Group=Shard" };
        var firstPlan = new VerifyPlan(
            [new(VerifyEcosystem.DotNet, VerifyCommandKind.Test, "", full.Command) { Stage = full },
             new(VerifyEcosystem.DotNet, VerifyCommandKind.Test, "", shard.Command) { Stage = shard }],
            VerifyPlan.SourceProjectDefinition) { Revision = new string('a', 40) };
        var nextPlan = firstPlan with { Revision = new string('b', 40) };
        using (var cold = await Memory().AcquireAsync("project", full.Id, firstPlan.MeasurementRevision(full),
            resources, CancellationToken.None))
            await cold.RecordPeakAsync(8 * GateHostMemory.GiB, CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var competing = await Memory().AcquireAsync("project", "compile", null,
            new ProjectStageResources(16 * GateHostMemory.GiB), deadline.Token);
        using var warm = await Memory().AcquireAsync("project", shard.Id, nextPlan.MeasurementRevision(shard), resources, deadline.Token);
        Assert.Equal(10 * GateHostMemory.GiB, warm.ReservedBytes);
        Assert.Equal("measured", warm.Source);
        var changed = shard with { Resources = resources with { PeakMarginPercent = 30 } };
        var changedPlan = nextPlan with { Commands = [firstPlan.Commands[0], firstPlan.Commands[1] with { Stage = changed }] };
        var incompatible = Memory().AcquireAsync("project", changed.Id, changedPlan.MeasurementRevision(changed),
            changed.Resources, deadline.Token);
        Assert.False(incompatible.IsCompleted);
        warm.Dispose();
        competing.Dispose();
        using var coldAgain = await incompatible;
        Assert.Equal(16 * GateHostMemory.GiB, coldAgain.ReservedBytes);
    }

    [Fact]
    public async Task Live_memory_pressure_queues_a_build_even_when_no_stage_holds_a_lease()
    {
        if (!OperatingSystem.IsLinux()) return;
        Interlocked.Exchange(ref _currentBytes, 20 * GateHostMemory.GiB);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var waiting = Memory().AcquireAsync("project", "build", null, new ProjectStageResources(16 * GateHostMemory.GiB), deadline.Token);
        Assert.False(waiting.IsCompleted);

        Interlocked.Exchange(ref _currentBytes, 2 * GateHostMemory.GiB);
        using var admitted = await waiting;
    }

    [Fact]
    public async Task Memory_admission_ends_at_the_gate_run_budget_without_launching_the_stage()
    {
        if (!OperatingSystem.IsLinux()) return;
        Interlocked.Exchange(ref _currentBytes, 25 * GateHostMemory.GiB);
        var marker = Path.Combine(_root, "started");
        var result = await Run($"touch '{marker}'", timeout: TimeSpan.FromSeconds(3), resources: new ProjectStageResources(16 * GateHostMemory.GiB))
            .WaitAsync(TimeSpan.FromSeconds(12));

        Assert.Equal(BuildTestGateFailureKind.Environment, result.FailureKind);
        Assert.Equal("gate-run", result.ViolatedBudget?.Name);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Failed_launch_releases_memory_and_the_stage_cap()
    {
        if (!OperatingSystem.IsLinux()) return;
        var resources = new ProjectStageResources(16 * GateHostMemory.GiB, MaxPerHost: 1);
        var failed = await Run("true", resources: resources, launch: _ => throw new IOException("test launch failure"));
        Assert.Equal(BuildTestGateFailureKind.ProcessLaunch, failed.FailureKind);
        Assert.Equal(GateStageOutcome.LaunchFailed, Assert.Single(failed.Processes).Stage?.Outcome);
        var rerun = await Run("true", resources: resources, timeout: TimeSpan.FromSeconds(5));
        Assert.Equal(BuildTestGateVerdict.Ok, rerun.Verdict);
    }

    [Fact]
    public async Task Requests_that_cannot_fit_are_refused_before_launch()
    {
        if (!OperatingSystem.IsLinux()) return;
        var result = await Run("true", resources: new ProjectStageResources(32 * GateHostMemory.GiB),
            launch: _ => throw new InvalidOperationException("Capacity refusal should happen before launch."));
        Assert.Equal(BuildTestGateFailureKind.StageCapacity, result.FailureKind);
        var stage = Assert.Single(result.Processes).Stage!;
        Assert.Equal(GateStageOutcome.CapacityRefused, stage.Outcome);
        Assert.Equal(32 * GateHostMemory.GiB, stage.RequestedBytes);
        Assert.Null(stage.ReservedBytes);
    }

    private Task<BuildTestGateResult> Run(string command, string? events = null, TimeSpan? timeout = null,
        ProjectStageResources? resources = null, Func<ProcessStartInfo, Process?>? launch = null)
    {
        var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(_root, "cache"))
        {
            HostMemory = Memory(events: events),
            StartStage = launch ?? Process.Start,
        };
        return runner.RunAsync(new BuildTestGateRequest(_root, null, "test", RequireExactSubject: false),
            null, new BuildProfile
            {
                BuildCmds = [command],
                Stages = resources is null ? null : [new("compile", ProjectStageKind.Build, command, resources)],
            }, PostStepMode.Fail, timeout ?? TimeSpan.FromSeconds(20),
            CancellationToken.None);
    }

    private GateHostMemory Memory(bool replay = false, string? events = null)
        => GateHostMemory.ForWorker(replay, path => path switch
        {
            "/proc/self/cgroup" => ["0::/gate/worker"],
            "/sys/fs/cgroup/gate/memory.max" => [(34 * GateHostMemory.GiB).ToString(CultureInfo.InvariantCulture)],
            "/sys/fs/cgroup/gate/memory.current" => [Interlocked.Read(ref _currentBytes).ToString(CultureInfo.InvariantCulture)],
            "/sys/fs/cgroup/gate/memory.events" when events is not null => File.ReadAllLines(events),
            _ => [],
        }, Path.Combine(_root, "memory"));

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
