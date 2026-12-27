using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AgentRunner;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>Background repack and shared leases of the host source cache on real Git repositories.</summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class HostSourceCacheMaintenanceTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private readonly string _root = Directory.CreateTempSubdirectory("source-maintenance-").FullName;
    private readonly FakeTimeProvider _clock = new();
    private readonly List<IReadOnlyList<string>> _calls = [];
    private Func<Task>? _duringClone;

    private string Origin => Path.Combine(_root, "origin");
    private string CacheRoot => Path.Combine(_root, "cache");
    private string Cache => Path.Combine(CacheRoot,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Origin))));
    private string PackFolder => Path.Combine(Cache, "objects", "pack");
    private int Fetches => Calls("fetch");

    public void Dispose()
    {
        HostSourceCacheMaintenance.StopAsync(CacheRoot).GetAwaiter().GetResult();
        ResilientDirectory.Delete(_root);
    }

    [Fact]
    public async Task Cold_entry_is_packed_with_a_bitmap_and_the_next_copy_equals_a_direct_clone()
    {
        var sha = await CreateHistoryAsync(2_100);
        var previousError = Console.Error;
        using var log = new StringWriter(CultureInfo.InvariantCulture);
        string warm;
        Console.SetError(TextWriter.Synchronized(log));
        try
        {
            await MaterializeAsync(sha, "cold");
            await HostSourceCacheMaintenance.WaitAsync(CacheRoot);
            warm = await MaterializeAsync(sha, "warm");
        }
        finally { Console.SetError(previousError); }

        Assert.Equal((1, true), HostSourceCacheMaintenance.Inspect(Cache));
        Assert.Equal(1, Fetches);
        // The repack renewed the proof, so the warm copy does not check every object again.
        Assert.Equal(1, Calls("fetch.fsckObjects=true"));
        Assert.Equal(1, Calls("fetch.fsckObjects=false"));
        var direct = Path.Combine(_root, "direct");
        await Git(_root, "clone", "-q", "--no-local", "--no-tags", Origin, direct);
        foreach (var query in new string[][] { ["rev-parse", "HEAD"], ["rev-parse", "HEAD^{tree}"],
            ["rev-list", "--count", "HEAD"], ["rev-list", "--objects", "--count", "HEAD"] })
            Assert.Equal(await Git(direct, query), await Git(warm, query));
        Assert.Equal("2100", await Git(warm, "rev-list", "--count", "HEAD"));
        await Git(warm, "fsck", "--full", "--strict");

        var lines = log.ToString().Split('\n');
        var ready = lines.Where(line => line.StartsWith("host_source_cache_ready ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, ready.Length);
        Assert.Contains("packs=1 bitmap=false", ready[0], StringComparison.Ordinal);
        Assert.Matches(@" enumerate_ms=\d+ packs=1 bitmap=true", ready[1]);
        Assert.Matches(@"^host_source_cache_repacked packs_before=1 ms=\d+",
            Assert.Single(lines, line => line.StartsWith("host_source_cache_repacked", StringComparison.Ordinal)));
        Assert.False(File.Exists(warm + ".trace"));
    }

    [Fact]
    public async Task Entry_is_packed_again_when_loads_reach_the_pack_limit()
    {
        await MaterializeAsync(await CreateHistoryAsync(3), "cold");
        await HostSourceCacheMaintenance.WaitAsync(CacheRoot);
        for (var packs = 2; packs <= HostSourceCacheMaintenance.RepackAtPacks; packs++)
        {
            Assert.Equal((packs - 1, true), HostSourceCacheMaintenance.Inspect(Cache));
            await Git(Origin, "commit", "-q", "--allow-empty", "-m", "next " + packs);
            await MaterializeAsync(await Git(Origin, "rev-parse", "HEAD"), "load-" + packs);
            await HostSourceCacheMaintenance.WaitAsync(CacheRoot);
        }
        Assert.Equal((1, true), HostSourceCacheMaintenance.Inspect(Cache));
    }

    [Fact]
    public async Task Warm_copies_run_together_and_a_repack_waits_for_both()
    {
        var sha = await CreateHistoryAsync(3);
        await MaterializeAsync(sha, "cold");
        await HostSourceCacheMaintenance.WaitAsync(CacheRoot);
        foreach (var bitmap in Directory.GetFiles(PackFolder, "*.bitmap")) File.Delete(bitmap);

        var inside = 0;
        var together = Signal();
        var release = Signal();
        _duringClone = async () =>
        {
            if (Interlocked.Increment(ref inside) == 2) together.SetResult();
            await release.Task;
        };
        var first = MaterializeAsync(sha, "first", IdleGit);
        var second = MaterializeAsync(sha, "second", IdleGit);
        await together.Task.WaitAsync(Patience);

        var copiesDone = false;
        var repack = HostSourceCacheMaintenance.RepackAsync(Cache, (cwd, args, ct) =>
        {
            Assert.True(Volatile.Read(ref copiesDone));
            return ProcessRunner.RunAsync("git", args, cwd, ct: ct);
        }, CancellationToken.None);
        await Task.Delay(500);
        Assert.False(repack.IsCompleted);
        Volatile.Write(ref copiesDone, true);
        release.SetResult();

        await Task.WhenAll(first, second, repack).WaitAsync(Patience);
        Assert.Equal((1, true), HostSourceCacheMaintenance.Inspect(Cache));
        Assert.Equal(1, Fetches);
    }

    [Fact]
    public async Task Stopped_repack_leaves_a_usable_entry_and_the_next_one_removes_its_files()
    {
        var sha = await CreateHistoryAsync(50);
        var started = Signal();
        await MaterializeAsync(sha, "cold", async (_, _, ct) =>
        {
            // What a killed pack-objects leaves: a partial pack and one that never got its index.
            var pack = await File.ReadAllBytesAsync(Directory.GetFiles(PackFolder, "*.pack").Single(), ct);
            File.WriteAllBytes(Path.Combine(PackFolder, "tmp_pack_partial"), pack[..(pack.Length / 2)]);
            File.WriteAllBytes(Path.Combine(PackFolder, ".tmp-1-pack-" + new string('a', 40) + ".pack"), pack);
            File.WriteAllBytes(Path.Combine(PackFolder, "pack-" + new string('b', 40) + ".pack"), pack);
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        await started.Task.WaitAsync(Patience);
        await HostSourceCacheMaintenance.StopAsync(CacheRoot).WaitAsync(Patience);
        Assert.Equal((1, false), HostSourceCacheMaintenance.Inspect(Cache));

        // This copy succeeds from the interrupted entry and asks for the next repack.
        var copy = await MaterializeAsync(sha, "after-stop");
        Assert.Equal(sha, await Git(copy, "rev-parse", "HEAD"));
        await HostSourceCacheMaintenance.WaitAsync(CacheRoot);

        Assert.Equal(1, Fetches);
        Assert.Equal((1, true), HostSourceCacheMaintenance.Inspect(Cache));
        Assert.Single(Directory.GetFiles(PackFolder, "*.pack"));
        Assert.DoesNotContain(Directory.GetFiles(PackFolder), HostSourceCacheMaintenance.IsTemporary);
    }

    [Fact]
    public async Task Cold_load_hands_out_its_copy_before_the_repack_starts()
    {
        var sha = await CreateHistoryAsync(3);
        var destination = Path.Combine(_root, "cold");
        var release = Signal();
        var checkedOut = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Completes although the repack is held back.
        await MaterializeAsync(sha, "cold", async (cwd, args, ct) =>
        {
            checkedOut.SetResult(File.Exists(Path.Combine(destination, "file.txt")));
            await release.Task;
            return await ProcessRunner.RunAsync("git", args, cwd, ct: ct);
        }).WaitAsync(Patience);
        Assert.True(await checkedOut.Task.WaitAsync(Patience));
        Assert.Equal((1, false), HostSourceCacheMaintenance.Inspect(Cache));

        release.SetResult();
        await HostSourceCacheMaintenance.WaitAsync(CacheRoot);
        Assert.Equal((1, true), HostSourceCacheMaintenance.Inspect(Cache));
    }

    [Fact]
    public async Task Failed_repack_does_not_fail_the_copy_or_the_entry()
    {
        var sha = await CreateHistoryAsync(3);
        await MaterializeAsync(sha, "cold", (_, _, _) => Task.FromResult(new ProcessResult(128, "", "no space left")));
        await HostSourceCacheMaintenance.WaitAsync(CacheRoot);
        await MaterializeAsync(sha, "warm");
        Assert.Equal(1, Fetches);
    }

    [Fact]
    public async Task Corrupt_packed_entry_is_discarded_and_loaded_again()
    {
        var sha = await CreateHistoryAsync(3);
        await MaterializeAsync(sha, "cold");
        await HostSourceCacheMaintenance.WaitAsync(CacheRoot);
        await DamagePackedObjectAsync(Cache, await Git(Origin, "rev-parse", "HEAD~1:file.txt"));

        var copy = await MaterializeAsync(sha, "after-damage");
        Assert.Equal(2, Fetches);
        Assert.Equal(1, Calls("fsck"));
        await Git(copy, "fsck", "--full");
        await HostSourceCacheMaintenance.WaitAsync(CacheRoot);
        await Git(Cache, "fsck", "--full");
        Assert.Equal((1, true), HostSourceCacheMaintenance.Inspect(Cache));
    }

    /// <summary>Overwrites one object inside a pack and keeps the file time, as silent disk damage does.</summary>
    internal static async Task DamagePackedObjectAsync(string cache, string sha)
    {
        foreach (var index in Directory.GetFiles(Path.Combine(cache, "objects", "pack"), "*.idx"))
        {
            var row = (await Git(cache, "verify-pack", "-v", index)).Split('\n')
                .FirstOrDefault(line => line.StartsWith(sha + " ", StringComparison.Ordinal));
            if (row is null) continue;
            var fields = row.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var pack = Path.ChangeExtension(index, ".pack");
            var stamp = File.GetLastWriteTimeUtc(pack);
            File.SetAttributes(pack, FileAttributes.Normal);
            await using (var stream = File.Open(pack, FileMode.Open, FileAccess.Write))
            {
                stream.Position = long.Parse(fields[4], CultureInfo.InvariantCulture) + 1;
                stream.Write(new byte[int.Parse(fields[3], CultureInfo.InvariantCulture) - 1]);
            }
            File.SetLastWriteTimeUtc(pack, stamp);
            return;
        }
        Assert.Fail($"Object {sha} is not packed in {cache}.");
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Task<ProcessResult> IdleGit(string cwd, IReadOnlyList<string> args, CancellationToken ct)
        => Task.FromResult(new ProcessResult(1, "", "not part of this test"));

    private async Task<string> CreateHistoryAsync(int commits)
    {
        await Git(_root, "init", "-q", "-b", "main", Origin);
        await Git(Origin, "config", "user.email", "cache@example.invalid");
        await Git(Origin, "config", "user.name", "Cache Test");
        var stream = new StringBuilder();
        for (var index = 1; index <= commits; index++)
        {
            var content = $"revision {index}\n";
            var message = $"commit {index}";
            stream.Append(CultureInfo.InvariantCulture,
                $"commit refs/heads/main\ncommitter Cache Test <cache@example.invalid> {1_700_000_000 + index} +0000\n")
                .Append(CultureInfo.InvariantCulture, $"data {message.Length}\n{message}\n")
                .Append(CultureInfo.InvariantCulture, $"M 100644 inline file.txt\ndata {content.Length}\n{content}\n");
        }
        var import = await ProcessRunner.RunAsync("git", ["fast-import", "--quiet"], Origin, stdin: stream.ToString());
        Assert.True(import.Success, import.StdErr);
        await Git(Origin, "reset", "-q", "--hard");
        return await Git(Origin, "rev-parse", "HEAD");
    }

    private async Task<string> MaterializeAsync(string sha, string name,
        HostSourceCacheMaintenance.GitRunner? maintenanceGit = null)
    {
        var destination = Path.Combine(_root, name);
        await HostSourceObjectCache.MaterializeAsync(Origin, sha, sha, destination, Run,
            () => _clock.GetUtcNow().UtcDateTime, CancellationToken.None,
            cacheRoot: CacheRoot, maintenanceGit: maintenanceGit);
        return destination;
    }

    private async Task<ProcessResult> Run(string cwd, IReadOnlyList<string> args, bool _, CancellationToken ct)
    {
        lock (_calls) _calls.Add(args);
        if (args.Contains("clone") && _duringClone is { } hook) await hook();
        return await ProcessRunner.RunAsync("git", args, cwd, ct: ct);
    }

    private int Calls(string argument)
    {
        lock (_calls) return _calls.Count(args => args.Contains(argument));
    }

    private static async Task<string> Git(string cwd, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, cwd);
        Assert.True(result.Success, result.StdErr);
        return result.StdOut.Trim();
    }
}
