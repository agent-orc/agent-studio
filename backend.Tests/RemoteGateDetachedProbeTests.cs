using System.Diagnostics;
using AgentStudio.Pipeline;
using AgentStudio.Shared;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4749: the detached integration worker probe, run by a real shell with a
/// real <c>flock</c> against a run folder, as the gate host runs it.
///
/// <para>
/// The incident: the gate host VM restarted under a running integration gate.
/// The run folder survived, no process held its worker, and the probe kept
/// answering "still running" until the run deadline, so the develop handoff
/// stayed reserved.
/// </para>
/// <para>The gate host is Linux; the probe needs <c>sh</c> and <c>flock</c>, so each proof is machine-bound.</para>
/// </summary>
public sealed class RemoteGateDetachedProbeTests : IDisposable
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(120);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "detached-probe-" + Guid.NewGuid().ToString("N"));
    private readonly string _run;
    private Process? _worker;

    public RemoteGateDetachedProbeTests()
    {
        _run = Path.Combine(_root, "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(_run);
        File.WriteAllText(Path.Combine(_run, "heartbeat"), "");
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task StartedWorkerWithoutLockHolder_IsGone_AndALateLaunchIsFenced()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_run, "started"), "");

        Assert.Equal([RemoteGateTransport.WorkerGoneMarker], await ProbeAsync());
        Assert.True(File.Exists(Path.Combine(_run, "cancel")));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task LiveWorkerHoldingTheStartLock_IsStillRunning()
    {
        if (OperatingSystem.IsWindows()) return;
        await StartWorkerAsync();

        Assert.Empty(await ProbeAsync());
        Assert.False(File.Exists(Path.Combine(_run, "cancel")));

        // The gate host restarts: every process of the worker is gone.
        StopWorker();
        Assert.Equal([RemoteGateTransport.WorkerGoneMarker], await ProbeAsync());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task LaunchWithinItsStartGrace_IsNotDeclaredLost()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Empty(await ProbeAsync());
        Assert.False(File.Exists(Path.Combine(_run, "cancel")));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task LaunchThatNeverStartedAfterItsGrace_IsGone()
    {
        if (OperatingSystem.IsWindows()) return;
        // A launch at the Unix epoch is far older than any start grace.
        File.SetLastWriteTimeUtc(Path.Combine(_run, "heartbeat"), DateTime.UnixEpoch);

        Assert.Equal([RemoteGateTransport.WorkerGoneMarker], await ProbeAsync());
        Assert.True(File.Exists(Path.Combine(_run, "cancel")));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task VerdictWins_OverAMissingWorker()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_run, "started"), "");
        File.WriteAllText(Path.Combine(_run, "response.json"), "{}");

        Assert.Equal(["READY"], await ProbeAsync());
        Assert.False(File.Exists(Path.Combine(_run, "cancel")));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task ExitedWorkerOrMissingFolder_IsLost()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_run, "exited"), "");
        Assert.Equal(["LOST"], await ProbeAsync());

        Directory.Delete(_run, recursive: true);
        Assert.Equal(["LOST"], await ProbeAsync());
    }

    private async Task<List<string>> ProbeAsync()
    {
        var command = RemoteGateTransport.DetachedProbeCommand(_run, "", Grace);
        var lines = new List<string>();
        using var process = Process.Start(new ProcessStartInfo("sh")
        {
            ArgumentList = { "-c", command },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"probe failed ({process.ExitCode}): {stderr}");
        lines.AddRange(stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return lines;
    }

    private async Task StartWorkerAsync()
    {
        _worker = Process.Start(new ProcessStartInfo("flock")
        {
            ArgumentList = { "worker-start.lock", "sh", "-c", "touch started; exec sleep 600" },
            WorkingDirectory = _run,
            UseShellExecute = false,
        })!;
        var started = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(_run, "started")))
        {
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), "the fixture worker did not start");
            await Task.Delay(20);
        }
    }

    private void StopWorker()
    {
        if (_worker is null) return;
        try
        {
            if (!_worker.HasExited) _worker.Kill(entireProcessTree: true);
            _worker.WaitForExit(10_000);
        }
        finally
        {
            _worker.Dispose();
            _worker = null;
        }
    }

    public void Dispose()
    {
        StopWorker();
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) { SilentCatch.Note(ex, "Detached probe test cleanup is best-effort."); }
    }
}
