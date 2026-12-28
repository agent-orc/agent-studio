using System.Diagnostics;
using System.Text;
using AgentRunner.WorkContainers;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5623: a worker the kernel slows down at its memory limit gets a higher
/// limit or loses its largest command. The cgroup is a temporary directory with
/// the kernel's file names; time is a controlled clock that moves 15 seconds
/// per sample.
/// </summary>
public sealed class WorkerMemoryThrottleTests : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;
    private const int SamplesToThrottled = 5;
    private const int SamplesOfWaiting = 20;
    private static readonly HostMemory Roomy = new(40 * GiB, 62 * GiB);
    private static readonly HostMemory Full = new(9 * GiB, 62 * GiB);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "worker-throttle-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 28, 4, 0, 0, TimeSpan.Zero));
    private readonly List<string> _journal = [];
    private readonly List<string> _evidence = [];
    private readonly string _cgroup;
    private readonly string _workerDirectory;
    private long _highEvents;
    private HostMemory _host = Roomy;
    private WorkerMemorySubject _subject;

    public WorkerMemoryThrottleTests()
    {
        _cgroup = Path.Combine(_root, "slice", "agent-runner.service", "worker-attempt");
        _workerDirectory = Path.Combine(_root, "attempt");
        Directory.CreateDirectory(_cgroup);
        Directory.CreateDirectory(_workerDirectory);
        File.WriteAllText(Path.Combine(_workerDirectory, WorkerCgroup.MarkerFileName), _cgroup);
        File.WriteAllText(Path.Combine(_cgroup, "cgroup.procs"), "");
        Limits(8 * GiB);
        _subject = new(_workerDirectory, 4711, _clock.GetUtcNow().UtcDateTime);
    }

    // ------------------------------------------------------------------ raises

    [Fact]
    public async Task Throttled_worker_gets_two_raises_each_after_a_throttled_minute_and_no_third()
    {
        await using var watch = Watch();

        Throttle(watch, SamplesToThrottled - 1);
        Assert.Equal((8 * GiB, Aligned(7.2)), Limits());
        Throttle(watch, 1);
        Assert.Equal((12 * GiB, Aligned(10.8)), Limits());

        Throttle(watch, SamplesToThrottled - 1);
        Assert.Equal(12 * GiB, Limits().Max);
        Throttle(watch, 1);
        Assert.Equal((18 * GiB, Aligned(16.2)), Limits());

        Throttle(watch, SamplesToThrottled * 3);
        Assert.Equal(18 * GiB, Limits().Max);
        Assert.Equal(2, _evidence.Count);
    }

    [Fact]
    public async Task Raise_is_one_line_in_the_journal_and_in_the_run_evidence()
    {
        await using var watch = Watch();

        Throttle(watch, SamplesToThrottled);

        var line = Assert.Single(_evidence);
        Assert.Equal([line], _journal);
        Assert.StartsWith("[runner] worker-memory-throttle action=raised attempt=attempt-1 worker=worker-attempt "
            + "memoryMaxBefore=8.0GiB memoryMaxAfter=12.0GiB memoryHighBefore=7.2GiB memoryHighAfter=10.8GiB "
            + "memoryAvailable=40.0GiB pressureAvg60=80.0% raise=1/2 ", line);
        Assert.DoesNotContain('\n', line);
    }

    [Fact]
    public async Task Raises_survive_a_daemon_restart_and_start_over_with_a_new_worker_process()
    {
        await using (var first = Watch()) Throttle(first, SamplesToThrottled);
        await using var second = Watch();
        Throttle(second, SamplesToThrottled);
        Throttle(second, SamplesToThrottled);
        Assert.Equal(18 * GiB, Limits().Max);
        Assert.Contains("raise=2/2", _evidence[^1]);

        // The relaunched worker of the same attempt starts in a fresh cgroup.
        Limits(8 * GiB);
        _subject = _subject with { ProcessId = 4712, ProcessStartedAtUtc = _clock.GetUtcNow().UtcDateTime };
        Throttle(second, SamplesToThrottled);
        Assert.Equal(12 * GiB, Limits().Max);
        Assert.Contains("raise=1/2", _evidence[^1]);
    }

    [Fact]
    public void Recorded_raise_that_never_took_effect_does_not_count_and_an_unreadable_record_ends_raising()
    {
        new WorkerMemoryRaises(_subject.ProcessId, _subject.ProcessStartedAtUtc, 1, 12 * GiB).Save(_workerDirectory);

        Assert.Equal(1, WorkerMemoryRaises.CountFor(_subject, 12 * GiB));
        Assert.Equal(0, WorkerMemoryRaises.CountFor(_subject, 8 * GiB));

        File.WriteAllText(Path.Combine(_workerDirectory, WorkerMemoryRaises.FileName), "{");
        Assert.Equal(WorkerMemoryRaisePolicy.MaximumRaises, WorkerMemoryRaises.CountFor(_subject, 12 * GiB));
    }

    [Fact]
    public async Task Refused_raise_is_a_journal_line_and_leaves_the_limit()
    {
        // The record of the raise cannot be written over a directory.
        Directory.CreateDirectory(Path.Combine(_workerDirectory, WorkerMemoryRaises.FileName));
        await using var watch = Watch();

        Throttle(watch, SamplesToThrottled + 3);

        Assert.Equal(8 * GiB, Limits().Max);
        Assert.Empty(_evidence);
        Assert.Contains("action=raise-failed", Assert.Single(_journal));
    }

    [Theory]
    // 62 GiB keep 6.2 GiB in reserve, and the first raise needs 4 GiB.
    [InlineData(10.3, WorkerMemoryAction.Raise)]
    [InlineData(10.1, WorkerMemoryAction.Wait)]
    public void Raise_needs_the_difference_above_the_host_reserve(double availableGiB, object expected)
        => Assert.Equal((WorkerMemoryAction)expected, WorkerMemoryRaisePolicy.Decide(8 * GiB, 7 * GiB, 0,
            new((long)(availableGiB * GiB), 62 * GiB), raiseRefused: false, TimeSpan.Zero).Action);

    // -------------------------------------------------------------------- stop

    [Fact]
    public async Task Without_free_memory_the_largest_command_ends_after_five_minutes_and_the_agent_stays()
    {
        if (!OperatingSystem.IsLinux()) return;
        _host = Full;
        using var worker = StartWorker();
        try
        {
            Assert.Equal("ready", await Line(worker));
            var tree = Descendants(worker.Id);
            File.WriteAllLines(Path.Combine(_cgroup, "cgroup.procs"), tree.Select(pid => pid.ToString()));
            var agent = int.Parse(File.ReadAllText(Path.Combine(_root, "agent.pid")));
            var small = int.Parse(File.ReadAllText(Path.Combine(_root, "small.pid")));
            var large = int.Parse(File.ReadAllText(Path.Combine(_root, "large.pid")));
            _subject = new(_workerDirectory, worker.Id, worker.StartTime.ToUniversalTime());
            await using var watch = Watch();

            Throttle(watch, SamplesToThrottled + SamplesOfWaiting - 1);
            Assert.Empty(_evidence);
            Assert.True(Alive(large));
            Throttle(watch, 1);

            // The agent reads its command's exit code: 128 + SIGKILL.
            Assert.Equal("command exit 137", await Line(worker));
            Assert.True(Alive(worker.Id));
            Assert.True(Alive(agent));
            Assert.True(Alive(small));
            Assert.Equal((8 * GiB, Aligned(7.2)), Limits());
            var line = Assert.Single(_evidence);
            Assert.Contains(line, _journal);
            Assert.StartsWith("[runner] worker-memory-throttle action=stopped attempt=attempt-1 worker=worker-attempt "
                + "memoryMaxBefore=8.0GiB memoryMaxAfter=8.0GiB memoryHighBefore=7.2GiB memoryHighAfter=7.2GiB "
                + $"memoryAvailable=9.0GiB pressureAvg60=80.0% obstacle=host-memory pid={large} ", line);
        }
        finally { worker.Kill(entireProcessTree: true); }
    }

    [Fact]
    public async Task Memory_that_becomes_free_while_waiting_is_used_for_a_raise()
    {
        _host = Full;
        await using var watch = Watch();
        Throttle(watch, SamplesToThrottled + 4);
        Assert.Equal(8 * GiB, Limits().Max);

        _host = Roomy;
        Throttle(watch, 1);

        Assert.Equal(12 * GiB, Limits().Max);
    }

    [Fact]
    public async Task Worker_that_recovers_while_waiting_starts_a_new_wait()
    {
        _host = Full;
        await using var watch = Watch();
        Throttle(watch, SamplesToThrottled + SamplesOfWaiting - 1);
        Sample(watch, grows: false);

        Throttle(watch, SamplesToThrottled + SamplesOfWaiting - 2);

        // A stop would have been tried by now: there is no command, so it would be reported as failed.
        Assert.Empty(_journal);
    }

    [Fact]
    public async Task Worker_without_a_command_is_reported_and_not_killed()
    {
        _host = Full;
        await using var watch = Watch();

        Throttle(watch, SamplesToThrottled + SamplesOfWaiting);

        Assert.Contains("action=stop-failed", Assert.Single(_journal));
        Assert.Empty(_evidence);
    }

    // ---------------------------------------------------------- which command

    [Fact]
    public void Largest_command_includes_its_compiler_server_and_never_the_agent()
    {
        WorkerProcess[] processes =
        [
            InWorker(100, 1, 1, 90, "agent-host"), InWorker(101, 100, 1, 5, "bash"),
            InWorker(102, 101, 1, 900, "claude"),
            InWorker(110, 102, 110, 5, "bash"), InWorker(111, 110, 110, 300, "dotnet"),
            InWorker(120, 102, 120, 5, "bash"), InWorker(121, 120, 120, 200, "dotnet"),
            // Left behind by the second build, handed to init, same session.
            InWorker(122, 1, 120, 250, "dotnet", "VBCSCompiler.dll"),
        ];

        var command = WorkerCommandTree.SelectLargest(processes, 100, new HashSet<string> { "claude" })!;

        Assert.Equal([120, 122], command.Roots);
        Assert.Equal([120, 121, 122], command.Pids);
        Assert.Equal(122, command.LargestPid);
        Assert.Equal(455, command.RssBytes);
    }

    [Fact]
    public void Launcher_and_binary_of_one_cli_are_both_the_agent()
    {
        WorkerProcess[] processes =
        [
            InWorker(100, 1, 1, 90, "agent-host"), InWorker(101, 100, 1, 50, "node", "codex"),
            InWorker(102, 101, 1, 900, "codex"), InWorker(103, 102, 103, 10, "sleep"),
        ];

        Assert.Equal([103], WorkerCommandTree.SelectLargest(processes, 100, new HashSet<string> { "codex" })!.Pids);
    }

    [Fact]
    public void Cli_under_an_unknown_name_is_told_from_commands_by_its_session()
    {
        WorkerProcess[] processes =
        [
            InWorker(100, 1, 1, 90, "agent-host"), InWorker(101, 100, 1, 900, "my-agent"),
            InWorker(102, 101, 102, 10, "sleep"),
        ];

        Assert.Equal([102], WorkerCommandTree.SelectLargest(processes, 100, new HashSet<string> { "claude" })!.Pids);
        Assert.Null(WorkerCommandTree.SelectLargest(processes[..2], 100, new HashSet<string> { "claude" }));
        // Without the worker nothing tells the agent from a command.
        Assert.Null(WorkerCommandTree.SelectLargest(processes[1..], 100, new HashSet<string> { "claude" }));
    }

    // -------------------------------------------------------- not throttled

    [Fact]
    public void Window_needs_a_growing_counter_without_gaps_and_forty_percent_pressure()
    {
        Assert.True(Throttled([1, 2, 3, 4, 5], 40));
        Assert.False(Throttled([1, 2, 3, 4, 5], 39.9));
        Assert.False(Throttled([1, 2, 3, 3, 4], 80));
        Assert.False(Throttled([1, 2, 3, 4], 80));
        Assert.False(Throttled([1, 2, 3], 80, seconds: 31));

        static bool Throttled(long[] counters, double avg60, int seconds = 15)
        {
            var window = new WorkerThrottleWindow();
            // clock-independent: only the distance between the samples counts.
            var start = new DateTime(2026, 12, 28, 4, 0, 0, DateTimeKind.Utc);
            return counters.Select((high, index) => window.Observe(start.AddSeconds(index * seconds),
                new WorkerMemoryReading(8 * GiB, 7 * GiB, high, 0, avg60))).Last();
        }
    }

    [Theory]
    [InlineData("memory.pressure", null)]
    [InlineData("memory.events", null)]
    [InlineData("memory.max", "max")]
    [InlineData("memory.high", "max")]
    [InlineData("cgroup", null)]
    public async Task Worker_without_psi_limit_or_cgroup_is_left_alone(string missing, string? content)
    {
        await using var watch = Watch();
        for (var sample = 0; sample < SamplesToThrottled + SamplesOfWaiting + 1; sample++)
        {
            Kernel(grows: true, avg60: 80);
            if (missing == "cgroup") File.Delete(Path.Combine(_workerDirectory, WorkerCgroup.MarkerFileName));
            else if (content is null) File.Delete(Path.Combine(_cgroup, missing));
            else File.WriteAllText(Path.Combine(_cgroup, missing), content);
            _clock.Advance(WorkerThrottleWindow.SampleInterval);
            watch.Sample();
        }

        Assert.Empty(_journal);
        Assert.Empty(_evidence);
    }

    // ---------------------------------------------------------- host observer

    [Fact]
    public async Task Observer_reports_throttled_workers_of_every_role_unit()
    {
        var review = Path.Combine(_root, "slice", "agent-runner-review.service", "worker-review");
        Directory.CreateDirectory(review);
        await using var observer = new WorkerPressureObserver(() => Path.GetDirectoryName(_cgroup), _clock);
        for (var sample = 0; sample < SamplesToThrottled; sample++)
        {
            Kernel(grows: true, avg60: 80);
            foreach (var file in new[] { "memory.max", "memory.high", "memory.events", "memory.pressure" })
                File.Copy(Path.Combine(_cgroup, file), Path.Combine(review, file), overwrite: true);
            File.WriteAllText(Path.Combine(_cgroup, "memory.events"), "high 0\n");
            _clock.Advance(WorkerThrottleWindow.SampleInterval);
            observer.Sample();
        }

        Assert.Equal(
            [new("agent-runner-review.service/worker-review", 66, true), new("agent-runner.service/worker-attempt", 66, false)],
            observer.Current().OrderBy(worker => worker.Worker, StringComparer.Ordinal));

        // Without a fresh sample there is no verdict, and an ended worker is no longer listed.
        _clock.Advance(TimeSpan.FromSeconds(31));
        Assert.DoesNotContain(observer.Current(), worker => worker.Throttled);
        Directory.Delete(review, recursive: true);
        Assert.Equal("agent-runner.service/worker-attempt", Assert.Single(observer.Current()).Worker);
    }

    [Fact]
    public async Task Observer_on_a_host_without_delegation_reports_nothing()
    {
        await using var observer = new WorkerPressureObserver(() => null, _clock);
        observer.Sample();
        Assert.Empty(observer.Current());
    }

    // --------------------------------------------------------- review evidence

    [Fact]
    public void Review_worker_lines_travel_as_an_artifact_of_the_report()
    {
        var evidence = new ReviewExecutionEvidence("Pass",
            new ReviewWorkspaceProofDto("example/repository", new string('a', 40), new string('a', 40), "main",
                false, false, new string('b', 64), "review-attempt"), [], [], []);
        Assert.Same(evidence, ReviewWorkerMemoryEvidence.Attach(evidence, _workerDirectory, _journal.Add));

        ReviewWorkerMemoryEvidence.Append(_workerDirectory, "first", _clock.GetUtcNow());
        ReviewWorkerMemoryEvidence.Append(_workerDirectory, "second", _clock.GetUtcNow());
        var artifact = Assert.Single(ReviewWorkerMemoryEvidence.Attach(evidence, _workerDirectory, _journal.Add).Artifacts);

        Assert.Equal(ReviewArtifactNames.WorkerMemory, artifact.Name);
        Assert.Equal("2026-12-28T04:00:00Z first\n2026-12-28T04:00:00Z second\n",
            Encoding.UTF8.GetString(Convert.FromBase64String(artifact.ContentBase64!)));
        Assert.Empty(_journal);
    }

    // ----------------------------------------------------------------- fixture

    private WorkerMemoryThrottleWatch Watch()
        => new(() => _subject, "attempt-1", ["claude"], _journal.Add, _evidence.Add, () => _host, _clock);

    private void Throttle(WorkerMemoryThrottleWatch watch, int samples)
    {
        for (var sample = 0; sample < samples; sample++) Sample(watch, grows: true);
    }

    private void Sample(WorkerMemoryThrottleWatch watch, bool grows)
    {
        Kernel(grows, avg60: 80);
        _clock.Advance(WorkerThrottleWindow.SampleInterval);
        watch.Sample();
    }

    private void Kernel(bool grows, double avg60)
    {
        if (grows) _highEvents += 100;
        File.WriteAllText(Path.Combine(_cgroup, "memory.events"), $"low 0\nhigh {_highEvents}\nmax 0\noom 0\noom_kill 0\n");
        File.WriteAllText(Path.Combine(_cgroup, "memory.pressure"),
            $"some avg10=66.00 avg60={avg60:0.00} avg300=50.00 total=1\nfull avg10=60.00 avg60=60.00 avg300=50.00 total=1\n");
    }

    private void Limits(long max)
    {
        File.WriteAllText(Path.Combine(_cgroup, "memory.max"), max + "\n");
        File.WriteAllText(Path.Combine(_cgroup, "memory.high"), WorkerCgroup.PageAlignedMemory((long)(max * 0.9)) + "\n");
    }

    private (long Max, long High) Limits()
        => (long.Parse(File.ReadAllText(Path.Combine(_cgroup, "memory.max"))),
            long.Parse(File.ReadAllText(Path.Combine(_cgroup, "memory.high"))));

    private static long Aligned(double gib) => WorkerCgroup.PageAlignedMemory((long)(gib * GiB));

    private static WorkerProcess InWorker(int pid, int parent, int session, long rss, params string[] names)
        => new(pid, parent, session, rss, names);

    /// <summary>A worker that runs an agent named claude with a small and a large command, each in its own session.</summary>
    private Process StartWorker()
    {
        var agent = Path.Combine(_root, "claude");
        File.WriteAllText(agent, """
            cd "$(dirname "$0")"
            echo $$ > agent.pid
            setsid sleep 300 &
            echo $! > small.pid
            setsid bash -c 'data=$(head -c 40000000 /dev/zero | tr "\0" a); echo ready; sleep 300; echo ${#data}' &
            large=$!
            echo $large > large.pid
            wait $large 2>/dev/null
            echo "command exit $?"
            wait
            """);
        var start = new ProcessStartInfo("bash") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var argument in new[] { "-c", "bash \"$0\" & wait", agent }) start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    private static async Task<string?> Line(Process process)
        => await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));

    private static IReadOnlyList<int> Descendants(int root)
    {
        var parents = Directory.GetDirectories("/proc").Select(path => Path.GetFileName(path)!)
            .Where(name => int.TryParse(name, out _)).Select(int.Parse)
            .Select(pid => (Pid: pid, Parent: Stat(pid) is { } stat ? int.Parse(stat[1]) : 0)).ToArray();
        var found = new List<int> { root };
        for (var index = 0; index < found.Count; index++)
            found.AddRange(parents.Where(process => process.Parent == found[index]).Select(process => process.Pid));
        return found;
    }

    private static bool Alive(int pid) => Stat(pid) is { } stat && stat[0] != "Z";

    private static string[]? Stat(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (IOException) { return null; }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
