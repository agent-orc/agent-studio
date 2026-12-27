using System.Collections.Concurrent;
using System.Diagnostics;

namespace AgentRunner;

/// <summary>
/// Packs a host source cache entry in the background so the next copy can use a
/// reachability bitmap instead of enumerating the whole history.
/// </summary>
internal static class HostSourceCacheMaintenance
{
    internal const int RepackAtPacks = 8;
    private static readonly TimeSpan RepackBudget = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan TerminationBudget = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, Pending> Running = new(StringComparer.Ordinal);

    internal delegate Task<ProcessResult> GitRunner(string cwd, IReadOnlyList<string> args, CancellationToken ct);

    /// <summary>Complete packs of an entry, and whether one of them has a bitmap.</summary>
    internal static (int Packs, bool Bitmap) Inspect(string cache)
    {
        var directory = Path.Combine(cache, "objects", "pack");
        if (!Directory.Exists(directory)) return (0, false);
        var indexes = Directory.GetFiles(directory, "pack-*.idx");
        return (indexes.Count(index => File.Exists(Path.ChangeExtension(index, ".pack"))),
            indexes.Any(index => File.Exists(Path.ChangeExtension(index, ".bitmap"))));
    }

    internal static bool IsDue((int Packs, bool Bitmap) state) => !state.Bitmap || state.Packs >= RepackAtPacks;

    /// <summary>
    /// Starts at most one repack per entry in this process and returns at once.
    /// It outlives the attempt that asked for it, so it never uses the attempt's
    /// cancellation, folders or credentials.
    /// </summary>
    internal static void Schedule(string cache, GitRunner? git = null)
    {
        var pending = new Pending();
        if (!Running.TryAdd(cache, pending))
        {
            pending.Stop.Dispose();
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                pending.Stop.CancelAfter(RepackBudget);
                await RepackAsync(cache, git ?? RunGitAsync, pending.Stop.Token);
            }
            catch (Exception exception)
            {
                // The copy that asked for this has already succeeded and the
                // entry stays usable; the next copy asks again.
                Console.Error.WriteLine(
                    $"host_source_cache_repack_failed entry={Path.GetFileName(cache)} "
                    + $"reason={exception.GetType().Name}: {exception.Message.ReplaceLineEndings(" ")}");
            }
            finally
            {
                Running.TryRemove(cache, out var _);
                pending.Done.SetResult();
            }
        });
    }

    /// <summary>Waits for the repacks of all entries below a cache root.</summary>
    internal static Task WaitAsync(string root)
        => Task.WhenAll(Below(root).Select(pending => pending.Done.Task));

    /// <summary>Ends the repacks below a cache root when the owning daemon stops.</summary>
    internal static async Task StopAsync(string root)
    {
        var pending = Below(root);
        foreach (var item in pending) item.Stop.Cancel();
        await Task.WhenAll(pending.Select(item => item.Done.Task));
    }

    /// <summary>Stops the repacks of the host cache when the daemon that holds it is disposed.</summary>
    internal static IAsyncDisposable StopWithDaemon() => new DaemonScope();

    /// <summary>Repacks an entry under its exclusive lease if that is still due.</summary>
    internal static async Task RepackAsync(string cache, GitRunner git, CancellationToken ct)
    {
        await using var lease = await HostSourceObjectCache.LeaseAsync(cache, exclusive: true, ct);
        // Another process may have repacked, discarded or evicted it meanwhile.
        if (!Directory.Exists(cache) || !HostSourceObjectCache.HasIndependentObjectStore(cache)) return;
        var before = Inspect(cache);
        if (!IsDue(before)) return;
        var elapsed = Stopwatch.StartNew();
        RemoveLeftovers(cache);
        var generation = HostSourceObjectCache.ObjectGeneration(cache);
        var proofs = HostSourceObjectCache.ProofsOf(cache, generation);
        var result = await git(cache,
            ["--no-replace-objects", "repack", "-a", "-d", "-q", "--write-bitmap-index"], ct);
        if (!result.Success)
            throw new ReviewInfrastructureException("SnapshotUnavailable",
                $"Source cache git repack failed: {result.StdErr.Trim()}");
        // Every proven commit has a ref, so the new pack holds the same objects
        // for it. A stop before this point only costs one more object check.
        var repacked = HostSourceObjectCache.ObjectGeneration(cache);
        foreach (var proof in proofs) HostSourceObjectCache.WriteProof(proof, repacked);
        Console.Error.WriteLine(FormattableString.Invariant(
            $"host_source_cache_repacked packs_before={before.Packs} ms={elapsed.ElapsedMilliseconds} packs={Inspect(cache).Packs} entry={Path.GetFileName(cache)}"));
    }

    /// <summary>
    /// Files a killed fetch or repack leaves behind. Git ignores a pack without
    /// its index, and a stale keep file would exclude its pack from the repack.
    /// The caller holds the exclusive lease, so no live process owns them.
    /// </summary>
    private static void RemoveLeftovers(string cache)
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(cache, "objects"), "*", SearchOption.AllDirectories)
            .Where(IsTemporary).ToList())
            Remove(file);
        var packs = Path.Combine(cache, "objects", "pack");
        if (!Directory.Exists(packs)) return;
        foreach (var file in Directory.GetFiles(packs, "pack-*"))
            if (Path.GetExtension(file) == ".keep" || !File.Exists(Path.ChangeExtension(file, ".idx"))
                || !File.Exists(Path.ChangeExtension(file, ".pack")))
                Remove(file);

        static void Remove(string file)
        {
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }
    }

    /// <summary>Git writes objects and packs under these names before it renames them into place.</summary>
    internal static bool IsTemporary(string file)
        => Path.GetFileName(file) is var name
            && (name.StartsWith("tmp_", StringComparison.Ordinal) || name.StartsWith(".tmp-", StringComparison.Ordinal));

    private static Task<ProcessResult> RunGitAsync(string cwd, IReadOnlyList<string> args, CancellationToken ct)
        => ProcessRunner.RunAsync("git", args, cwd,
            environment: new Dictionary<string, string?>
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH"),
                ["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot"),
                ["HOME"] = cwd,
                ["GIT_CONFIG_NOSYSTEM"] = "1",
                ["LC_ALL"] = "C",
            },
            clearEnvironment: true, isolateProcessGroup: true, ct: ct, terminationBudget: TerminationBudget);

    private static List<Pending> Below(string root)
        => Running.Where(item => item.Key == Path.Combine(root, Path.GetFileName(item.Key)))
            .Select(item => item.Value).ToList();

    private sealed class Pending
    {
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class DaemonScope : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await StopAsync(HostSourceObjectCache.Root);
    }
}
