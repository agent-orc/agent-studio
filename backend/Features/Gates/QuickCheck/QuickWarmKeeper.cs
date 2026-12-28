using System.Runtime.InteropServices;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

/// <summary>
/// AGT-5573: owns the warm copy between gate runs. It holds the memory
/// reservation, moves the copy to each new target with
/// <c>scripts/quick-warm.sh</c> and stops it when the host is drained, when a
/// gate needs the memory or when it is asked to end. The running build also ends
/// by itself when this process is gone.
/// </summary>
internal sealed class QuickWarmKeeper(string root, GateHostMemory memory, Action<string> log)
{
    private const string Script = "quick-warm.sh";
    private static readonly string[] ScriptFiles = [Script, "quick-warm.mjs"];
    private const int OtherPackages = 4;
    private const int Unusable = 3;

    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(500);
    /// <summary>Installing the packages and the first build, on a busy host.</summary>
    private static readonly TimeSpan StartLimit = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan MoveLimit = TimeSpan.FromMinutes(5);

    /// <summary>How long the start waits for memory before it leaves the host to the gates.</summary>
    internal TimeSpan AdmissionLimit { get; init; } = TimeSpan.FromMinutes(2);

    private string Copy => QuickWarmCopy.DirectoryOf(root);

    /// <summary>The body of the keeper process.</summary>
    public static async Task<int> RunProcessAsync(string root)
    {
        using var ended = new CancellationTokenSource();
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            ended.Cancel();
        });
        await new QuickWarmKeeper(root, GateHostMemory.ForWorker(replay: false),
            line => Console.WriteLine($"{DateTimeOffset.UtcNow:O} quick_warm {line}")).RunAsync(ended.Token);
        return 0;
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        await using var kept = QuickWarmCopy.TryKeep(root);
        if (kept is null) return;
        GateHostMemory.Lease reservation;
        using (var admission = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            admission.CancelAfter(AdmissionLimit);
            try
            {
                reservation = await memory.AcquireAsync("quick-warm", "copy", null,
                    new ProjectStageResources(QuickWarmCopy.ReservedBytes, MaxPerHost: 1), admission.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or GateHostMemory.CapacityException)
            {
                log("not started: the host has too little free memory");
                return;
            }
        }
        using (reservation)
        {
            memory.AnnounceWarmCopy();
            using var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watch = WatchAsync(end);
            try { await KeepAsync(end.Token); }
            catch (OperationCanceledException) when (end.IsCancellationRequested) { log("stopping"); }
            catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception)
            {
                log("failed: " + exception.Message);
            }
            finally
            {
                await end.CancelAsync();
                await watch;
                // A new copy may only follow when no process of this one is left.
                if (Directory.Exists(Copy))
                    await RunScriptAsync(Path.Combine(Copy, "bin"), root, TimeSpan.FromMinutes(1), CancellationToken.None, "stop");
                memory.WithdrawWarmCopy();
                log("stopped");
            }
        }
    }

    /// <summary>Cancels <paramref name="end"/> for every reason to stop, also while the copy starts or builds.</summary>
    private async Task WatchAsync(CancellationTokenSource end)
    {
        while (!end.IsCancellationRequested)
        {
            var reason = QuickWarmCopy.StopRequested(root) ? "the host is drained or the setting is off"
                : memory.WarmCopyIsInTheWay ? "the gates need the memory" : null;
            if (reason is not null)
            {
                log("stop: " + reason);
                await end.CancelAsync();
                return;
            }
            await Task.Delay(Tick, CancellationToken.None);
        }
    }

    private async Task KeepAsync(CancellationToken ct)
    {
        QuickWarmCopy.Target? current = null;
        while (true)
        {
            var target = QuickWarmCopy.ReadTarget(root) ?? throw new IOException("The target of the warm copy is missing.");
            if (target != current)
            {
                var result = current is null ? OtherPackages : await MoveAsync(target, ct);
                if (result == OtherPackages)
                {
                    if (current is not null) log("other package or build files: a new copy starts");
                    if (!await StartAsync(target, ct)) return;
                }
                // The copy still works for a check. The next round asks again.
                if (result != Unusable) current = target;
            }
            if (!await IsAliveAsync(ct))
            {
                log("the running build ended");
                return;
            }
            await Task.Delay(Tick * 4, ct);
        }
    }

    private Task<int> MoveAsync(QuickWarmCopy.Target target, CancellationToken ct)
        => RunScriptAsync(Path.Combine(Copy, "bin"), target.Source, MoveLimit, ct, "build", target.Commit);

    private async Task<bool> StartAsync(QuickWarmCopy.Target target, CancellationToken ct)
    {
        // The workspace of the gate run is gone by now, so the script comes from the commit.
        var scripts = Path.Combine(root, "scripts");
        Directory.CreateDirectory(scripts);
        foreach (var file in ScriptFiles)
        {
            var lines = new List<string>();
            await RemoteGateWorker.SourceGitAsync(target.Source, ["show", $"{target.Commit}:scripts/{file}"], root,
                TimeSpan.FromMinutes(1), ct, lines.Add);
            await File.WriteAllLinesAsync(Path.Combine(scripts, file), lines, ct);
        }
        // Also ends what a keeper left behind that was killed.
        await RunScriptAsync(scripts, root, TimeSpan.FromMinutes(1), ct, "stop");
        return await RunScriptAsync(scripts, target.Source, StartLimit, ct, "start", target.Commit) == 0;
    }

    private async Task<bool> IsAliveAsync(CancellationToken ct)
    {
        var state = "";
        await RunScriptAsync(Path.Combine(Copy, "bin"), root, TimeSpan.FromMinutes(1), ct, line => state = line, "status");
        return state != "stopped";
    }

    private Task<int> RunScriptAsync(string scripts, string repository, TimeSpan limit, CancellationToken ct,
        params string[] arguments) => RunScriptAsync(scripts, repository, limit, ct, log, arguments);

    private Task<int> RunScriptAsync(string scripts, string repository, TimeSpan limit, CancellationToken ct,
        Action<string> output, params string[] arguments)
        => RemoteGateProcess.RunForExitCodeAsync("env",
            [$"{QuickWarmCopy.DirectoryVariable}={Copy}", $"QUICK_WARM_OWNER_PID={Environment.ProcessId}",
                $"QUICK_WARM_TIMEOUT={(int)MoveLimit.TotalSeconds}", "bash", Path.Combine(scripts, Script), .. arguments],
            repository, limit, ct, output);
}
