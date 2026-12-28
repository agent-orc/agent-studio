using System.Diagnostics;
using System.Text.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-4234: the memory half of the worker envelope. The reference is the host
/// of 27.11.2026: 12 cores, 62 GiB, two test hosts at 15 and 18 GB, swap full.
/// The cgroup side runs against a temporary directory that mimics a delegated
/// cgroup v2 subtree, like <see cref="WorkerCgroupTests"/>.
/// </summary>
// clock-independent: the fixed instant only fills lease, log and result records; nothing compares it with now.
public sealed class WorkerMemoryLimitTests : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly DateTime At = new(2026, 11, 27, 10, 50, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "worker-memory-tests", Guid.NewGuid().ToString("N"));
    private readonly List<string> _log = [];

    // ------------------------------------------------------------------ sizing

    [Fact]
    public void Observed_host_gives_every_worker_the_named_floor()
    {
        // 62 GiB minus the 10 percent reserve, shared by 10 coding and 2 review
        // slots, is 4.65 GiB: below the floor, so every worker gets the floor.
        var envelope = WorkerResourceEnvelope.Compute(12, 10, 2, hostMemoryBytes: 62 * GiB);

        Assert.Equal(WorkerResourceEnvelope.MinimumMemoryMaxBytes, envelope.MemoryMaxBytes);
        Assert.Equal((long)(8 * GiB * WorkerResourceEnvelope.MemoryHighFraction), envelope.MemoryHighBytes);
        Assert.Contains("memoryMax=8.0GiB memoryHigh=7.2GiB memorySwapMax=0", envelope.Describe());
    }

    [Theory]
    // 62 GiB, 2 + 2 slots: (62 - 6.2) / 4 = 13.95 GiB per worker.
    [InlineData(62L, 2, 2, 13.95)]
    // 8 GiB, one slot: the 4 GiB reserve leaves 4 GiB, so the floor is capped by what is left.
    [InlineData(8L, 1, 0, 4.0)]
    // 128 GiB, 4 + 0 slots: (128 - 12.8) / 4 = 28.8 GiB.
    [InlineData(128L, 4, 0, 28.8)]
    public void Memory_limit_is_the_host_share_per_slot_with_floor_and_reserve(
        long hostGiB, int coding, int review, double expectedGiB)
    {
        var envelope = WorkerResourceEnvelope.Compute(12, coding, review, hostMemoryBytes: hostGiB * GiB);

        Assert.Equal(expectedGiB, envelope.MemoryMaxBytes!.Value / (double)GiB, 2);
        Assert.True(envelope.MemoryHighBytes < envelope.MemoryMaxBytes);
    }

    [Fact]
    public void Unknown_or_too_small_host_memory_sets_no_memory_limit()
    {
        var unknown = WorkerResourceEnvelope.Compute(12, 2, 2);
        var tiny = WorkerResourceEnvelope.Compute(2, 1, 0, hostMemoryBytes: 4 * GiB);

        Assert.Null(unknown.MemoryMaxBytes);
        Assert.Null(tiny.MemoryMaxBytes);
        Assert.EndsWith("memoryMax=none", unknown.Describe());
    }

    [Fact]
    public void Host_memory_is_read_from_meminfo()
    {
        if (!OperatingSystem.IsLinux()) return;
        Directory.CreateDirectory(_root);
        var meminfo = Path.Combine(_root, "meminfo");
        File.WriteAllText(meminfo, "MemTotal:       65011712 kB\nMemFree:         1000 kB\n");

        Assert.Equal(65011712L * 1024, WorkerResourceEnvelope.ReadHostMemoryBytes(meminfo));
        Assert.Null(WorkerResourceEnvelope.ReadHostMemoryBytes(Path.Combine(_root, "missing")));
    }

    // ------------------------------------------------------------ enforcement

    [Fact]
    public void Worker_cgroup_gets_memory_max_high_and_no_swap()
    {
        var delegated = DelegatedRoot(memoryKnobs: true);
        var envelope = WorkerResourceEnvelope.Compute(12, 10, 2, hostMemoryBytes: 62 * GiB);

        var cgroup = WorkerCgroup.TryCreate(delegated, Path.Combine(_root, "attempt"), "memory", envelope, _log.Add);

        Assert.NotNull(cgroup);
        Assert.Equal((8 * GiB).ToString(), Read(cgroup!.CgroupDirectory, "memory.max"));
        Assert.Equal(WorkerCgroup.PageAlignedMemory(envelope.MemoryHighBytes!.Value).ToString(),
            Read(cgroup.CgroupDirectory, "memory.high"));
        Assert.Equal("0", Read(cgroup.CgroupDirectory, "memory.swap.max"));
        Assert.Equal("+memory", Read(delegated, "cgroup.subtree_control"));
        Assert.DoesNotContain(_log, line => line.Contains("not enforced", StringComparison.Ordinal));
    }

    [Fact]
    public void Host_without_memory_control_keeps_the_cpu_envelope_and_reports_memory_not_enforced()
    {
        var delegated = DelegatedRoot(memoryKnobs: false);
        var workerDirectory = Path.Combine(_root, "attempt");
        var envelope = WorkerResourceEnvelope.Compute(12, 10, 2, hostMemoryBytes: 62 * GiB);

        var cgroup = WorkerCgroup.TryCreate(delegated, workerDirectory, "memory", envelope, _log.Add);
        File.WriteAllText(Path.Combine(cgroup!.CgroupDirectory, "cpu.stat"), "usage_usec 1000000\n");

        Assert.Equal(envelope.CpuMax, Read(cgroup.CgroupDirectory, "cpu.max"));
        Assert.Contains(_log, line => line.StartsWith("[runner] worker memory limit not enforced at ", StringComparison.Ordinal));
        // The same line that states CPU enforcement states memory enforcement.
        var line = WorkerCgroup.ObserveWorker(workerDirectory, pid: null).Describe();
        Assert.StartsWith("applied=no memoryLimit=not-enforced ", line);
        Assert.Contains("memoryMax=unknown", line);
        Assert.Contains("not enforced: ", WorkerCgroup.DescribeMemoryControl(delegated, envelope));
    }

    [Fact]
    public void Envelope_line_shows_the_enforced_limit_and_the_peak()
    {
        var delegated = DelegatedRoot(memoryKnobs: true);
        var workerDirectory = Path.Combine(_root, "attempt");
        var envelope = WorkerResourceEnvelope.Compute(12, 10, 2, hostMemoryBytes: 62 * GiB);
        var cgroup = WorkerCgroup.TryCreate(delegated, workerDirectory, "memory", envelope, _log.Add)!;
        File.WriteAllText(Path.Combine(cgroup.CgroupDirectory, "cpu.stat"), "usage_usec 1000000\n");
        File.WriteAllText(Path.Combine(cgroup.CgroupDirectory, "memory.peak"), (3 * GiB).ToString());
        File.WriteAllText(Path.Combine(cgroup.CgroupDirectory, "memory.events"), "low 0\nhigh 4\nmax 2\noom 1\noom_kill 1\n");
        File.WriteAllText(Path.Combine(delegated, "cgroup.controllers"), "cpuset cpu io memory pids");

        var line = WorkerCgroup.ObserveWorker(workerDirectory, pid: null).Describe();

        Assert.Contains("memoryLimit=enforced", line);
        Assert.Contains("memoryMax=8.0GiB memoryPeak=3.0GiB oomKills=1", line);
        Assert.Equal("[runner] worker memory limit enforced memoryMax=8.0GiB",
            WorkerCgroup.DescribeMemoryControl(delegated, envelope));
    }

    [Fact]
    public void Full_suite_budget_uses_available_memory_and_preserves_coding_and_review_limits()
    {
        var worker = WorkerResourceEnvelope.Compute(12, 10, 2, hostMemoryBytes: 62 * GiB);
        var host = new AgentRunner.WorkContainers.HostMemory(36 * GiB, 62 * GiB);

        Assert.Equal(8 * GiB, worker.MemoryMaxBytes);
        Assert.Equal((long)(8 * GiB * 0.9), worker.MemoryHighBytes);
        Assert.Equal(16 * GiB, WorkerCgroup.TestCommandMemory(host, null).MaxBytes);
        var measured = WorkerCgroup.TestCommandMemory(host, 12 * GiB);
        Assert.Equal(18 * GiB, measured.MaxBytes);
        Assert.Equal(WorkerCgroup.PageAlignedMemory((long)(18 * GiB * 0.9)), measured.HighBytes);
        Assert.Equal(0, measured.SwapMaxBytes);
        Assert.True(WorkerCgroup.TestCommandMemory(host, 40 * GiB).MaxBytes <= 36 * GiB - 6.2 * GiB);
    }

    [Theory]
    [InlineData(10, 6)]
    [InlineData(6, 2)]
    [InlineData(4, 0)]
    public void Small_host_keeps_the_reserve_even_below_the_worker_floor(int available, int expected)
    {
        var limit = WorkerCgroup.TestCommandMemory(new(available * GiB, 10 * GiB), 18 * GiB);
        Assert.Equal(expected * GiB, limit.MaxBytes);
        Assert.True(limit.HighBytes <= limit.MaxBytes);
    }

    // ------------------------------------------------------- memory-limit kill

    [Fact]
    public async Task Worker_watch_names_the_killed_command_in_the_run_log_and_the_notice()
    {
        if (!OperatingSystem.IsLinux()) return;
        var cgroup = Path.Combine(_root, "worker-attempt");
        var workerDirectory = Path.Combine(_root, "attempt");
        Directory.CreateDirectory(cgroup);
        Directory.CreateDirectory(workerDirectory);
        File.WriteAllText(Path.Combine(cgroup, "memory.max"), (8 * GiB).ToString());
        File.WriteAllText(Path.Combine(cgroup, "memory.events"), "oom 0\noom_kill 0\n");
        using var victim = Process.Start(new ProcessStartInfo("sleep", "30") { UseShellExecute = false })!;
        File.WriteAllText(Path.Combine(cgroup, "cgroup.procs"), $"{victim.Id}\n");
        var appended = new List<(string Stream, string Text)>();
        await using var watch = WorkerMemoryWatch.Start(workerDirectory, (stream, text) => appended.Add((stream, text)),
            cgroup, Timeout.InfiniteTimeSpan)!;

        watch.Poll();
        victim.Kill();
        await victim.WaitForExitAsync();
        File.WriteAllText(Path.Combine(cgroup, "cgroup.procs"), "");
        File.WriteAllText(Path.Combine(cgroup, "memory.events"), "oom 1\noom_kill 1\n");
        var evidence = await watch.StopAsync();

        Assert.Equal(new WorkerMemoryLimitEvidence(8 * GiB, 1, "sleep 30"), evidence);
        var line = Assert.Single(appended);
        Assert.Equal("system", line.Stream);
        Assert.StartsWith("[runner] worker-memory-limit oomKills=1 ", line.Text);
        Assert.Contains($"pid={victim.Id}", line.Text);
        Assert.EndsWith(evidence!.Sentence(), line.Text);
        Assert.Equal(evidence, WorkerMemoryLimitNotice.Read(workerDirectory));
    }

    [Fact]
    public async Task Worker_watch_names_the_raised_limit_when_the_kernel_kills_after_a_raise()
    {
        var cgroup = Path.Combine(_root, "worker-raised");
        Directory.CreateDirectory(cgroup);
        File.WriteAllText(Path.Combine(cgroup, "memory.max"), (8 * GiB).ToString());
        File.WriteAllText(Path.Combine(cgroup, "memory.events"), "oom 0\noom_kill 0\n");
        await using var watch = WorkerMemoryWatch.Start(_root, (_, _) => { }, cgroup, Timeout.InfiniteTimeSpan)!;

        // AGT-5623: the daemon raised the limit while the worker ran.
        File.WriteAllText(Path.Combine(cgroup, "memory.max"), (12 * GiB).ToString());
        File.WriteAllText(Path.Combine(cgroup, "memory.events"), "oom 1\noom_kill 1\n");

        Assert.Equal(new WorkerMemoryLimitEvidence(12 * GiB, 1, null), await watch.StopAsync());
    }

    [Fact]
    public void Worker_without_an_enforced_memory_limit_starts_no_watch()
    {
        var cgroup = Path.Combine(_root, "worker-unlimited");
        Directory.CreateDirectory(cgroup);
        File.WriteAllText(Path.Combine(cgroup, "memory.max"), "max\n");

        Assert.Null(WorkerMemoryWatch.Start(_root, (_, _) => { }, cgroup, Timeout.InfiniteTimeSpan));
    }

    [Fact]
    public void Sentence_names_the_command_and_the_limit_and_fits_the_continuation()
    {
        var sentence = WorkerMemoryLimitNotice.Sentence(
            "/usr/share/dotnet/dotnet exec --runtimeconfig testhost.runtimeconfig.json " + new string('x', 400), 8 * GiB);

        Assert.StartsWith("The worker memory limit of 8.0GiB stopped '/usr/share/dotnet/dotnet exec", sentence);
        Assert.Contains("Run a narrower test selection", sentence);
        // RunContinuationCause keeps at most 300 characters of the lost worker's detail.
        Assert.True(sentence.Length <= 300, sentence);
        Assert.Contains("stopped a command:", WorkerMemoryLimitNotice.Sentence(null, 8 * GiB));
    }

    [Fact]
    public void Cli_killed_at_the_memory_limit_ends_with_the_typed_outcome_and_the_sentence()
    {
        var (lease, workspace) = Context();
        var killed = new ProcessResult(137, string.Empty, "Killed", Signal: 9);
        var evidence = new WorkerMemoryLimitEvidence(8 * GiB, 1, "dotnet testhost.dll --port 40123");

        var withLimit = RemoteTaskRunner.ClassifyDetachedResult(lease, workspace, killed, false, 0,
            memoryLimit: evidence).Result;
        var withoutLimit = RemoteTaskRunner.ClassifyDetachedResult(lease, workspace, killed, false, 0).Result;

        Assert.Equal(ExecutionOutcomeKind.OutOfMemory, withLimit.Decision.Outcome);
        Assert.True(withLimit.Decision.RawFacts.OomKilled);
        Assert.Equal(evidence.Sentence(), withLimit.Decision.Detail);
        Assert.Equal(evidence.Sentence(), withLimit.Outcome.Reason);
        Assert.Contains("'dotnet testhost.dll --port 40123'", withLimit.Outcome.Reason);
        Assert.Contains("8.0GiB", withLimit.Outcome.Reason);
        // Before AGT-4234 the same kill read as an unexplained CLI crash.
        Assert.Equal(ExecutionOutcomeKind.CliCrash, withoutLimit.Decision.Outcome);
    }

    [Fact]
    public void Agent_that_finished_after_a_kill_keeps_its_own_outcome()
    {
        var (lease, workspace) = Context();
        var evidence = new WorkerMemoryLimitEvidence(8 * GiB, 2, "dotnet testhost.dll");

        var done = RemoteTaskRunner.ClassifyDetachedResult(lease, workspace,
            new ProcessResult(0, "narrowed the selection\n[[TASK_DONE]]", string.Empty), false, 0,
            memoryLimit: evidence).Result;
        var otherFailure = RemoteTaskRunner.ClassifyDetachedResult(lease, workspace,
            new ProcessResult(1, string.Empty, "fatal: cannot continue"), false, 0, memoryLimit: evidence).Result;

        Assert.Equal(RunOutcomeKind.Done, done.Outcome.Kind);
        Assert.NotEqual(ExecutionOutcomeKind.OutOfMemory, otherFailure.Decision.Outcome);
    }

    [Fact]
    public void Daemon_reads_the_kernel_count_when_the_worker_left_no_evidence()
    {
        var result = new DetachedJobResult(137, string.Empty, string.Empty, false, At, Signal: 9);
        var measured = new WorkerEnvelopeObservation(WorkerAttachment.Verified,
            new WorkerResourceUsage(10, 40, 8 * GiB, 8 * GiB, 1));
        var unlimited = new WorkerEnvelopeObservation(WorkerAttachment.Verified, new WorkerResourceUsage(10, 40));

        Assert.Equal(new WorkerMemoryLimitEvidence(8 * GiB, 1, null), RemoteTaskRunner.MemoryLimitEvidence(result, measured));
        Assert.Null(RemoteTaskRunner.MemoryLimitEvidence(result, unlimited));
        var own = new WorkerMemoryLimitEvidence(8 * GiB, 1, "dotnet test");
        Assert.Same(own, RemoteTaskRunner.MemoryLimitEvidence(result with { MemoryLimit = own }, measured));
    }

    [Fact]
    public void Lost_worker_hands_the_sentence_to_the_next_round()
    {
        var workerDirectory = Path.Combine(_root, "lost");
        Directory.CreateDirectory(workerDirectory);
        File.WriteAllText(Path.Combine(workerDirectory, "output.jsonl"),
            JsonSerializer.Serialize(new DetachedJobLogLine(1, At, "stderr", "Killed"),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)) + "\n");
        Assert.Equal("Killed", WorkerCrashEvidenceReader.Read(workerDirectory).HandoffDetail);

        var evidence = new WorkerMemoryLimitEvidence(8 * GiB, 1, "dotnet test runner.Tests");
        WorkerMemoryLimitNotice.Write(workerDirectory, evidence);

        Assert.Equal(evidence.Sentence(), WorkerCrashEvidenceReader.Read(workerDirectory).HandoffDetail);
    }

    [Fact]
    public void Result_written_before_the_memory_limit_still_loads()
    {
        var json = """{"exitCode":1,"stdOut":"","stdErr":"","timedOut":false,"completedAtUtc":"2026-11-27T10:50:00Z"}""";

        var result = JsonSerializer.Deserialize<DetachedJobResult>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(result);
        Assert.Null(result!.MemoryLimit);
    }

    // ---------------------------------------------------------------- fixture

    private string DelegatedRoot(bool memoryKnobs)
    {
        var delegated = Path.Combine(_root, "system.slice", "agent-runner.service");
        var child = Path.Combine(delegated, WorkerCgroup.WorkerPrefix + "memory");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(delegated, "cgroup.subtree_control"), "cpu pids");
        File.WriteAllText(Path.Combine(delegated, "cgroup.controllers"), "cpu pids");
        foreach (var knob in new[] { "cpu.max", "cpu.weight", "pids.max" })
            File.WriteAllText(Path.Combine(child, knob), "max");
        if (memoryKnobs)
            foreach (var knob in new[] { "memory.max", "memory.high", "memory.swap.max" })
                File.WriteAllText(Path.Combine(child, knob), "max");
        return delegated;
    }

    private static string Read(string directory, string file) => File.ReadAllText(Path.Combine(directory, file)).Trim();

    private (RunLeaseInfoDto Lease, GitWorkspace Workspace) Context()
    {
        var options = new RunnerOptions
        {
            ServerUrl = "http://localhost",
            RunnerId = "runner-memory-test",
            RunnerName = "runner-memory-test",
            Hostname = "test-host",
            BackendName = "test",
            WorkDir = _root,
            BaseBranch = "develop",
            ClaudeCliBin = "claude",
        };
        var lease = new RunLeaseInfoDto("AGT-MEMORY", options.RunnerId, options.RunnerId, "test-host",
            Environment.ProcessId, "test", "lease-memory", 1, At, At.AddMinutes(2),
            AttemptId: "attempt-memory");
        return (lease, new GitWorkspace(options, lease.TaskKey, _ => { }));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
