using System.Diagnostics;
using System.Globalization;
using AgentRunner;
using AgentStudio.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace AgentRunner.Tests;

public sealed class WorkerProcessAccountingTests(ITestOutputHelper output)
{
    [Fact]
    public void Reparented_child_stays_in_the_totals_until_exit_and_a_reused_pid_stays_out()
    {
        var tree = new ProcessTreeUsage(100);
        var processes = new Dictionary<int, ProcessTreeCpu.Stat>
        {
            [100] = new(90, 50, 1, 25),
            [101] = new(100, 25, 2, 50),
            [102] = new(101, 80, 3, 10),
        };
        var first = tree.Sample(processes, _ => null)!;
        Assert.Equal(1.55, first.CpuSeconds);
        Assert.Equal(85L * Environment.SystemPageSize, first.MemoryPeakBytes);

        processes.Remove(101);
        processes[100] = new(90, 75, 1, 25);
        processes[102] = new(1, 150, 3, 100);
        processes[103] = new(102, 25, 4, 25);
        var detached = tree.Sample(processes, _ => null)!;
        Assert.Equal(2.5, detached.CpuSeconds);
        Assert.Equal(150L * Environment.SystemPageSize, detached.MemoryPeakBytes);

        processes.Remove(103);
        processes[102] = new(1, 200, 3, 1);
        Assert.Equal(2.75, tree.Sample(processes, _ => null)!.CpuSeconds);
        processes[102] = new(1, 2000, 9, 500);
        processes[100] = new(90, 90, 1, 25);
        var final = tree.Sample(processes, _ => null)!;
        Assert.Equal(2.9, final.CpuSeconds);
        Assert.Equal(detached.MemoryPeakBytes, final.MemoryPeakBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Detached_subtree_keeps_its_cpu_when_the_parent_exits(bool childSurvives)
    {
        var tree = new ProcessTreeUsage(100);
        var processes = new Dictionary<int, ProcessTreeCpu.Stat>
        {
            [100] = new(90, 50, 1, 1),
            [101] = new(100, 25, 2, 1),
        };
        tree.Sample(processes, _ => null);
        processes[101] = new(1, 100, 2, 1);
        processes[102] = new(101, 200, 3, 1);
        processes[103] = new(102, 50, 4, 1);
        Assert.Equal(4, tree.Sample(processes, _ => null)!.CpuSeconds);

        processes.Remove(101);
        if (childSurvives)
            processes[102] = new(1, 250, 3, 1);
        else
            processes.Remove(102);
        processes.Remove(103);
        processes[100] = new(90, 75, 1, 1);
        Assert.Equal(4.25, tree.Sample(processes, _ => null)!.CpuSeconds);

        processes.Remove(102);
        processes[100] = new(90, 125, 1, 1);
        Assert.Equal(4.75, tree.Sample(processes, _ => null)!.CpuSeconds);
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Reaped_children_count_even_when_all_finish_inside_one_interval()
    {
        PlatformGate.LinuxOnly("uses Linux wait accounting");
        using var worker = Start("""
            import os, resource, sys, time
            print('ready', flush=True)
            sys.stdin.readline()
            for i in range(24):
                if os.fork() == 0:
                    end = time.process_time() + 0.035
                    while time.process_time() < end: pass
                    os._exit(0)
                os.wait()
            usage = resource.getrusage(resource.RUSAGE_CHILDREN)
            print(usage.ru_utime + usage.ru_stime, flush=True)
            sys.stdin.readline()
            """);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        Assert.Equal("ready", await worker.StandardOutput.ReadLineAsync(token));
        var tree = new ProcessTreeUsage(worker.Id);
        var initial = tree.Sample()!;
        worker.StandardInput.WriteLine();
        var expected = double.Parse((await worker.StandardOutput.ReadLineAsync(token))!, CultureInfo.InvariantCulture);
        var measurement = tree.Sample()!;
        var actual = measurement.CpuSeconds - initial.CpuSeconds;
        output.WriteLine($"Reaped children: {expected:F4}s by wait, {actual:F4}s by process tree.");
        Assert.True(expected >= 0.8);
        Assert.InRange(actual, 0.9 * expected, 1.2 * expected);
        worker.StandardInput.Close();
        await worker.WaitForExitAsync(token);
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Peak_keeps_a_child_that_exited_before_the_worker()
    {
        PlatformGate.LinuxOnly("measures PSS or resident pages from proc");
        using var worker = Start("""
            import subprocess, sys
            subprocess.run([sys.executable, '-c',
                "data = bytearray(48 * 1024**2); print('ready', flush=True); import sys; sys.stdin.readline()"], check=True)
            print('reaped', flush=True)
            sys.stdin.readline()
            """);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        Assert.Equal("ready", await worker.StandardOutput.ReadLineAsync(token));
        var tree = new ProcessTreeUsage(worker.Id);
        var active = tree.Sample()!;
        Assert.True(active.MemoryPeakBytes >= 48 * 1024 * 1024);
        Assert.True(active.MemoryPeakBytes < 96 * 1024 * 1024);
        worker.StandardInput.WriteLine();
        Assert.Equal("reaped", await worker.StandardOutput.ReadLineAsync(token));
        var usage = tree.Sample()!;
        Assert.Equal(active.MemoryPeakBytes, usage.MemoryPeakBytes);
        Assert.Equal("process-tree", usage.Method);
        Assert.True(usage.CpuSeconds > 0);
        worker.StandardInput.Close();
        await worker.WaitForExitAsync(token);
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    [Trait("Category", "MachineBound")]
    public async Task Compare_process_tree_with_kernel_accounting()
    {
        PlatformGate.LinuxOnly("needs a dedicated cgroup v2 scope");
        var root = WorkerCgroupTests.WritableDelegatedSubtree();
        Skip.If(root is null, "Run inside a dedicated run-*.scope with AGENT_STUDIO_TEST_CGROUP_ROOT.");
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var cgroup = WorkerCgroup.TryCreate(root!, directory.FullName, WorkerCgroup.NameFor(directory.FullName),
                WorkerResourceEnvelope.Compute(12, 2, 2), _ => { });
            Assert.NotNull(cgroup);
            using var worker = Start("""
                import subprocess, sys
                for i in range(10):
                    subprocess.run([sys.executable, '-c',
                        'import time; end = time.process_time() + 0.25\nwhile time.process_time() < end: pass'], check=True)
                print('done', flush=True)
                sys.stdin.readline()
                """, cgroup);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await using var release = worker.StandardInput;
            var tree = new ProcessTreeUsage(worker.Id);
            tree.Sample();
            Assert.Equal("done", await worker.StandardOutput.ReadLineAsync(timeout.Token));
            var sampled = tree.Sample()!.CpuSeconds;
            var exact = WorkerCgroup.ReadUsageFor(directory.FullName)!.CpuSeconds;
            release.Close();
            await worker.WaitForExitAsync(timeout.Token);
            output.WriteLine($"cgroup={exact:F4}s process-tree={sampled:F4}s");
            Assert.True(exact > 2);
            Assert.InRange(sampled / exact, 0.9, 1.1);
            Directory.Delete(cgroup.CgroupDirectory);
        }
        finally { directory.Delete(recursive: true); }
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    [Trait("Category", "MachineBound")]
    public async Task Measure_sample_cost_for_a_worker_and_eight_children()
    {
        PlatformGate.LinuxOnly("uses proc");
        using var worker = Start("""
            import subprocess, sys
            children = [subprocess.Popen([sys.executable, '-c', 'import sys; data = bytearray(16 * 1024**2); sys.stdin.read()'],
                stdin=subprocess.PIPE) for i in range(8)]
            print('ready', flush=True)
            sys.stdin.readline()
            for child in children:
                child.stdin.close()
                child.wait()
            """);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Assert.Equal("ready", await worker.StandardOutput.ReadLineAsync(timeout.Token));
        var tree = new ProcessTreeUsage(worker.Id);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            WorkerResourceUsage Snapshot()
            {
                var usage = tree.Sample()!;
                WorkerProcessAccounting.Save(directory.FullName, worker.Id, new(WorkerAttachment.Unavailable, usage));
                return usage;
            }

            while (Snapshot().MemoryPeakBytes < 128 * 1024 * 1024)
                await Task.Delay(100, timeout.Token);
            const int count = 50;
            using var observer = Process.GetCurrentProcess();
            var cpu = observer.TotalProcessorTime;
            var elapsed = Stopwatch.StartNew();
            for (var i = 0; i < count; i++) Snapshot();
            elapsed.Stop();
            observer.Refresh();
            var cost = observer.TotalProcessorTime - cpu;
            output.WriteLine($"{count} samples: {cost.TotalMilliseconds:F2} ms CPU, {elapsed.Elapsed.TotalMilliseconds:F2} ms elapsed.");
            Assert.NotNull(WorkerProcessAccounting.Read(directory.FullName, worker.Id));
        }
        finally
        {
            worker.StandardInput.Close();
            await worker.WaitForExitAsync(timeout.Token);
            directory.Delete(recursive: true);
        }
    }

    private static Process Start(string script, WorkerCgroup? group = null)
    {
        Skip.IfNot(File.Exists("/usr/bin/python3"), "The process fixture needs Python 3.");
        var launch = WorkerCgroup.Launch("/usr/bin/python3", ["-c", script], group);
        var start = new ProcessStartInfo(launch.FileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in launch.Arguments) start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }
}
