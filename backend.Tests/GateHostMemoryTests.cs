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
        Assert.False(stage.TimedOut);
        Assert.False(File.Exists(childSurvived));
        Assert.True((stage.CompletedAtUtc - stage.StartedAtUtc) < TimeSpan.FromSeconds(4));
        IntegrationGateReceipts.Record(_root, "pre-develop-build-gate", result);
        var log = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_root, "post-steps"), "*.log")));
        Assert.Equal(GateEnvironmentKinds.OomKilled, GateFailureTriagePolicy.Classify(log).Kind);
    }

    [Fact]
    public async Task Frontend_stages_on_the_same_host_wait_for_the_first_build_to_release_memory()
    {
        if (!OperatingSystem.IsLinux()) return;
        await File.WriteAllTextAsync(Path.Combine(_root, "npm-frontend.sh"), """
            test "$GOMEMLIMIT" = 8GiB || exit 23
            printf '%s\n' "$3-start" >> "$4"
            sleep 0.6
            printf '%s\n' "$3-end" >> "$4"
            """);
        var trace = Path.Combine(_root, "trace");

        var results = await Task.WhenAll(
            Run($"bash npm-frontend.sh run build first '{trace}'"),
            Run($"bash npm-frontend.sh run build second '{trace}'")).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.All(results, result => Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict));
        var lines = File.ReadAllLines(trace);
        Assert.Equal(4, lines.Length);
        Assert.EndsWith("-start", lines[0]);
        Assert.Equal(lines[0].Replace("-start", "-end"), lines[1]);
        Assert.EndsWith("-start", lines[2]);
        Assert.Equal(lines[2].Replace("-start", "-end"), lines[3]);
        Assert.NotEqual(lines[0], lines[2]);
    }

    [Fact]
    public async Task Replay_waits_for_a_competing_stage_even_when_the_ordinary_charge_would_fit()
    {
        if (!OperatingSystem.IsLinux()) return;
        var normal = Memory();
        var replay = Memory(replay: true);
        using var competitor = await normal.AcquireAsync("dotnet build", null, CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var waiting = replay.AcquireAsync("bash npm-frontend.sh run build", null, deadline.Token);
        Assert.False(waiting.IsCompleted);
        competitor.Dispose();
        using var admitted = await waiting;
    }

    [Fact]
    public async Task A_test_stage_uses_its_recorded_peak_in_the_next_worker()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string test = "dotnet test tests.csproj";
        using (var cold = await Memory().AcquireAsync(test, test, CancellationToken.None))
            await cold.RecordPeakAsync(8 * GateHostMemory.GiB, CancellationToken.None);
        using var frontend = await Memory().AcquireAsync("npm run build", null, CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // 16 GiB for the frontend plus 10 GiB for the measured suite fits.
        // Another cold 16 GiB reservation would leave this stage waiting.
        using var warm = await Memory().AcquireAsync(test, test, deadline.Token);
    }

    [Fact]
    public async Task Live_memory_pressure_queues_a_build_even_when_no_stage_holds_a_lease()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string frontend = "bash npm-frontend.sh run build";
        Interlocked.Exchange(ref _currentBytes, 20 * GateHostMemory.GiB);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var waiting = Memory().AcquireAsync(frontend, null, deadline.Token);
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
        var result = await Run($"touch '{marker}'; npm run build", timeout: TimeSpan.FromSeconds(3))
            .WaitAsync(TimeSpan.FromSeconds(12));

        Assert.Equal(BuildTestGateFailureKind.Environment, result.FailureKind);
        Assert.Equal("gate-run", result.ViolatedBudget?.Name);
        Assert.False(File.Exists(marker));
    }

    private Task<BuildTestGateResult> Run(string command, string? events = null, TimeSpan? timeout = null)
    {
        var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(_root, "cache"))
        {
            HostMemory = Memory(events: events),
        };
        return runner.RunAsync(new BuildTestGateRequest(_root, null, "test", RequireExactSubject: false),
            null, new BuildProfile { BuildCmds = [command] }, PostStepMode.Fail, timeout ?? TimeSpan.FromSeconds(20),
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
