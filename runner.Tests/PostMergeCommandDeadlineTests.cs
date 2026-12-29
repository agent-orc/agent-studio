using System.Diagnostics;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5237: on 20.12.2026 a post-merge run stayed on "test command 7" for hours
/// after dotnet test had printed its results, because the command's output pipe
/// stayed open after its main process exited.
/// </summary>
public sealed class PostMergeCommandDeadlineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "post-merge-deadline-" + Guid.NewGuid().ToString("N"));
    private readonly HttpClient _http = new();
    private readonly FakeTimeProvider _clock = new();

    public PostMergeCommandDeadlineTests() => Directory.CreateDirectory(_root);

    // Linux-only: the descendant joins the command's process group or leaves it through setsid.
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Command_ends_within_the_drain_bound_while_a_descendant_keeps_its_output_open(bool ownSession)
    {
        PlatformGate.LinuxOnly("the descendant is placed with setsid and observed through /proc");
        var pidFile = Path.Combine(_root, "descendant.pid");
        using var output = new StringWriter();
        var worker = Worker(output, outputDrainLimit: TimeSpan.FromSeconds(1));
        using var failSafe = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var started = Stopwatch.StartNew();
        int? descendant = null;
        try
        {
            var result = await worker.RunCommand(
                $"{(ownSession ? "setsid " : "")}sleep 120 & echo $! > '{pidFile}'; echo 'Passed! - Failed: 0'",
                new Dictionary<string, string>(), failSafe.Token);
            descendant = int.Parse(File.ReadAllText(pidFile).Trim());

            Assert.True(started.Elapsed < TimeSpan.FromSeconds(20), $"The command took {started.Elapsed}.");
            Assert.Equal(0, result.ExitCode);
            Assert.False(result.TimedOut);
            Assert.Contains("Passed! - Failed: 0", result.Output);
            Assert.Contains("post-merge test command 1: main process exited with 0, a descendant held its output open for 1 s",
                output.ToString());
            if (!ownSession)
                Assert.True(SpinWait.SpinUntil(() => !Directory.Exists($"/proc/{descendant}"), TimeSpan.FromSeconds(10)),
                    "The descendant in the command's process group was not ended.");
        }
        finally
        {
            if (descendant is { } pid)
                try { using var process = Process.GetProcessById(pid); process.Kill(); }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
        }
    }

    // Linux-only: the command runs through sh with a process group of its own.
    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Command_past_its_limit_is_reported_as_timed_out()
    {
        PlatformGate.LinuxOnly("the command is stopped through its isolated process group");
        using var output = new StringWriter();
        var commandStep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = Worker(output, progress: new PostMergeRunProgress("deadline", _clock, line =>
        {
            if (line.Contains("step test command 1,", StringComparison.Ordinal)) commandStep.TrySetResult();
        }));
        using var failSafe = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var started = Stopwatch.StartNew();

        var run = worker.RunCommand("sleep 120", new Dictionary<string, string>(), failSafe.Token);
        await commandStep.Task.WaitAsync(failSafe.Token);
        _clock.Advance(PostMergeDeadline.CommandLimit);

        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => run);
        Assert.Equal("Post-merge test command exceeded its time limit.", timeout.Message);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(20), $"The command took {started.Elapsed}.");
        Assert.False(failSafe.IsCancellationRequested);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Command_failure_survives_an_unreadable_process_list_during_cleanup(bool deadline)
    {
        PlatformGate.LinuxOnly("uses a simulated cgroup v2 process list");
        var list = Path.Combine(_root, "cgroup.procs");
        File.WriteAllText(list, Environment.ProcessId.ToString());
        var host = new RunnerOptions
        {
            ServerUrl = "http://test/", RunnerId = "runner", RunnerName = "fixture",
            Hostname = "host", BackendName = "fixture", WorkDir = _root, BaseBranch = "main",
            PostMergeDedicated = true, CheckContainer = new PostMergeContainer(_root),
        };
        using var output = new StringWriter();
        var worker = new PostMergeRunCommand(new("demo", _root, "http://test/", "develop", "origin", "unused",
            "window", 1, TimeSpan.Zero, 1, [], false), output, _clock, _http, hostOptions: host);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = worker.RunCommand("touch started && exec sleep 60", TestEnvelope.EmptyEnvironment, stop.Token);
        try
        {
            while (!File.Exists(Path.Combine(_root, "started")))
            {
                if (run.IsCompleted) await run;
                await Task.Delay(20, stop.Token);
            }
            File.Delete(list);
            if (deadline) _clock.Advance(PostMergeDeadline.CommandLimit);
            else stop.Cancel();
            Exception primary = deadline
                ? await Assert.ThrowsAsync<TimeoutException>(() => run)
                : await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.IsType<FileNotFoundException>(primary.Data["ContainerCleanup"]);
        }
        finally { stop.Cancel(); }
    }

    private PostMergeRunCommand Worker(TextWriter output, TimeSpan? outputDrainLimit = null,
        PostMergeRunProgress? progress = null)
        => new(new PostMergeRunOptions("demo", _root, "http://test/", "develop", "origin", "unused", "window",
                6, TimeSpan.Zero, 1, [], false), output, _clock, _http)
        {
            OutputDrainLimit = outputDrainLimit ?? PostMergeDeadline.OutputDrainAfterExit,
            Progress = progress,
        };

    public void Dispose()
    {
        _http.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
