using System.Diagnostics;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// Minimal <see cref="RunnerOptions"/> for the AGT-2866 envelope suites. Only the
/// required members plus the slot budget matter here; nothing in this file starts
/// a CLI.
/// </summary>
internal static class RunnerOptionsFixture
{
    internal static RunnerOptions WithSlots(
        int codingSlots,
        int reviewSlots,
        double burst = WorkerResourceEnvelope.DefaultCpuBurst,
        bool envelopeEnabled = true,
        string? workDir = null)
        => new()
        {
            ServerUrl = "http://127.0.0.1:5030",
            RunnerId = "agent-runner-envelope-test",
            RunnerName = "agent-runner-envelope-test",
            Hostname = "envelope-test-host",
            BackendName = "envelope-test",
            WorkDir = workDir ?? Path.Combine(Path.GetTempPath(), "agent-runner-envelope-test"),
            BaseBranch = "main",
            ClaudeCliBin = "claude",
            HostMaxParallelism = Math.Max(1, codingSlots),
            HostCodingSlots = codingSlots,
            HostReviewSlots = reviewSlots,
            WorkerCpuBurst = burst,
            WorkerEnvelopeEnabled = envelopeEnabled,
        };
}

/// <summary>
/// The cgroup side of the AGT-2866 envelope. Everything below the mount root is
/// ordinary file work, so the limits actually written are asserted against a
/// temporary directory that mimics a delegated cgroup v2 subtree. The one
/// behaviour that cannot be faked, a runaway child tree being refused by
/// <c>pids.max</c>, runs only where a writable subtree really exists.
/// </summary>
public sealed class WorkerCgroupTests : IDisposable
{
    private const string DetachedFixtureScript = "sleep 60 </dev/null >/dev/null 2>&1 & echo $!";
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "worker-cgroup-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void Worker_cgroup_is_created_with_the_computed_limits()
    {
        var delegated = FakeDelegatedRoot("AGT-2866");
        var workerDirectory = Path.Combine(_root, "worker");
        var envelope = WorkerResourceEnvelope.Compute(hostCores: 12, codingSlots: 2, reviewSlots: 2);

        var cgroup = WorkerCgroup.TryCreate(delegated, workerDirectory, "AGT-2866", envelope, Ignore);

        Assert.NotNull(cgroup);
        var directory = Path.Combine(delegated, "worker-AGT-2866");
        Assert.Equal(directory, cgroup!.CgroupDirectory);
        Assert.Equal("600000 100000", File.ReadAllText(Path.Combine(directory, "cpu.max")));
        Assert.Equal("100", File.ReadAllText(Path.Combine(directory, "cpu.weight")));
        Assert.Equal("1536", File.ReadAllText(Path.Combine(directory, "pids.max")));
        // The marker is what lets a replacement daemon report the same worker's
        // usage after a KillMode=process restart.
        Assert.Equal(
            directory,
            File.ReadAllText(Path.Combine(workerDirectory, WorkerCgroup.MarkerFileName)));
    }

    [Fact]
    public async Task Physical_worker_applies_all_limits_and_refuses_an_unattached_launch()
    {
        if (!OperatingSystem.IsLinux()) return;
        var delegated = Path.Combine(_root, "service");
        Directory.CreateDirectory(delegated);
        var directory = Path.Combine(_root, "attempt");
        var budget = WorkerResourceEnvelope.Compute(12, 1, 1) with { CpuQuotaPercent = 150, TasksMax = 360 };
        var grant = new AgentStudio.TaskServer.Contracts.PhysicalLaunchLimits(128L << 20, 360);

        var group = WorkerCgroup.TryCreate(delegated, directory, "physical", budget, Ignore, grant, required: true,
            createDirectory: path =>
            {
                Directory.CreateDirectory(path);
                foreach (var knob in new[] { "cpu.max", "memory.max", "memory.swap.max", "pids.max" })
                    File.WriteAllText(Path.Combine(path, knob), "max");
                File.WriteAllText(Path.Combine(path, "cpu.stat"), "nr_throttled 8\nthrottled_usec 950\n");
            });
        Assert.NotNull(group);
        File.WriteAllText(Path.Combine(delegated, "cpu.max"), "100000 100000");
        var observed = WorkerCgroup.ObservePhysicalFor(directory);
        Assert.Equal(new PhysicalCgroupObservation("100000 100000", 128L << 20, 360, 8, 950), observed);
        Assert.Equal("0", File.ReadAllText(Path.Combine(group.CgroupDirectory, "memory.swap.max")));
        Assert.Null(WorkerCgroup.TryCreate(delegated, directory, "physical", budget, Ignore, grant, required: true));

        var marker = Path.Combine(_root, "executed");
        var attachment = Path.Combine(_root, "attached");
        var launch = WorkerCgroup.LaunchDetached("/usr/bin/touch", [marker], group, attachment);
        var applied = await ProcessRunner.RunAsync(launch.FileName, launch.Arguments);
        Assert.True(applied.Success);
        Assert.True(File.Exists(attachment));
        Assert.True(File.Exists(marker));

        var physical = new AgentStudio.TaskServer.Contracts.PhysicalHostGrant("host", 1, 3, grant);
        var belowGrant = Path.Combine(_root, "below-grant");
        var lowered = await Assert.ThrowsAsync<PhysicalLaunchException>(() => group.RunPhysicalAsync(
            physical, "/usr/bin/touch", [belowGrant], _root, new Dictionary<string, string?>(), CancellationToken.None));
        Assert.Equal(physical, lowered.Grant);
        Assert.False(File.Exists(belowGrant));
        File.Delete(Path.Combine(delegated, "cpu.max"));
        foreach (var exitCode in new[] { 0, 125 })
        {
            var result = await group.RunPhysicalAsync(physical, "/bin/sh",
                ["-c", $"echo 'worker cgroup attach failed'; echo 'test envelope attach failed' >&2; exit {exitCode}"],
                _root, new Dictionary<string, string?>(), CancellationToken.None);
            Assert.Equal(exitCode, result.ExitCode);
            Assert.Contains("worker cgroup attach failed", result.StdOut);
            Assert.Contains("test envelope attach failed", result.StdErr);
        }

        File.Delete(group.ProcsPath);
        File.Delete(attachment);
        File.Delete(marker);
        Directory.CreateDirectory(group.ProcsPath);
        var refused = await ProcessRunner.RunAsync(launch.FileName, launch.Arguments);
        Assert.Equal(125, refused.ExitCode);
        Assert.False(File.Exists(attachment));
        Assert.False(File.Exists(marker));
        var failure = await Assert.ThrowsAsync<PhysicalLaunchException>(() => group.RunPhysicalAsync(
            physical, "/usr/bin/touch", [marker], _root, new Dictionary<string, string?>(), CancellationToken.None));
        Assert.Equal(physical, failure.Grant);
        Assert.False(File.Exists(marker));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Coding_preparation_distinguishes_launcher_refusal_from_repository_output(bool attachmentWritable)
    {
        if (!OperatingSystem.IsLinux()) return;
        var options = RunnerOptionsFixture.WithSlots(1, 1, workDir: _root);
        var workspace = new GitWorkspace(options, "preparation", Ignore);
        var config = Path.Combine(workspace.RepoPath, ".agent-studio");
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "project.yml"), """
            schemaVersion: 1
            stack: [shell]
            commands:
              prepare: .agent-studio/prepare
            """);
        File.WriteAllText(Path.Combine(config, "prepare"), """
            #!/bin/sh
            touch prepare-started
            echo 'worker cgroup attach failed'
            echo 'test envelope attach failed' >&2
            exit 125
            """);
        var groupRoot = FakeDelegatedRoot();
        var limits = new PhysicalLaunchLimits(128L << 20, 360);
        var grant = new PhysicalHostGrant("host", 7, 3, limits);
        var group = WorkerCgroup.TryCreate(groupRoot, Path.Combine(_root, "attempt"), "preparation",
            WorkerResourceEnvelope.Compute(12, 1, 1) with { CpuQuotaPercent = 150, TasksMax = 360 },
            Ignore, limits, required: true, createDirectory: path =>
            {
                Directory.CreateDirectory(path);
                foreach (var knob in new[] { "cpu.max", "memory.max", "pids.max" })
                    File.WriteAllText(Path.Combine(path, knob), "max");
            });
        Assert.NotNull(group);
        if (!attachmentWritable) Directory.CreateDirectory(group.ProcsPath);

