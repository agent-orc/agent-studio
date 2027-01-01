using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

/// <summary>
/// AGT-5573: the one warm copy of the interface on a gate host, as the gate
/// workers see it. A worker over SSH lives for one run only, so the copy belongs
/// to a <see cref="QuickWarmKeeper"/> process. The workers and the keeper share
/// the files below <paramref name="root"/>.
/// </summary>
/// <param name="launch">Starts the keeper for a root as a process that outlives this one.</param>
public sealed class QuickWarmCopy(string root, bool enabled, Action<string> launch)
{
    internal const string SettingVariable = "QUICK_WARM";
    internal const string DirectoryVariable = "QUICK_WARM_DIR";
    internal const string KeeperFlag = "--quick-warm-keeper";
    internal const long ReservedBytes = 5 * GateHostMemory.GiB;

    /// <summary>What the copy shall show next. Every check writes a new one, also for the same commit.</summary>
    /// <param name="Source">The source cache of the project on this host. It has the commit.</param>
    internal sealed record Target(string Id, string Project, string Source, string Commit);

    internal bool Enabled { get; } = enabled;

    internal static QuickWarmCopy ForThisHost() => new(LocalStateRoot.Combine("agentstudio", "quick-warm"),
        Environment.GetEnvironmentVariable(SettingVariable) == "1", LaunchKeeper);

    internal static string DirectoryOf(string root) => Path.Combine(root, "copy");
    internal static string LogOf(string root) => Path.Combine(root, "keeper.log");
    private static string TargetOf(string root) => Path.Combine(root, "target.json");
    private static string StopOf(string root) => Path.Combine(root, "stop");

    /// <summary>The folder of the copy when it is ready and belongs to this project, otherwise null.</summary>
    internal string? ReadyFor(string? project)
        => Enabled && ReadTarget(root)?.Project == project && File.Exists(Path.Combine(DirectoryOf(root), "ready"))
            ? DirectoryOf(root) : null;

    /// <summary>
    /// Moves the copy to the live commit after a check, and starts it when there is
    /// none. A quick commit is one commit on top of the live one. This never
    /// changes the result of the check.
    /// </summary>
    internal async Task FollowLiveAsync(string? project, string source, string repository, string quickCommit,
        ILogger logger, CancellationToken ct)
    {
        if (!Enabled || project is null) return;
        try
        {
            string? live = null;
            await RemoteGateWorker.SourceGitAsync(repository, ["rev-parse", "--verify", quickCommit + "^"], repository,
                TimeSpan.FromSeconds(30), ct, line => live = line);
            var running = IsKept(root);
            if (running && ReadTarget(root)?.Project != project) return;
            Directory.CreateDirectory(root);
            new AtomicJsonFileWriter().Write(TargetOf(root),
                JsonSerializer.Serialize(new Target(Guid.NewGuid().ToString("N"), project, source, live!)));
            File.Delete(StopOf(root));
            if (!running) launch(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException
            or System.ComponentModel.Win32Exception)
        {
            logger.LogWarning(exception, "quick_warm_not_moved project={Project} commit={Commit}", project, quickCommit);
        }
    }

    /// <summary>Asks a running copy to stop. The next quick check may start it again.</summary>
    internal void RequestStop()
    {
        if (!IsKept(root)) return;
        try { File.WriteAllText(StopOf(root), ""); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { AgentStudio.Shared.SilentCatch.Note(exception, "Warm copy: the stop request could not be written"); }
    }

    /// <summary>Asks a running copy to stop and waits until its processes have ended.</summary>
    internal async Task StopAsync(TimeSpan limit)
    {
        RequestStop();
        for (var clock = Stopwatch.StartNew(); IsKept(root) && clock.Elapsed < limit;) await Task.Delay(100);
    }

    internal static Target? ReadTarget(string root)
    {
        try { return JsonSerializer.Deserialize<Target>(File.ReadAllText(TargetOf(root))); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Shared.SilentCatch.Note(exception, "Warm copy: there is no target");
            return null;
        }
    }

    internal static bool StopRequested(string root) => File.Exists(StopOf(root));

    /// <summary>The lock of the one keeper on this host, or null while another one holds it.</summary>
    internal static FileStream? TryKeep(string root)
    {
        try { return new FileStream(Path.Combine(root, "keeper.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    private static bool IsKept(string root)
    {
        if (!Directory.Exists(root)) return false;
        using var free = TryKeep(root);
        return free is null;
    }

    /// <summary>
    /// The keeper outlives a worker that <c>flock</c> and <c>timeout</c> started
    /// over SSH. It gets its own session and closes the inherited files; with the
    /// lock of the run still open, the run would never count as ended.
    /// </summary>
    internal const string DetachScript = """
        for file in /proc/$$/fd/*; do file=${file##*/}; if ((file > 2)); then eval "exec $file>&-"; fi; done
        log=$1; shift
        exec "$@" </dev/null >"$log" 2>&1
        """;

    internal static void Launch(string root, IReadOnlyList<string> command)
    {
        var start = new ProcessStartInfo("setsid")
        { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in (string[])["bash", "-c", DetachScript, "quick-warm", LogOf(root), .. command])
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start);
    }

    private static void LaunchKeeper(string root)
    {
        var program = Environment.ProcessPath!;
        string[] worker = Path.GetFileNameWithoutExtension(program) == "dotnet"
            ? [program, Assembly.GetEntryAssembly()!.Location] : [program];
        Launch(root, [.. worker, KeeperFlag, root]);
    }
}
