using System.Diagnostics;
using AgentStudio.TaskServer.Contracts;
using System.Globalization;
using AgentStudio.Pipeline;
using Microsoft.Extensions.Logging.Abstractions;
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
        Assert.Equal("exclusive-legacy", stage.Stage?.Source);
        Assert.Equal(Memory().CapacityBytes, stage.Stage?.ReservedBytes);
        Assert.False(stage.TimedOut);
        Assert.False(File.Exists(childSurvived));
        Assert.True((stage.CompletedAtUtc - stage.StartedAtUtc) < TimeSpan.FromSeconds(4));
        IntegrationGateReceipts.Record(_root, "pre-develop-build-gate", result);
        var log = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_root, "post-steps"), "*.log")));
        Assert.Equal(GateEnvironmentKinds.OomKilled, GateFailureTriagePolicy.Classify(log).Kind);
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
        using (var cold = await Memory().AcquireAsync("project", "full-suite", "revision-a", resources, CancellationToken.None))
            await cold.RecordPeakAsync(8 * GateHostMemory.GiB, CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var competing = await Memory().AcquireAsync("project", "compile", null,
            new ProjectStageResources(16 * GateHostMemory.GiB), deadline.Token);
        using var warm = await Memory().AcquireAsync("project", "suite-shard", "revision-a", resources, deadline.Token);
        Assert.Equal(10 * GateHostMemory.GiB, warm.ReservedBytes);
        Assert.Equal("measured", warm.Source);
        var incompatible = Memory().AcquireAsync("project", "suite-shard", "revision-b", resources, deadline.Token);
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
