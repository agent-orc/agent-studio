using System.Diagnostics;
using AgentStudio.TaskServer.Contracts;
using System.Globalization;
using AgentStudio.Pipeline;
using Microsoft.Extensions.Logging;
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
    [Trait("Category", "Guard")]
    public async Task Declared_Studio_stages_match_expected_admission()
    {
        if (!OperatingSystem.IsLinux()) return;
        const long gib = GateHostMemory.GiB;
        var repository = RepositoryRoot.Find();
        var plan = VerifyCommandPlanner.Plan(repository, profile: null);
        Assert.True(plan.HasStageDeclarations);
        Assert.All(plan.Commands, command => Assert.NotNull(command.Stage?.Resources));

        // Baseline from AGT-4698, updated for AGT-4844 lint and AGT-5217 solution build reservations.
        // Entries follow commands.prepare, build, test and lint in project.yml.
        // Every backend test project (one, or one per area after the split of
        // AGT-4750) is admitted like the former backend test command.
        var backendTests = plan.Commands.Count(command => command.Command.StartsWith("dotnet test backend.Tests/", StringComparison.Ordinal));
        Assert.True(backendTests > 0);
        (long Reserved, string? GoLimit, int Concurrent)[] before =
        [
            (gib, null, 30),
            .. plan.Commands.Where(command => command.Kind == VerifyCommandKind.Build).Select(command =>
                command.Command switch
                {
                    "bash scripts/npm-frontend.sh run build" => (16 * gib, "8GiB", 1),
                    "dotnet build agent-taskboard.sln --no-restore" => (6 * gib, (string?)null, 5),
                    _ => (gib, (string?)null, 30),
                }),
            (gib, null, 30), .. Enumerable.Repeat((16 * gib, (string?)null, 1), backendTests),
            (16 * gib, null, 1), // backend-isolated-tests
            (16 * gib, null, 1), // runner-tests
            (16 * gib, null, 1), // task-server-tests
            (16 * gib, null, 1), // orchestrator-engine-tests
            (12 * gib, null, 2), // frontend-tests
            (gib, null, 30), // k8s-package-tests
            (2 * gib, null, 15), // frontend-lint
            (gib, null, 30), // repository-lint
        ];
        var commands = new[] { (Command: plan.Prepare!, Verification: (VerifyCommand?)null) }
            .Concat(plan.Commands.Select(command => (command.Command, (VerifyCommand?)command))).ToArray();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var memory = Memory();
        var after = new List<(long, string?, int)>();
        foreach (var (command, verification) in commands)
        {
            var admission = GateHostMemory.Request.Resolve(plan, verification, command, stageMeasurement: false);
            Assert.Equal(verification is null ? "central-fallback" : "declared", admission.Source);
            Assert.Null(admission.Resources?.MaxPerHost);
            var environment = ProjectExecutionStagePolicy.MergeEnvironment(plan.Environment, admission.Stage);
            using var lease = await Acquire(memory, plan, admission, deadline.Token);
            after.Add((lease.ReservedBytes, environment.GetValueOrDefault("GOMEMLIMIT"),
                (int)(memory.CapacityBytes / lease.ReservedBytes)));
        }
        Assert.Equal(before, after);

        // A shard shares the suite peak: 16 GiB cold, the 4 GiB floor, then peak plus 25 %.
        var backend = plan.Commands.First(command => command.Command.Contains("dotnet test backend.Tests/", StringComparison.Ordinal));
        var shard = GateHostMemory.Request.Resolve(plan, backend, backend.Command + " --filter-shard 1", stageMeasurement: true);
        using (var cold = await Acquire(memory, plan, shard, deadline.Token))
        {
            Assert.Equal(16 * gib, cold.ReservedBytes);
            await cold.RecordPeakAsync(gib, deadline.Token);
        }
        using (var floor = await Acquire(memory, plan, shard, deadline.Token))
        {
            Assert.Equal(4 * gib, floor.ReservedBytes);
            await floor.RecordPeakAsync(8 * gib, deadline.Token);
        }
        using (var warm = await Acquire(memory, plan, GateHostMemory.Request.Resolve(plan, backend, backend.Command, false), deadline.Token))
            Assert.Equal(10 * gib, warm.ReservedBytes);

        // Before, a narrowed .NET run kept a sample under its own command text.
        var guard = GateHostMemory.Request.Resolve(plan, IntegrationBackendGuardCheck.Bound(plan),
            IntegrationBackendGuardCheck.Command.Command, stageMeasurement: false);
        Assert.Equal(backend.Stage, guard.Stage);
        using (var coldGuard = await Acquire(memory, plan, guard, deadline.Token))
        {
            Assert.Equal(16 * gib, coldGuard.ReservedBytes);
            await coldGuard.RecordPeakAsync(gib, deadline.Token);
        }
        using (var warmGuard = await Acquire(memory, plan, guard, deadline.Token))
            Assert.Equal(4 * gib, warmGuard.ReservedBytes);

        // A test project outside the command lists inherits the first declared .NET test stage.
        var other = DeterministicTestScope.DotNetProjectCommand(plan, DotNetBuiltProjects.Unknown, "other.Tests/Other.Tests.csproj", ["Other.Tests.SampleTests"])!;
        var otherAdmission = GateHostMemory.Request.Resolve(plan, other, other.Command, stageMeasurement: false);
        Assert.Equal(16 * gib, otherAdmission.Resources?.MemoryBytes);
        Assert.Equal(other.Command, otherAdmission.Invocation);

        // A command the platform adds without a declared source keeps the shared default.
        var compose = new VerifyCommand(VerifyEcosystem.Custom, VerifyCommandKind.Test, "", "bash scripts/compose-render.sh");
        Assert.Equal("central-fallback", GateHostMemory.Request.Resolve(plan, compose, compose.Command, false).Source);
    }

    private static Task<GateHostMemory.Lease> Acquire(GateHostMemory memory, VerifyPlan plan,
        GateHostMemory.Request admission, CancellationToken ct)
        => memory.AcquireAsync("studio", admission.Stage?.Id ?? "legacy",
            admission.Stage is null ? null : plan.MeasurementRevision(admission.Stage), admission.Resources, ct,
            trackStage: false, sharedDefault: admission.SharedDefault, invocation: admission.Invocation);

    [Fact]
    public async Task Undeclared_projects_take_the_shared_default_without_platform_classification()
    {
        if (!OperatingSystem.IsLinux()) return;
        var plan = new VerifyPlan(
            [new(VerifyEcosystem.Node, VerifyCommandKind.Build, "", "npm run build"),
             new(VerifyEcosystem.DotNet, VerifyCommandKind.Test, "", "dotnet test")],
            VerifyPlan.SourceAutoDiscovery);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var memory = Memory();
        foreach (var command in plan.Commands)
        {
            var admission = GateHostMemory.Request.Resolve(plan, command, command.Command, stageMeasurement: false);
            Assert.Equal("central-fallback", admission.Source);
            using var lease = await Acquire(memory, plan, admission, deadline.Token);
            Assert.Equal(GateHostMemory.GiB, lease.ReservedBytes);
            Assert.Empty(ProjectExecutionStagePolicy.MergeEnvironment(plan.Environment, admission.Stage));
        }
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
    public async Task An_oversized_measured_estimate_waits_for_exclusive_admission()
    {
        if (!OperatingSystem.IsLinux()) return;
        const long gib = GateHostMemory.GiB;
        var resources = new ProjectStageResources(12 * gib, MeasuredFloorBytes: 4 * gib, PeakMarginPercent: 25);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using (var cold = await Memory().AcquireAsync("project", "test", "revision", resources, deadline.Token))
            await cold.RecordPeakAsync(28 * gib, deadline.Token);

        var memory = Memory();
        Assert.Null(memory.CheckDeclaration("project", "test", "revision", resources));
        var impossible = resources with { MemoryBytes = 32 * gib };
        Assert.Equal(32 * gib, memory.CheckDeclaration("project", "test", "revision", impossible)!.RequestedBytes);
        var refusal = await Assert.ThrowsAsync<GateHostMemory.CapacityException>(() =>
            memory.AcquireAsync("project", "test", "revision", impossible, deadline.Token));
        Assert.Equal(32 * gib, refusal.RequestedBytes);

        // An idle host already has some live memory usage.
        Interlocked.Exchange(ref _currentBytes, 2 * gib);
        using var competing = await Memory().AcquireAsync("project", "build", null, new(gib), deadline.Token);
        var logger = new WarningLogger();
        var waiting = memory.AcquireAsync("project", "test", "revision", resources, deadline.Token, logger: logger);
        Assert.False(waiting.IsCompleted);
        competing.Dispose();
        using var exclusive = await waiting;
        Assert.Equal(memory.CapacityBytes, exclusive.RequestedBytes);
        Assert.Equal(memory.CapacityBytes, exclusive.ReservedBytes);
        Assert.Equal("measured-clamped", exclusive.Source);
        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("stage=test", warning);
        Assert.Contains($"sample_bytes={28 * gib}", warning);
        Assert.Contains($"capacity_bytes={memory.CapacityBytes}", warning);

        var next = Memory().AcquireAsync("project", "lint", null, new(gib), deadline.Token);
        Assert.False(next.IsCompleted);
        exclusive.Dispose();
        using var admitted = await next;
        Assert.Equal(gib, admitted.ReservedBytes);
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

    private sealed class WarningLogger : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Warnings.Add(formatter(state, exception));
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
