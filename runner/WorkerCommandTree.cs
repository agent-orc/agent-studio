using System.Globalization;

namespace AgentRunner;

/// <param name="Names">File names of the first two arguments: the program, or the script an interpreter runs.</param>
internal sealed record WorkerProcess(int Pid, int ParentPid, int SessionId, long RssBytes, IReadOnlyList<string> Names);

/// <summary>
/// One command of the agent: the process it started with everything below it,
/// and processes of the same session that were handed to init, such as the
/// compiler server a build leaves running. <see cref="Roots"/> starts with the
/// command itself.
/// </summary>
internal sealed record WorkerCommand(IReadOnlyList<int> Roots, IReadOnlyList<int> Pids, int LargestPid, long RssBytes);

/// <summary>
/// Finds and ends the largest command inside a worker cgroup (AGT-5623). The
/// worker, the agent CLI and the processes between them are never part of a
/// command, so the agent keeps running and sees a failed command.
/// </summary>
internal static class WorkerCommandTree
{
    private static readonly string[] CliNames =
        [CliSelection.ClaudeCli, CliSelection.CodexCli, CliSelection.GeminiCli, "agy"];

    public static WorkerCommand? FindLargest(string cgroupDirectory, int workerPid, IEnumerable<string> cliBinaries)
        => SelectLargest(Snapshot(cgroupDirectory), workerPid,
            cliBinaries.Select(Path.GetFileName).OfType<string>().Concat(CliNames).ToHashSet(StringComparer.Ordinal));

    /// <summary>Null when the worker itself is not in the list: without it the agent cannot be told from a command.</summary>
    internal static WorkerCommand? SelectLargest(
        IReadOnlyList<WorkerProcess> processes, int workerPid, IReadOnlySet<string> cliNames)
    {
        var byPid = processes.DistinctBy(process => process.Pid).ToDictionary(process => process.Pid);
        if (!byPid.TryGetValue(workerPid, out var worker)) return null;
        var children = byPid.Values.Where(process => process.Pid != workerPid).ToLookup(process => process.ParentPid);

        var agent = new HashSet<int> { workerPid };
        ProtectNamedClis(worker, []);
        // A CLI under another name: Claude and Codex give every command its own session.
        if (agent.Count == 1) ProtectSession(worker);

        var sessions = agent.Select(pid => byPid[pid].SessionId).ToHashSet();
        var attached = agent.SelectMany(pid => children[pid]).Where(process => !agent.Contains(process.Pid))
            .Select(root => (Roots: new List<int> { root.Pid }, Members: Tree(root))).ToList();
        var reachable = attached.SelectMany(command => command.Members).Select(member => member.Pid)
            .Concat(agent).ToHashSet();
        var orphans = byPid.Values.Where(process => !reachable.Contains(process.Pid) && !byPid.ContainsKey(process.ParentPid));
        foreach (var orphan in orphans)
        {
            // A session shared with the agent says nothing about the command it came from.
            var owner = sessions.Contains(orphan.SessionId) ? default : attached.FirstOrDefault(command =>
                command.Members.Any(member => member.SessionId == orphan.SessionId));
            if (owner.Roots is null) attached.Add(([orphan.Pid], Tree(orphan)));
            else
            {
                owner.Roots.Add(orphan.Pid);
                owner.Members.AddRange(Tree(orphan));
            }
        }
        return attached
            .Select(command => new WorkerCommand(command.Roots, command.Members.Select(member => member.Pid).ToArray(),
                command.Members.MaxBy(member => member.RssBytes)!.Pid, command.Members.Sum(member => member.RssBytes)))
            .MaxBy(command => command.RssBytes);

        void ProtectNamedClis(WorkerProcess process, IReadOnlyList<int> path)
        {
            foreach (var child in children[process.Pid])
            {
                IReadOnlyList<int> below = [.. path, child.Pid];
                if (!child.Names.Any(cliNames.Contains))
                {
                    ProtectNamedClis(child, below);
                    continue;
                }
                agent.UnionWith(below);
                ProtectLauncherChain(child);
            }
        }

        // The npm launcher of a CLI starts the real binary under the same name.
        void ProtectLauncherChain(WorkerProcess cli)
        {
            foreach (var child in children[cli.Pid].Where(child => child.Names.Any(cliNames.Contains)))
            {
                agent.Add(child.Pid);
                ProtectLauncherChain(child);
            }
        }

        void ProtectSession(WorkerProcess process)
        {
            foreach (var child in children[process.Pid].Where(child => child.SessionId == worker.SessionId))
            {
                agent.Add(child.Pid);
                ProtectSession(child);
            }
        }

        List<WorkerProcess> Tree(WorkerProcess root)
        {
            var members = new List<WorkerProcess> { root };
            for (var index = 0; index < members.Count; index++) members.AddRange(children[members[index].Pid]);
            return members;
        }
    }

    /// <summary>Ends every tree of the command and returns whether the command itself was signalled.</summary>
    public static bool Stop(string cgroupDirectory, WorkerCommand command, Action<string> log)
    {
        var context = $"worker-memory-throttle cgroup={Path.GetFileName(cgroupDirectory)}";
        // The start time is read while the process is still a member, so a
        // number the kernel hands out again afterwards is refused by the guard.
        var starts = command.Roots.ToDictionary(pid => pid, StartedAt);
        var members = ReadMembers(cgroupDirectory);
        var stopped = false;
        foreach (var pid in command.Roots)
        {
            if (starts[pid] is not { } startedAt || !members.Contains(pid)) continue;
            bool signalled;
            try { signalled = ProcessSignalGuard.TryKillTree(pid, context, startedAt, log); }
            catch (AggregateException exception)
            {
                // The root was signalled; some descendant had already gone.
                log($"[runner] {context} pid={pid} tree only partly signalled: {exception.Message}");
                signalled = true;
            }
            if (pid == command.Roots[0]) stopped = signalled;
        }
        return stopped;
    }

    private static DateTime? StartedAt(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static IReadOnlyList<WorkerProcess> Snapshot(string cgroupDirectory)
        => ReadMembers(cgroupDirectory).Select(Read).OfType<WorkerProcess>().ToArray();

    private static HashSet<int> ReadMembers(string cgroupDirectory)
    {
        try
        {
            return File.ReadAllLines(Path.Combine(cgroupDirectory, "cgroup.procs"))
                .Select(line => int.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ? pid : 0)
                .Where(pid => pid > 0).ToHashSet();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
    }

    private static WorkerProcess? Read(int pid)
    {
        try
        {
            var directory = $"/proc/{pid.ToString(CultureInfo.InvariantCulture)}";
            var stat = File.ReadAllText(directory + "/stat");
            // The name in parentheses may hold spaces and parentheses itself.
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4
                || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent)
                || !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var session))
                return null;
            var names = File.ReadAllText(directory + "/cmdline").Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Take(2).Select(argument => Path.GetFileName(argument)!).ToArray();
            return new(pid, parent, session, WorkerMemoryWatch.ReadRss(pid), names);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }
}