        Task<ProjectPreparationResult?> PrepareAsync() => RemoteTaskRunner.RunProjectPreparationAsync(
            workspace, false, _root, null, Ignore, CancellationToken.None, (group, grant));

        if (attachmentWritable)
        {
            var result = Assert.IsType<ProjectPreparationResult>(await PrepareAsync());
            Assert.False(result.Succeeded);
            Assert.True(result.ExitCode == 125, result.FailureReason);
            Assert.Contains("worker cgroup attach failed", result.Output);
            Assert.Contains("test envelope attach failed", result.Output);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<PhysicalLaunchException>(PrepareAsync);
            Assert.Equal(grant, failure.Grant);
        }
        Assert.Equal(attachmentWritable, File.Exists(Path.Combine(workspace.RepoPath, "prepare-started")));
    }

    [Theory]
    [InlineData("cpu.max", "210000 150000")]
    [InlineData("memory.max", "67108864")]
    [InlineData("pids.max", "359")]
    public void Physical_worker_rechecks_ancestor_ceilings_before_publishing_each_launch(string knob, string value)
    {
        var role = Path.Combine(_root, "slice", "service");
        Directory.CreateDirectory(role);
        var envelope = WorkerResourceEnvelope.Compute(12, 1, 1) with { CpuQuotaPercent = 150, TasksMax = 360 };
        var limits = new AgentStudio.TaskServer.Contracts.PhysicalLaunchLimits(128L << 20, 360);

        WorkerCgroup? Prepare(string name) => WorkerCgroup.TryCreate(role, Path.Combine(_root, name), name,
            envelope, Ignore, limits, required: true, createDirectory: path =>
            {
                Directory.CreateDirectory(path);
                foreach (var file in new[] { "cpu.max", "memory.max", "pids.max" })
                    File.WriteAllText(Path.Combine(path, file), "max");
            });

        Assert.NotNull(Prepare("probe"));
        File.WriteAllText(Path.Combine(_root, "slice", knob), value);
        Assert.Null(Prepare("attempt"));
        Assert.False(File.Exists(Path.Combine(_root, "attempt", WorkerCgroup.MarkerFileName)));
    }

    [Theory]
    [InlineData("cpu.max", "210000 150000")]
    [InlineData("memory.max", "67108864")]
    [InlineData("pids.max", "359")]
    public void Detached_coding_rechecks_the_prepared_cgroups_ancestor_ceilings_before_start(string knob, string value)
    {
        var role = Path.Combine(_root, "slice", "service");
        Directory.CreateDirectory(role);
        var envelope = WorkerResourceEnvelope.Compute(12, 1, 1) with { CpuQuotaPercent = 150, TasksMax = 360 };
        var limits = new AgentStudio.TaskServer.Contracts.PhysicalLaunchLimits(128L << 20, 360);
        var grant = new AgentStudio.TaskServer.Contracts.PhysicalHostGrant("host", 4, 3, limits);
        var workerDirectory = Path.Combine(_root, "attempt");
        var prepared = WorkerCgroup.TryCreate(role, workerDirectory, "attempt",
            envelope, Ignore, limits, required: true, createDirectory: path =>
            {
                Directory.CreateDirectory(path);
                foreach (var file in new[] { "cpu.max", "memory.max", "pids.max" })
                    File.WriteAllText(Path.Combine(path, file), "max");
            });
        Assert.NotNull(prepared);
        prepared.VerifyEffective(grant);

        File.WriteAllText(Path.Combine(_root, "slice", knob), value);

        var options = RunnerOptionsFixture.WithSlots(1, 1, workDir: _root);
        // A missing working directory prevents an actual spawn if the ceiling check regresses.
        var failure = Assert.Throws<PhysicalLaunchException>(() => DurableAgentProcess.Start(
            options, workerDirectory, Path.Combine(_root, "missing-checkout"), "fixture", _root,
            physicalGrant: grant, preparedCgroup: prepared));
        Assert.Equal(grant, failure.Grant);
        Assert.False(File.Exists(prepared.ProcsPath));
    }

    [Fact]
    public void Caps_written_to_the_cgroup_follow_the_slot_counts()
    {
        var delegated = FakeDelegatedRoot("two-slots", "eight-slots");

        WorkerCgroup.TryCreate(
            delegated,
            Path.Combine(_root, "two"),
            "two-slots",
            WorkerResourceEnvelope.Compute(12, 1, 1),
            Ignore);
        WorkerCgroup.TryCreate(
            delegated,
            Path.Combine(_root, "eight"),
            "eight-slots",
            WorkerResourceEnvelope.Compute(12, 4, 4),
            Ignore);

        Assert.Equal(
            "1200000 100000",
            File.ReadAllText(Path.Combine(delegated, "worker-two-slots", "cpu.max")));
        Assert.Equal("3072", File.ReadAllText(Path.Combine(delegated, "worker-two-slots", "pids.max")));
        Assert.Equal(
            "300000 100000",
            File.ReadAllText(Path.Combine(delegated, "worker-eight-slots", "cpu.max")));
        Assert.Equal("1024", File.ReadAllText(Path.Combine(delegated, "worker-eight-slots", "pids.max")));
    }

    [Fact]
    public void A_subtree_without_delegated_controllers_leaves_the_launch_alone()
    {
        // A unit without Delegate=cpu pids has no cpu.max/pids.max below it.
        var delegated = Path.Combine(_root, "undelegated");
        Directory.CreateDirectory(delegated);
        var messages = new List<string>();

        var cgroup = WorkerCgroup.TryCreate(
            delegated,
            Path.Combine(_root, "worker"),
            "AGT-2866",
            WorkerResourceEnvelope.Compute(12, 2, 2),
            messages.Add);

        Assert.Null(cgroup);
        Assert.Contains(messages, message => message.Contains("not delegated", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(delegated, "worker-AGT-2866")));
    }

    [Fact]
    public void Launch_without_a_cgroup_is_the_unchanged_pre_envelope_command()
    {
        var launch = WorkerCgroup.Launch("/opt/agent-host/current/agent-host", ["--detached-worker", "spec.json"], null);

        Assert.Equal("/opt/agent-host/current/agent-host", launch.FileName);
        Assert.Equal(new[] { "--detached-worker", "spec.json" }, launch.Arguments);
    }

    [Fact]
    public void Launch_inside_a_cgroup_attaches_first_and_then_execs_the_worker()
    {
        var delegated = FakeDelegatedRoot("AGT-2866");
        var cgroup = WorkerCgroup.TryCreate(
            delegated,
            Path.Combine(_root, "worker"),
            "AGT-2866",
            WorkerResourceEnvelope.Compute(12, 2, 2),
            Ignore)!;

        var launch = WorkerCgroup.Launch(
            "/opt/agent-host/current/agent-host",
            ["--detached-worker", "/var/lib/agent-runner/state/w/spec.json"],
            cgroup);

        Assert.Equal("/bin/sh", launch.FileName);
        Assert.Equal(
            new[]
            {
                "-c",
                WorkerCgroup.AttachScript,
                "agent-host-worker",
                Path.Combine(delegated, "worker-AGT-2866", "cgroup.procs"),
                "/opt/agent-host/current/agent-host",
                "--detached-worker",
                "/var/lib/agent-runner/state/w/spec.json",
            },
            launch.Arguments);
    }

    /// <summary>
    /// The load-bearing property of the wrapper: the pid written into
    /// <c>cgroup.procs</c> is the pid the payload keeps, because the shell
    /// <c>exec</c>s instead of forking. Every reattachment proof in
    /// <c>DurableAgentProcess</c> and <c>DurableReviewProcess</c> (persisted pid,
    /// start time, <c>/proc/&lt;pid&gt;/cwd</c>) depends on it.
    ///
    /// <para>Linux-only, and not merely "needs a shell": the assertion is that
    /// <c>exec</c> replaces the process image, which is a POSIX kernel property.
    /// An MSYS <c>sh</c> from Git for Windows accepts the same script but Windows
    /// has no <c>execve</c>, so the payload always starts as a new process and the
    /// attached pid can never equal the worker pid there. Gating this on
    /// <see cref="PlatformGate.RequiresPosixShell"/> would therefore assert a
    /// property the platform cannot have.</para>
    /// </summary>
    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public void The_attached_pid_is_the_worker_pid_because_the_shell_execs()
    {
        PlatformGate.LinuxOnly("the wrapper relies on exec replacing the process image");
        Directory.CreateDirectory(_root);
        var procs = Path.Combine(_root, "cgroup.procs");
        var launch = WorkerCgroup.Wrap(procs, PosixShell.RequirePath(), ["-c", "echo $$"]);

        var start = new ProcessStartInfo
        {
            FileName = PosixShell.RequirePath(),
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _root,
        };
        foreach (var argument in launch.Arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var payloadPid = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();

        Assert.Equal(0, process.ExitCode);
        Assert.Equal(payloadPid, File.ReadAllText(procs).Trim());
        Assert.Equal(process.Id.ToString(), payloadPid);
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public void An_unwritable_cgroup_never_costs_the_run_its_worker()
    {
        PlatformGate.RequiresPosixShell();
        var delegated = FakeDelegatedRoot("optional");
        var workerDirectory = Path.Combine(_root, "attempt");
        var cgroup = WorkerCgroup.TryCreate(delegated, workerDirectory, "optional",
            WorkerResourceEnvelope.Compute(12, 2, 2), Ignore)!;
        Directory.CreateDirectory(cgroup.ProcsPath);
        File.WriteAllText(Path.Combine(cgroup.CgroupDirectory, "cpu.stat"), "usage_usec 0\n");
        File.WriteAllText(Path.Combine(cgroup.CgroupDirectory, "pids.peak"), "0\n");
        var launch = WorkerCgroup.LaunchWorker(
            PosixShell.RequirePath(),
            ["-c", "echo worker-still-ran"], cgroup, workerDirectory);

        var start = new ProcessStartInfo
        {
            FileName = launch.FileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _root,
        };
        foreach (var argument in launch.Arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var diagnostics = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.Equal(0, process.ExitCode);
        Assert.Contains("worker-still-ran", output);
        Assert.Contains("worker cgroup attach failed", diagnostics);
        var observation = WorkerCgroup.ObserveWorker(workerDirectory, process.Id);
        Assert.Equal(WorkerAttachment.Failed, observation.Attachment);
        Assert.Null(observation.Usage);
        Assert.Equal("applied=no memoryLimit=not-enforced attachment=failed accounting=unavailable", observation.Describe());
    }

    [Fact]
    public void Worker_accounting_and_pid_bound_attachment_are_independent()
    {
        var delegated = FakeDelegatedRoot("optional");
        var workerDirectory = Path.Combine(_root, "attempt");
        var cgroup = WorkerCgroup.TryCreate(delegated, workerDirectory, "optional",
            WorkerResourceEnvelope.Compute(12, 2, 2), Ignore)!;
        var stat = Path.Combine(cgroup.CgroupDirectory, "cpu.stat");
        var receipt = Path.Combine(workerDirectory, "worker-cgroup-attachment");
        File.WriteAllText(receipt, "1234 verified\n");
        File.WriteAllText(stat, "usage_usec invalid\n");

        var verified = WorkerCgroup.ObserveWorker(workerDirectory, 1234);
        Assert.Equal(WorkerAttachment.Verified, verified.Attachment);
        Assert.Null(verified.Usage);
        Assert.Equal("applied=yes memoryLimit=not-enforced attachment=verified accounting=unavailable", verified.Describe());

        File.WriteAllText(stat, "usage_usec 0\n");
        var differentPid = WorkerCgroup.ObserveWorker(workerDirectory, 4321);
        Assert.Equal(WorkerAttachment.Unverified, differentPid.Attachment);
        Assert.Equal(0d, differentPid.Usage!.CpuSeconds);
        Assert.Null(differentPid.Usage.Measurement);
        Assert.Contains("cpuSeconds=unknown", differentPid.Describe());
        Assert.StartsWith("applied=no memoryLimit=not-enforced attachment=unverified accounting=measured", differentPid.Describe());
    }

    [Fact]
    public void Review_usage_reads_the_joint_peak_before_release_and_survives_recovery()
    {
        var attempt = Path.Combine(_root, "review");
        var root = FakeDelegatedRoot();
        Directory.CreateDirectory(attempt);
        var parent = WorkerCgroup.PrepareReviewCommands(attempt, root, Ignore)!;
        var leaf = FakeWorkerLeaf(parent, WorkerCgroup.NameFor(attempt));
        var options = RunnerOptionsFixture.WithSlots(1, 1, workDir: _root);
        var group = WorkerCgroup.TryPrepare(options, attempt, Ignore, reviewParent: parent);
        Assert.NotNull(group);
        Assert.Equal(leaf, group.CgroupDirectory);
        var commands = Directory.CreateDirectory(Path.Combine(parent, "worker-test-step")).FullName;
        File.WriteAllText(Path.Combine(group.CgroupDirectory, "cpu.stat"), "usage_usec 1250000");
        File.WriteAllText(Path.Combine(group.CgroupDirectory, "memory.peak"), "2000000");
        File.WriteAllText(Path.Combine(commands, "cpu.stat"), "usage_usec 7500000");
        File.WriteAllText(Path.Combine(commands, "memory.peak"), "4000000");
        File.WriteAllText(Path.Combine(parent, "cpu.stat"), "usage_usec 8750000");
        File.WriteAllText(Path.Combine(parent, "memory.peak"), "5500000");
        Directory.Delete(commands, recursive: true);
        var observed = WorkerCgroup.ObserveWorker(attempt, null);
        Assert.Equal("cgroup", observed.Usage!.Method);
        Assert.Equal(8.75, observed.Usage.CpuSeconds);
        Assert.Equal(5500000, observed.Usage.MemoryPeakBytes);
        Assert.Contains("method=cgroup", observed.Describe());
        File.Delete(Path.Combine(parent, "memory.peak"));
        Assert.Null(WorkerCgroup.ReadUsageFor(attempt)!.Measurement!.MemoryPeakBytes);
        WorkerProcessAccounting.Save(attempt, 54321, observed);
        Assert.True(WorkerCgroup.TryReleaseReviewFor(attempt, null, Ignore, out _, root,
            path => Directory.Delete(path, recursive: true)));
        Assert.False(Directory.Exists(parent));
        Assert.Equal(observed, WorkerCgroup.ObserveWorker(attempt, 54321));
        Assert.Null(WorkerCgroup.ObserveWorker(attempt, 54322).Usage);
        File.WriteAllText(Path.Combine(attempt, "worker-usage-54321.json"), "{");
        Assert.Null(WorkerCgroup.ObserveWorker(attempt, 54321).Usage);
    }

    [Fact]
    public void Legacy_review_siblings_keep_cpu_but_have_no_joint_memory_peak()
    {
        var attempt = Path.Combine(_root, "legacy");
        var root = FakeDelegatedRoot(WorkerCgroup.NameFor(attempt));
        var group = WorkerCgroup.TryCreate(root, attempt, WorkerCgroup.NameFor(attempt),
            WorkerResourceEnvelope.Compute(12, 2, 2), Ignore)!;
        var commands = WorkerCgroup.PrepareReviewCommands(attempt, root, Ignore)!;
        File.WriteAllText(Path.Combine(group.CgroupDirectory, "cpu.stat"), "usage_usec 1250000");
        File.WriteAllText(Path.Combine(group.CgroupDirectory, "memory.peak"), "2000000");
        File.WriteAllText(Path.Combine(commands, "cpu.stat"), "usage_usec 7500000");
        File.WriteAllText(Path.Combine(commands, "memory.peak"), "4000000");
        var usage = WorkerCgroup.ReadUsageFor(attempt)!;
        Assert.Equal(8.75, usage.CpuSeconds);
        Assert.Null(usage.Measurement!.MemoryPeakBytes);
    }

    [Fact]
    public void Review_recovery_requires_removal_of_the_dead_generations_leaves_only()
    {
        var delegated = FakeDelegatedRoot();
        var dead = Path.Combine(_root, "dead");
        var live = Path.Combine(_root, "live");
        Directory.CreateDirectory(dead);
        Directory.CreateDirectory(live);
        var deadParent = WorkerCgroup.PrepareReviewCommands(dead, delegated, Ignore)!;
        var liveParent = WorkerCgroup.PrepareReviewCommands(live, delegated, Ignore)!;
        var firstLeaf = AddCommand(deadParent, "first");
        var busyLeaf = AddCommand(deadParent, "busy");
        var liveLeaf = AddCommand(liveParent, "running");
        var canRemoveBusyLeaf = false;

        Assert.False(WorkerCgroup.TryReleaseReviewFor(dead, null, Ignore, out _, delegated, Remove));
        Assert.Throws<IOException>(() => WorkerCgroup.PrepareReviewCommands(dead, delegated, Ignore));
        Assert.True(Directory.Exists(busyLeaf));
        Assert.Equal("0", File.ReadAllText(Path.Combine(liveLeaf, "cgroup.kill")));

        // The orphan exits asynchronously after the first kill request.
        Assert.Equal("1", File.ReadAllText(Path.Combine(busyLeaf, "cgroup.kill")));
        canRemoveBusyLeaf = true;
        Assert.True(WorkerCgroup.TryReleaseReviewFor(dead, null, Ignore, out _, delegated, Remove));
        Assert.True(WorkerCgroup.TryReleaseReviewFor(dead, null, Ignore, out _, delegated, Remove));
        Assert.False(Directory.Exists(firstLeaf));
        Assert.False(Directory.Exists(deadParent));
        Assert.Equal("0", File.ReadAllText(Path.Combine(liveLeaf, "cgroup.kill")));
        Assert.NotEqual(deadParent, WorkerCgroup.PrepareReviewCommands(dead, delegated, Ignore));

        static string AddCommand(string parent, string name)
        {
            var path = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
            File.WriteAllText(Path.Combine(path, "cgroup.kill"), "0");
            return path;
        }

        void Remove(string path)
        {
            if (path == busyLeaf && !canRemoveBusyLeaf)
                throw new IOException("The cgroup still holds a process.");
            var kill = Path.Combine(path, "cgroup.kill");
            if (File.Exists(kill))
            {
                Assert.Equal("1", File.ReadAllText(kill));
                File.Delete(kill);
            }
            Directory.Delete(path);
        }
    }

    [Fact]
    public void Finished_worker_reports_cpu_seconds_and_peak_tasks()
    {
        var delegated = FakeDelegatedRoot("AGT-2866");
        var workerDirectory = Path.Combine(_root, "worker");
        var cgroup = WorkerCgroup.TryCreate(
            delegated,
            workerDirectory,
            "AGT-2866",
            WorkerResourceEnvelope.Compute(12, 2, 2),
            Ignore)!;
        File.WriteAllText(
            Path.Combine(cgroup.CgroupDirectory, "cpu.stat"),
            "usage_usec 2000500000\nuser_usec 1800000000\nsystem_usec 200500000\n");
        File.WriteAllText(Path.Combine(cgroup.CgroupDirectory, "pids.peak"), "271\n");

        var usage = WorkerCgroup.ReadUsageFor(workerDirectory);

        Assert.NotNull(usage);
        Assert.Equal(2000.5, usage!.CpuSeconds, 3);
        Assert.Equal(271, usage.PeakTasks);
        // The card's test: 2,000 CPU seconds of real work must read differently
        // from a run that spun.
        Assert.Equal(
            "cpuSeconds=2000.5 peakTasks=271 memoryMax=unknown memoryPeak=unknown oomKills=unknown",
            usage.Describe());
    }

    [Fact]
    public void Usage_is_absent_rather_than_wrong_when_no_envelope_was_applied()
    {
        var workerDirectory = Path.Combine(_root, "worker");
        Directory.CreateDirectory(workerDirectory);

        Assert.Null(WorkerCgroup.ReadUsageFor(workerDirectory));
        WorkerCgroup.ReleaseFor(workerDirectory);
    }

    [Fact]
    public void Release_and_sweep_remove_only_finished_worker_cgroups()
    {
        var delegated = FakeDelegatedRoot("finished");
        var workerDirectory = Path.Combine(_root, "worker");
        var cgroup = WorkerCgroup.TryCreate(
            delegated,
            workerDirectory,
            "finished",
            WorkerResourceEnvelope.Compute(12, 2, 2),
            Ignore)!;
        var abandoned = Path.Combine(delegated, "worker-previous-generation");
        Directory.CreateDirectory(abandoned);
        // The kernel removes a cgroup on plain rmdir together with its own
        // interface files, and refuses only while processes remain in it. A
        // temporary directory cannot model that, so the seeded interface files
        // are cleared first and the assertion stays about the right target.
        foreach (var file in Directory.EnumerateFiles(cgroup.CgroupDirectory)) File.Delete(file);

        WorkerCgroup.ReleaseFor(workerDirectory);
        WorkerCgroup.SweepAbandoned(delegated, [], Ignore);

        Assert.False(Directory.Exists(cgroup.CgroupDirectory));
        Assert.False(Directory.Exists(abandoned));
    }

    /// <summary>
    /// A worker that finished while the daemon was down still has its counters
    /// read once the replacement daemon reports it, so the startup sweep must
    /// not take the cgroup of a slot that is about to be adopted.
    /// </summary>
    [Fact]
    public void Sweep_keeps_the_cgroup_of_a_slot_this_daemon_is_about_to_adopt()
    {
        var delegated = FakeDelegatedRoot(WorkerCgroup.NameFor(Path.Combine(_root, "adopted")));
        var adoptedWorkerDirectory = Path.Combine(_root, "adopted");
        var cgroup = WorkerCgroup.TryCreate(
            delegated,
            adoptedWorkerDirectory,
            WorkerCgroup.NameFor(adoptedWorkerDirectory),
            WorkerResourceEnvelope.Compute(12, 2, 2),
            Ignore)!;
        var abandoned = Path.Combine(delegated, "worker-previous-generation");
        Directory.CreateDirectory(abandoned);

        WorkerCgroup.SweepAbandoned(delegated, [adoptedWorkerDirectory], Ignore);

        Assert.True(Directory.Exists(cgroup.CgroupDirectory));
        Assert.False(Directory.Exists(abandoned));
    }

    [Fact]
    public void Worker_names_stay_unique_across_a_same_session_resume()
    {
        var attempt = Path.Combine(_root, "state", "attempt-1");
        var resume = Path.Combine(attempt, "resume-1");

        Assert.StartsWith("attempt-1-", WorkerCgroup.NameFor(attempt), StringComparison.Ordinal);
        Assert.StartsWith("resume-1-", WorkerCgroup.NameFor(resume), StringComparison.Ordinal);
        Assert.NotEqual(WorkerCgroup.NameFor(attempt), WorkerCgroup.NameFor(resume));
        Assert.Equal(WorkerCgroup.NameFor(attempt), WorkerCgroup.NameFor(attempt));
    }

    [Fact]
    public void The_daemon_delegates_from_the_unit_cgroup_systemd_parked_it_below()
    {
        var unit = Path.Combine(_root, "system.slice", "agent-runner.service");
        Directory.CreateDirectory(Path.Combine(unit, WorkerCgroup.DaemonLeafName));
        File.WriteAllText(Path.Combine(unit, "cgroup.subtree_control"), string.Empty);
        File.WriteAllText(
            Path.Combine(unit, WorkerCgroup.DaemonLeafName, "cpu.weight"),
            "100");

        var root = WorkerCgroup.TryPrepareDelegationRoot(
            _root,
            "/system.slice/agent-runner.service/daemon",
            Ignore);

        Assert.Equal(unit, root);
        Assert.Equal(
            WorkerCgroup.RequiredControllers,
            File.ReadAllText(Path.Combine(unit, "cgroup.subtree_control")));
        // Lease renewal outranks the run it is keeping alive.
        Assert.Equal(
            WorkerResourceEnvelope.SupervisorCpuWeight.ToString(),
            File.ReadAllText(Path.Combine(unit, WorkerCgroup.DaemonLeafName, "cpu.weight")));
    }

    [Fact]
    public void Controllers_already_delegated_by_systemd_are_not_rewritten()
    {
        var unit = Path.Combine(_root, "system.slice", "agent-runner-review.service");
        Directory.CreateDirectory(Path.Combine(unit, WorkerCgroup.DaemonLeafName));
        File.WriteAllText(Path.Combine(unit, "cgroup.subtree_control"), "cpu pids");

        var root = WorkerCgroup.TryPrepareDelegationRoot(
            _root,
            "/system.slice/agent-runner-review.service/daemon",
            Ignore);

        Assert.Equal(unit, root);
        Assert.Equal("cpu pids", File.ReadAllText(Path.Combine(unit, "cgroup.subtree_control")));
    }

    /// <summary>
    /// The daemon must never move itself out of the unit cgroup. Once that
    /// cgroup distributes controllers the kernel refuses to put a process back
    /// into it, and <c>KillMode=process</c> keeps it alive across a restart, so
    /// a self-relocating daemon would leave its own replacement unstartable for
    /// as long as one worker survived. The unit has to say
    /// <c>DelegateSubgroup=daemon</c> instead, and the message says so.
    /// </summary>
    [Fact]
    public void A_daemon_still_in_the_unit_cgroup_refuses_to_move_itself()
    {
        var unit = Path.Combine(_root, "system.slice", "agent-runner.service");
        Directory.CreateDirectory(unit);
        File.WriteAllText(Path.Combine(unit, "cgroup.subtree_control"), string.Empty);
        var messages = new List<string>();

        var root = WorkerCgroup.TryPrepareDelegationRoot(
            _root,
            "/system.slice/agent-runner.service",
            messages.Add);

        Assert.Null(root);
        Assert.Contains(
            messages,
            message => message.Contains("DelegateSubgroup=daemon", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(unit, WorkerCgroup.DaemonLeafName)));
        Assert.Equal(string.Empty, File.ReadAllText(Path.Combine(unit, "cgroup.subtree_control")));
    }

    [Fact]
    public void A_host_without_a_delegated_subtree_says_what_the_operator_must_add()
    {
        var messages = new List<string>();

        var root = WorkerCgroup.TryPrepareDelegationRoot(
            Path.Combine(_root, "not-a-cgroup-mount"),
            "/system.slice/agent-runner.service/daemon",
            messages.Add);

        Assert.Null(root);
        Assert.Contains(messages, message => message.Contains("Delegate=cpu pids", StringComparison.Ordinal));
    }

    [Fact]
    public void A_process_outside_a_service_cgroup_never_reshapes_the_subtree_it_landed_in()
    {
        // A login shell or a CI container sits in a cgroup it does not own.
        var scope = Path.Combine(_root, "user.slice", "session-3.scope");
        Directory.CreateDirectory(Path.Combine(scope, WorkerCgroup.DaemonLeafName));
        File.WriteAllText(Path.Combine(scope, "cgroup.subtree_control"), string.Empty);
        var messages = new List<string>();

        var root = WorkerCgroup.TryPrepareDelegationRoot(
            _root,
            "/user.slice/session-3.scope/daemon",
            messages.Add);

        Assert.Null(root);
        Assert.Contains(
            messages,
            message => message.Contains("not a systemd service cgroup", StringComparison.Ordinal));
        Assert.Equal(string.Empty, File.ReadAllText(Path.Combine(scope, "cgroup.subtree_control")));
    }

    /// <summary>
    /// The runaway case the card asks for, proven against the kernel rather than
    /// a fake: a worker that forks more tasks than its envelope allows is refused
    /// by <c>pids.max</c> instead of filling the host's process table. Runs only
    /// where the run explicitly owns a delegated transient test scope. A shared
    /// agent-host service subtree is never owned by this test.
    /// </summary>
    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public void A_runaway_child_tree_is_contained_by_pids_max()
    {
        PlatformGate.LinuxOnly("pids.max containment is a cgroup v2 controller");
        var delegated = WritableDelegatedSubtree();
        Skip.If(
            delegated is null,
            "No owned test cgroup: run in a dedicated delegated run-*.scope and set AGENT_STUDIO_TEST_CGROUP_ROOT.");

        var workerDirectory = Path.Combine(_root, "worker");
        var envelope = WorkerResourceEnvelope.Compute(12, 2, 2) with { TasksMax = 8 };
        var cgroup = WorkerCgroup.TryCreate(
            delegated!,
            workerDirectory,
            "runaway-" + Guid.NewGuid().ToString("N")[..8],
            envelope,
            Ignore);
        Skip.If(cgroup is null, "The cpu and pids controllers are not delegated to this subtree.");

        try
        {
            // Forty detached busy loops is the shape of the 17.09.2026 incident,
            // scaled down. pids.max must refuse most of them and the shell must
            // report the refusal.
            var launch = WorkerCgroup.Wrap(
                cgroup!.ProcsPath,
                "/bin/sh",
                ["-c", "i=0; while [ $i -lt 40 ]; do sh -c 'sleep 5' & i=$((i+1)); done; wait"]);
            var start = new ProcessStartInfo
            {
                FileName = launch.FileName,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = _root,
            };
            foreach (var argument in launch.Arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var diagnostics = process.StandardError.ReadToEnd();
            process.WaitForExit(30_000);

            var peak = WorkerCgroup.ReadUsageFor(workerDirectory)!.PeakTasks;
            // The envelope, not the host, is what stopped the fan-out.
            Assert.InRange(peak, 1, envelope.TasksMax);
            Assert.NotEqual(string.Empty, diagnostics.Trim());
        }
        finally
        {
            WorkerCgroup.ReleaseFor(workerDirectory);
        }
    }

    /// <summary>
    /// The kernel-free half of the teardown: on a kernel without
    /// <c>cgroup.kill</c> (before 5.14) the release still has to reach every
    /// process the cgroup listed, one signal at a time, and still has to report
    /// how many there were. The count is what surfaces a leaking fixture on the
    /// <c>worker-envelope</c> line.
    /// </summary>
    [SkippableFact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public void Teardown_without_cgroup_kill_signals_every_listed_leftover()
    {
        PlatformGate.LinuxOnly("the fallback signals cgroup resident processes");
        var delegated = FakeDelegatedRoot("legacy-kernel");
        var workerDirectory = Path.Combine(_root, "worker");
        var cgroup = WorkerCgroup.TryCreate(
            delegated,
            workerDirectory,
            "legacy-kernel",
            WorkerResourceEnvelope.Compute(12, 2, 2),
            Ignore)!;
        using var leftover = Process.Start(new ProcessStartInfo(PosixShell.RequirePath())
        {
            ArgumentList = { "-c", "exec sleep 60" },
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        File.WriteAllText(cgroup.ProcsPath, $"{leftover.Id}\n");

        try
        {
            // Exercise the old-kernel fallback directly. ReleaseFor validates a
            // persisted marker against the real daemon root, not this fake root.
            var killed = WorkerCgroup.KillResidents(cgroup.CgroupDirectory);
            Assert.Equal(1, killed);
            Assert.True(leftover.WaitForExit(10_000));
        }
        finally
        {
            if (!leftover.HasExited) leftover.Kill(entireProcessTree: true);
            leftover.WaitForExit(10_000);
        }
    }

    /// <summary>
    /// AGT-2868: a worker's process tree is its cgroup, so whatever is still in
    /// <c>worker-&lt;attempt&gt;/</c> after the worker exited is a leftover by
    /// definition. On 18.09.2026 six <c>qs-dev-stack</c> fixture servers, up to
    /// 20 days old, were found in the coding unit cgroup because nothing killed
    /// them when their run ended. Proven against the kernel rather than a fake,
    /// because the load-bearing part is that <c>cgroup.kill</c> reaches a process
    /// the worker already let go of.
    /// </summary>
    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Teardown_kills_a_fixture_that_outlived_the_worker_that_started_it()
    {
        PlatformGate.LinuxOnly("cgroup membership is what the teardown acts on");
        var delegated = WritableDelegatedSubtree();
        Skip.If(
            delegated is null,
            "No owned test cgroup: run in a dedicated delegated run-*.scope and set AGENT_STUDIO_TEST_CGROUP_ROOT.");

        var workerDirectory = Path.Combine(_root, "worker");
        var cgroup = WorkerCgroup.TryCreate(
            delegated!,
            workerDirectory,
            "teardown-" + Guid.NewGuid().ToString("N")[..8],
            WorkerResourceEnvelope.Compute(12, 2, 2),
            Ignore);
        Skip.If(cgroup is null, "The cpu and pids controllers are not delegated to this subtree.");

        try
        {
            // The shape of a test fixture: the worker starts a detached server
            // and then exits. Nothing reparents the server out of the cgroup.
            var launch = WorkerCgroup.Wrap(
                cgroup!.ProcsPath,
                "/bin/sh",
                ["-c", DetachedFixtureScript]);
            var start = new ProcessStartInfo
            {
                FileName = launch.FileName,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = _root,
            };
            foreach (var argument in launch.Arguments) start.ArgumentList.Add(argument);
            using var worker = Process.Start(start)!;
            // A fixture must not keep the worker's stdout pipe open. Bound the
            // protocol read as well, so a regression cannot wait for the sleep.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var fixturePid = int.Parse((await worker.StandardOutput.ReadToEndAsync(deadline.Token)).Trim());
            Assert.True(worker.WaitForExit(5_000));

            var residents = File.ReadAllLines(cgroup.ProcsPath)
                .Where(line => line.Trim().Length > 0)
                .Select(int.Parse)
                .ToArray();
            Assert.Contains(fixturePid, residents);

            var killed = WorkerCgroup.ReleaseFor(workerDirectory);

            Assert.Equal(residents.Length, killed);
            Assert.False(Directory.Exists(cgroup.CgroupDirectory));
            // A killed orphan can remain as an init-owned zombie. It must no
            // longer be running or counted in the cgroup, rather than reaped by
            // an unrelated init within this test's scheduling window.
            Assert.True(SpinWait.SpinUntil(() => IsGoneOrZombie(fixturePid), TimeSpan.FromSeconds(5)));
        }
        finally
        {
            WorkerCgroup.ReleaseFor(workerDirectory);
        }
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Review_recovery_kills_a_reparented_command_helper_outside_the_attempt()
    {
        PlatformGate.LinuxOnly("Review command recovery requires Linux cgroup v2");
        var delegated = WritableDelegatedSubtree();
        Skip.If(delegated is null, "Requires a dedicated delegated run-*.scope and AGENT_STUDIO_TEST_CGROUP_ROOT.");

        var attempt = Directory.CreateDirectory(Path.Combine(_root, "review")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        var parent = WorkerCgroup.PrepareReviewCommands(attempt, delegated, Ignore);
        try
        {
            Assert.NotNull(parent);
            await WorkerCgroup.RunReviewCommandsAsync(parent, async () =>
            {
                using var envelope = WorkerCgroup.PrepareTestCommand(TestEnvelope.EmptyEnvironment, Ignore);
                Assert.Equal("worker", envelope.CgroupKind);
                var launch = envelope.Launch("/bin/sh",
                    ["-c", "cd \"$1\" || exit 1; echo $$; " + DetachedFixtureScript, "helper", outside]);
                var start = new ProcessStartInfo
                {
                    FileName = "/bin/sh",
                    ArgumentList = { "-c", "\"$@\" || exit; exec sleep 60", "owner", launch.FileName },
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    WorkingDirectory = attempt,
                };
                foreach (var argument in launch.Arguments) start.ArgumentList.Add(argument);
                using var owner = Process.Start(start)!;
                try
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var commandPid = int.Parse((await owner.StandardOutput.ReadLineAsync(deadline.Token))!);
                    var helperPid = int.Parse((await owner.StandardOutput.ReadLineAsync(deadline.Token))!);
                    Assert.True(SpinWait.SpinUntil(() => IsGoneOrZombie(commandPid), TimeSpan.FromSeconds(5)));
                    owner.Kill();
                    await owner.WaitForExitAsync(deadline.Token);
                    Assert.False(IsGoneOrZombie(helperPid));
                    Assert.Equal(outside, Directory.ResolveLinkTarget($"/proc/{helperPid}/cwd", true)?.FullName);
                    Assert.True(WorkerCgroup.TryReleaseReviewFor(attempt, null, Ignore, out var killed, delegated));
                    Assert.True(killed >= 1);
                    Assert.False(Directory.Exists(parent));
                    Assert.True(SpinWait.SpinUntil(() => IsGoneOrZombie(helperPid), TimeSpan.FromSeconds(5)));
                }
                finally
                {
                    if (!owner.HasExited) owner.Kill();
                    owner.WaitForExit(5_000);
                }
                return true;
            });
        }
        finally
        {
            WorkerCgroup.TryReleaseReviewFor(attempt, null, Ignore, out _, delegated);
        }
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Detached_fixture_closes_the_worker_pipe_while_it_is_still_alive()
    {
        PlatformGate.LinuxOnly("the fixture reports a POSIX process id");
        using var worker = Process.Start(new ProcessStartInfo(PosixShell.RequirePath())
        {
            ArgumentList = { "-c", DetachedFixtureScript },
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var fixturePid = int.Parse((await worker.StandardOutput.ReadLineAsync(deadline.Token))!);
        try
        {
            Assert.Equal(string.Empty, await worker.StandardOutput.ReadToEndAsync(deadline.Token));
            Assert.True(worker.WaitForExit(5_000));
            using var fixture = Process.GetProcessById(fixturePid);
            Assert.False(fixture.HasExited);
        }
        finally
        {
            ProcessSignalGuard.TryKillSingle(fixturePid, "test-owned-detached-fixture");
        }
    }

    [Theory]
    [InlineData("/cg/agent-runner.service", "/cg/agent-runner.service", false)]
    [InlineData("/cg/worker-test", "/cg/worker-test", false)]
    [InlineData("/cg/session-1.scope", "/cg/session-1.scope", false)]
    [InlineData("/cg/run-test.scope", null, false)]
    [InlineData("/cg/run-test.scope", "/cg/run-other.scope", false)]
    [InlineData("/cg/run-test.scope", "/cg/run-test.scope", true)]
    public void Only_an_explicitly_owned_transient_test_scope_can_be_reshaped(string root, string? owned, bool expected)
        => Assert.Equal(expected, OwnsTestScope(root, owned));

    private static bool IsGoneOrZombie(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[(stat.LastIndexOf(')') + 1)..].TrimStart().StartsWith("Z", StringComparison.Ordinal);
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    private static bool OwnsTestScope(string root, string? ownedRoot)
    {
        var name = Path.GetFileName(root);
        return name.StartsWith("run-", StringComparison.Ordinal)
            && name.EndsWith(".scope", StringComparison.Ordinal)
            && string.Equals(root, ownedRoot, StringComparison.Ordinal);
    }

    /// <summary>
    /// A directory shaped like a delegated cgroup v2 subtree. The kernel grows
    /// <c>cpu.max</c> and <c>pids.max</c> inside a child the moment it is
    /// created below a cgroup that distributes those controllers, and
    /// <see cref="WorkerCgroup.TryCreate"/> treats their absence as proof that
    /// the unit lacks <c>Delegate=cpu pids</c>. The fake therefore seeds the
    /// children it is asked for, and the undelegated case simply omits them.
    /// </summary>
    private string FakeDelegatedRoot(params string[] workerNames)
    {
        var delegated = Path.Combine(_root, "system.slice", "agent-runner.service");
        Directory.CreateDirectory(delegated);
        File.WriteAllText(Path.Combine(delegated, "cgroup.subtree_control"), "cpu pids");
        foreach (var name in workerNames) FakeWorkerLeaf(delegated, name);
        return delegated;
    }

    private static string FakeWorkerLeaf(string parent, string name)
    {
        var child = Path.Combine(parent, WorkerCgroup.WorkerPrefix + name);
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(child, "cpu.max"), "max 100000");
        File.WriteAllText(Path.Combine(child, "cpu.weight"), "100");
        File.WriteAllText(Path.Combine(child, "pids.max"), "max");
        return child;
    }

    /// <summary>
    /// The explicitly owned transient test scope. A daemon's service subtree is
    /// shared with live workers and must never be reshaped by a test. A dedicated
    /// run-*.scope with AGENT_STUDIO_TEST_CGROUP_ROOT set to its absolute cgroup
    /// path opts into moving that test run into a leaf and enabling controllers.
    /// </summary>
    internal static string? WritableDelegatedSubtree()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            var unified = File.ReadAllLines("/proc/self/cgroup")
                .FirstOrDefault(line => line.StartsWith("0::", StringComparison.Ordinal));
            if (unified is null) return null;
            var own = Path.GetFullPath(Path.Combine(
                WorkerCgroup.DefaultMountRoot,
                unified[3..].Trim().TrimStart('/')));
            var root = string.Equals(
                Path.GetFileName(own),
                WorkerCgroup.DaemonLeafName,
                StringComparison.Ordinal)
                ? Path.GetDirectoryName(own)!
                : own;

            if (!OwnsTestScope(root, Environment.GetEnvironmentVariable("AGENT_STUDIO_TEST_CGROUP_ROOT")))
                return null;

            var leaf = Path.Combine(root, WorkerCgroup.DaemonLeafName);
            Directory.CreateDirectory(leaf);
            // cgroup v2 refuses to distribute controllers out of a cgroup that
            // still holds processes, so the whole test run steps into the leaf
            // first. The daemon never does this to itself (see
            // A_daemon_still_in_the_unit_cgroup_refuses_to_move_itself); a
            // transient test scope is not restarted, so here it is safe and it
            // is the only way to get a delegated subtree without systemd's
            // DelegateSubgroup=.
            foreach (var resident in File.ReadAllLines(Path.Combine(root, "cgroup.procs"))
                         .Where(line => line.Trim().Length > 0))
                File.WriteAllText(Path.Combine(leaf, "cgroup.procs"), resident.Trim());
            var subtree = Path.Combine(root, "cgroup.subtree_control");
            if (!File.ReadAllText(subtree).Contains("pids", StringComparison.Ordinal))
                File.WriteAllText(subtree, WorkerCgroup.RequiredControllers);
            return root;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static void Ignore(string message) { }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
