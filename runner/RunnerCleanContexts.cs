using AgentStudio.CliHosting;

namespace AgentRunner;

/// <summary>Retains task session homes on a coding host between attempts.</summary>
internal sealed class RunnerCleanContexts(
    string root,
    Func<IReadOnlyList<PersistedRunnerSlot>> slots,
    Action<string> log)
{
    private static readonly string ProbeHash = TaskCleanContextStore.TaskIdentityHash(ProviderAuthProbe.CleanContextIdentity);
    /// <summary>Upper bound of one prune pass. The next pass continues with the homes left.</summary>
    internal static readonly TimeSpan PruneBudget = TimeSpan.FromMinutes(2);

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
                var reserved = ReservedHashes();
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

    /// <summary>
    /// Remove the regenerable Codex folders of homes whose task holds no slot.
    /// The store skips any home a worker or probe currently holds.
    /// </summary>
    internal void PruneRegenerable(TimeSpan budget, CancellationToken stop)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(budget);
        try
        {
            var reserved = ReservedHashes();
            var candidates = TaskCleanContextStore.Inventory(root)
                .Where(home => home.TaskIdentityHash is { } hash && !reserved.Contains(hash))
                .ToArray();
            var prune = TaskCleanContextStore.PruneRegenerable(root, candidates, limit.Token);
            foreach (var failure in prune.FailedPaths) log($"clean-context-prune-failed path={failure}");
            var timedOut = limit.IsCancellationRequested && !stop.IsCancellationRequested;
            if (prune.Deleted > 0 || timedOut)
                log($"clean-context-pruned homes={prune.Deleted} candidates={candidates.Length}"
                    + (timedOut ? " time-limit=reached" : ""));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log($"clean-context-prune-failed error={ex.Message}");
        }
    }

    // Slots reserve the task before the daemon reads continuation state or
    // launches a worker.
    private HashSet<string> ReservedHashes()
        => slots().Select(slot => TaskCleanContextStore.TaskIdentityHash(slot.TaskKey))
            .ToHashSet(StringComparer.Ordinal);
}

public sealed record CleanContextUsage(string Path, long Bytes, int Count);
