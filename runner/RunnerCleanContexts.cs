using AgentStudio.CliHosting;

namespace AgentRunner;

/// <summary>Retains task session homes on a coding host between attempts.</summary>
internal sealed class RunnerCleanContexts(
    string root,
    Func<IReadOnlyList<PersistedRunnerSlot>> slots,
    Action<string> log)
{
    private static readonly string ProbeHash = TaskCleanContextStore.TaskIdentityHash(ProviderAuthProbe.CleanContextIdentity);
    private CleanContextUsage? _usage;

    public CleanContextUsage? Usage => Volatile.Read(ref _usage);

    internal void Sweep(DateTimeOffset now, CancellationToken stop)
    {
        try
        {
            stop.ThrowIfCancellationRequested();
            var homes = TaskCleanContextStore.Inventory(root);
            if (OperatingSystem.IsLinux() && homes.Count > 0)
            {
                // Slots reserve the task before the daemon reads continuation state
                // or launches a worker.
                var reserved = slots().Select(slot => TaskCleanContextStore.TaskIdentityHash(slot.TaskKey))
                    .ToHashSet(StringComparer.Ordinal);
                var cutoff = now - TaskCleanContextStore.DefaultRetention;
                reserved.Add(ProbeHash);
                var candidates = homes.Where(home =>
                    (home.TaskIdentityHash is not { } hash || !reserved.Contains(hash))
                    && home.LastUsedAtUtc < cutoff)
                    .ToArray();
                var sweep = TaskCleanContextStore.SweepHomes(root, candidates);
                foreach (var failure in sweep.FailedPaths) log($"clean-context-remove-failed path={failure}");
                if (sweep.Deleted > 0)
                    log($"clean-context-swept removed={sweep.Deleted} candidates={candidates.Length}");
                if (candidates.Length > 0) homes = TaskCleanContextStore.Inventory(root);
            }
            stop.ThrowIfCancellationRequested();
            Volatile.Write(ref _usage, new CleanContextUsage(root, homes.Sum(home =>
                RunnerPreparationCopies.Measure(new DirectoryInfo(home.Path), stop)), homes.Count));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log($"clean-context-sweep-failed error={ex.Message}");
        }
    }
}

public sealed record CleanContextUsage(string Path, long Bytes, int Count);
