using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentRunner;

/// <summary>Bounded, disposable Git object copies shared by review and gate slots on one host.</summary>
internal static class HostSourceObjectCache
{
    private const long MaximumBytes = 4L * 1024 * 1024 * 1024;
    private const int MaximumEntries = 8;
    private const int MaximumLoads = 3;
    private const string ProofFolder = "source-verified";

    internal static string Root
    {
        get
        {
            var basePath = OperatingSystem.IsWindows()
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                    Environment.SpecialFolderOption.Create)
                : Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } xdg
                    ? xdg
                    : Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } home
                        ? Path.Combine(home, ".cache")
                        : string.Empty;
            return string.IsNullOrWhiteSpace(basePath) ? string.Empty
                : Path.Combine(basePath, "agentstudio", "source", "cache");
        }
    }

    internal static string EnsureRoot(string? cacheRoot = null)
    {
        var root = cacheRoot ?? Root;
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new InvalidOperationException(
                $"Host source cache root must be absolute; resolved '{root}'. "
                + "Set XDG_CACHE_HOME to an absolute path or configure an absolute HOME.");
        try { Directory.CreateDirectory(root); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Host source cache root '{root}' could not be created: {exception.Message}", exception);
        }
        return root;
    }

    internal static Task<(long Bytes, TimeSpan Ready)> MaterializeAsync(
        string repositoryUrl, string resultRef, string expectedSha, string destination,
        Func<string, IReadOnlyList<string>, bool, CancellationToken, Task<ProcessResult>> git,
        Func<DateTime> utcNow, CancellationToken ct, IReadOnlyList<string>? sparsePaths = null,
        string? cacheRoot = null, HostSourceCacheMaintenance.GitRunner? maintenanceGit = null)
    {
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(repositoryUrl)));
        return MaterializeAsync(key, repositoryUrl, expectedSha, destination, Fetch, git,
            utcNow, ct, sparsePaths, cacheRoot, maintenanceGit);

        async Task<long> Fetch(string root, string cache)
        {
            if (!Directory.Exists(cache))
                await Required(git, root, ["init", "--bare", "--quiet",
                    expectedSha.Length == 64 ? "--object-format=sha256" : "--object-format=sha1", cache], false, ct);
            // Only this fetch process receives scoped credentials.
            var before = ObjectBytes(cache);
            // Always store a pack: maintenance counts packs, not loose objects.
            await Required(git, cache, ["-c", "fetch.unpackLimit=1", "fetch", "--no-tags", "--no-recurse-submodules",
                "--no-auto-maintenance", repositoryUrl, resultRef], true, ct, "fetch");
            var fetched = await git(cache, ["rev-parse", "--verify", "FETCH_HEAD"], false, ct);
            if (!fetched.Success || !string.Equals(fetched.StdOut.Trim(), expectedSha,
                    StringComparison.OrdinalIgnoreCase))
                throw new ReviewInfrastructureException("ShaMismatch",
                    $"Fetched result ref '{resultRef}' at '{fetched.StdOut.Trim()}' "
                    + $"instead of expected Result-SHA '{expectedSha}'.");
            return Math.Max(0, ObjectBytes(cache) - before);
        }
    }

    internal static Task<(long Bytes, TimeSpan Ready)> MaterializeBundleAsync(
        string bundleSha256, string expectedSha, string destination,
        Func<CancellationToken, Task<byte[]>> download,
        Func<string, IReadOnlyList<string>, bool, CancellationToken, Task<ProcessResult>> git,
        Func<DateTime> utcNow, CancellationToken ct, IReadOnlyList<string>? sparsePaths = null,
        string? cacheRoot = null)
    {
        return MaterializeAsync(bundleSha256.ToLowerInvariant(), null, expectedSha, destination, LoadBundle,
            git, utcNow, ct, sparsePaths, cacheRoot);

        async Task<long> LoadBundle(string root, string cache)
        {
            var content = await download(ct);
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(content)),
                bundleSha256, StringComparison.OrdinalIgnoreCase))
                throw new ReviewInfrastructureException("SourceBundleDigestMismatch",
                    "Source bundle does not match its recorded SHA-256 digest.");
            var bundle = Path.Combine(root, "source-" + Guid.NewGuid().ToString("N") + ".bundle");
            try
            {
                await File.WriteAllBytesAsync(bundle, content, ct);
                await Required(git, root, ["clone", "--bare", "--quiet", bundle, cache], false, ct);
                return content.LongLength;
            }
            finally { if (File.Exists(bundle)) File.Delete(bundle); }
        }
    }

    private static async Task<(long Bytes, TimeSpan Ready)> MaterializeAsync(
        string key, string? repositoryUrl, string expectedSha, string destination,
        Func<string, string, Task<long>> load,
        Func<string, IReadOnlyList<string>, bool, CancellationToken, Task<ProcessResult>> git,
        Func<DateTime> utcNow, CancellationToken ct, IReadOnlyList<string>? sparsePaths, string? cacheRoot,
        HostSourceCacheMaintenance.GitRunner? maintenanceGit = null)
    {
        if (expectedSha.Length is not (40 or 64) || !expectedSha.All(Uri.IsHexDigit))
            throw new ReviewInfrastructureException("SnapshotUnavailable", "Host source requires an exact commit SHA.");
        var started = Stopwatch.StartNew();
        var validation = new Stopwatch();
        var copy = new Stopwatch();
        var checkout = new Stopwatch();
        var root = EnsureRoot(cacheRoot);
        var cache = Path.Combine(root, key);
        var proof = Path.Combine(cache, ProofFolder, expectedSha.ToLowerInvariant());
        var branch = "source-cache/" + expectedSha;
        var wait = new Stopwatch();
        var bytes = 0L;
        var enumerateMs = -1L;
        (int Packs, bool Bitmap) state = default;
        var loaded = false;
        string? corrupt = null;
        for (var loads = 0; ; loads++)
        {
            await using (await WaitForLeaseAsync(exclusive: false))
            {
                if (await IsReadyAsync())
                {
                    try
                    {
                        await CopyAsync();
                        Directory.SetLastWriteTimeUtc(cache, utcNow());
                        break;
                    }
                    catch (ReviewInfrastructureException) when (!loaded && !ct.IsCancellationRequested)
                    {
                        // Clone failure alone says nothing about the shared source.
                        // Diagnose the cache without writing to the failed destination.
                        validation.Start();
                        var diagnostic = await git(cache, ["--no-replace-objects", "fsck", "--full",
                            "--no-reflogs", "--no-dangling", "--no-progress"], false, ct);
                        validation.Stop();
                        if (diagnostic.ExitCode is not (> 0 and < 128))
                            throw;
                        corrupt = ObjectGeneration(cache);
                    }
                }
            }
            if (loads == MaximumLoads)
                throw new ReviewInfrastructureException("SnapshotUnavailable",
                    $"Host source cache entry was replaced {MaximumLoads} times before it could be copied.");
            await using (await WaitForLeaseAsync(exclusive: true)) await LoadAsync();
        }
        if (repositoryUrl is not null)
        {
            copy.Start();
            await Required(git, destination, ["remote", "set-url", "origin", repositoryUrl], false, ct);
            await Required(git, destination, ["remote", "set-branches", "origin", "*"], false, ct);
            await Required(git, destination, ["config", "--unset", "remote.origin.tagOpt"], false, ct);
            copy.Stop();
        }
        checkout.Start();
        if (sparsePaths is { Count: > 0 })
        {
            await Required(git, destination, ["sparse-checkout", "init", "--cone"], false, ct);
            await Required(git, destination, ["sparse-checkout", "set", "--", .. sparsePaths], false, ct);
        }
        await Required(git, destination, ["checkout", "--detach", expectedSha], false, ct);
        checkout.Stop();
        started.Stop();
        Console.Error.WriteLine(FormattableString.Invariant(
            $"host_source_cache_ready bytes={bytes} ready_ms={started.ElapsedMilliseconds} cache_wait_ms={wait.ElapsedMilliseconds} validation_ms={validation.ElapsedMilliseconds} copy_import_ms={copy.ElapsedMilliseconds} checkout_ms={checkout.ElapsedMilliseconds} enumerate_ms={enumerateMs} packs={state.Packs} bitmap={(state.Bitmap ? "true" : "false")}"));
        TryEvict(root, cache);
        if (HostSourceCacheMaintenance.IsDue(state)) HostSourceCacheMaintenance.Schedule(cache, maintenanceGit);
        return (bytes, started.Elapsed);

        async Task<FileStream> WaitForLeaseAsync(bool exclusive)
        {
            wait.Start();
            try { return await LeaseAsync(cache, exclusive, ct); }
            finally { wait.Stop(); }
        }

        async Task<bool> IsReadyAsync()
        {
            validation.Start();
            try { return IsComplete(cache) && await HasCommitAsync(cache, "refs/heads/" + branch, expectedSha, git, ct); }
            finally { validation.Stop(); }
        }

        // Runs under the exclusive lease and checks the entry again, because
        // another slot may have loaded or replaced it since the shared lease ended.
        async Task LoadAsync()
        {
            validation.Start();
            var present = false;
            if (Directory.Exists(cache))
            {
                var complete = IsComplete(cache);
                var damaged = complete && corrupt is not null && ObjectGeneration(cache) == corrupt;
                present = complete && !damaged && await HasCommitAsync(cache, expectedSha, expectedSha, git, ct);
                if (!present && (!complete || damaged || repositoryUrl is null || File.Exists(proof)))
                    Discard(cache);
            }
            corrupt = null;
            validation.Stop();
            if (!present)
            {
                copy.Start();
                bytes += await load(root, cache);
                copy.Stop();
                loaded = true;
            }
            validation.Start();
            if (!await HasCommitAsync(cache, expectedSha, expectedSha, git, ct))
                throw new ReviewInfrastructureException("SnapshotUnavailable",
                    "Host source cache does not contain the requested commit.");
            // Copies hold only a shared lease, so the ref they clone is written here.
            await Required(git, cache, ["update-ref", "refs/heads/" + branch, expectedSha], false, ct);
            validation.Stop();
            Directory.SetLastWriteTimeUtc(cache, utcNow());
        }

        async Task CopyAsync()
        {
            validation.Start();
            var generation = ObjectGeneration(cache);
            var verified = File.Exists(proof) && File.ReadAllText(proof) == generation;
            state = HostSourceCacheMaintenance.Inspect(cache);
            validation.Stop();
            // Beside the checkout, so the attempt cleanup removes it after a crash.
            var trace = destination + ".trace";
            copy.Start();
            try
            {
                // Use upload-pack against a single branch. Local clone mode
                // copies every object and ties transfer cost to the whole cache.
                await Required(git, root, ["--no-replace-objects", "-c", "fetch.unpackLimit=1", "-c",
                    verified ? "fetch.fsckObjects=false" : "fetch.fsckObjects=true",
                    "clone", "--no-local", "--no-checkout", "--no-tags", "--single-branch",
                    "--upload-pack", $"GIT_TRACE2_EVENT={ShellQuote(trace)} git-upload-pack",
                    "--branch", branch, cache, destination], false, ct, "clone");
            }
            finally
            {
                copy.Stop();
                enumerateMs = TakeEnumerateMs(trace);
            }
            if (!verified) WriteProof(proof, generation);
        }
    }

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Reads and removes the Git trace of one copy. The time is a diagnostic, so
    /// a missing or unreadable trace reports -1 and never fails the copy.
    /// </summary>
    private static long TakeEnumerateMs(string trace)
    {
        try
        {
            if (!File.Exists(trace)) return -1;
            var line = File.ReadLines(trace).FirstOrDefault(line =>
                line.Contains("\"region_leave\"", StringComparison.Ordinal)
                && line.Contains("\"label\":\"enumerate-objects\"", StringComparison.Ordinal));
            File.Delete(trace);
            if (line is null) return -1;
            using var json = JsonDocument.Parse(line);
            return (long)(json.RootElement.GetProperty("t_rel").GetDouble() * 1000);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Trace.TraceWarning("Host source cache copy trace could not be read: {0}", exception.Message);
            return -1;
        }
    }

    /// <summary>Paths of the proofs that were written for exactly this object generation.</summary>
    internal static IReadOnlyList<string> ProofsOf(string cache, string generation)
    {
        var folder = Path.Combine(cache, ProofFolder);
        return Directory.Exists(folder)
            ? Directory.GetFiles(folder).Where(path => Path.GetFileName(path).Length is 40 or 64
                && File.ReadAllText(path) == generation).ToList()
            : [];
    }

    /// <summary>Replaces a proof in one step, because parallel copies of the entry may read it.</summary>
    internal static void WriteProof(string proof, string generation)
    {
        var temporary = proof + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(proof)!);
            File.WriteAllText(temporary, generation);
            File.Move(temporary, proof, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Host source cache proof could not be saved: {0}", exception.Message);
        }
    }

    private static bool IsComplete(string cache)
        => File.Exists(Path.Combine(cache, "HEAD"))
            && Directory.Exists(Path.Combine(cache, "objects")) && HasIndependentObjectStore(cache);

    private static void Discard(string cache)
    {
        var bad = cache + ".corrupt-" + Guid.NewGuid().ToString("N");
        Directory.Move(cache, bad);
        ResilientDirectory.Delete(bad);
    }

    internal static bool HasIndependentObjectStore(string cache)
        => !File.Exists(Path.Combine(cache, "shallow"))
            && !File.Exists(Path.Combine(cache, "info", "grafts"))
            && !File.Exists(Path.Combine(cache, "objects", "info", "alternates"));

    /// <summary>Identity of the stored objects. Leftovers of a stopped Git process are not objects.</summary>
    internal static string ObjectGeneration(string cache)
    {
        if (!HasIndependentObjectStore(cache))
            throw new ReviewInfrastructureException("SnapshotUnavailable",
                "Host source cache requires a complete, independent object store.");
        var objects = new DirectoryInfo(Path.Combine(cache, "objects"));
        var inventory = new StringBuilder();
        foreach (var file in objects.EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(file => !HostSourceCacheMaintenance.IsTemporary(file.Name))
            .OrderBy(file => file.FullName, StringComparer.Ordinal))
            inventory.Append(Path.GetRelativePath(objects.FullName, file.FullName)).Append('|')
                .Append(file.Length).Append('|').Append(file.LastWriteTimeUtc.Ticks).Append('\n');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(inventory.ToString())));
    }

    private static async Task<bool> HasCommitAsync(string cache, string revision, string sha,
        Func<string, IReadOnlyList<string>, bool, CancellationToken, Task<ProcessResult>> git,
        CancellationToken ct)
    {
        var result = await git(cache, ["--no-replace-objects", "rev-parse", "--verify", revision + "^{commit}"], false, ct);
        return result.Success && string.Equals(sha, result.StdOut.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static long ObjectBytes(string cache)
    {
        var objects = Path.Combine(cache, "objects");
        return Directory.Exists(objects)
            ? Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories)
                .Sum(path => new FileInfo(path).Length)
            : 0;
    }

    private static async Task Required(
        Func<string, IReadOnlyList<string>, bool, CancellationToken, Task<ProcessResult>> git,
        string cwd, IReadOnlyList<string> args, bool credentialed, CancellationToken ct, string? command = null)
    {
        var result = await git(cwd, args, credentialed, ct);
        if (!result.Success)
            throw new ReviewInfrastructureException("SnapshotUnavailable",
                $"Source cache git {command ?? args[0]} failed: {result.StdErr.Trim()}");
    }

    /// <summary>
    /// Copies share an entry; load, repack and eviction hold it alone. The lease
    /// file lives outside the entry so recovery and eviction can replace it.
    /// </summary>
    internal static async Task<FileStream> LeaseAsync(string cache, bool exclusive, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return exclusive
                    ? new FileStream(cache + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                    : new FileStream(cache + ".lock", FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
            }
            catch (IOException) { await Task.Delay(100, ct); }
        }
    }

    private static void TryEvict(string root, string active)
    {
        try { Evict(root, active); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Host source cache sweep failed: {0}", exception.Message);
        }
    }

    private static void Evict(string root, string active)
    {
        var entries = Directory.EnumerateDirectories(root)
            .Where(path => Path.GetFileName(path).Length == 64)
            .Select(path => (Path: path, Stamp: Directory.GetLastWriteTimeUtc(path),
                Bytes: Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                    .Sum(file => new FileInfo(file).Length)))
            .OrderBy(entry => entry.Stamp).ToList();
        var bytes = entries.Sum(entry => entry.Bytes);
        while (entries.Count > 0 && (entries.Count > MaximumEntries || bytes > MaximumBytes))
        {
            var victim = entries.FirstOrDefault(entry => entry.Path != active);
            if (victim.Path is null) victim = entries[0];
            try
            {
                using var held = new FileStream(victim.Path + ".lock", FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
                ResilientDirectory.Delete(victim.Path);
                entries.Remove(victim);
                bytes -= victim.Bytes;
            }
            catch (IOException) { entries.Remove(victim); }
        }
    }
}
